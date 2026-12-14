using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

internal sealed partial class ReplyReader
{
    private ChromeNativeBridge chromeBridge;
    private ChromeReadRequest chromeRequest;
    private ChromeToolbarTarget displayedChromeTarget;
    private string pendingChromeRead, pendingChromeTrigger;
    private IntPtr pendingChromeWindow;
    private ChromeWordMap chromeWords;
    private IList<string> chromeSections;
    private int chromeBaseOffset;
    private int chromeWordStart = -1, chromeWordEnd = -1;
    private int chromeSentenceStart = -1, chromeSentenceEnd = -1;
    private int chromeLastSection = -1;
    private long chromeLastWordAt;
    private ChromePlaybackTiming chromeTiming;
    private long chromeNextStatusAt;
    private readonly Dictionary<int, double> chromeWordTimes = new Dictionary<int, double>();

    private void StartChromeBridge()
    {
        var ui = SynchronizationContext.Current;
        chromeBridge = new ChromeNativeBridge(
            request => ui.Post(ignored => ReceiveChromeRead(request), null),
            session => ui.Post(ignored => {
                if (!closing && chromeRequest != null && chromeRequest.Session == session)
                    StopVia("chrome");
            }, null),
            (session, offset) => ui.Post(ignored => SeekChromeRead(session, offset), null),
            () => ui.Post(ignored => ChromeTargetChanged(), null),
            id => ui.Post(ignored => FailChromeToolbarRead(id), null),
            (session, action, rate) => ui.Post(ignored => ControlChromeRead(session, action, rate), null), VoiceId);
        PublishDesktopPlayerVisibility();
    }

    private void PublishDesktopPlayerVisibility()
    {
        if (chromeBridge != null)
            chromeBridge.SetDesktopPlayerVisible(!closing && tile != null && tile.Visible && tile.TopMost);
    }

    private static bool SameChromeTarget(ChromeToolbarTarget first, ChromeToolbarTarget second)
    {
        return first == second || (first != null && second != null &&
            first.Target == second.Target && first.Source == second.Source);
    }

    private string ReadTargetTitle()
    {
        if (selectionRun != null && selectionRun == activeRun) return "Selected text";
        if (chromeRequest != null && targetState == ReadTargetState.Reading) return ChromeTargetTitle(chromeRequest.Source);
        if (displayedChromeTarget != null) return ChromeTargetTitle(displayedChromeTarget.Source);
        if (displayedTarget == null) return null;
        return displayedTarget.IsClaudeCode ? displayedTarget.Title : "Codex · " + displayedTarget.Title;
    }

    private void ChromeTargetChanged()
    {
        if (closing) return;
        if (pendingChromeRead != null && (Native.GetForegroundWindow() != pendingChromeWindow ||
            !SameChromeTarget(displayedChromeTarget, chromeBridge.ToolbarTarget)))
        {
            FailChromeToolbarRead(pendingChromeRead);
            return;
        }
        if (Native.IsChromeWindow(Native.GetForegroundWindow()) || displayedChromeTarget != null)
            RefreshReadTarget();
    }

    private bool RefreshChromeTarget(IntPtr foreground)
    {
        bool chrome = Native.IsChromeWindow(foreground);
        if (chrome)
        {
            var target = chromeBridge.ToolbarTarget;
            var state = target == null ? ReadTargetState.NoBrowserPassage : ReadTargetState.Ready;
            if (targetState != state || !SameChromeTarget(displayedChromeTarget, target))
            {
                CancelTargetPreview();
                SetReadTarget(null, state, chrome: target);
            }
            targetStale = false;
        }
        else if (displayedChromeTarget != null || targetState == ReadTargetState.NoBrowserPassage)
        {
            CancelTargetPreview();
            SetReadTarget(null, ReadTargetState.Checking);
            nextTargetCheck = 0;
            targetStale = true;
        }
        return chrome;
    }

