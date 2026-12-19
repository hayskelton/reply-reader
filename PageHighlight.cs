using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows.Automation;
using System.Windows.Automation.Text;
using System.Windows.Forms;

internal struct PageLocation
{
    internal Rectangle[] Sentence;
    internal Rectangle[] Word;
    internal string Problem;
    internal Rectangle SampleCrop;
    internal bool HasSentence { get { return Sentence != null && Sentence.Length != 0; } }
    internal bool HasWord { get { return Word != null && Word.Length != 0; } }
}

internal struct PageSection
{
    internal int Start;
    internal int End;
    internal bool HasWords { get { return End > Start; } }
}

// A short, immutable window of actual UI Automation bounds. The playback
// thread only resolves text here. All provider calls stay on the serial worker.
internal sealed class NativeWordFrame
{
    private readonly PageWords words;
    private readonly int section, first;
    private readonly PageSection span;
    private readonly Rectangle[][] boxes;
    private readonly Rectangle[] sentence;
    private readonly long checkedAt;

    internal NativeWordFrame(PageWords words, int section, PageSection span, int first,
        Rectangle[][] boxes, Rectangle[] sentence, long checkedAt)
    {
        this.words = words;
        this.section = section;
        this.span = span;
        this.first = first;
        this.boxes = boxes;
        this.sentence = sentence;
        this.checkedAt = checkedAt;
    }

    internal PageLocation Locate(int current, string[] context, long now)
    {
        if (current != section || context == null || now - checkedAt > 180) return default(PageLocation);
        int offset = words.FindPageWord(context, span) - first;
        if (offset < 0 || offset >= boxes.Length) return default(PageLocation);
        return new PageLocation { Sentence = sentence, Word = boxes[offset] };
    }

    internal bool NeedsRefresh(long now) { return now - checkedAt >= 60; }
}

// One verified automatic read. UI Automation calls run serially on a worker.
internal sealed partial class PageReply
{
    private const int TextLimit = 32000;
    internal string CodexThreadId { get; set; }
    internal readonly IntPtr Window;
    internal IList<string> Sections { get; set; }
    private readonly string title;
    private readonly string reply;
    private readonly bool selection;
    private readonly bool anchorsOnly;
    internal bool SimilarRendering { get { return anchorsOnly; } }
    private readonly Func<bool> viewIsCurrent;
    private readonly bool excludeEmbeddedDocuments;
    private readonly CodexChatPane codexScope;
    private readonly Stopwatch retry = Stopwatch.StartNew();
    private long nextBind;
    private int failedBinds;
    private AutomationElement document;
    private TextPatternRange body;
    private string renderedText;
    private PageWords words;
    private PageWords spokenWords;
    private PageSection[] spokenSections;
    private ConversationViewport conversation;
    private PageSection[] sectionIndex;
    private int lastSection = -1;
    private PageSection[] sentences;
    private int lastSentence;
    private TextPatternRange sentenceRange;
    private long nextSentenceRangeAttempt;
    private int lastVisibleWord = -1;
    private readonly PageScrollRecovery scrollRecovery = new PageScrollRecovery();
    internal bool ForwardOnly;
    internal Layout PreparedLayout;

    internal bool Reusable(IntPtr window, string expectedTitle, string expectedReply)
    {
        if (window != Window || title != expectedTitle || reply != expectedReply || selection ||
            codexScope != null || PreparedLayout == null) return false;
        try { return ValidateLayout(PreparedLayout, () => Native.GetForegroundWindow() == Window); }
        catch (Exception) { return false; }
    }
    private volatile int previousSection = -1;
    private long previousUntil;

    internal void RequestSection(int section, int step)
    {
        System.Threading.Interlocked.Exchange(ref previousUntil, retry.ElapsedMilliseconds + 2500);
        previousSection = step < 0 ? section : -1;
    }

    internal static double FollowDelta(double delta, double height, bool backward)
    {
        if (height <= 0 || (delta < 0 && !backward)) return 0;
        return Math.Sign(delta) * Math.Min(Math.Abs(delta), height * .55);
    }
    private string lastContext;
    private int lastOrdinal;
    private TextPatternRange wordRange;
    private int wordIndex;
    private TextPatternRange lastResolvedRange;
    private int lastResolvedOffset;

    internal PageReply(IntPtr window, string title, string reply, AutomationElement document,
        TextPatternRange body, string renderedText, bool selection = false, Func<bool> viewIsCurrent = null,
        bool excludeEmbeddedDocuments = false, CodexChatPane codexScope = null, bool anchorsOnly = false)
    {
        Window = window;
        this.title = title;
        this.reply = reply;
        this.selection = selection;
        this.anchorsOnly = anchorsOnly;
        this.viewIsCurrent = viewIsCurrent;
        this.excludeEmbeddedDocuments = excludeEmbeddedDocuments;
        this.codexScope = codexScope;
        this.document = document;
        this.body = body;
        this.renderedText = renderedText;
    }

    // A Codex range can start with an embedded object or a line break.
    // FindText and GetText then disagree about offsets. Pin the start to the
    // actual reply endpoint and only advance the end, never outside the reply.
    private TextPatternRange OpeningRange()
    {
        var token = Regex.Match(renderedText, @"[\p{L}\p{Nd}]+");
        int count = token.Success ? Math.Min(64, token.Index + token.Length) : 1;
        var start = TextPatternRangeEndpoint.Start;
        var end = TextPatternRangeEndpoint.End;
        try
        {
            var range = body.Clone();
            range.MoveEndpointByRange(end, body, start);
            range.MoveEndpointByUnit(end, TextUnit.Character, count);
            if (range.CompareEndpoints(end, body, end) > 0) range.MoveEndpointByRange(end, body, end);
            if (range.CompareEndpoints(start, body, start) == 0 &&
                range.CompareEndpoints(end, body, start) > 0) return range;
        }
        catch (InvalidOperationException) { }
        if (!token.Success) return null;
        var first = body.FindText(token.Value, false, false);
        return first != null && AtOffset(first, token) ? first : null;
    }

    // Only the explicit Read path calls this, after the final chat check.
    // Anchor inside the verified response. Never scroll the entire document
    // to zero or search the thread for an opening that might occur twice.
    internal string RevealOpening(Func<bool> active)
    {
        if (!active() || selection || Window != Native.GetForegroundWindow()) return "inactive";
        using (Native.PhysicalPixelScope.Enter())
        {
            if (body == null && (!anchorsOnly || !Bind())) return "no_range";
            if (document == null || string.IsNullOrWhiteSpace(renderedText)) return "empty_range";
            var first = OpeningRange();
            if (first == null) return "no_opening";
            var region = ConversationViewport.Find(document, body.GetEnclosingElement()) ??
                ConversationViewport.Find(document, first.GetEnclosingElement());
            var view = document.Current;
            if (view.IsOffscreen || view.Name != title || !active()) return "inactive";
            var viewport = region == null ? view.BoundingRectangle : region.Bounds(view.BoundingRectangle);
            if (viewport.IsEmpty || viewport.Height < 40) return "no_viewport";
            Func<bool> current = () => active() && Native.GetForegroundWindow() == Window &&
                (viewIsCurrent == null || viewIsCurrent()) && (codexScope == null || codexScope.Mounted()) &&
                document.Current.Name == title && body.GetText(renderedText.Length + 1) == renderedText &&
                active() && Native.GetForegroundWindow() == Window;

            // Chromium can clip an offscreen range to nothing and silently
            // ignore ScrollIntoView. Use the verified text node's top instead.
            var line = ReadBounds(first).FirstOrDefault(b => b.Width > 0 && b.Height >= 4);
            if (line.Height < 4 && region != null)
                line = region.OpeningBounds(document, body, first, viewport);
            if (line.Height >= 4 && line.Width > 0)
            {
                double delta = ConversationViewport.OpeningDelta(line, viewport);
                if (delta == 0) return "visible";
                if (!current()) return "inactive";
                if (region != null)
                {
                    PreparedLayout = null;
                    if (region.ScrollBy(delta)) return "positioned";
                    if (line.Top >= viewport.Top && line.Bottom <= viewport.Bottom) return "visible";
                }
            }
            if (!current()) return "inactive";
            PreparedLayout = null;
            first.ScrollIntoView(true);
            if (region == null) return "range";
            // With only clipped geometry, take one bounded step in a proven
            // direction and remeasure. No scrolling loop during playback.
            System.Threading.Thread.Sleep(32);
            if (!current()) return "inactive";
            line = ReadBounds(first).FirstOrDefault(b => b.Width > 0 && b.Height >= 4);
            if (line.Height < 4)
            {
                double step = region.OffscreenDelta(document, first, viewport);
                if (step == 0 || !current() || !region.ScrollBy(step)) return "range";
                System.Threading.Thread.Sleep(32);
                line = ReadBounds(first).FirstOrDefault(b => b.Width > 0 && b.Height >= 4);
                if (line.Height < 4) return "clipped";
            }
            double adjust = ConversationViewport.OpeningDelta(line, viewport);
            if (adjust != 0 && current()) region.ScrollBy(adjust);
            return "recovered";
        }
    }

    internal PageLocation Locate(int section, string[] context, Func<bool> canScroll = null)
    {
        return LocateCore(section, context, canScroll, false);
    }

