using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

internal enum ReadStage { ActiveReplyLookup, SpeechGeneration, Playback }
internal enum ReadOutcome { Completed, Failed, TimedOut, Cancelled }
internal enum ReadReason
{
    None, PreviousLookupRunning, NoReadWindow, AppServerMissing, ChatTitleUnavailable,
    ChatNotUnique, NoCompletedReply, ReplyNotVerified, NoReadableText, AccessibilityUnavailable,
    TargetChanged, UserStopped, Superseded, ReaderClosed, OperationCancelled, DeadlineExceeded,
    LookupError, SpeechError, PlaybackError, ChooseClaudePane
}

// A read can stream speech and play audio at the same time. Stage tracks what
// the read is waiting for. A playback fault supplies its own stage explicitly.
internal sealed class ReadRun
{
    private readonly string folder;
    private readonly string id = Guid.NewGuid().ToString("N");
    private readonly ReadTiming timing = new ReadTiming();
    private bool ended;
    private Func<double> generated, played;

    internal ReadStage Stage { get; set; }
    internal string Id { get { return id; } }
    internal int Chars { get; set; }
    internal int Requests { get; set; }
    internal int FurthestSection { get; set; }

    // Content-free context and tallies for the one-line summary of this read in the event log.
    private readonly Dictionary<string, object> facts = new Dictionary<string, object>();
    private readonly Dictionary<string, int> counts = new Dictionary<string, int>();

    // The configured default can differ from the voice selected for this thread.
    // Replays and summaries must use the same per-read value, even after a pause.
    internal HighlightReplay CreateHighlightReplay(IList<string> sections, string app)
    {
        object voice;
        lock (facts) facts.TryGetValue("voice_engine", out voice);
        return new HighlightReplay(folder, id, sections, app, voice as string);
    }

    internal void Set(string name, object value)
    {
        lock (facts) facts[name] = value;
    }

    private readonly Dictionary<string, long> times = new Dictionary<string, long>();

    // Milliseconds of playback spent in a named state, such as what the page highlight was showing.
    internal void AddTime(string name, long milliseconds)
    {
        lock (facts)
        {
            long current;
            times.TryGetValue(name, out current);
            times[name] = current + milliseconds;
        }
    }

    private WordCue measured;
    private long lastTick = -1, gapMs, longestGap;
    private bool missing, shown, previousTimed;
    private long observedMs, missingMs, longestInterval;
    private double previousSeconds;
    private readonly List<int> delays = new List<int>();

    // Screen visibility sampled on playback ticks, independent of screenshot
    // verification. Exclude speech pauses and time spent outside the reader.
    internal void SuspendMarkers()
    {
        lock (facts)
        {
            lastTick = -1;
            previousTimed = missing = false;
            gapMs = 0;
        }
    }

    internal void ObserveMarker(WordCue cue, WordCue visible, double seconds, double speed, long now)
    {
        lock (facts)
        {
            long interval = now - lastTick;
            if (lastTick >= 0 && interval > 0 && interval <= 250 && previousTimed)
            {
                observedMs += interval;
                if (missing)
                {
                    missingMs += interval;
                    gapMs += interval;
                    longestGap = Math.Max(longestGap, gapMs);
                    AddTime("cue_missing", interval);
                }
            }
            // A long sampling interval can hide skipped words. Report it separately
            // when audio advanced at playback speed, excluding pauses and seeks.
            if (lastTick >= 0 && interval > 0 && speed > 0 &&
                Math.Abs(1000 * (seconds - previousSeconds) / speed - interval) <= 60)
            {
                longestInterval = Math.Max(longestInterval, interval);
                if (interval > 100) Count("slow_ticks");
            }
            if (interval > 250) missing = false;
            previousSeconds = seconds;
            lastTick = now;
            bool timed = cue.Context != null && !cue.BetweenWords;
            previousTimed = timed;
            bool blank = timed && !visible.IsSameWord(cue);
            if (blank && !missing) { Count("cue_gaps"); gapMs = 0; }
            missing = blank;
            if (!timed) return;
            if (!measured.IsSameWord(cue))
            {
                measured = cue;
                shown = false;
                Count("timed_words");
                if (cue.Estimated) Count("estimated_words");
            }
            if (!blank && !shown && speed > 0)
            {
                shown = true;
                delays.Add((int)Math.Max(0, Math.Round(1000 * (seconds - cue.StartSeconds) / speed)));
            }
        }
    }