    // The non-activating tile leaves the original browser window in front. Both ends
    // pin the offered target, and Chrome checks the document again before sending text.
    private bool TryReadChromeFromToolbar(string trigger)
    {
        if (pendingChromeRead != null) return true;
        IntPtr window = Native.GetForegroundWindow();
        bool chrome = Native.IsChromeWindow(window);
        if (!chrome && displayedChromeTarget == null) return false;
        var target = chrome ? chromeBridge.ToolbarTarget : null;
        bool visible = tile != null && tile.Visible;
        bool changed = visible && !targetStale &&
            ((displayedChromeTarget != null && !SameChromeTarget(target, displayedChromeTarget)) || displayedTarget != null);
        if (target == null || changed)
        {
            RefreshReadTarget();
            Tell(changed ? "The active page changed. Check the toolbar and press Read again." :
                "Open an article, Gmail message, Jira issue, Confluence page, or Google Doc. " +
                "For another passage, select the text. If the player still shows Select text, check Reply Reader’s access to this site.", true,
                changed ? "chrome_target_changed" : "chrome_no_passage");
            return true;
        }
        CancelTargetPreview();
        SetReadTarget(null, ReadTargetState.Ready, chrome: target);
        string id = chromeBridge.TryToolbarRead(target);
        if (id == null)
        {
            Tell("The Chrome page changed. Press Read again.", true);
            RefreshReadTarget();
            return true;
        }
        pendingChromeRead = id;
        pendingChromeTrigger = trigger;
        pendingChromeWindow = window;
        SetActivity("Opening passage", true);
        WaitForChromePassage(id);
        return true;
    }

    private async void WaitForChromePassage(string id)
    {
        await Task.Delay(5000);
        FailChromeToolbarRead(id);
    }

    private void CancelChromeToolbarRead()
    {
        string id = pendingChromeRead;
        pendingChromeRead = pendingChromeTrigger = null;
        pendingChromeWindow = IntPtr.Zero;
        if (id != null) chromeBridge.CancelToolbarRead(id);
    }

    private void FailChromeToolbarRead(string id)
    {
        if (closing || id == null || pendingChromeRead != id) return;
        CancelChromeToolbarRead();
        SetActivity("Ready to read", false);
        RefreshReadTarget();
        Tell("The Chrome passage is no longer available. Check the page and press Read again.", true);
    }

    private void ReceiveChromeRead(ChromeReadRequest request)
    {
        string trigger = "chrome";
        if (request.RequestId != null)
        {
            if (closing || request.RequestId != pendingChromeRead || Native.GetForegroundWindow() != pendingChromeWindow ||
                !Native.IsChromeWindow(pendingChromeWindow) || !chromeBridge.CanBegin(request))
            {
                chromeBridge.Finish(request.Session);
                FailChromeToolbarRead(request.RequestId);
                return;
            }
            trigger = pendingChromeTrigger;
        }
        BeginChromeRead(request, request.Offset, trigger);
    }

    private static string ChromeTargetTitle(string source)
    {
        switch (source)
        {
            case "gmail": return "Gmail message";
            case "jira": return "Jira issue";
            case "confluence": return "Confluence page";
            case "docs": return "Google Docs";
            case "article": return "Web article";
            default: return "Chrome selection";
        }
    }

    private ChromePlaybackTiming ResetChromePlayback(ChromeReadRequest request)
    {
        // An unbuffered seek and a pending toolbar read already have a voice.
        // Going idle here would apply a queued provider to the current text.
        bool seeking = chromeRequest != null && chromeRequest.Session == request.Session;
        bool opening = request.RequestId != null && request.RequestId == pendingChromeRead;
        if (opening)
        {
            pendingChromeRead = pendingChromeTrigger = null;
            pendingChromeWindow = IntPtr.Zero;
        }
        var timing = seeking ? chromeTiming : null;
        if (seeking) chromeRequest = null; // Preserve this connection across ClearFollowAlong.
        CancelTargetPreview();
        CancelPlayback(ReadReason.Superseded);
        if (seeking || opening) ClearFollowAlong();
        else SetActivity("Ready to read", false);
        return timing;
    }