    internal PageLocation LocateForTracking(int section, WordCue cue, Func<bool> canScroll)
    {
        return LocateCore(section, cue.Context, canScroll, true, cue.Ordinal);
    }

    private PageLocation LocateCore(int section, string[] context, Func<bool> canScroll, bool smooth, int ordinal = 0)
    {
        var result = new PageLocation();
        try
        {
            if (Native.GetForegroundWindow() != Window || (viewIsCurrent != null && !viewIsCurrent())) return result;
            if (reply.Length > TextLimit)
                return new PageLocation { Problem = "The reply is too long for on-page highlighting." };
            if (body == null && !Bind())
                return new PageLocation { Problem = "Windows did not expose the reply text range." };
            if (string.IsNullOrEmpty(renderedText) || renderedText.Length > TextLimit)
                return new PageLocation { Problem = "The rendered reply text is empty or exceeds the on-page limit." };
            var view = document.Current;
            if (view.IsOffscreen || view.Name != title || body.GetText(renderedText.Length + 1) != renderedText)
            {
                body = null;
                return new PageLocation { Problem = "The visible reply changed during highlighting." };
            }
            if (Sections == null || section < 0 || section >= Sections.Count) return result;
            if (words == null) IndexBody();
            if (!sectionIndex[section].HasWords)
                return LocateInChangedSection(section, context, view.BoundingRectangle);
            int wordIndex = ordinal > 0 ? SelectTimedRange(section, context, ordinal) : SelectRange(section, context);
            int sentence = lastSentence;

            bool useWord = context != null && wordRange != null;
            TextPatternRange anchor = useWord ? wordRange : sentenceRange;
            if (conversation == null && anchor != null)
                conversation = ConversationViewport.Find(document, anchor.GetEnclosingElement());

            var viewport = ViewportBounds(view.BoundingRectangle);
            if (viewport.IsEmpty) return result;
            var wordBoxes = context == null ? null : ReadBounds(wordRange);
            var sentenceBoxes = ReadBounds(sentenceRange);
            result = LocateBounds(sentenceBoxes, wordBoxes, viewport, sentenceRange != null);
            if (sentenceRange != null && !result.HasSentence && result.HasWord &&
                retry.ElapsedMilliseconds >= nextSentenceRangeAttempt)
            {
                // A visible word with no sentence bounds can indicate a stale
                // composite range. Resolve it again from the verified reply.
                ResolveSentence(sentences[sentence], wordIndex);
                sentenceBoxes = ReadBounds(sentenceRange);
                result = LocateBounds(sentenceBoxes, wordBoxes, viewport, sentenceRange != null);
            }
            if (!useWord) anchor = sentenceRange;

            var anchorBoxes = useWord ? wordBoxes : sentenceBoxes;
            var anchorBox = anchorBoxes == null ? System.Windows.Rect.Empty :
                anchorBoxes.FirstOrDefault(box => box.Width > 0 && box.Height >= 4);
            double scrollDelta = conversation == null ? 0 : ConversationViewport.ScrollDelta(anchorBox, viewport);
            bool anchorVisible = useWord ? result.HasWord : result.HasSentence;
            if (anchorVisible && useWord && previousSection == section) previousSection = -1;
            bool backward = previousSection == section &&
                retry.ElapsedMilliseconds <= System.Threading.Interlocked.Read(ref previousUntil);
            bool restrictUp = smooth || ForwardOnly;
            bool above = restrictUp && scrollDelta < 0 && !backward;
            if (restrictUp) scrollDelta = FollowDelta(scrollDelta, viewport.Height, backward);
            int targetWord = useWord ? wordIndex : sentence >= 0 ? sentences[sentence].Start : -1;
            if (anchorVisible) lastVisibleWord = targetWord;
            if (anchor != null && !above && (!restrictUp || useWord) && (!anchorVisible || scrollDelta != 0) &&
                Native.GetForegroundWindow() == Window &&
                canScroll != null && canScroll())
            {
                int anchorOffset = words.At(targetWord).Index;
                if (scrollRecovery.TryScroll(anchorOffset, anchorVisible, retry.ElapsedMilliseconds))
                {
                    try
                    {
                        bool moved = scrollDelta != 0 && (smooth ?
                            conversation.Ease(scrollDelta, canScroll, shift => { }) : conversation.ScrollBy(scrollDelta));
                        if (!moved && !anchorVisible)
                        {
                            double recoveryDelta = conversation == null ? 0 :
                                conversation.OffscreenDelta(document, anchor, viewport);
                            if (recoveryDelta == 0 && conversation != null && !result.HasSentence && !result.HasWord)
                                recoveryDelta = conversation.HiddenTextDelta(document, body, anchor, viewport);
                            if (recoveryDelta == 0 && conversation != null && lastVisibleWord >= 0 &&
                                !result.HasSentence && !result.HasWord)
                            {
                                recoveryDelta = ConversationViewport.RecoveryStep(viewport.Height,
                                    targetWord.CompareTo(lastVisibleWord));
                            }
                            if (restrictUp) recoveryDelta = FollowDelta(recoveryDelta, viewport.Height, backward);
                            if (Native.GetForegroundWindow() == Window && canScroll())
                            {
                                bool recovered = recoveryDelta != 0 && (smooth ?
                                    conversation.Ease(recoveryDelta, canScroll, shift => { }) : conversation.ScrollBy(recoveryDelta));
                                if (!recovered && !restrictUp) anchor.ScrollIntoView(true);
                            }
                        }
                    }
                    catch (InvalidOperationException)
                    {
                        result.Problem = "Windows could not scroll the reply into view.";
                        return result;
                    }
                    viewport = ViewportBounds(document.Current.BoundingRectangle);
                    result = LocateBounds(ReadBounds(sentenceRange), context == null ? null : ReadBounds(wordRange),
                        viewport, sentenceRange != null);
                }
            }
            return Native.GetForegroundWindow() == Window && (viewIsCurrent == null || viewIsCurrent()) ? result : new PageLocation();
        }
        catch (Exception error)
        {
            // The provider can invalidate a range when the conversation is remounted.
            body = null;
            return new PageLocation { Problem = "Windows accessibility failed (" + error.GetType().Name + ")." };
        }
    }

    private int SelectRange(int section, string[] context)
    {
        return SelectTimedRange(section, context, 0);
    }

    private int SelectTimedRange(int section, string[] context, int ordinal)
    {
        PageSection span = sectionIndex[section];
        if (section != lastSection)
        {
            lastSection = section;
            sentences = words.Sentences(span);
            lastSentence = -1;
            sentenceRange = null;
            lastContext = null;
            wordRange = null;
            scrollRecovery.Reset();
        }
        int wordIndex = ResolveWord(context, span, ordinal);
        int sentence = wordIndex < 0 ? Math.Max(0, lastSentence) :
            Array.FindIndex(sentences, candidate => candidate.Start <= wordIndex && wordIndex < candidate.End);
        if (sentence != lastSentence)
        {
            lastSentence = sentence;
            sentenceRange = null;
            nextSentenceRangeAttempt = 0;
        }
        if (sentence >= 0 && sentenceRange == null && retry.ElapsedMilliseconds >= nextSentenceRangeAttempt)
        {
            ResolveSentence(sentences[sentence], wordIndex);
        }
        return wordIndex;
    }

    // Use the verified sentence, not speculative audio context, to look ahead.
    // Never scroll for a preview. Refuse a batch if the page moved while resolving it.
    internal NativeWordFrame PrepareLine(int section, string[] context, Func<bool> active, Stopwatch clock)
    {
        if (body == null || words == null || lastSection != section ||
            sentenceRange == null || lastSentence < 0 || !active()) return null;
        try
        {
            var span = sectionIndex[section];
            var sentence = sentences[lastSentence];
            int first = context == null ? sentence.Start : words.FindPageWord(context, span);
            if (first < sentence.Start || first + 1 >= sentence.End) return null;
            long started = clock.ElapsedMilliseconds;
            var view = document.Current;
            if (view.IsOffscreen || view.Name != title || (viewIsCurrent != null && !viewIsCurrent())) return null;
            var viewport = ViewportBounds(view.BoundingRectangle);
            var line = VisibleBounds(ReadBounds(sentenceRange), viewport);
            if (line.Length == 0) return null;
            var boxes = new List<Rectangle[]>();
            for (int i = first; i < Math.Min(first + 8, sentence.End); i++)
            {
                if (!active() || clock.ElapsedMilliseconds - started > 40) break;
                var token = words.FigureAt(i) ?? words.At(i);
                var range = i == wordIndex && wordRange != null ? wordRange : RangeAt(token);
                var area = VisibleBounds(ReadBounds(range), viewport);
                if (area.Length == 0 || !area.All(box => line.Any(row => row.IntersectsWith(box)))) break;
                boxes.Add(area);
            }
            if (boxes.Count < 2 || !active() || body.GetText(renderedText.Length + 1) != renderedText ||
                (viewIsCurrent != null && !viewIsCurrent()) ||
                !line.SequenceEqual(VisibleBounds(ReadBounds(sentenceRange), ViewportBounds(document.Current.BoundingRectangle))))
                return null;
            return new NativeWordFrame(words, section, span, first, boxes.ToArray(), line, started);
        }
        catch (ElementNotAvailableException) { return null; }
        catch (InvalidOperationException) { return null; }
        catch (System.Runtime.InteropServices.COMException) { return null; }
    }

