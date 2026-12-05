using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Threading;

// One verified Codex read. Only the serial page worker touches the viewport and word map.
internal sealed class ScreenshotFollowAlong
{
    private readonly ChatTarget target;
    private readonly IList<string> sections;
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private ScreenshotViewport pinnedReply;
    private ScreenshotViewport viewport;
    private ScreenshotWordMap map;
    private long capturedAt, nextCapture, nextScroll, preferUntil;
    private int generation, frameGeneration, missedWords;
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

    internal void Invalidate() { Interlocked.Increment(ref generation); }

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

    internal PageLocation AtPlayhead(ScreenshotWordMap frame, int section, string[] context)
    {
        if (context == null && frame == lastPaintedFrame && section == lastPaintedSection &&
            clock.ElapsedMilliseconds - lastPaintedAt <= 500)
            return new PageLocation { Sentence = lastSentence };
        var location = frame.Locate(section, context);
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
        int observed = Volatile.Read(ref generation);
        Func<bool> current = () => observed == Volatile.Read(ref generation) && active();
        try
        {
            long now = clock.ElapsedMilliseconds;
            if (frameGeneration != observed || (map != null && !viewport.IsCurrent()))
            {
                frameGeneration = observed;
                viewport = null;
                map = null;
                nextCapture = 0;
            }
            if (map == null || now - capturedAt >= 4000)
            {
                map = null;
                if (now < nextCapture || !current()) return null;
                nextCapture = now + 350;
                hideMarkers();
                if (!current()) return null;
                viewport = ScreenshotViewport.Find(target.Window, target.Title);
                if (viewport == null || !viewport.Matches(target) ||
                    (pinnedReply != null && !viewport.SameReply(pinnedReply)) || !viewport.IsCaptureClear()) return null;
                viewport.SetOverlays(sentenceOverlay, wordOverlay);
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
            if (context == null) return map;
            if (map.Locate(section, context).HasWord)
            {
                Prefer();
                return map;
            }
            int direction = map.ScrollDirection(section, context);
            if (direction != 0 && clock.ElapsedMilliseconds >= nextScroll && current())
            {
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
            return current() ? map : null;
        }
        catch (Exception error)
        {
            Debug.WriteLine("Screenshot follow along unavailable: " + error.GetType().Name);
            map = null;
            viewport = null;
            nextCapture = clock.ElapsedMilliseconds + 500;
            return null;
        }
    }
}