    private async void BeginChromeRead(ChromeReadRequest request, int offset, string trigger = "chrome-seek",
        bool startPaused = false)
    {
        if (closing) return;
        if (!chromeBridge.IsActive(request.Session) || offset < 0 || offset >= request.Text.Length)
        {
            FailChromeToolbarRead(request.RequestId);
            return;
        }
        // Establish table boundaries before a seek slices away the header.
        string passage = offset == 0 ? request.Text : NarrationText.Mask(request.Text).Substring(offset);
        var sections = ChromeWordMap.Sections(passage);
        if (sections.Count == 0)
        {
            if (chromeRequest != null && chromeRequest.Session == request.Session) return;
            chromeBridge.Status(request.Session, "error", "There is no readable text here.");
            chromeBridge.Finish(request.Session);
            FailChromeToolbarRead(request.RequestId);
            return;
        }

        var timing = ResetChromePlayback(request);
        if (!chromeBridge.IsActive(request.Session))
        {
            if (reading) SetActivity("Ready to read", false);
            return;
        }
        var run = new ReadRun(SettingsFolder);
        activeRun = run;
        chromeRequest = request;
        chromeBaseOffset = offset;
        chromeTiming = timing ?? new ChromePlaybackTiming(request.Text);
        chromeTiming.StartAt(offset);
        chromeSections = sections;
        chromeWords = new ChromeWordMap(passage, sections);
        chromeBridge.Cue(request.Session, -1, -1);
        run.Set("source", "chrome-" + request.Source);
        run.Set("trigger", trigger);
        run.Set("sections", sections.Count);
        run.Set("pace", ReaderPanel.PlaybackSpeed(rate));
        run.Event("Chrome passage received");
        SetReadTarget(null, ReadTargetState.Reading);
        SetActivity(startPaused ? "Paused" : "Preparing playback", true);
        await PrepareSpeech(sections, run, null, null, allowPageSampling: false, claudeSampleTarget: IntPtr.Zero,
            startPaused: startPaused);
    }

    private void ControlChromeRead(string session, string action, int newRate)
    {
        if (closing || chromeRequest == null || chromeRequest.Session != session || !chromeBridge.IsActive(session)) return;
        switch (action)
        {
            case "pause":
                if (!playback.IsPaused) ToggleExistingPlayback("chrome");
                break;
            case "resume":
                if (playback.IsPaused) ToggleExistingPlayback("chrome");
                break;
            case "skipBack":
            case "skipForward":
                MoveSection(action == "skipForward" ? 1 : -1, "chrome");
                break;
            case "setSpeed":
                if (newRate != rate) SetRate(newRate, "chrome");
                break;
        }
        PublishChromeStatus(true);
    }

    private void PublishChromeStatus(bool force)
    {
        if (chromeRequest == null || chromeTiming == null) return;
        long now = followClock.ElapsedMilliseconds;
        if (!force && now < chromeNextStatusAt) return;
        chromeNextStatusAt = now + 500;
        double speed = ReaderPanel.PlaybackSpeed(rate);
        bool estimated;
        int? remaining = RemainingPlaybackSeconds(out estimated);
        string state = activity == "Paused" ? "paused" : activity == SpeechAudio.Playing ? "reading" : "preparing";
        chromeBridge.Status(chromeRequest.Session, state, null, speed, remaining, estimated);
    }

    private void SeekChromeRead(string session, int offset, bool preservePause = false)
    {
        var request = chromeRequest;
        if (closing || request == null || request.Session != session || !chromeBridge.IsActive(session) ||
            offset < 0 || offset >= request.Text.Length) return;
        int firstWord = offset;
        while (firstWord < request.Text.Length && !char.IsLetterOrDigit(request.Text[firstWord])) firstWord++;
        if (firstWord == request.Text.Length) return;
        double seconds;
        if ((chromeWordTimes.TryGetValue(offset, out seconds) || chromeWordTimes.TryGetValue(firstWord, out seconds)) &&
            playback.SeekBuffered(seconds, preservePause))
        {
            PublishChromeCue(-1, -1, -1, -1);
            return;
        }
        BeginChromeRead(request, offset, "chrome-seek", preservePause && playback.IsPaused);
    }