    // The UI reads only this immutable snapshot. The serial worker verifies
    // the text and line rectangles again before each renewal.
    internal sealed partial class Layout
    {
        internal PageWords Words;
        internal PageSection[] Sections;
        internal PageWords Spoken;
        internal PageSection[] SpokenSections;
        internal Rectangle[] Lines;
        internal System.Windows.Rect View;
        internal Dictionary<int, PageLocation> Positions = new Dictionary<int, PageLocation>();
        internal PageSection[] Spans;
        internal int SpanIndex, NextWord;
        internal Rectangle[] Rows;

        // Reserve an extra 30 ms for a provider call while the same worker
        // still has to fetch positions as well as validate the current view.
        internal int RefreshAfterMs { get { return SpanIndex < Spans.Length ? 30 : 60; } }

        internal Layout Fork()
        {
            var copy = (Layout)MemberwiseClone();
            copy.Positions = new Dictionary<int, PageLocation>(Positions);
            return copy;
        }

        internal PageLocation Lookup(int section, string[] context, out bool unresolved)
        {
            int index;
            return FindPosition(section, context, 0, out unresolved, out index);
        }

        private PageLocation FindPosition(int section, string[] context, int ordinal, out bool unresolved, out int index)
        {
            index = -1;
            unresolved = false;
            if (section < 0 || section >= Sections.Length || context == null) return default(PageLocation);
            bool partial = !Sections[section].HasWords;
            if (partial && Spoken == null) return default(PageLocation);
            PageLocation found;
            index = Resolve(section, context, ordinal);
            unresolved = index < 0;
            Positions.TryGetValue(index, out found);
            // A unique phrase confirms only its own word, never the surrounding sentence.
            if (partial) found.Sentence = null;
            return found;
        }
    }

    internal bool ValidateLayout(Layout layout, Func<bool> active)
    {
        if (layout == null || !active() || body == null || layout.Words != words) return false;
        var view = document.Current;
        return !view.IsOffscreen && view.Name == title && (viewIsCurrent == null || viewIsCurrent()) &&
            body.GetText(renderedText.Length + 1) == renderedText && ViewportBounds(view.BoundingRectangle) == layout.View &&
            layout.Lines.SequenceEqual(VisibleBounds(ReadBounds(body), layout.View)) && active();
    }

    internal static bool CanPrepare(long elapsed, int budget, Func<bool> waitingForAudio)
    {
        return elapsed < budget || (elapsed < 3000 && waitingForAudio != null && waitingForAudio());
    }

    internal Layout WarmLayout(Func<bool> active, int budget, Func<bool> waitingForAudio)
    {
        return PrepareLayout(active, budget, waitingForAudio, null);
    }

    internal Layout PrepareLayout(Func<bool> active, int budget, Func<bool> waitingForAudio,
        Func<Prediction[]> upcoming)
    {
        if (!active() || Sections == null || (body == null && (!anchorsOnly || !Bind())) || string.IsNullOrEmpty(renderedText) ||
            renderedText.Length > TextLimit || reply.Length > TextLimit) return null;
        var timer = Stopwatch.StartNew();
        Func<bool> preparing = () => active() && CanPrepare(timer.ElapsedMilliseconds, budget, waitingForAudio);
        if (words == null) IndexBody();
        if (conversation == null) conversation = ConversationViewport.Find(document, body.GetEnclosingElement());
        var viewport = ViewportBounds(document.Current.BoundingRectangle);
        if (viewport.IsEmpty) return null;
        var layout = new Layout { Words = words, Sections = sectionIndex, View = viewport,
            Lines = VisibleBounds(ReadBounds(body), viewport) };
        if (layout.Lines.Length == 0) return null;
        if (sectionIndex.Any(s => !s.HasWords))
        {
            EnsureSpokenIndex();
            layout.Spoken = spokenWords;
            layout.SpokenSections = spokenSections;
            layout.Ordered = words.OrderedReply(spokenWords) ?? words.PartialOrder(spokenWords);
        }
        layout.Spans = words.LayoutSpans(sectionIndex, layout.Spoken != null).ToArray();
        if (layout.Spans.Length == 0) return null;
        // After a reflow or focus return, prepare the live phrase before
        // validating. Never publish a blank layout and wait a second full
        // provider round trip for its first word.
        if (upcoming != null)
        {
            var plan = upcoming();
            if (plan.Length != 0)
                return Track(layout, plan, active, 28, new Dictionary<int, long>());
        }
        FillLayout(layout, preparing);
        return ValidateLayout(layout, active) ? layout : null;
    }

    // Reuse the serial validation worker. Never publish partially updated
    // geometry or read provider objects from the playback thread.
    internal Layout RenewLayout(Layout previous, Func<bool> active, int limit)
    {
        if (!active() || body == null || previous.Words != words) return null;
        var next = previous;
        if (limit > 0 && previous.SpanIndex < previous.Spans.Length)
        {
            next = previous.Fork();
            var timer = Stopwatch.StartNew();
            Func<bool> withinBudget = () => timer.ElapsedMilliseconds < 35 && active();
            FillLayout(next, () => limit-- > 0 && withinBudget(), withinBudget);
        }
        return ValidateLayout(next, active) ? next : null;
    }

    // After scrolling, start with the current sentence instead of retracing
    // earlier paragraphs. Do not transfer any rectangles from the old view.
    internal Layout RebuildLayout(int section, string[] context, Func<bool> active)
    {
        var seed = WarmLayout(active, 0, null);
        if (seed == null || section < 0 || section >= seed.Sections.Length) return null;
        var span = seed.Sections[section];
        int position = context == null ? -1 : span.HasWords ? seed.Words.FindPageWord(context, span) :
            seed.Spoken == null ? -1 : seed.Words.FindAnchoredWord(context, seed.Spoken, seed.SpokenSections[section]);
        if (!span.HasWords && position < 0) return RenewLayout(seed, active, 6);
        if (position < 0) position = span.Start;
        int start = Array.FindIndex(seed.Spans, s => s.Start <= position && position < s.End);
        if (start < 0) return null;
        seed.SpanIndex = start;
        seed.NextWord = position;
        return RenewLayout(seed, active, 6);
    }

    private void FillLayout(Layout layout, Func<bool> preparing, Func<bool> afterRow = null)
    {
        while (layout.SpanIndex < layout.Spans.Length && preparing())
        {
            var sentence = layout.Spans[layout.SpanIndex];
            if (layout.Rows == null)
            {
                layout.Rows = VisibleBounds(ReadBounds(RangeForSpan(sentence, -1)), layout.View);
                layout.NextWord = Math.Max(sentence.Start, layout.NextWord);
                // Some providers take a full slice just to return the row.
                // Preserve it for the next pass and validate before it expires.
                if (layout.Rows.Length != 0 && afterRow != null && !afterRow()) return;
            }
            var rows = layout.Rows;
            int i = layout.NextWord++;
            if (rows.Length == 0 || layout.NextWord >= sentence.End)
            {
                layout.Rows = null;
                layout.SpanIndex++;
            }
            if (rows.Length == 0) continue;
            var bounds = ReadBounds(RangeAt(words.FigureAt(i) ?? words.At(i)));
            if (bounds == null || bounds.Length == 0) continue;
            // Leave edge cues to the ordinary lookup, which owns scrolling.
            if (conversation != null && ConversationViewport.ScrollDelta(bounds[0], layout.View) != 0) continue;
            var area = VisibleBounds(bounds, layout.View);
            if (area.Length == 0 || !area.All(box => rows.Any(row => row.IntersectsWith(box)))) continue;
            layout.Positions[i] = new PageLocation { Sentence = rows, Word = area };
        }
    }

    private System.Windows.Rect ViewportBounds(System.Windows.Rect documentBounds)
    {
        var bounds = conversation == null ? documentBounds : conversation.Bounds(documentBounds);
        if (codexScope == null) return bounds;
        var feed = codexScope.Feed.Current;
        return feed.IsOffscreen ? System.Windows.Rect.Empty : System.Windows.Rect.Intersect(bounds, feed.BoundingRectangle);
    }

    internal Rectangle GetSampleCrop(PageLocation location)
    {
        try
        {
            if (document == null || body == null || Native.GetForegroundWindow() != Window ||
                (viewIsCurrent != null && !viewIsCurrent()))
                return Rectangle.Empty;
            var view = document.Current;
            if (view.IsOffscreen || view.Name != title) return Rectangle.Empty;

            var viewport = ViewportBounds(view.BoundingRectangle);
            var replyBounds = VisibleBounds(ReadBounds(body), viewport);
            if (replyBounds.Length == 0) return Rectangle.Empty;
            var visibleReply = replyBounds.Aggregate(Rectangle.Union);
            var focus = location.HasWord ? location.Word.Aggregate(Rectangle.Union) :
                location.HasSentence ? location.Sentence.Aggregate(Rectangle.Union) : Rectangle.Empty;
            var screen = focus.IsEmpty ? Screen.FromHandle(Window) : Screen.FromPoint(focus.Location);
            return PageSamples.Crop(Rectangle.Intersect(visibleReply, screen.Bounds), focus);
        }
        catch (Exception)
        {
            // The verified range can disappear while the conversation is remounted.
            return Rectangle.Empty;
        }
    }

