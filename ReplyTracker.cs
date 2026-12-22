using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

// One tracker per verified desktop reply. The renderer never waits for an
// accessibility call, OCR, a screenshot, disk I/O or a scrolling operation.
// Only the geometry worker touches the PageReply's mutable provider ranges.
internal sealed class ReplyTracker : IDisposable
{
    private sealed class Request
    {
        internal int Epoch, Section;
        internal double Seconds, Speed;
        internal WordCue Cue;
        internal bool Playing;
        internal IntPtr Sentence, Word;
        internal ReplayTick Tick;
        internal PageSamples Samples;
        internal PageLocation Location;
    }

    private sealed class View
    {
        internal int Number;
        internal ReplyPixels Pixels;
        internal volatile ScreenshotWordMap Ocr;
        internal Rectangle OcrArea;
        internal Action PublishOcr;
        internal long Witness = -1;
        internal volatile bool Changed;
        internal long LastOcr;
        internal volatile InkProof Proof;
        internal Rectangle ProofArea;
    }

    private sealed class Frame
    {
        internal int Epoch;
        internal long Validated;
        internal View Surface;
        internal PageReply.Layout Map;
        internal int Shift;
        internal bool Moving;
    }

    private readonly PageReply page;
    private readonly FollowAlong speech;
    private readonly ReadRun run;
    private readonly Stopwatch clock;
    private readonly Dictionary<int, long> retries = new Dictionary<int, long>();
    private volatile Request latest, presented;
    private volatile Frame frame;
    private volatile bool stopped, legacy;
    private volatile HighlightReplay replay;
    private int epoch, viewNumber, working, capturing, recognizing, probing;
    private long nextGeometry, nextPixels, nextRecovery;
    private int unbound, unboundEpoch, lastWord = int.MinValue;
    private string lastSource;
    private bool suspended;
    private long resumedAt = -1;

    internal bool Legacy { get { return legacy; } }

    internal ReplyTracker(PageReply page, FollowAlong speech, ReadRun run, Stopwatch clock, HighlightReplay replay)
    {
        this.page = page;
        this.speech = speech;
        this.run = run;
        this.clock = clock;
        this.replay = replay;
        run.Set("tracking_engine", "predictive");
    }

    internal async void Prime()
    {
        if (Native.GetForegroundWindow() != page.Window) return;
        var seed = new Request { Epoch = Volatile.Read(ref epoch), Speed = 2, Seconds = -1.0 / 24000 };
        latest = seed;
        // The first clip can take longer than the geometry lifetime. Continue
        // resolving its cues until playback takes over. Never scroll or record here.
        long deadline = clock.ElapsedMilliseconds + 5000;
        try
        {
            while (latest == seed && !legacy && clock.ElapsedMilliseconds < deadline && Active(seed))
            {
                Schedule(seed);
                await Task.Delay(50).ConfigureAwait(false);
            }
        }
        catch (Exception error) { run.Set("tracker_prime_error", error.GetType().Name); }
    }

    private bool Active(Request request)
    {
        return !stopped && request != null && request.Epoch == Volatile.Read(ref epoch) &&
            Native.GetForegroundWindow() == page.Window;
    }

    private bool Current(Request request, View view)
    {
        var shown = frame;
        return Active(request) && shown != null && shown.Surface == view && !view.Changed;
    }

    internal void Invalidate()
    {
        Interlocked.Increment(ref epoch);
        latest = null;
        presented = null;
        frame = null;
        Interlocked.Exchange(ref nextGeometry, 0);
        Interlocked.Exchange(ref nextPixels, 0);
        Interlocked.Exchange(ref nextRecovery, 0);
        resumedAt = -1;
        lastWord = int.MinValue;
    }

    internal void Suspend()
    {
        if (!suspended) Invalidate();
        suspended = true;
    }

    internal void StopRecording()
    {
        var writer = replay;
        replay = null;
        if (writer != null) writer.Finish();
    }

    public void Dispose()
    {
        stopped = true;
        Invalidate();
        StopRecording();
    }