    internal void Count(string name, int amount = 1)
    {
        lock (facts)
        {
            int current;
            counts.TryGetValue(name, out current);
            counts[name] = current + amount;
        }
    }

    // Content-free spend figures for the terminal record: counts and seconds only.
    internal void Measure(Func<double> generatedSeconds, Func<double> playedSeconds)
    {
        generated = generatedSeconds;
        played = playedSeconds;
    }

    internal ReadRun(string folder)
    {
        this.folder = folder;
        FurthestSection = -1;
        Event("Read started");
    }

    internal void Mark(string milestone) { timing.Mark(milestone); }

    internal void Event(string milestone)
    {
        ReadTiming.LogEvent(folder, milestone, "read_id=" + id);
    }

    internal Task StartAttemptScreenshot(IntPtr window, DateTimeOffset until, bool claudeCode = false,
        ClaudePane requestedPane = ClaudePane.None, ChatTarget expectedTarget = null)
    {
        if (DateTimeOffset.UtcNow >= until) return Task.CompletedTask;
        var pressed = DateTimeOffset.Now;
        return Task.Run(() => {
            using (Native.PhysicalPixelScope.Enter())
                PageSamples.CaptureAttempt(folder, id, window, pressed, until, claudeCode, requestedPane, expectedTarget);
        });
    }

    internal void FirstAudio()
    {
        Mark("First audio played");
        timing.SaveLastRead(folder, id);
        Event("First audio played");
    }

    // Keep the chain intact even if a second Stop arrives. WaitForLookupAsync bounds
    // the UI wait. A cancelled waiter must never start another provider request.
    internal static async Task DrainStoppedLookup(Task previous, CancellationToken cancellation)
    {
        try { await previous.ConfigureAwait(false); }
        catch (Exception) { } // The retiring run owns its failure and result.
        cancellation.ThrowIfCancellationRequested();
    }

    internal static async Task<ReplyLookupResult> WaitForLookupAsync(Task<ReplyLookupResult> lookup, CancellationToken deadline)
    {
        using (var wait = CancellationTokenSource.CreateLinkedTokenSource(deadline))
        {
            try
            {
                if (await Task.WhenAny(lookup, Task.Delay(Timeout.Infinite, wait.Token)) != lookup)
                    throw new TimeoutException();
                deadline.ThrowIfCancellationRequested();
                return await lookup;
            }
            finally { wait.Cancel(); }
        }
    }

    internal static ReadOutcome ClassifyFailure(Exception error, CancellationToken deadline, out ReadReason reason)
    {
        var speechError = error as OpenAiSpeechException;
        if (speechError != null && speechError.InnerException != null) error = speechError.InnerException;
        if (error is TimeoutException || (error is OperationCanceledException && deadline.IsCancellationRequested))
        {
            reason = ReadReason.DeadlineExceeded;
            return ReadOutcome.TimedOut;
        }
        if (error is OperationCanceledException)
        {
            reason = ReadReason.OperationCancelled;
            return ReadOutcome.Cancelled;
        }
        reason = ReadReason.None;
        return ReadOutcome.Failed;
    }