    private void EnsureSpokenIndex()
    {
        if (spokenWords != null) return;
        spokenWords = new PageWords(string.Join("\n", Sections));
        spokenSections = spokenWords.IndexSections(Sections);
    }

    private PageLocation LocateInChangedSection(int section, string[] context, System.Windows.Rect documentBounds)
    {
        var missing = new PageLocation { Problem = "The spoken section could not be matched to the rendered reply." };
        if (context == null) return missing;
        EnsureSpokenIndex();
        int index = words.FindAnchoredWord(context, spokenWords, spokenSections[section]);
        if (index < 0) return missing;
        var range = RangeAt(words.At(index));
        if (range == null) return missing;
        if (conversation == null) conversation = ConversationViewport.Find(document, range.GetEnclosingElement());
        var viewport = ViewportBounds(documentBounds);
        var bounds = VisibleBounds(ReadBounds(range), viewport);
        // Only this word is verified. A partial match cannot scroll or select a whole sentence.
        if (bounds.Length == 0 || Native.GetForegroundWindow() != Window ||
            (viewIsCurrent != null && !viewIsCurrent())) return missing;
        return new PageLocation { Word = bounds };
    }

    private int ResolveWord(string[] context, PageSection span, int ordinal)
    {
        if (context == null) return -1;
        string key = string.Join("\u001f", context);
        if (key == lastContext && ordinal == lastOrdinal && wordRange != null) return wordIndex;
        lastContext = key;
        lastOrdinal = ordinal;
        wordIndex = words.FindTimedWord(context, span, ordinal);
        wordRange = null;
        if (wordIndex >= 0)
        {
            Match word = words.FigureAt(wordIndex) ?? words.At(wordIndex);
            wordRange = RangeAt(word);
            if (wordRange != null)
            {
                lastResolvedRange = wordRange;
                lastResolvedOffset = word.Index;
            }
        }
        return wordIndex;
    }

    private void ResolveSentence(PageSection span, int cueWord)
    {
        sentenceRange = RangeForSpan(span, cueWord);
        // A different word cue may resolve a sentence that the previous cue couldn't.
        nextSentenceRangeAttempt = retry.ElapsedMilliseconds + (sentenceRange == null ? 100 : 500);
    }

    private TextPatternRange RangeForSpan(PageSection span, int cueWord)
    {
        Match start = words.At(span.Start);
        Match end = words.At(span.End - 1);
        int endOffset = end.Index + end.Length;
        string sentence = renderedText.Substring(start.Index, endOffset - start.Index);
        var range = SentenceFromCue(start.Index, endOffset, sentence, span, cueWord);
        if (range == null)
        {
            // Searching a complete literal also works when one of its words
            // has too many occurrences to locate on its own.
            range = body.FindText(sentence, false, false);
            if (!IsExactRange(range, start.Index, sentence))
            {
                range = body.FindText(sentence, true, false);
                if (!IsExactRange(range, start.Index, sentence)) range = null;
            }
        }
        if (range == null)
        {
            TextPatternRange first = RangeAt(start);
            TextPatternRange last = RangeAt(end);
            if (first == null || last == null) return null;
            range = first.Clone();
            range.MoveEndpointByRange(TextPatternRangeEndpoint.End, last, TextPatternRangeEndpoint.End);
            if (!IsExactRange(range, start.Index, sentence)) return null;
        }
        int punctuationEnd = endOffset;
        while (punctuationEnd < renderedText.Length && char.IsPunctuation(renderedText[punctuationEnd]))
            punctuationEnd++;
        if (punctuationEnd == endOffset) return range;
        var expanded = range.Clone();
        expanded.MoveEndpointByUnit(TextPatternRangeEndpoint.End, TextUnit.Character, punctuationEnd - endOffset);
        string expected = renderedText.Substring(start.Index, punctuationEnd - start.Index);
        return expanded.GetText(expected.Length + 1) == expected ? expanded : range;
    }

    private TextPatternRange SentenceFromCue(int start, int end, string sentence, PageSection span, int cueWord)
    {
        if (wordRange == null || cueWord < span.Start || cueWord >= span.End || words.FigureAt(cueWord) != null)
            return null;
        Match cue = words.At(cueWord);
        var range = wordRange.Clone();
        range.MoveEndpointByUnit(TextPatternRangeEndpoint.Start, TextUnit.Character, start - cue.Index);
        range.MoveEndpointByUnit(TextPatternRangeEndpoint.End, TextUnit.Character, end - cue.Index - cue.Length);
        return IsExactRange(range, start, sentence) ? range : null;
    }

    private bool IsExactRange(TextPatternRange range, int offset, string expected)
    {
        return range != null && range.GetText(expected.Length + 1) == expected && Offset(range, offset + 1) == offset;
    }

    private static System.Windows.Rect[] ReadBounds(TextPatternRange range)
    {
        return range == null ? null : range.GetBoundingRectangles();
    }

    internal static PageLocation LocateBounds(System.Windows.Rect[] sentence, System.Windows.Rect[] word,
        System.Windows.Rect viewport, bool sentenceResolved)
    {
        var location = new PageLocation {
            Sentence = VisibleBounds(sentence, viewport),
            Word = VisibleBounds(word, viewport)
        };
        if (location.HasSentence) return location;

        location.Problem = !sentenceResolved ? "Could not resolve the sentence text range." :
            sentence == null || sentence.Length == 0 ? "Windows returned no rectangles for the sentence text range." :
            "The sentence rectangles were outside the usable conversation viewport.";
        return location;
    }

    internal static Rectangle[] VisibleBounds(System.Windows.Rect[] boxes, System.Windows.Rect viewport)
    {
        if (boxes == null || boxes.Length == 0 || viewport.IsEmpty) return Array.Empty<Rectangle>();
        return boxes.Select(box => System.Windows.Rect.Intersect(box, viewport))
            .Where(box => box.Width > 0 && box.Height >= 4).Select(ToRectangle).ToArray();
    }

    private static Rectangle ToRectangle(System.Windows.Rect box)
    {
        return Rectangle.FromLTRB((int)Math.Floor(box.Left), (int)Math.Floor(box.Top),
            (int)Math.Ceiling(box.Right), (int)Math.Ceiling(box.Bottom));
    }

    private bool Bind()
    {
        if (retry.ElapsedMilliseconds < nextBind) return false;
        // A saved reply the page renders differently may never bind, so each miss in a row
        // waits longer before asking the chat app again.
        nextBind = retry.ElapsedMilliseconds + (600 << Math.Min(failedBinds, 2));
        failedBinds++;
        words = null;
        scrollRecovery.Reset();
        if (codexScope != null && !codexScope.Mounted()) return false;
        if (selection || viewIsCurrent != null)
        {
            object pattern;
            if (document.Current.Name != title || !document.TryGetCurrentPattern(TextPattern.Pattern, out pattern))
                return false;
            var provider = (TextPattern)pattern;
            var documentRange = codexScope == null ? provider.DocumentRange : provider.RangeFromChild(codexScope.Feed);
            if (documentRange == null) return false;
            var first = documentRange.FindText(renderedText, false, false);
            var last = documentRange.FindText(renderedText, true, false);
            if (first != null && last != null && first.Compare(last) && first.GetText(renderedText.Length + 1) == renderedText)
                body = first;
        }
        else body = ActiveReply.FindOpenReply(Window, title, reply, out document, out renderedText, codexScope, anchorsOnly);
        if (body != null) failedBinds = 0;
        return body != null;
    }

    private void IndexBody()
    {
        conversation = null;
        var speechText = renderedText;
        var alignmentText = renderedText;
        string saved = selection || viewIsCurrent != null ? null : reply;
        object pattern;
        if (document.TryGetCurrentPattern(TextPattern.Pattern, out pattern))
        {
            speechText = ActiveReply.MaskNarrationControls(document, (TextPattern)pattern, body, renderedText,
                excludeEmbeddedDocuments, selected: selection, savedReply: saved);
            if (saved != null)
                alignmentText = ActiveReply.ReadWithoutReplyButtons(document, (TextPattern)pattern, body, -1, renderedText);
        }
        else speechText = ActiveReply.MaskFileLinkLineLabels(saved, renderedText);
        string indexedText = ReadingSections.MaskRenderedMarkers(speechText, selected: selection);
        words = new PageWords(indexedText, saved, alignmentText);
        sectionIndex = IndexNarration(words);
        lastSection = -1;
        sentenceRange = null;
        lastContext = null;
        wordRange = null;
        lastResolvedRange = null;
        lastVisibleWord = -1;
    }

