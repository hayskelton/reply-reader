using System;
using System.Globalization;

internal sealed partial class ReplyReader
{
    private string bookmarkRunId, bookmarkChromeSession;
    private double bookmarkSeconds;
    private int bookmarkWord = -1;

    private void SkipDesktopSeconds(int wallSeconds)
    {
        if (activeRun == null || followAudio == null || (wallSeconds != -10 && wallSeconds != 10)) return;
        if (chromeRequest != null)
        {
            SkipChromeRead(wallSeconds);
            return;
        }
        double? position = playback.ListenerSeconds;
        double buffered = followAudio.BufferedSeconds;
        if (!position.HasValue || buffered <= 0) return;
        double target = position.Value + wallSeconds * playback.Speed;
        double lastSample = Math.Max(0, buffered - 1.0 / SpeechAudio.SampleRate);
        playback.SeekBuffered(Math.Max(0, Math.Min(target, lastSample)), preservePause: true);
    }

    private int? RemainingPlaybackSeconds(out bool estimated)
    {
        bool complete = followAudio != null && followAudio.IsComplete;
        double? position = playback.ListenerSeconds;
        estimated = !complete || !position.HasValue;
        double buffered = followAudio == null ? 0 : followAudio.BufferedSeconds;
        if (chromeTiming == null && (!complete || !position.HasValue)) return null;
        double total = chromeTiming == null ? buffered : chromeTiming.Duration(buffered, complete);
        double left = Math.Max(0, total - (position ?? playback.PlayedSeconds));
        return (int)Math.Ceiling(left / ReaderPanel.PlaybackSpeed(rate));
    }

    private string DesktopRemainingTime()
    {
        if (activeRun == null) return null;
        bool estimated;
        int? remaining = RemainingPlaybackSeconds(out estimated);
        if (!remaining.HasValue) return null;
        return string.Format(CultureInfo.InvariantCulture, "{0}{1}:{2:00}",
            estimated ? "~" : "", remaining.Value / 60, remaining.Value % 60);
    }

    private bool HasDesktopBookmark()
    {
        return activeRun != null && (bookmarkRunId == activeRun.Id ||
            (chromeRequest != null && bookmarkChromeSession == chromeRequest.Session && bookmarkWord >= 0));
    }

    private string DesktopBookmarkLabel()
    {
        if (activeRun == null || followAudio == null || !playback.ListenerSeconds.HasValue || followAudio.BufferedSeconds <= 0)
            return null;
        return HasDesktopBookmark() ? "Return to bookmark" : "Bookmark position";
    }

    private void UseDesktopBookmark()
    {
        if (DesktopBookmarkLabel() == null) return;
        if (HasDesktopBookmark())
        {
            if (bookmarkRunId == activeRun.Id)
                playback.SeekBuffered(bookmarkSeconds, preservePause: true);
            else
                SeekChromeRead(chromeRequest.Session, bookmarkWord, preservePause: true);
            return;
        }
        bookmarkRunId = activeRun.Id;
        bookmarkSeconds = Math.Min(playback.ListenerSeconds.Value,
            Math.Max(0, followAudio.BufferedSeconds - 1.0 / SpeechAudio.SampleRate));
        bookmarkChromeSession = chromeRequest == null ? null : chromeRequest.Session;
        // A jump into unbuffered Chrome text replaces the PCM. Only reuse the
        // bookmark on that new stream if we also know the original word.
        bookmarkWord = chromeWordStart;
        if (chromeRequest != null && bookmarkWord < 0)
        {
            if (bookmarkSeconds == 0) bookmarkWord = chromeBaseOffset;
            // Pause clears the painted word. Recover a recently observed cue
            // from the same stream instead of inventing an offset from speed.
            double nearest = bookmarkSeconds - 1;
            foreach (var cue in chromeWordTimes)
            {
                if (cue.Value < nearest || cue.Value > bookmarkSeconds) continue;
                nearest = cue.Value;
                bookmarkWord = cue.Key;
            }
        }
    }

    private void ClearDesktopBookmark()
    {
        bookmarkRunId = bookmarkChromeSession = null;
        bookmarkWord = -1;
    }
}
