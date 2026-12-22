using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Windows.Automation;
using System.Windows.Automation.Text;

internal struct Prediction
{
    internal readonly int Section;
    internal readonly WordCue Cue;
    internal Prediction(int section, WordCue cue) { Section = section; Cue = cue; }
}

internal sealed partial class PageReply
{
    internal bool CanTrack { get { return !selection && reply != null && reply.Length <= TextLimit; } }

    internal sealed partial class Layout
    {
        internal int[] Ordered;

        internal int Resolve(int section, string[] context, int ordinal)
        {
            if (context == null || context.Length == 0 || section < 0 || section >= Sections.Length) return -1;
            if (Sections[section].HasWords) return Words.FindTimedWord(context, Sections[section], ordinal);
            if (Spoken == null) return -1;
            var span = SpokenSections[section];
            if (Ordered != null && ordinal > 0 && ordinal <= span.End - span.Start)
            {
                int index = span.Start + ordinal - 1;
                if (Ordered[index] >= 0 && Spoken.FindTimedWord(context, span, ordinal) == index) return Ordered[index];
            }
            return Words.FindAnchoredWord(context, Spoken, span);
        }

        internal IEnumerable<int> Priorities(IEnumerable<Prediction> predictions)
        {
            var seen = new HashSet<int>();
            foreach (var prediction in predictions)
            {
                int index = Resolve(prediction.Section, prediction.Cue.Context, prediction.Cue.Ordinal);
                if (index >= 0 && !Positions.ContainsKey(index) && seen.Add(index)) yield return index;
            }
        }

        // Recognition may reveal only one or two future timings at 2x. Once an
        // exact section and cue have been located, also prepare its next few
        // printed words. Geometry alone never authorizes a word highlight or
        // scroll: the renderer will still need the actual matching audio cue.
        internal IEnumerable<int> GeometryPriorities(Prediction[] plan)
        {
            var seen = new HashSet<int>();
            foreach (int index in Priorities(plan))
            {
                seen.Add(index);
                yield return index;
            }
            foreach (var prediction in plan.Take(2))
            {
                int section = prediction.Section;
                if (section < 0 || section >= Sections.Length || !Sections[section].HasWords) continue;
                int index = Resolve(section, prediction.Cue.Context, prediction.Cue.Ordinal);
                if (index < 0) continue;
                for (int next = index + 1; next < Math.Min(index + 7, Sections[section].End); next++)
                    if (!Positions.ContainsKey(next) && seen.Add(next)) yield return next;
            }
        }

        internal bool SameView(Layout other)
        {
            return other != null && Words == other.Words && View == other.View && Lines.SequenceEqual(other.Lines);
        }

        internal PageLocation Near(int section, WordCue cue, out bool unresolved)
        {
            int index;
            var hit = FindPosition(section, cue.Context, cue.Ordinal, out unresolved, out index);
            if (!hit.HasWord || hit.HasSentence || !Sections[section].HasWords || Spans == null) return hit;
            var span = Array.Find(Spans, s => s.Start <= index && index < s.End);
            if (!span.HasWords) return hit;
            var boxes = new List<Rectangle>();
            PageLocation neighbor;
            for (int i = Math.Max(index - 32, span.Start); i < Math.Min(index + 33, span.End); i++)
                if (Positions.TryGetValue(i, out neighbor) && neighbor.HasWord) boxes.AddRange(neighbor.Word);
            if (boxes.Count > 1) hit.Sentence = boxes.ToArray();
            return hit;
        }
    }

    internal ReplyPixels Surface(Layout layout)
    {
        if (!CanTrack || body == null || layout == null || layout.Lines.Length == 0) return null;
        var doc = document;
        var region = conversation;
        var scope = codexScope;
        return new ReplyPixels(Window, title, renderedText, doc, body.Clone(),
            () => (viewIsCurrent == null || viewIsCurrent()) && (scope == null || scope.Mounted()),
            layout.Lines, layout.View, () => {
                var rect = doc.Current.BoundingRectangle;
                if (region != null) rect = region.Bounds(rect);
                if (scope != null)
                {
                    var feed = scope.Feed.Current;
                    if (feed.IsOffscreen) return System.Windows.Rect.Empty;
                    rect.Intersect(feed.BoundingRectangle);
                }
                return rect;
            });
    }