    private TextPatternRange RangeAt(Match word)
    {
        if (lastResolvedRange != null && Math.Abs(lastResolvedOffset - word.Index) < 120)
        {
            if (lastResolvedOffset == word.Index && lastResolvedRange.GetText(word.Length + 1) == word.Value)
                return lastResolvedRange;
            var nearby = SearchFrom(word, lastResolvedRange, lastResolvedOffset > word.Index);
            if (nearby != null) return nearby;
        }

        // Use the provider's character position when it agrees with the rendered string.
        var indexed = body.Clone();
        indexed.MoveEndpointByRange(TextPatternRangeEndpoint.End, indexed, TextPatternRangeEndpoint.Start);
        indexed.MoveEndpointByUnit(TextPatternRangeEndpoint.Start, TextUnit.Character, word.Index);
        indexed.MoveEndpointByUnit(TextPatternRangeEndpoint.End, TextUnit.Character, word.Length);
        if (AtOffset(indexed, word)) return indexed;

        // Some providers count embedded controls differently. Verify a literal's offset.
        var first = body.FindText(word.Value, false, false);
        if (first == null || AtOffset(first, word)) return first;
        var last = body.FindText(word.Value, true, false);
        if (last != null && AtOffset(last, word)) return last;

        // After a jump, use a nearby unique literal to narrow the range.
        for (Match anchor = words.After(word); anchor.Success && anchor.Index - word.Index < 100; anchor = anchor.NextMatch())
        {
            if (anchor.Length < 4 || renderedText.IndexOf(anchor.Value, StringComparison.Ordinal) != anchor.Index ||
                renderedText.LastIndexOf(anchor.Value, StringComparison.Ordinal) != anchor.Index) continue;
            var range = body.FindText(anchor.Value, false, false);
            if (range != null && AtOffset(range, anchor)) return SearchFrom(word, range, true);
        }
        return SearchFrom(word, first, false);
    }

    private TextPatternRange SearchFrom(Match word, TextPatternRange anchor, bool backward)
    {
        var search = body.Clone();
        var edge = backward ? TextPatternRangeEndpoint.End : TextPatternRangeEndpoint.Start;
        var inward = backward ? TextPatternRangeEndpoint.Start : TextPatternRangeEndpoint.End;
        search.MoveEndpointByRange(edge, anchor, inward);
        for (int attempt = 0; attempt < 8; attempt++)
        {
            var range = search.FindText(word.Value, backward, false);
            if (range == null) break;
            int offset = Offset(range, word.Index + 1);
            if (offset == word.Index && range.GetText(word.Length + 1) == word.Value) return range;
            if ((backward ? offset <= word.Index : offset >= word.Index) ||
                search.CompareEndpoints(edge, range, inward) == 0) break;
            search.MoveEndpointByRange(edge, range, inward);
        }
        return null;
    }

    private bool AtOffset(TextPatternRange range, Match word)
    {
        return range.GetText(word.Length + 1) == word.Value && Offset(range, word.Index + 1) == word.Index;
    }

    private int Offset(TextPatternRange range, int limit)
    {
        var prefix = body.Clone();
        prefix.MoveEndpointByRange(TextPatternRangeEndpoint.End, range, TextPatternRangeEndpoint.Start);
        return prefix.GetText(limit).Length;
    }
}

internal sealed class PageScrollRecovery
{
    private int lastOffset = -1;
    private long nextScroll;

    internal void Reset() { lastOffset = -1; }

    internal bool TryScroll(int offset, bool visible, long now)
    {
        // UI Automation can return before scrolling has settled, or the first
        // request can leave the target hidden. Only deduplicate visible anchors.
        if (now < nextScroll || (visible && offset == lastOffset)) return false;
        lastOffset = offset;
        nextScroll = now + 750;
        return true;
    }
}

internal sealed partial class ConversationViewport
{
    private readonly AutomationElement region;
    internal AutomationElement Element { get { return region; } }
    private readonly ScrollPattern scroll;
    private readonly AutomationElement composer;

    private ConversationViewport(AutomationElement region, ScrollPattern scroll, AutomationElement composer)
    {
        this.region = region;
        this.scroll = scroll;
        this.composer = composer;
    }

    internal static ConversationViewport Find(AutomationElement document, AutomationElement anchor)
    {
        var walker = TreeWalker.RawViewWalker;
        for (var element = anchor; element != null && !element.Equals(document); element = walker.GetParent(element))
        {
            // The accessibility tree includes tiny scrollable text nodes. Use the surrounding conversation region.
            var bounds = element.Current.BoundingRectangle;
            object pattern;
            if (element.Current.ControlType == ControlType.Group && bounds.Width >= 100 && bounds.Height >= 100 &&
                element.TryGetCurrentPattern(ScrollPattern.Pattern, out pattern) && ((ScrollPattern)pattern).Current.VerticallyScrollable)
            {
                return new ConversationViewport(element, (ScrollPattern)pattern, FindComposer(element, bounds));
            }
        }
        return null;
    }