    private Prediction[] Plan(Request request)
    {
        var plan = new List<Prediction>();
        if (request.Cue.Context != null) plan.Add(new Prediction(request.Section, request.Cue));
        for (int offset = 1; offset <= 24; offset++)
        {
            int next;
            var cue = speech.UpcomingWord(request.Seconds, request.Speed, request.Section, offset, out next);
            if (cue.Context == null) break;
            plan.Add(new Prediction(next, cue));
        }
        return plan.ToArray();
    }

    internal PageLocation Render(int section, WordCue cue, double seconds, double speed,
        bool playing, IntPtr sentence, IntPtr word, out string source, PageSamples samples)
    {
        long now = clock.ElapsedMilliseconds;
        if (suspended)
        {
            suspended = false;
            resumedAt = now;
            run.Count("tracker_resumes");
        }
        var request = new Request { Epoch = Volatile.Read(ref epoch), Section = section, Cue = cue,
            Seconds = seconds, Speed = speed, Playing = playing, Sentence = sentence, Word = word };
        var snapshot = frame;
        var result = ResolveLocation(request, snapshot, now, out source);
        if (playing && cue.Context != null && !cue.BetweenWords && resumedAt >= 0)
        {
            if (result.HasWord)
            {
                run.Set("last_resume_word_ms", now - resumedAt);
                resumedAt = -1;
            }
        }
        if (playing && result.HasWord && !cue.BetweenWords && samples != null && samples.IsDue)
        {
            request.Samples = samples;
            request.Location = result;
        }
        if (cue.Context == null) source = "pause";
        if (playing)
        {
            if (cue.Context != null && !cue.BetweenWords && (lastWord != cue.Index || lastSource != source))
            {
                run.Count("tracker_" + source);
                lastWord = cue.Index;
                lastSource = source;
            }
            request.Tick = new ReplayTick { At = now, Position = seconds, Speed = speed, Onset = cue.StartSeconds,
                Section = section, Index = cue.Index, Epoch = request.Epoch, View = snapshot == null ? -1 : snapshot.Surface.Number,
                Age = snapshot == null ? -1 : (int)(now - snapshot.Validated), Between = cue.BetweenWords,
                Cue = cue.Context, Ordinal = cue.Ordinal, Source = source };
        }
        latest = request;
        if (playing) Schedule(request);
        return result;
    }

    private static PageLocation ResolveLocation(Request request, Frame snapshot, long now,
        out string source)
    {
        source = "preparing";
        if (snapshot == null || snapshot.Epoch != request.Epoch) return default(PageLocation);
        var view = snapshot.Surface;
        source = "validating";
        if (view.Changed || !InkProof.Current(now, snapshot.Validated, Interlocked.Read(ref view.Witness)))
            return default(PageLocation);
        bool unresolved;
        var result = snapshot.Map.Near(request.Section, request.Cue, out unresolved);
        source = result.HasWord ? "native" : unresolved ? "unresolved" : "no_position";
        var ocr = view.Ocr;
        if (!snapshot.Moving && !result.HasWord && request.Cue.Context != null && ocr != null)
        {
            var hit = ocr.Locate(request.Section, request.Cue.Context);
            if (hit.HasWord)
            {
                if (hit.Word.Length == 1)
                    hit.Word = new[] { AlignOcrRow(hit.Word[0], snapshot.Map.Lines) };
                result = hit;
                source = "ocr";
            }
        }
        if (snapshot.Moving && result.HasWord)
        {
            result.Word = ShiftBoxes(result.Word, snapshot.Shift, snapshot.Map.View);
            result.Sentence = ShiftBoxes(result.Sentence, snapshot.Shift, snapshot.Map.View);
            source = "scroll";
        }
        return result;
    }

    // OCR hugs the letter shapes. Use the verified line height only when
    // exactly one rendered row contains the word. Keep the OCR width.
    internal static Rectangle AlignOcrRow(Rectangle word, Rectangle[] lines)
    {
        var matched = Rectangle.Empty;
        foreach (var row in lines)
        {
            if (!row.Contains(word) || row.Height > word.Height * 2.5) continue;
            if (!matched.IsEmpty) return word;
            matched = row;
        }
        return matched.IsEmpty ? word : new Rectangle(word.X, matched.Y, word.Width, matched.Height);
    }