    // At 2x a short word can finish before a normal speculative retry. Give
    // the active cue and its immediate successor another chance in time, while
    // keeping the full cooldown on distant, often offscreen predictions.
    internal static bool RetryDue(long elapsed, bool current, bool upcoming)
    {
        return elapsed >= RetryAfter(current, upcoming);
    }

    internal static int RetryAfter(bool current, bool upcoming)
    {
        return current ? 25 : upcoming ? 60 : 350;
    }

    internal int RetryDelay(long missed)
    {
        return (int)Math.Max(0L, RetryAfter(true, false) - (retry.ElapsedMilliseconds - missed));
    }

    internal Layout Track(Layout previous, Prediction[] plan, Func<bool> active, int budget,
        Dictionary<int, long> lastMiss)
    {
        if (!active() || body == null || previous.Words != words) return null;
        Layout next = previous;
        long until = retry.ElapsedMilliseconds + budget;
        Func<bool> timeLeft = () => active() && retry.ElapsedMilliseconds < until;
        int attempts = 0;
        int first = plan.Length == 0 ? -1 :
            previous.Resolve(plan[0].Section, plan[0].Cue.Context, plan[0].Cue.Ordinal);
        int second = plan.Length < 2 ? -1 :
            previous.Resolve(plan[1].Section, plan[1].Cue.Context, plan[1].Cue.Ordinal);
        foreach (int i in previous.GeometryPriorities(plan))
        {
            if (!timeLeft() || attempts >= 12) break;
            long missed;
            if (lastMiss.TryGetValue(i, out missed) &&
                !RetryDue(retry.ElapsedMilliseconds - missed, i == first, i == second)) continue;
            attempts++;
            var token = words.FigureAt(i) ?? words.At(i);
            var range = RangeAt(token);
            var area = VisibleBounds(ReadBounds(range), previous.View);
            if (area.Length == 0 || !area.All(box => previous.Lines.Any(row => row.IntersectsWith(box))))
            {
                lastMiss[i] = retry.ElapsedMilliseconds;
                continue;
            }
            lastMiss.Remove(i);
            lastResolvedRange = range;
            lastResolvedOffset = token.Index;
            if (next == previous) next = previous.Fork();
            next.Positions[i] = new PageLocation { Word = area };
        }
        // The sequential sweep starts at the top of the reply. Once speech
        // has a plan, avoid spending its budget on earlier offscreen lines.
        if (plan.Length == 0 && timeLeft() && previous.SpanIndex < previous.Spans.Length)
        {
            next = previous.Fork();
            int allowance = 6;
            FillLayout(next, () => allowance-- > 0 && timeLeft(), timeLeft);
        }
        return ValidateLayout(next, active) ? next : null;
    }

    internal bool ScrollTracked(Layout layout, Prediction current, Func<bool> active, Action<double> shifted)
    {
        if (conversation == null || current.Cue.Context == null || current.Cue.BetweenWords ||
            !active() || current.Section < 0 || current.Section >= layout.Sections.Length ||
            !layout.Sections[current.Section].HasWords) return false;
        int index = layout.Resolve(current.Section, current.Cue.Context, current.Cue.Ordinal);
        PageLocation location;
        if (index < 0 || !layout.Positions.TryGetValue(index, out location) || !location.HasWord) return false;
        lastVisibleWord = index;
        if (previousSection == current.Section) previousSection = -1;
        var box = location.Word[0];
        var view = layout.View;
        // Trigger a short, forward-only movement while the speaking row is
        // still visible. Never use a predicted word as a scroll target.
        if (box.Bottom < view.Bottom - Math.Min(view.Height * .22, 120) || view.Height < 80 ||
            !scrollRecovery.TryScroll(words.At(index).Index, true, retry.ElapsedMilliseconds)) return false;
        if (!active() || !ValidateLayout(layout, active)) return false;
        double aim = view.Top + view.Height * .58 - Math.Min(box.Height, view.Height * .12);
        double delta = Math.Min(view.Height * .30, box.Top - aim);
        return delta > 0 && conversation.Ease(delta, active, shifted);
    }
}