    private static AutomationElement FindComposer(AutomationElement region, System.Windows.Rect viewport)
    {
        var edits = region.FindAll(TreeScope.Descendants, new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit),
            new PropertyCondition(AutomationElement.IsOffscreenProperty, false)));
        var walker = TreeWalker.RawViewWalker;
        foreach (AutomationElement edit in edits)
        {
            var child = edit;
            for (var parent = walker.GetParent(child); parent != null; parent = walker.GetParent(child))
            {
                if (parent.Equals(region))
                {
                    var bounds = child.Current.BoundingRectangle;
                    if (bounds.Top > viewport.Top && bounds.Left <= viewport.Left + 2 &&
                        bounds.Right >= viewport.Right - 2 && Math.Abs(bounds.Bottom - viewport.Bottom) <= 2)
                        return child;
                    break;
                }
                child = parent;
            }
        }
        return null;
    }

    internal bool IsNearBottom()
    {
        var info = scroll.Current;
        if (!info.VerticallyScrollable) return true;
        if (info.VerticalViewSize <= 0 || info.VerticalScrollPercent < 0) return false;
        double height = region.Current.BoundingRectangle.Height;
        double remaining = height * (100 / info.VerticalViewSize - 1) * (100 - info.VerticalScrollPercent) / 100;
        return height > 0 && remaining <= Math.Min(96, height * 0.1);
    }

    internal System.Windows.Rect Bounds(System.Windows.Rect document)
    {
        var viewport = System.Windows.Rect.Intersect(document, region.Current.BoundingRectangle);
        if (composer == null || composer.Current.IsOffscreen) return viewport;
        return ClipAboveComposer(viewport, composer.Current.BoundingRectangle.Top);
    }

    internal static System.Windows.Rect ClipAboveComposer(System.Windows.Rect viewport, double composerTop)
    {
        if (viewport.IsEmpty || composerTop <= viewport.Top || composerTop >= viewport.Bottom) return viewport;
        return new System.Windows.Rect(viewport.Left, viewport.Top, viewport.Width, composerTop - viewport.Top);
    }

    internal static double OpeningDelta(System.Windows.Rect first, System.Windows.Rect viewport)
    {
        if (viewport.IsEmpty || viewport.Height < 40 || first.Width <= 0 || first.Height < 4) return 0;
        double margin = Math.Min(24, viewport.Height * .08);
        double offset = first.Top - viewport.Top;
        if (offset >= 0 && offset <= margin * 2 && first.Bottom <= viewport.Bottom) return 0;
        return offset - margin;
    }

    internal static double ScrollDelta(System.Windows.Rect anchor, System.Windows.Rect viewport)
    {
        if (viewport.IsEmpty || anchor.Width <= 0 || anchor.Height <= 0) return 0;
        if (anchor.Top < viewport.Top)
            return anchor.Top - (viewport.Top + viewport.Height * 0.25);
        double bottomMargin = Math.Min(96, viewport.Height * 0.15);
        if (anchor.Bottom >= viewport.Bottom - bottomMargin)
            return anchor.Top - (viewport.Top + viewport.Height * 0.60);
        return 0;
    }

    internal double OffscreenDelta(AutomationElement document, TextPatternRange target, System.Windows.Rect viewport)
    {
        object pattern;
        if (viewport.IsEmpty || viewport.Height < 40 ||
            !document.TryGetCurrentPattern(TextPattern.Pattern, out pattern)) return 0;

        // A text range can have valid endpoints even when it has no rectangles.
        var text = (TextPattern)pattern;
        double x = viewport.Left + viewport.Width / 2;
        TextPatternRange top = null, bottom = null;
        for (int sample = 1; sample <= 5; sample++)
        {
            double y = viewport.Top + viewport.Height * sample / 6;
            var point = text.RangeFromPoint(new System.Windows.Point(x, y));
            if (point == null) continue;
            if (top == null || point.CompareEndpoints(TextPatternRangeEndpoint.Start, top, TextPatternRangeEndpoint.Start) < 0)
                top = point;
            if (bottom == null || point.CompareEndpoints(TextPatternRangeEndpoint.Start, bottom, TextPatternRangeEndpoint.Start) > 0)
                bottom = point;
        }
        if (top == null || bottom == null ||
            top.CompareEndpoints(TextPatternRangeEndpoint.Start, bottom, TextPatternRangeEndpoint.Start) >= 0)
        {
            // Hit testing whitespace can return the same offset at every point.
            top = null;
            bottom = null;
            foreach (var range in text.GetVisibleRanges())
            {
                if (!range.GetBoundingRectangles().Any(box => System.Windows.Rect.Intersect(box, viewport).Height >= 4))
                    continue;
                if (top == null || range.CompareEndpoints(TextPatternRangeEndpoint.Start, top, TextPatternRangeEndpoint.Start) < 0)
                    top = range;
                if (bottom == null || range.CompareEndpoints(TextPatternRangeEndpoint.End, bottom, TextPatternRangeEndpoint.End) > 0)
                    bottom = range;
            }
            if (top == null || bottom == null) return 0;
        }
        return OffscreenDelta(viewport.Height,
            top.CompareEndpoints(TextPatternRangeEndpoint.Start, bottom, TextPatternRangeEndpoint.End),
            target.CompareEndpoints(TextPatternRangeEndpoint.End, top, TextPatternRangeEndpoint.Start),
            target.CompareEndpoints(TextPatternRangeEndpoint.Start, bottom, TextPatternRangeEndpoint.End));
    }

    internal static double OffscreenDelta(double height, int viewportOrder, int targetEndToTop, int targetStartToBottom)
    {
        if (viewportOrder >= 0) return 0;
        if (targetEndToTop <= 0) return RecoveryStep(height, -1);
        if (targetStartToBottom >= 0) return RecoveryStep(height, 1);
        return 0;
    }

    // Chromium sometimes reports no rectangles for an offscreen range and places every hit test
    // inside it. Its containing text element can still report an accurate offscreen position.
    private static readonly Condition TextElements = new OrCondition(
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text),
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.DataItem),
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.HeaderItem));

    internal System.Windows.Rect OpeningBounds(AutomationElement document, TextPatternRange body,
        TextPatternRange first, System.Windows.Rect viewport)
    {
        object pattern;
        if (!document.TryGetCurrentPattern(TextPattern.Pattern, out pattern)) return System.Windows.Rect.Empty;
        var text = (TextPattern)pattern;
        var start = TextPatternRangeEndpoint.Start;
        var end = TextPatternRangeEndpoint.End;
        var needle = body.GetText(64).TrimStart(' ', '\r', '\n', '\t', '\uFFFC');
        if (needle.Length == 0) return System.Windows.Rect.Empty;
        var cache = new CacheRequest();
        cache.Add(AutomationElement.NameProperty);
        cache.Add(AutomationElement.BoundingRectangleProperty);
        using (cache.Activate())
        {
            foreach (AutomationElement element in region.FindAll(TreeScope.Descendants, TextElements))
            {
                var info = element.Cached;
                var box = info.BoundingRectangle;
                if (box.Width <= 0 || box.Height < 4 || string.IsNullOrEmpty(info.Name) ||
                    (!info.Name.StartsWith(needle, StringComparison.Ordinal) &&
                     !needle.StartsWith(info.Name, StringComparison.Ordinal))) continue;
                TextPatternRange span;
                try { span = text.RangeFromChild(element); }
                catch (ArgumentException) { continue; }
                if (span == null || span.CompareEndpoints(start, body, start) < 0 ||
                    span.CompareEndpoints(start, first, start) > 0 || span.CompareEndpoints(end, first, end) < 0 ||
                    span.CompareEndpoints(end, body, end) > 0) continue;
                // A clipped node at the viewport boundary cannot prove its first line.
                if (Math.Abs(box.Top - viewport.Top) < 1) continue;
                return new System.Windows.Rect(box.X, box.Y, box.Width, Math.Min(box.Height, 24));
            }
        }
        return System.Windows.Rect.Empty;
    }

    internal double HiddenTextDelta(AutomationElement document, TextPatternRange body, TextPatternRange target,
        System.Windows.Rect viewport)
    {
        if (viewport.IsEmpty) return 0;
        var needle = target.GetText(64);
        object pattern;
        if (string.IsNullOrWhiteSpace(needle) || !document.TryGetCurrentPattern(TextPattern.Pattern, out pattern)) return 0;
        var text = (TextPattern)pattern;
        var cache = new CacheRequest();
        cache.Add(AutomationElement.NameProperty);
        cache.Add(AutomationElement.BoundingRectangleProperty);
        using (cache.Activate())
        {
            foreach (AutomationElement element in region.FindAll(TreeScope.Descendants, TextElements))
            {
                var info = element.Cached;
                var bounds = info.BoundingRectangle;
                if (bounds.IsEmpty || bounds.Height < 4 || bounds.Width <= 0 ||
                    (bounds.Bottom > viewport.Top && bounds.Top < viewport.Bottom) ||
                    string.IsNullOrEmpty(info.Name) || !info.Name.Contains(needle)) continue;
                TextPatternRange span;
                try { span = text.RangeFromChild(element); }
                catch (ArgumentException) { continue; }
                var start = TextPatternRangeEndpoint.Start;
                var end = TextPatternRangeEndpoint.End;
                if (span != null && span.CompareEndpoints(start, body, start) >= 0 &&
                    span.CompareEndpoints(end, body, end) <= 0 &&
                    span.CompareEndpoints(start, target, start) <= 0 && span.CompareEndpoints(end, target, end) >= 0)
                    return ScrollDelta(bounds, viewport);
            }
        }
        return 0;
    }

    internal static double RecoveryStep(double height, int direction)
    {
        return height > 0 ? height * 0.65 * Math.Sign(direction) : 0;
    }

    internal bool ScrollBy(double pixels)
    {
        var info = scroll.Current;
        double target = ScrollPercent(info.VerticalScrollPercent, info.VerticalViewSize,
            region.Current.BoundingRectangle.Height, pixels);
        if (!info.VerticallyScrollable || Math.Abs(target - info.VerticalScrollPercent) < 0.01) return false;
        scroll.SetScrollPercent(ScrollPattern.NoScroll, target);
        return true;
    }

    internal static double ScrollPercent(double position, double viewSize, double regionHeight, double pixels)
    {
        if (position < 0 || viewSize <= 0 || viewSize >= 100 || regionHeight <= 0) return position;
        double scrollableHeight = regionHeight * (100 / viewSize - 1);
        return Math.Max(0, Math.Min(100, position + pixels * 100 / scrollableHeight));
    }
}