    internal static bool ProbeDue(long now, long validated, long witness)
    {
        return now - validated >= 100 && now - validated <= 900 &&
            witness >= 0 && now - witness >= 50;
    }

    // A full screenshot check may wait on the accessibility provider. During
    // that wait, compare only the masked strip already verified for this view.
    // No new target, OCR, recording or extension of the 900 ms limit.
    private void Probe(Request request, Frame snapshot, InkProof proof, Rectangle area)
    {
        try
        {
            using (Native.PhysicalPixelScope.Enter())
            {
                var view = snapshot.Surface;
                if (!Current(request, view) || frame != snapshot || view.Proof != proof) return;
                long started = clock.ElapsedMilliseconds;
                using (var strip = view.Pixels.Copy(area, request.Sentence, request.Word))
                {
                    if (strip == null || !Current(request, view) || frame != snapshot || view.Proof != proof) return;
                    if (!proof.Matches(strip))
                    {
                        view.Changed = true;
                        run.Count("tracker_visual_changes");
                    }
                    else
                    {
                        long witness = Interlocked.Read(ref view.Witness);
                        if (witness >= 0 && started > witness && view.Proof == proof &&
                            Interlocked.CompareExchange(ref view.Witness, started, witness) == witness)
                            run.Count("tracker_proof_refresh");
                    }
                }
            }
        }
        catch (Exception error) { run.Set("tracker_probe_error", error.GetType().Name); }
        finally { Volatile.Write(ref probing, 0); }
    }

    internal void Presented(WordCue visible, Rectangle[] areas)
    {
        var request = latest;
        if (request == null || request.Tick == null) return;
        var tick = request.Tick;
        tick.Drawn = request.Cue.IsSameWord(visible) && areas != null && areas.Length != 0;
        if (tick.Drawn)
        {
            var box = areas[0];
            tick.Box = new[] { box.X, box.Y, box.Width, box.Height };
        }
        tick.PaintMs = (int)Math.Max(0, clock.ElapsedMilliseconds - tick.At);
        presented = request;
        var writer = replay;
        if (writer != null) writer.Tick(tick);
        var snapshot = frame;
        long now = clock.ElapsedMilliseconds;
        if (snapshot == null || snapshot.Surface.Pixels == null || snapshot.Moving ||
            snapshot.Epoch != request.Epoch || snapshot.Surface.Changed || snapshot.Surface.Number != tick.View) return;
        if (now < Interlocked.Read(ref nextPixels)) return;
        if (Interlocked.CompareExchange(ref capturing, 1, 0) != 0)
        {
            var view = snapshot.Surface;
            var proof = view.Proof;
            if (proof != null && ProbeDue(now, snapshot.Validated, Interlocked.Read(ref view.Witness)) &&
                Interlocked.CompareExchange(ref probing, 1, 0) == 0)
            {
                var area = view.ProofArea;
                Task.Run(() => Probe(request, snapshot, proof, area));
            }
            return;
        }
        Task.Run(() => Observe(request, snapshot));
    }

    internal static Rectangle[] ShiftBoxes(Rectangle[] boxes, int delta, System.Windows.Rect view)
    {
        if (boxes == null || delta == 0) return boxes;
        var crop = new Rectangle((int)view.X, (int)view.Y, (int)view.Width, (int)view.Height);
        return boxes.Select(box => { box.Offset(0, -delta); return Rectangle.Intersect(box, crop); })
            .Where(box => box.Height >= 4 && box.Width > 0).ToArray();
    }

    private void Schedule(Request request)
    {
        if (stopped || legacy || clock.ElapsedMilliseconds < Interlocked.Read(ref nextGeometry) ||
            Interlocked.CompareExchange(ref working, 1, 0) != 0) return;
        Task.Run(() => Refresh(request));
    }

    // Leave 60 ms of the native proof lifetime for provider jitter.
    internal static int RefreshDelay(int wait, long cost)
    {
        return (int)Math.Min(wait, Math.Max(0L, 120 - cost));
    }