    private void RefreshChromeHighlight()
    {
        if (followMode != FollowMode.Page || followAlong == null || activity != SpeechAudio.Playing)
        {
            PublishChromeCue(-1, -1, -1, -1);
            return;
        }
        double seconds;
        int section = playback.ReadPlayheadSection(out seconds);
        var cue = section < 0 ? default(WordCue) : followAlong.GetWordCue(seconds);
        int start, end, sentenceStart, sentenceEnd;
        if (!chromeWords.Locate(section, cue, out start, out end, out sentenceStart, out sentenceEnd))
        {
            bool shortGap = cue.Context == null && section == chromeLastSection &&
                followClock.ElapsedMilliseconds - chromeLastWordAt <= 350;
            PublishChromeCue(-1, -1, shortGap ? chromeSentenceStart : -1, shortGap ? chromeSentenceEnd : -1);
            return;
        }
        start += chromeBaseOffset;
        if (!chromeWordTimes.ContainsKey(start)) chromeWordTimes.Add(start, cue.StartSeconds);
        chromeTiming.Observe(start, cue.StartSeconds);
        chromeLastSection = section;
        chromeLastWordAt = followClock.ElapsedMilliseconds;
        PublishChromeCue(start, end + chromeBaseOffset, sentenceStart + chromeBaseOffset, sentenceEnd + chromeBaseOffset);
    }

    private void PublishChromeCue(int start, int end, int sentenceStart, int sentenceEnd)
    {
        if (start == chromeWordStart && end == chromeWordEnd && sentenceStart == chromeSentenceStart &&
            sentenceEnd == chromeSentenceEnd) return;
        chromeWordStart = start;
        chromeWordEnd = end;
        chromeSentenceStart = sentenceStart;
        chromeSentenceEnd = sentenceEnd;
        chromeBridge.Cue(chromeRequest.Session, start, end, sentenceStart, sentenceEnd);
    }

    private void EndChromeRead(bool completed = false)
    {
        if (chromeRequest != null) chromeBridge.Finish(chromeRequest.Session, completed);
        chromeRequest = null;
        chromeWords = null;
        chromeTiming = null;
        chromeNextStatusAt = 0;
        chromeSections = null;
        chromeWordTimes.Clear();
        chromeLastSection = -1;
        chromeWordStart = chromeWordEnd = chromeSentenceStart = chromeSentenceEnd = -1;
    }
}

// PCM duration and the device's playhead are authoritative once the stream is complete.
// Until then, use the source words (including those before a sentence jump) to estimate time.
internal sealed class ChromePlaybackTiming
{
    private readonly int[] words;
    private int baseWord, lastObservedWord;
    private double secondsPerWord = 0.4;

    internal ChromePlaybackTiming(string text)
    {
        var starts = new List<int>();
        foreach (Match token in Regex.Matches(NarrationText.Mask(text), @"\S+"))
            if (NarrationText.HasWords(token.Value)) starts.Add(token.Index);
        words = starts.ToArray();
    }

    internal void StartAt(int offset)
    {
        int index = Array.BinarySearch(words, offset);
        baseWord = index >= 0 ? index : Math.Min(words.Length, ~index);
        lastObservedWord = baseWord;
    }

    internal void Observe(int offset, double sourceSeconds)
    {
        int index = Array.BinarySearch(words, offset);
        if (index < 0) index = ~index - 1;
        if (index < baseWord + 6 || index <= lastObservedWord || sourceSeconds <= 0) return;
        lastObservedWord = index;
        secondsPerWord = Math.Max(0.15, Math.Min(1.5, sourceSeconds / (index - baseWord)));
    }

    internal double Duration(double bufferedSeconds, bool complete)
    {
        return complete ? bufferedSeconds : Math.Max(bufferedSeconds, (words.Length - baseWord) * secondsPerWord);
    }

    internal int OffsetAt(double sourceSeconds)
    {
        if (words.Length == 0) return -1;
        int index = baseWord + (int)Math.Round(sourceSeconds / secondsPerWord);
        return words[Math.Max(0, Math.Min(words.Length - 1, index))];
    }
}