internal sealed class PageWords
{
    private static readonly Regex Token = new Regex(@"[\p{L}\p{M}\p{N}][\p{L}\p{M}\p{N}\u2063]*(?:['’][\p{L}\p{M}\p{N}][\p{L}\p{M}\p{N}\u2063]*)*");
    private static readonly Regex FenceLine = new Regex(@"(?m)^\s*(?:`{3,}|~{3,})[^\r\n]*");
    private static readonly Regex SentenceEnd = new Regex(@"[.!?]+[""')\]\u2019\u201D]*(?=\s)");
    private static readonly HashSet<string> Abbreviations = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "mr", "mrs", "ms", "dr", "prof", "sr", "jr", "st", "vs", "etc", "fig", "no"
    };
    private readonly string text;
    private static readonly Regex Figure = new Regex(
        @"(?<![\p{L}\p{N}_])(?<parens>\()?(?:[+\-−]\p{Sc}?|\p{Sc}[+\-−]?)?\d+(?:[.,/]\d+)*[%‰]?(?(parens)\))(?![\p{L}\p{N}_])");
    private readonly Match[] figures;
    private readonly List<Match> tokens = new List<Match>();
    private readonly List<string> keys = new List<string>();
    private readonly Dictionary<string, List<int>> positions = new Dictionary<string, List<int>>();

    internal PageWords(string text, string savedReply = null, string rendered = null)
    {
        this.text = text;
        int start = 0;
        foreach (int end in InlineWordBreaks(savedReply, rendered ?? text).Concat(new[] { text.Length }))
        {
            for (Match token = Token.Match(text, start, end - start); token.Success; token = token.NextMatch())
                tokens.Add(token);
            start = end;
        }
        foreach (Match token in tokens)
        {
            string key = Key(token.Value);
            List<int> occurrences;
            if (!positions.TryGetValue(key, out occurrences))
                positions.Add(key, occurrences = new List<int>());
            occurrences.Add(keys.Count);
            keys.Add(key);
        }
        figures = new Match[Count];
        int word = 0;
        foreach (Match figure in Figure.Matches(text))
        {
            while (word < Count && At(word).Index < figure.Index) word++;
            while (word < Count && At(word).Index < figure.Index + figure.Length) figures[word++] = figure;
        }
    }

    // Keep UI Automation offsets intact. Accept a missing separator only when the
    // entire rendered word stream agrees with the saved reply and its markup places it here.
    private static IList<int> InlineWordBreaks(string saved, string rendered)
    {
        if (saved == null) return Array.Empty<int>();
        char marker = ActiveReply.OptionalInlineSpace;
        string marked = ActiveReply.SpokenText(saved.Replace(marker, ' '), markOptionalSpaces: true);
        if (marked.IndexOf(marker) < 0) return Array.Empty<int>();
        rendered = ActiveReply.MaskFileLinkLineLabels(saved, rendered);
        var breaks = MatchInlineWordBreaks(marked, rendered);
        if (breaks != null) return breaks;
        // Some pages expose a code block's language in their text, others expose only its contents.
        string withoutFences = FenceLine.Replace(marked, "");
        return withoutFences == marked ? Array.Empty<int>() :
            MatchInlineWordBreaks(withoutFences, rendered) ?? Array.Empty<int>();
    }

    private static IList<int> MatchInlineWordBreaks(string marked, string rendered)
    {
        var breaks = new List<int>();
        Match authored = Token.Match(marked);
        foreach (Match visible in Token.Matches(rendered))
        {
            int end = visible.Index + visible.Length;
            int offset = visible.Index;
            while (offset < end)
            {
                if (!authored.Success || authored.Length > end - offset ||
                    string.CompareOrdinal(rendered, offset, marked, authored.Index, authored.Length) != 0)
                    return null;
                offset += authored.Length;
                int gap = authored.Index + authored.Length;
                authored = authored.NextMatch();
                if (offset == end) break;
                if (!authored.Success || authored.Index != gap + 1 || marked[gap] != ActiveReply.OptionalInlineSpace)
                    return null;
                breaks.Add(offset);
            }
        }
        return authored.Success ? null : breaks;
    }

    internal int Count { get { return tokens.Count; } }
    internal Match At(int index) { return tokens[index]; }
    internal Match After(Match word) { return Token.Match(text, word.Index + word.Length); }

    // For a verified but differently rendered turn, prepare only entire phrases
    // that occur once on both sides. All other words still require local anchors.
    internal PageSection[] UniqueSections(IList<string> sections)
    {
        var result = IndexSections(sections);
        var spoken = new PageWords(string.Join("\n", sections));
        for (int i = 0; i < result.Length; i++)
        {
            var span = result[i];
            int count = span.End - span.Start;
            if (count < 3) { result[i] = default(PageSection); continue; }
            var phrase = keys.GetRange(span.Start, count).ToArray();
            int source = spoken.UniquePhrase(phrase, 0, count - 1);
            if (source < 0 || UniquePhrase(phrase, 0, count - 1) != span.Start ||
                Enumerable.Range(0, count).Any(j => NumericSign(span.Start + j) != spoken.NumericSign(source + j)))
                result[i] = default(PageSection);
        }
        return result;
    }

    // Collect geometry in document order, including gaps between exact sections.
    // A gap can only be painted through the unique anchored word check.
    internal IEnumerable<PageSection> LayoutSpans(PageSection[] sections, bool includeGaps)
    {
        int cursor = 0;
        foreach (var span in sections)
        {
            if (!span.HasWords) continue;
            if (includeGaps && cursor < span.Start)
                foreach (var row in Sentences(new PageSection { Start = cursor, End = span.Start })) yield return row;
            foreach (var sentence in Sentences(span)) yield return sentence;
            cursor = span.End;
        }
        if (includeGaps && cursor < Count)
            foreach (var row in Sentences(new PageSection { Start = cursor, End = Count })) yield return row;
    }

    internal PageSection[] IndexSections(IList<string> sections)
    {
        if (sections == null) return new PageSection[0];
        var result = new PageSection[sections.Count];
        int cursor = 0;
        for (int section = 0; section < sections.Count; section++)
        {
            var expected = Token.Matches(FenceLine.Replace(sections[section], "")).Cast<Match>()
                .Select(word => Key(word.Value)).ToArray();
            List<int> starts;
            if (expected.Length == 0 || !positions.TryGetValue(expected[0], out starts)) continue;
            foreach (int start in starts)
            {
                if (start < cursor) continue;
                if (expected.Length <= 2 && start > cursor + 8) break;
                int end = start + expected.Length;
                if (end > keys.Count) break;
                int match = 1;
                while (match < expected.Length && keys[start + match] == expected[match]) match++;
                if (match != expected.Length) continue;
                result[section] = new PageSection { Start = start, End = end };
                cursor = end;
                break;
            }
        }
        return result;
    }

    internal PageSection[] Sentences(PageSection section)
    {
        var spans = new List<PageSection>();
        int start = section.Start;
        for (int next = start + 1; next < section.End; next++)
        {
            Match previous = tokens[next - 1];
            int end = previous.Index + previous.Length;
            string gap = text.Substring(end, tokens[next].Index - end);
            if (!SentenceEnd.IsMatch(gap)) continue;
            if (gap[0] == '.' && ((previous.Length == 1 && char.IsLetter(previous.Value[0])) || Abbreviations.Contains(previous.Value))) continue;
            spans.Add(new PageSection { Start = start, End = next });
            start = next;
        }
        if (start < section.End) spans.Add(new PageSection { Start = start, End = section.End });
        return spans.ToArray();
    }

    internal Match FigureAt(int index) { return figures[index]; }

    private int BracketedNumber(string[] context, PageSection section, int center)
    {
        // Vosk can report the several syllables of one amount as adjacent [unk] cues.
        // Use the known surrounding words and section edges. A decimal figure can
        // span multiple PageWords tokens but describes just one visible value.
        int left = center - 1, right = center + 1;
        while (left >= 0 && context[left] == "[unk]") left--;
        while (right < context.Length && context[right] == "[unk]") right++;
        string before = left < 0 ? null : context[left];
        string after = right >= context.Length ? null : context[right];
        int found = -1;
        for (int i = section.Start; i < section.End; i++)
        {
            var figure = figures[i];
            int first = i;
            while (figure != null && i + 1 < section.End && figures[i + 1] == figure) i++;
            if (first > section.Start && (before == null || keys[first - 1] != Key(before))) continue;
            if (i + 1 < section.End && (after == null || keys[i + 1] != Key(after))) continue;
            if (found >= 0) return -1;
            found = first;
        }
        return found >= 0 && figures[found] != null ? found : -1;
    }

    internal int FindTimedWord(string[] context, PageSection section, int ordinal)
    {
        if (ordinal > 0 && ordinal <= section.End - section.Start)
        {
            int candidate = section.Start + ordinal - 1, center = context.Length / 2;
            if (context[center] != null && keys[candidate] == Key(context[center]))
            {
                bool left = center > 0 && candidate > section.Start && !string.IsNullOrEmpty(context[center-1]);
                bool right = center + 1 < context.Length && candidate + 1 < section.End && !string.IsNullOrEmpty(context[center+1]);
                if (!left && !right) return candidate;
                // A single Hazel mark can span several tokens in a printed amount.
                // Check the adjacent spoken figure as well as the adjacent digit group.
                if (left)
                {
                    string before = Key(context[center-1]);
                    int previous = candidate - 1;
                    if (keys[previous] == before) return candidate;
                    var figure = figures[previous];
                    while (figure != null && previous > section.Start && figures[previous-1] == figure) previous--;
                    if (keys[previous] == before) return candidate;
                }
                if (right)
                {
                    string after = Key(context[center+1]);
                    int next = candidate + 1;
                    if (keys[next] == after) return candidate;
                    var figure = figures[candidate];
                    while (figure != null && next < section.End && figures[next] == figure) next++;
                    if (next < section.End && keys[next] == after) return candidate;
                }
            }
        }
        return FindPageWord(context, section);
    }

    internal int FindPageWord(string[] context, PageSection section)
    {
        int center = context.Length / 2;
        int index = FindWord(context, section);
        if (index < 0) return BracketedToken(context, section, center);
        if (context[center] == "[unk]") return index;
        // A unique token in the wrong phrase can otherwise jump across a
        // paragraph. Apply the same neighbor check as the browser word map.
        bool left = index > section.Start && center > 0 && !string.IsNullOrEmpty(context[center - 1]);
        bool right = index + 1 < section.End && center + 1 < context.Length && !string.IsNullOrEmpty(context[center + 1]);
        if (!left && !right) return index;
        return (left && keys[index - 1] == Key(context[center - 1])) ||
            (right && keys[index + 1] == Key(context[center + 1])) ? index : BracketedToken(context, section, center);
    }

    // A printed compound such as "hotkey" may have two separate speech
    // timestamps. Keep its box through both, only between unique exact pairs.
    private int BracketedToken(string[] context, PageSection section, int center)
    {
        int found = -1;
        for (int first = center; first >= 2 && first >= center - 2; first--)
        {
            List<int> starts;
            if (string.IsNullOrEmpty(context[first - 1]) ||
                !positions.TryGetValue(Key(context[first - 1]), out starts)) continue;
            foreach (int before in starts)
            {
                int i = before + 1;
                if (i < section.Start + 2 || i + 2 >= section.End ||
                    Neighbors(i, context, first, -1) < 2) continue;
                for (int last = center; last < first + 3 && last + 2 < context.Length; last++)
                {
                    if (Neighbors(i, context, last, 1) < 2) continue;
                    if (figures[i] != null || (found >= 0 && found != i)) return -1;
                    var parts = context.Skip(first).Take(last - first + 1);
                    if (!parts.Contains("[unk]") && Key(string.Concat(parts)) != keys[i]) continue;
                    found = i;
                }
            }
        }
        return found;
    }

    internal int FindWord(string[] context, PageSection section)
    {
        int center = context.Length / 2;
        if (context[center] == "[unk]") return BracketedNumber(context, section, center);
        List<int> candidates;
        if (!positions.TryGetValue(Key(context[center]), out candidates)) return -1;

        int best = -1, bestScore = section.HasWords ? -1 : 1;
        bool tied = false;
        foreach (int candidate in candidates)
        {
            if (section.HasWords && (candidate < section.Start || candidate >= section.End)) continue;
            int score = Neighbors(candidate, context, center, -1) + Neighbors(candidate, context, center, 1);
            if (score > bestScore)
            {
                best = candidate;
                bestScore = score;
                tied = false;
            }
            else if (score == bestScore) tied = true;
        }
        return tied ? -1 : best;
    }

    // A small display label can break a full paragraph match. Only accept an
    // ordered map if every spoken token has the same position scanning from
    // both ends of this verified reply. Never split or change a printed value.
    // A changed label can invalidate the full ordering. Preserve exact, unique
    // three-word runs across short section boundaries. Never interpolate gaps.
    private Dictionary<string, int> UniqueTriples()
    {
        var triples = new Dictionary<string, int>();
        for (int i = 0; i + 2 < Count; i++)
        {
            string key = keys[i] + "\0" + keys[i + 1] + "\0" + keys[i + 2];
            triples[key] = triples.ContainsKey(key) ? -1 : i;
        }
        return triples;
    }

    internal int[] PartialOrder(PageWords spoken)
    {
        var order = Enumerable.Repeat(-1, spoken.Count).ToArray();
        var rendered = UniqueTriples();
        foreach (var triple in spoken.UniqueTriples())
        {
            int i = triple.Value, j;
            if (i < 0 || !rendered.TryGetValue(triple.Key, out j) || j < 0) continue;
            for (int k = 0; k < 3; k++)
            {
                int p = j + k, s = i + k;
                if (NumericSign(p) != spoken.NumericSign(s) ||
                    (figures[p] == null ? null : figures[p].Value) !=
                    (spoken.figures[s] == null ? null : spoken.figures[s].Value)) continue;
                if (order[s] == -1) order[s] = p;
                else if (order[s] != p) order[s] = -2;
            }
        }
        return order;
    }

    internal int[] OrderedReply(PageWords spoken)
    {
        if (spoken.Count < 3 || Count < spoken.Count) return null;
        var order = new int[spoken.Count];
        int page = 0;
        for (int i = 0; i < spoken.Count; i++)
        {
            while (page < Count && keys[page] != spoken.keys[i]) page++;
            if (page == Count || NumericSign(page) != spoken.NumericSign(i) ||
                (figures[page] == null ? null : figures[page].Value) !=
                (spoken.figures[i] == null ? null : spoken.figures[i].Value)) return null;
            // Limit insertions to a word cue's radius. More distant matches
            // still need independent local phrases.
            if (i > 0 && page - order[i - 1] > 5) return null;
            order[i] = page++;
        }
        page = Count - 1;
        for (int i = spoken.Count - 1; i >= 0; i--)
        {
            while (page > order[i] && keys[page] != spoken.keys[i]) page--;
            if (page-- != order[i]) return null;
        }
        return order;
    }

    internal int FindAnchoredWord(string[] context, PageWords spoken, PageSection section)
    {
        if (context == null || context.Length < 3 || !section.HasWords) return -1;
        int center = context.Length / 2;
        var phrase = context.Select(w => string.IsNullOrEmpty(w) ? null : Key(w)).ToArray();
        int found = -1;
        for (int left = center; left >= 0 && phrase[left] != null; left--)
        {
            for (int right = center; right < phrase.Length && phrase[right] != null; right++)
            {
                if (right - left < 2) continue;
                int inScript = spoken.UniquePhrase(phrase, left, right);
                if (inScript < section.Start || inScript + right - left >= section.End) continue;
                int onPage = UniquePhrase(phrase, left, right);
                if (onPage < 0) continue;
                int word = onPage + center - left;
                if (NumericSign(word) != spoken.NumericSign(inScript + center - left)) continue;
                if (found >= 0 && found != word) return -1;
                found = word;
            }
        }
        return found;
    }

    private char NumericSign(int index)
    {
        var token = tokens[index];
        if (!char.IsDigit(token.Value[0]) || token.Index == 0) return '\0';
        char prefix = text[token.Index - 1];
        return prefix == '+' ? '+' : prefix == '-' || prefix == '−' ? '-' : '\0';
    }

    private int UniquePhrase(string[] phrase, int left, int right)
    {
        List<int> starts;
        if (!positions.TryGetValue(phrase[left], out starts)) return -1;
        int found = -1;
        foreach (int start in starts)
        {
            if (start + right - left >= keys.Count) break;
            int offset = 1;
            while (offset <= right - left && keys[start + offset] == phrase[left + offset]) offset++;
            if (offset <= right - left) continue;
            if (found >= 0) return -1;
            found = start;
        }
        return found;
    }

    private int Neighbors(int index, string[] context, int center, int direction)
    {
        int count = 0;
        for (int position = center + direction; position >= 0 && position < context.Length; position += direction)
        {
            index += direction;
            if (index < 0 || index >= keys.Count || context[position] == null || keys[index] != Key(context[position])) break;
            count++;
        }
        return count;
    }

    private static string Key(string word) { return word.Replace('’', '\'').ToLowerInvariant(); }
}