    private void Refresh(Request request)
    {
        long started = clock.ElapsedMilliseconds;
        int wait = 35;
        try
        {
            using (Native.PhysicalPixelScope.Enter())
            {
                Func<bool> active = () => Active(request);
                if (!active()) return;
                var previous = frame;
                var map = previous == null || previous.Epoch != request.Epoch || previous.Surface.Changed ?
                    null : previous.Map;
                if (map == null)
                {
                    var cached = page.PreparedLayout;
                    page.PreparedLayout = null;
                    map = cached != null && page.ValidateLayout(cached, active) ? cached :
                        page.PrepareLayout(active, 0, null, () => {
                            var pending = latest;
                            return pending != null && pending.Epoch == request.Epoch ? Plan(pending) : new Prediction[0];
                        });
                    if (!active()) return;
                    if (map == null)
                    {
                        Missing(request);
                        return;
                    }
                    retries.Clear();
                    previous = Publish(request, map, null);
                    if (previous == null) return;
                    if (request.Playing && map.Positions.Count > 0) { unbound = 0; wait = 0; return; }
                }
                var current = latest;
                if (current == null || request.Epoch != current.Epoch || !active()) return;
                var plan = Plan(current);
                var updated = page.Track(map, plan, active, current.Playing ? 48 : 115, retries);
                if (!active()) return;
                if (updated == null)
                {
                    if (previous != null) previous.Surface.Changed = true;
                    run.Count("tracker_reflow");
                    frame = null;
                    wait = 0;
                    return;
                }
                if (updated.Positions.Count > map.Positions.Count)
                    run.Count("positions_added", updated.Positions.Count - map.Positions.Count);
                var published = Publish(request, updated, previous);
                if (published == null) return;
                unbound = 0;
                var live = latest;
                if (live == null || !live.Playing || live.Epoch != request.Epoch || !active()) return;
                int liveIndex = updated.Resolve(live.Section, live.Cue.Context, live.Cue.Ordinal);
                long missed;
                if (ScrollOrRecover(live, published)) wait = 0;
                else if (updated.GeometryPriorities(live == current ? plan : Plan(live)).Any(i => !retries.ContainsKey(i))) wait = 0;
                else if (live.Cue.Context != null && !live.Cue.BetweenWords &&
                    liveIndex >= 0 && !updated.Positions.ContainsKey(liveIndex) &&
                    retries.TryGetValue(liveIndex, out missed)) wait = Math.Max(15, page.RetryDelay(missed));
                else if (plan.Length > 0 || updated.SpanIndex >= updated.Spans.Length) wait = 64;
            }
        }
        catch (Exception error)
        {
            if (Active(request))
            {
                run.Set("tracker_error", error.GetType().Name);
                Missing(request);
            }
        }
        finally
        {
            long now = clock.ElapsedMilliseconds;
            if (now - started > 150) run.Count("tracker_slow_checks");
            // A worker returning from a suspended view cannot delay the new one.
            long delay = request.Epoch == Volatile.Read(ref epoch) ? RefreshDelay(wait, now - started) : 0;
            Interlocked.Exchange(ref nextGeometry, now + delay);
            Volatile.Write(ref working, 0);
        }
    }

    private void Missing(Request request)
    {
        if (!Active(request)) return;
        frame = null;
        if (request.Epoch != unboundEpoch) { unbound = 0; unboundEpoch = request.Epoch; }
        if (++unbound < 2) return;
        run.Count("tracker_unbound");
        legacy = true;
    }

    private Frame Publish(Request request, PageReply.Layout map, Frame previous)
    {
        if (!Active(request)) return null;
        View view;
        if (previous != null && !previous.Surface.Changed && previous.Map.SameView(map)) view = previous.Surface;
        else
        {
            view = new View { Number = ++viewNumber };
            try { view.Pixels = page.Surface(map); }
            catch (Exception error) { run.Set("tracker_surface_error", error.GetType().Name); }
            run.Count("tracker_views");
            if (viewNumber == 1) run.Set("prepared_positions", map.Positions.Count);
        }
        if (!Active(request)) return null;
        var published = new Frame { Epoch = request.Epoch, Map = map, Surface = view, Validated = clock.ElapsedMilliseconds };
        frame = published;
        return published;
    }

