using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Threading;

// The playback thread can use a verified immutable map while the worker rechecks the view.
internal sealed class VerifiedPageFrame
{
    private readonly object sync = new object();
    private int generation;
    private ScreenshotWordMap frame;
    private long verifiedAt;

    internal int Generation { get { return Volatile.Read(ref generation); } }

    internal void Invalidate()
    {
        lock (sync) { Interlocked.Increment(ref generation); frame = null; }
    }

    internal void Clear() { lock (sync) frame = null; }

    internal void Publish(ScreenshotWordMap map, int observed, long now)
    {
        lock (sync)
        {
            if (observed != generation) return;
            frame = map;
            verifiedAt = now;
        }
    }

    internal ScreenshotWordMap Current(long now)
    {
        lock (sync) return now - verifiedAt <= 180 ? frame : null;
    }

    internal bool NeedsValidation(long now)
    {
        lock (sync) return frame == null || now - verifiedAt >= 60;
    }
}

// One verified Codex read. Only the serial page worker touches the live viewport.
internal sealed class ScreenshotFollowAlong
{
    private readonly ChatTarget target;
    private readonly IList<string> sections;
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private ScreenshotViewport pinnedReply;
    private ScreenshotViewport viewport;
    private ScreenshotWordMap map;
    private long capturedAt, nextCapture, nextScroll, preferUntil;
    private readonly VerifiedPageFrame verified = new VerifiedPageFrame();
    private int frameGeneration, missedWords;
    private IntPtr sentenceOverlay, wordOverlay;
    // Only the playback UI reads or writes this last confirmed sentence.
    private ScreenshotWordMap lastPaintedFrame;
    private int lastPaintedSection;
    private long lastPaintedAt;
    private Rectangle[] lastSentence;
    private int lateNativeWords;

    internal ScreenshotFollowAlong(ChatTarget target, IList<string> sections)
    {
        this.target = target;
        this.sections = sections;
    }

    internal bool Preferred { get { return clock.ElapsedMilliseconds < preferUntil; } }
    internal Rectangle Bounds { get { return viewport == null ? Rectangle.Empty : viewport.Bounds; } }
    internal bool Scrolled { get; private set; }

    internal void Invalidate() { verified.Invalidate(); }
    internal ScreenshotWordMap CurrentFrame { get { return verified.Current(clock.ElapsedMilliseconds); } }
    internal bool NeedsValidation { get { return verified.NeedsValidation(clock.ElapsedMilliseconds); } }
    internal int Generation { get { return verified.Generation; } }

    internal void SetOverlays(IntPtr sentence, IntPtr word)
    {
        sentenceOverlay = sentence;
        wordOverlay = word;
        if (viewport != null) viewport.SetOverlays(sentence, word);
    }

    internal bool NeedsFallback(PageLocation native, bool hasCue)
    {
        if (native.HasWord)
        {
            missedWords = 0;
            return false;
        }
        if (hasCue) missedWords++;
        return hasCue && (!native.HasSentence || missedWords >= 2);
    }

    internal void Prefer() { preferUntil = clock.ElapsedMilliseconds + 1400; }

    internal void ObserveNativeWord(bool stillPlaying, long elapsed)
    {
        lateNativeWords = stillPlaying ? 0 : lateNativeWords + 1;
        if (!stillPlaying && (lateNativeWords >= 3 || elapsed > 200)) Prefer();
    }

    internal PageLocation NativeOnMiss(ScreenshotWordMap frame, int section, string[] context,
        Func<PageLocation> locateNative)
    {
        if (Scrolled || (frame != null && frame.Locate(section, context).HasWord))
            return new PageLocation();
        return locateNative();
    }

    internal PageLocation AtPlayhead(ScreenshotWordMap frame, int section, string[] context)
    {
        var location = frame.Locate(section, context);
        if (!location.HasSentence && frame == lastPaintedFrame && section == lastPaintedSection &&
            clock.ElapsedMilliseconds - lastPaintedAt <= (context == null ? 500 : 180))
            return new PageLocation { Sentence = lastSentence };
        lastPaintedFrame = location.HasSentence ? frame : null;
        lastPaintedSection = section;
        lastPaintedAt = clock.ElapsedMilliseconds;
        lastSentence = location.Sentence;
        return location;
    }

    internal ScreenshotWordMap Locate(int section, string[] context, Func<bool> active, Action hideMarkers)
    {
        Scrolled = false;
        if (!active()) return null;
        int observed = verified.Generation;
        Func<bool> current = () => observed == verified.Generation && active();
        try
        {
            long now = clock.ElapsedMilliseconds;
            if (frameGeneration != observed || (map != null && !viewport.IsCurrent()))
            {
                verified.Clear();
                frameGeneration = observed;
                viewport = null;
                map = null;
                nextCapture = 0;
            }
            if (map != null && now - capturedAt >= 4000)
            {
                if (viewport.CheckLayout(remember: false) && viewport.IsCurrent()) capturedAt = now;
                else map = null;
            }
            if (map == null)
            {
                verified.Clear();
                if (now < nextCapture || !current()) return null;
                nextCapture = now + 350;
                hideMarkers();
                if (!current()) return null;
                viewport = ScreenshotViewport.Find(target.Window, target.Title);
                if (viewport == null || !viewport.Matches(target) ||
                    (pinnedReply != null && !viewport.SameReply(pinnedReply)) || !viewport.IsCaptureClear()) return null;
                viewport.SetOverlays(sentenceOverlay, wordOverlay);
                viewport.CheckLayout(remember: true);
                OcrPageWord[] words;
                using (var image = PageSamples.CopyScreen(viewport.Bounds))
                {
                    if (!current() || !viewport.IsCaptureClear()) return null;
                    words = WindowsWordOcr.Read(image);
                }
                if (!current() || !viewport.IsCurrent() || words.Length == 0) return null;
                map = new ScreenshotWordMap(sections, words, viewport.Bounds);
                if (pinnedReply == null) pinnedReply = viewport;
                capturedAt = clock.ElapsedMilliseconds;
            }
            if (!current()) return null;
            long validatedAt = clock.ElapsedMilliseconds;
            if (context == null || map.Locate(section, context).HasWord)
            {
                verified.Publish(map, observed, validatedAt);
                if (context != null) Prefer();
                return map;
            }
            int direction = map.ScrollDirection(section, context);
            // OCR cannot distinguish an earlier repeated phrase from a deliberate rewind.
            // Only the verified native range handles an explicit Previous section.
            if (direction > 0 && clock.ElapsedMilliseconds >= nextScroll && current())
            {
                verified.Clear();
                nextScroll = clock.ElapsedMilliseconds + 320;
                hideMarkers();
                if (current() && viewport.Scroll(direction))
                {
                    Scrolled = true;
                    map = null;
                    viewport = null;
                    nextCapture = clock.ElapsedMilliseconds + 50;
                    Prefer();
                }
            }
            else if (current()) verified.Publish(map, observed, validatedAt);
            return current() ? map : null;
        }
        catch (Exception error)
        {
            verified.Clear();
            Debug.WriteLine("Screenshot follow along unavailable: " + error.GetType().Name);
            map = null;
            viewport = null;
            nextCapture = clock.ElapsedMilliseconds + 500;
            return null;
        }
    }
}