internal sealed class PageHighlight : Form
{
    internal static readonly Color Tint = Color.FromArgb(129, 104, 240);
    internal const double SentenceOpacity = 0.22;
    internal const double WordOpacity = 0.46;
    private readonly bool wordMarker;
    private Rectangle[] visibleAreas;

    internal PageHighlight(bool word = false)
    {
        wordMarker = word;
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        BackColor = Tint;
        Opacity = word ? WordOpacity : SentenceOpacity;
    }

    protected override bool ShowWithoutActivation { get { return true; } }

    protected override CreateParams CreateParams
    {
        get
        {
            var parameters = base.CreateParams;
            const int layeredTransparentNoActivate = 0x08080020;
            parameters.ExStyle |= layeredTransparentNoActivate;
            return parameters;
        }
    }

    private Rectangle from, destination;
    private long started;
    private readonly Stopwatch motion = Stopwatch.StartNew();

    // Cover the new word on its audio onset. Ease only the trailing edge,
    // never sweep across intervening words or across a line break.
    internal static Rectangle Transition(Rectangle previous, Rectangle target, long milliseconds)
    {
        int gap = target.Left - previous.Right;
        if (previous.IsEmpty || milliseconds >= 40 || Math.Abs(previous.Top - target.Top) > target.Height / 3 ||
            gap < -2 || gap > target.Height || previous.Left >= target.Left) return target;
        double remaining = 1 - milliseconds / 40.0;
        // On short words even a single character of overhang can dominate the marker.
        int reach = Math.Min(target.Width / 5, Math.Min(Math.Max(0, gap), target.Height / 4));
        int trail = (int)Math.Round(reach * remaining * remaining);
        return Rectangle.FromLTRB(target.Left - Math.Max(0, trail), target.Top, target.Right, target.Bottom);
    }

    internal bool Targets(Rectangle[] areas)
    {
        return areas.Length == 1 && destination == areas[0];
    }

    internal void PresentWord(Rectangle[] areas)
    {
        if (areas.Length != 1)
        {
            destination = Rectangle.Empty;
            Present(areas);
            return;
        }
        if (!Visible || destination != areas[0])
        {
            from = Visible ? destination : Rectangle.Empty;
            destination = areas[0];
            started = motion.ElapsedMilliseconds;
        }
        Advance();
    }

    internal void Advance()
    {
        if (destination.IsEmpty) return;
        Rectangle box = Transition(from, destination, motion.ElapsedMilliseconds - started);
        if (box == destination) from = Rectangle.Empty;
        if (!Visible || visibleAreas == null || visibleAreas.Length != 1 || visibleAreas[0] != box)
            Present(new[] { box });
    }

    internal void Present(Rectangle[] areas)
    {
        Place(areas);
        if (!Visible)
        {
            using (Native.PhysicalPixelScope.Enter()) Show();
            Update();
        }
    }

    // Native prediction and OCR can supply one box per word. Join only nearby
    // fragments of the same line, after clipping and measured scroll shifts.
    // Keep the original boxes for word motion, validation and replay scoring.
    internal static Rectangle[] SentenceRows(Rectangle[] areas)
    {
        if (areas.Length < 2) return areas;
        var rows = new List<Rectangle>();
        var row = areas[0];
        for (int i = 1; i < areas.Length; i++)
        {
            var box = areas[i];
            int height = Math.Max(row.Height, box.Height);
            int overlap = Math.Min(row.Bottom, box.Bottom) - Math.Max(row.Top, box.Top);
            int gap = Math.Max(row.Left - box.Right, box.Left - row.Right);
            if (overlap * 3 >= height * 2 && gap <= Math.Min(16, (height + 1) / 2))
                row = Rectangle.Union(row, box);
            else
            {
                rows.Add(row);
                row = box;
            }
        }
        rows.Add(row);
        return rows.ToArray();
    }

    internal void Place(Rectangle[] areas)
    {
        if (!wordMarker) areas = SentenceRows(areas);
        if (IsHandleCreated && visibleAreas != null && visibleAreas.SequenceEqual(areas)) return;
        using (Native.PhysicalPixelScope.Enter())
        {
            if (!IsHandleCreated) CreateHandle();
            if (areas.Length == 1)
            {
                if (Region != null) Region = null;
                bool resized = Size != areas[0].Size;
                Bounds = areas[0];
                if (resized && Visible) Update();
                visibleAreas = areas;
                return;
            }
            Rectangle bounds = areas.Aggregate(Rectangle.Union);
            var mask = new Region();
            mask.MakeEmpty();
            foreach (Rectangle area in areas)
            {
                var relative = area;
                relative.Offset(-bounds.X, -bounds.Y);
                mask.Union(relative);
            }
            Bounds = bounds;
            Region = mask;
            visibleAreas = areas;
        }
    }
}