internal sealed partial class ConversationViewport
{
    internal static double[] Motion(double pixels, double height)
    {
        if (pixels == 0 || height <= 0 || double.IsNaN(pixels) || double.IsInfinity(pixels)) return new double[0];
        int n = Math.Max(4, Math.Min(12, (int)Math.Ceiling(16 * Math.Abs(pixels) / height)));
        var steps = new double[n];
        double before = 0;
        for (int i = 0; i < n; i++)
        {
            double t = (i + 1.0) / n;
            double position = pixels * t * t * (3 - 2 * t);
            steps[i] = position - before;
            before = position;
        }
        return steps;
    }

    internal enum StepState { Waiting, Reached, Interrupted }

    internal static StepState Movement(double from, double target, double actual)
    {
        double direction = Math.Sign(target - from);
        if ((actual - from) * direction < -1 || (actual - target) * direction > 2)
            return StepState.Interrupted;
        return Math.Abs(target - actual) <= 1.1 ? StepState.Reached : StepState.Waiting;
    }

    internal bool Ease(double pixels, Func<bool> active, Action<double> shifted)
    {
        var state = scroll.Current;
        double start = state.VerticalScrollPercent, size = state.VerticalViewSize;
        double height = region.Current.BoundingRectangle.Height;
        if (!state.VerticallyScrollable || size <= 0 || size >= 100 || start < 0 || height <= 0) return false;
        double length = height * (100 / size - 1);
        double requested = ScrollPercent(start, size, height, pixels);
        double total = (requested - start) * length / 100;
        if (Math.Abs(total) < 2) return false;
        var timer = Stopwatch.StartNew();
        double measured = start, moved = 0;
        foreach (double step in Motion(total, height))
        {
            if (!active() || timer.ElapsedMilliseconds > 300) break;
            var live = scroll.Current;
            if (Math.Abs(measured - live.VerticalScrollPercent) * length / 100 > 2 ||
                Math.Abs(live.VerticalViewSize - size) > .001) break;
            long tick = timer.ElapsedMilliseconds;
            moved += step;
            double target = ScrollPercent(start, size, height, moved);
            double prior = live.VerticalScrollPercent;
            if ((target - prior) * Math.Sign(pixels) * length / 100 <= 1.1) continue;
            if (!active()) break;
            scroll.SetScrollPercent(ScrollPattern.NoScroll, target);
            // Chromium may acknowledge the call a frame before the new position.
            // Only advance the overlay by measured motion. Abandon this movement
            // if the user moves the page independently or the viewport changes.
            while (active())
            {
                var after = scroll.Current;
                double actual = after.VerticalScrollPercent;
                if (!active() || actual < 0 || !after.VerticallyScrollable ||
                    Math.Abs(after.VerticalViewSize - size) > .001) return true;
                var stepState = Movement(prior * length / 100, target * length / 100, actual * length / 100);
                if (stepState == StepState.Interrupted) return true;
                if (actual != measured)
                {
                    measured = actual;
                    shifted((measured - start) * length / 100);
                }
                if (stepState == StepState.Reached) break;
                if (timer.ElapsedMilliseconds - tick > 75) return true;
                Thread.Sleep(3);
            }
            int wait = (int)(15 - (timer.ElapsedMilliseconds - tick));
            if (wait > 0) Thread.Sleep(wait);
        }
        return moved != 0;
    }
}