    private bool ScrollOrRecover(Request current, Frame published)
    {
        if (current.Cue.Context == null || current.Cue.BetweenWords) return false;
        var map = published.Map;
        var view = published.Surface;
        Func<bool> active = () => {
            var live = latest;
            return live != null && live.Playing && live.Section == current.Section && Current(current, view);
        };
        if (!active()) return false;
        var point = new Prediction(current.Section, current.Cue);
        if (page.ScrollTracked(map, point, active, delta => {
            if (active()) frame = new Frame { Epoch = current.Epoch, Map = map, Surface = view,
                Moving = true, Shift = (int)Math.Round(delta), Validated = clock.ElapsedMilliseconds };
        }))
        {
            run.Count("tracker_scrolls");
            nextRecovery = clock.ElapsedMilliseconds + 300;
            // Keep the last measured rectangles visible while the provider
            // reports fresh ones. A new view always starts with new ranges.
            var moved = frame;
            if (moved != null && moved.Moving && active())
            {
                var layout = page.WarmLayout(active, 0, null);
                var next = latest;
                if (layout != null && next != null && active())
                {
                    retries.Clear();
                    var refreshed = page.Track(layout, Plan(next), active, 48, retries);
                    if (refreshed != null && active() && Publish(next, refreshed, null) != null) return true;
                }
            }
            view.Changed = true;
            frame = null;
            return true;
        }
        int index = map.Resolve(current.Section, current.Cue.Context, current.Cue.Ordinal);
        if (clock.ElapsedMilliseconds < nextRecovery || index < 0 || map.Positions.ContainsKey(index) ||
            !retries.ContainsKey(index) || !map.Sections[current.Section].HasWords || !active() ||
            (view.Ocr != null && view.Ocr.Locate(current.Section, current.Cue.Context).HasWord)) return false;
        nextRecovery = clock.ElapsedMilliseconds + 450;
        var result = page.LocateForTracking(current.Section, current.Cue, () => {
            var live = latest;
            return live != null && current.Cue.IsSameWord(live.Cue) && active();
        });
        if (!active()) return false;
        if (!page.ValidateLayout(map, active))
        {
            view.Changed = true;
            frame = null;
            return true;
        }
        if (result.HasWord)
        {
            var fresh = map.Fork();
            fresh.Positions[index] = result;
            if (Publish(current, fresh, published) != null) retries.Remove(index);
        }
        return false;
    }