    internal void Finish(ReadOutcome outcome, ReadReason reason = ReadReason.None,
        Exception error = null, ReadStage? stage = null)
    {
        if (ended) return;
        ended = true;
        ReadStage failedStage = stage ?? Stage;
        string detail = "read_id=" + id + " stage=" + failedStage + " outcome=" + outcome;
        if (reason != ReadReason.None) detail += " reason=" + reason;
        var speechError = error as OpenAiSpeechException;
        if (speechError != null)
        {
            detail += " speech_error=" + speechError.Reason;
            if (speechError.HttpStatus.HasValue)
                detail += " http_status=" + speechError.HttpStatus.Value.ToString(CultureInfo.InvariantCulture);
            if (speechError.ProviderCode != null) detail += " provider_code=" + speechError.ProviderCode;
            error = speechError.InnerException ?? speechError;
        }
        if (error != null) detail += " exception_type=" + error.GetType().Name;
        double generatedSeconds = generated == null ? 0 : generated();
        // A read that finished by itself played everything; the transport has already let go of its position.
        double playedSeconds = outcome == ReadOutcome.Completed ? generatedSeconds : played == null ? 0 : played();
        detail += string.Format(CultureInfo.InvariantCulture, " chars={0} requests={1} generated_s={2:F1} played_s={3:F1}",
            Chars, Requests, generatedSeconds, Math.Min(generatedSeconds, playedSeconds));
        ReadTiming.LogEvent(folder, "Read ended", detail);

        // One row per read: enough to judge whether it worked and how it was used, without the other lines.
        var summary = new List<object> {
            "read_id", id, "outcome", outcome.ToString(), "stage", failedStage.ToString(),
            "reason", reason == ReadReason.None ? null : reason.ToString(),
            "exception_type", error == null ? null : error.GetType().Name,
            "total_ms", timing.ElapsedMs,
            "found_ms", timing.At("Latest reply found") ?? timing.At("Selection captured"),
            "first_audio_ms", timing.At("First audio played"),
            "voice_queued_ms", timing.At("Voice queued"),
            "api_started_ms", timing.At("API started"),
            "session_ready_ms", timing.At("Session ready"),
            "request_sent_ms", timing.At("Request sent"),
            "audio_received_ms", timing.At("First audio received"),
            "api_finished_ms", timing.At("API finished"),
            "chars", Chars, "requests", Requests,
            "generated_s", Math.Round(generatedSeconds, 1), "played_s", Math.Round(Math.Min(generatedSeconds, playedSeconds), 1),
            "heard_share", generatedSeconds <= 0 ? (object)null : Math.Round(Math.Min(generatedSeconds, playedSeconds) / generatedSeconds, 2),
            "furthest_section", FurthestSection < 0 ? (object)null : FurthestSection + 1
        };
        lock (facts)
        {
            if (lastTick >= 0)
            {
                facts["hl_longest_gap_ms"] = longestGap;
                facts["hl_longest_tick_ms"] = longestInterval;
                if (observedMs > 0) facts["hl_timed_share"] = Math.Round(1 - missingMs / (double)observedMs, 3);
                facts["hl_words_shown"] = delays.Count;
                delays.Sort();
                if (delays.Count > 0) facts["hl_onset_p95_ms"] = delays[(int)Math.Ceiling(delays.Count * .95) - 1];
            }
            foreach (var fact in facts) { summary.Add(fact.Key); summary.Add(fact.Value); }
            foreach (var count in counts) { summary.Add("n_" + count.Key); summary.Add(count.Value); }
            // What the reader believes it drew on the page while audio played, in seconds per state.
            long word, sentence, nothing;
            times.TryGetValue("word", out word);
            times.TryGetValue("sentence_only", out sentence);
            times.TryGetValue("nothing", out nothing);
            foreach (var time in times) { summary.Add("hl_" + time.Key + "_s"); summary.Add(Math.Round(time.Value / 1000.0, 1)); }
            if (word + sentence + nothing > 0)
            {
                summary.Add("hl_word_share");
                summary.Add(Math.Round(word / (double)(word + sentence + nothing), 2));
            }
        }
        EventLog.WriteTo(folder, "read_summary", summary.ToArray());
        if (failedStage == ReadStage.ActiveReplyLookup &&
            reason != ReadReason.PreviousLookupRunning && reason != ReadReason.NoReadWindow &&
            (outcome == ReadOutcome.Failed || outcome == ReadOutcome.TimedOut))
            ReadTiming.SaveLookupFailure(folder, detail);
    }
}