    // The image loop is independent of the potentially slow UIA word queue.
    // Pixel checks can bridge a slow refresh, never establish a new target.
    private void Observe(Request request, Frame snapshot)
    {
        var view = snapshot.Surface;
        var pixels = view.Pixels;
        try
        {
            using (Native.PhysicalPixelScope.Enter())
            {
                Func<bool> active = () => {
                    var shown = frame;
                    return shown != null && !shown.Moving && shown.Surface == view && Current(request, view);
                };
                if (!active()) return;
                long now = clock.ElapsedMilliseconds;
                var area = pixels.ClearArea(request.Sentence, request.Word);
                if (area.Width < 32 || area.Height < 12) return;
                var writer = replay;
                bool recording = writer != null && writer.NeedsImage(request.Tick);
                bool capture = recording || (request.Samples != null && request.Samples.IsDue);
                var publish = Interlocked.Exchange(ref view.PublishOcr, null);
                if (publish != null) publish();
                bool needOcr = Volatile.Read(ref recognizing) == 0 && (view.Ocr == null || area != view.OcrArea) &&
                    (view.LastOcr == 0 || now - view.LastOcr > 800);
                bool initialize = view.Proof == null || !area.Contains(view.ProofArea);
                bool extended = now - snapshot.Validated >= 70;
                if (!needOcr && !capture && !initialize && !extended) return;
                Rectangle focus = Box(request.Tick);
                var crop = PageSamples.Crop(area, focus);
                if (needOcr && area.Width <= 2200 && area.Height <= 1700 && (long)area.Width * area.Height < 3000000)
                    crop = area;
                if (!initialize && !capture && !needOcr) crop = view.ProofArea;
                bool verify = capture || initialize || needOcr;
                if (verify && (!pixels.Verified(crop) || !active()))
                {
                    run.Count("tracker_capture_declined");
                    return;
                }
                var moment = presented;
                if (!active() || moment == null || moment.Tick == null || moment.Tick.View != view.Number) return;
                var capturedAt = DateTimeOffset.Now;
                using (var image = pixels.Copy(crop, moment.Sentence, moment.Word))
                {
                    if (image == null || !active()) return;
                    var after = presented;
                    long captured = clock.ElapsedMilliseconds;
                    if (verify && (!pixels.Verified(crop) || !active())) return;
                    if (initialize)
                    {
                        view.Proof = null;
                        Interlocked.Exchange(ref view.Witness, -1);
                        view.ProofArea = PageSamples.Crop(crop, Box(moment.Tick));
                        using (var strip = Slice(image, crop, view.ProofArea))
                            view.Proof = InkProof.Measure(strip);
                    }
                    if (view.Proof != null && crop.Contains(view.ProofArea))
                    {
                        using (var strip = Slice(image, crop, view.ProofArea))
                        {
                            if (!view.Proof.Matches(strip))
                            {
                                view.Changed = true;
                                run.Count("tracker_visual_changes");
                                return;
                            }
                        }
                        Interlocked.Exchange(ref view.Witness, captured);
                    }
                    if (capture && active() && after != null && after.Tick != null &&
                        after.Tick.View == moment.Tick.View && after.Section == moment.Section &&
                        after.Epoch == moment.Epoch && after.Tick.Drawn == moment.Tick.Drawn &&
                        (moment.Cue.IsSameWord(after.Cue) || (moment.Cue.Context == null && after.Cue.Context == null)) &&
                        captured - moment.Tick.At <= 85)
                    {
                        var clip = PageSamples.Crop(crop, Box(moment.Tick));
                        using (var strip = Slice(image, crop, clip))
                        {
                            if (recording && replay == writer && writer.NeedsImage(moment.Tick))
                            {
                                writer.Image(moment.Tick, strip, clip);
                                run.Count("replay_frames");
                            }
                            if (moment.Samples != null && moment.Samples == request.Samples && active())
                                moment.Samples.CaptureTracked(strip, clip, capturedAt, moment.Tick, moment.Location);
                        }
                    }
                    if (needOcr && active())
                    {
                        view.LastOcr = captured;
                        // Keep pixel checks running while Windows recognizes the isolated copy.
                        // Only the serial observer can revalidate and publish a completed map.
                        var copy = (Bitmap)image.Clone();
                        var sections = page.Sections;
                        Volatile.Write(ref recognizing, 1);
                        Task.Run(() => {
                            try
                            {
                                using (copy)
                                {
                                    if (!active()) return;
                                    var words = WindowsWordOcr.ReadHighlighted(copy);
                                    if (words.Length == 0 || !active()) return;
                                    var map = new ScreenshotWordMap(sections, words, crop);
                                    Interlocked.Exchange(ref view.PublishOcr, new Action(() => {
                                        if (!active() || !pixels.Verified(crop) || !active()) return;
                                        view.OcrArea = area;
                                        view.Ocr = map;
                                        run.Count("tracker_ocr_maps");
                                    }));
                                }
                            }
                            catch (Exception error) { run.Set("tracker_ocr_error", error.GetType().Name); }
                            finally { Volatile.Write(ref recognizing, 0); }
                        });
                    }
                }
            }
        }
        catch (Exception error) { run.Set("tracker_pixel_error", error.GetType().Name); }
        finally
        {
            Interlocked.Exchange(ref nextPixels, request.Epoch == Volatile.Read(ref epoch) ?
                clock.ElapsedMilliseconds + 48 : 0);
            Volatile.Write(ref capturing, 0);
        }
    }

    private static Rectangle Box(ReplayTick tick)
    {
        var a = tick.Box;
        return a == null ? Rectangle.Empty : new Rectangle(a[0], a[1], a[2], a[3]);
    }

    private static Bitmap Slice(Bitmap image, Rectangle source, Rectangle crop)
    {
        crop.Offset(-source.X, -source.Y);
        return image.Clone(crop, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
    }
}
