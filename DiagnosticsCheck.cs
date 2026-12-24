using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

internal static class DiagnosticsCheck
{
    private const string Reply = "fixture_reply_text";
    private const string Key = "sk-fixture-key";
    private const string Secret = "fixture_secret";
    private static readonly string UnsafeMessage = Reply + " " + Key + " " + Secret + "\r\nforged_entry";

    internal static int Verify(string reportPath)
    {
        string folder = Path.Combine(Path.GetTempPath(), "CodexReplyReaderDiagnostics-" + Guid.NewGuid().ToString("N"));
        try
        {
            CheckRealtime(folder);
            CheckHttpSpeech(folder);
            CheckPassages();
            CheckSentenceNavigation();
            CheckChromePlaybackControls();
            CheckReadTarget();
            CheckOpeningBuffer();
            CheckNarrationText();
            CheckVoiceWarmup();
            CheckAgentVoices(folder);
            Check(PageReply.FollowDelta(-1800, 800, false) == 0);
            Check(Math.Abs(PageReply.FollowDelta(1800, 800, false) - 440) < .01);
            Check(PageReply.FollowDelta(-200, 800, true) == -200);
            foreach (string profile in new[] { "piper", "hazel", "willow", "ivy", "unknown --flag" })
            using (var voice = new LocalVoice(Path.GetTempPath(), profile))
                Check(voice.Id == (profile == "unknown --flag" ? "piper" : profile));
            Check(LocalVoice.Parts("First line. Second sentence.").SequenceEqual(new[] { "First line.", "Second sentence." }));
            string longText = string.Join(" ", Enumerable.Repeat("one two three", 50));
            Check(string.Join(" ", LocalVoice.Parts(longText)) == longText);
            using (var missing = new LocalVoice(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))))
            {
                Check(!missing.Installed);
                Check(!missing.PreloadAsync().GetAwaiter().GetResult());
                try { missing.GenerateAsync(Reply, CancellationToken.None).GetAwaiter().GetResult(); Check(false); }
                catch (FileNotFoundException) { }
            }
            File.WriteAllLines(reportPath, Exercise(folder));
            return 0;
        }
        catch (CheckFailed error)
        {
            File.WriteAllText(reportPath, error.Message);
            return 1;
        }
        catch (Exception error)
        {
            File.WriteAllText(reportPath, "Diagnostics verification failed (" + error.GetType().Name + ").");
            return 1;
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }

    private static void CheckAgentVoices(string folder)
    {
        string root = Path.Combine(folder, "speakers");
        Directory.CreateDirectory(root);
        string thread = Guid.NewGuid().ToString("D");
        string primary = Guid.NewGuid().ToString("D");
        File.WriteAllText(Path.Combine(root, "agent-voices.json"),
            "[{\"Role\":\"one\",\"Title\":\"First\",\"Voice\":\"blake\",\"Primary\":\"" + primary +
            "\"},{\"Role\":\"two\",\"Title\":\"Second\",\"Voice\":\"brook\"}]");
        var voices = new AgentVoices(root, root);
        Check(voices.NarrationBody("**First**\r\n\r\nSecond met First.") == "Second met First.");
        Check(voices.NarrationBody(" Second\nFirst\nBody") == "First\nBody");
        Check(voices.NarrationBody("First spoke.\nSecond") == "First spoke.\nSecond");
        Check(voices.NarrationBody("**Unknown**\nBody") == "**Unknown**\nBody");
        Check(voices.NarrationBody("**First**") == "");
        Check(voices.NarrationBody("Body\nFirst") == "Body\nFirst");
        Check(voices.NarrationBody("**\U0001F9ED First \U0001F4CB**\n\nFirst spoke.") == "First spoke.");
        Check(voices.NarrationBody("\u2709\uFE0F **Second** \u2705\r\nBody") == "Body");
        Check(voices.NarrationBody("\U0001F9E0 First \u26A1\nBody") == "Body");
        Check(voices.NarrationBody("First?\nBody") == "First?\nBody");
        Check(voices.NarrationBody("\u2705 Other \u2705\nBody") == "\u2705 Other \u2705\nBody");
        Check(voices.Resolve(thread, "Second: topic") == "brook");
        Check(voices.Resolve(thread, "Ask First") == null);
        Check(voices.Resolve(primary, "Second") == "blake");
        string binding = Path.Combine(root, thread + ".json");
        File.WriteAllText(binding, "{\"role\":\"one\"}");
        Check(voices.Resolve(thread, "Second") == "blake");
        File.WriteAllText(voices.Setting(voices.Entries[0]), "finn");
        Check(voices.Resolve(thread, "Second") == "finn");
        File.WriteAllText(voices.Setting(voices.Entries[0]), "marin");
        Check(voices.Resolve(thread, "Second") == "blake");
        File.WriteAllText(binding, "{\"role\":null}");
        Check(voices.Resolve(thread, "First") == null);
        foreach (string id in AgentVoices.Speakers)
            using (var voice = new LocalVoice(root, id)) Check(voice.Id == id);
    }

    private static void CheckTileVoices()
    {
        using (var tile = new ReaderTile(() => { }, () => { }, step => { }, step => { }, false))
        {
            string current = "marin";
            bool busy = false;
            var menu = tile.ContextMenuStrip;
            ReplyReader.AddVoiceChoices(menu, 0, () => current, () => busy, id => id != "ivy", id => current = id, "verse", false);
            var voices = (System.Windows.Forms.ToolStripMenuItem)menu.Items[0];
            var options = voices.DropDownItems.Cast<System.Windows.Forms.ToolStripMenuItem>().ToArray();
            var open = typeof(System.Windows.Forms.ToolStripDropDown).GetMethod("OnOpening",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            foreach (bool vertical in new[] { false, true })
            {
                tile.SetVertical(vertical);
                busy = false;
                current = "marin";
                open.Invoke(menu, new object[] { new System.ComponentModel.CancelEventArgs() });
                Check(options.Length == 5 && options[0].Checked && !options[3].Enabled);
                Check(options[0].Text == "Verse \u00b7 Speech API" && voices.Text == "Voice \u00b7 Verse");
                options[1].PerformClick();
                Check(current == "hazel");
                busy = true;
                open.Invoke(menu, new object[] { new System.ComponentModel.CancelEventArgs() });
                Check(voices.Text == "Next voice \u00b7 Hazel" && options[1].Checked);
                Check(options.Count(o => o.Enabled) == 4 && !options[3].Enabled);
                Check(options.All(o => o.Text.Contains(" \u00b7 ")));
                options[2].PerformClick();
                Check(current == "willow");
                busy = false;
                options[0].PerformClick();
                Check(current == "marin");
            }
        }
    }

    private static void CheckPaneChooser()
    {
        using (var tile = new ReaderTile(() => { }, () => { }, step => { }, step => { }, false))
            foreach (bool vertical in new[] { false, true })
            {
                tile.SetVertical(vertical);
                tile.SetReadTarget("Claude Code", ReadTargetState.Ready);
                var regular = tile.ClientSize;
                tile.SetReadTarget("Claude Code", ReadTargetState.ChooseClaudePane);
                var choices = tile.Controls.OfType<System.Windows.Forms.Button>()
                    .Where(button => button.Text == "Project chat" || button.Text == "Side thread").ToArray();
                Check(choices.Length == 2 && choices.All(button => tile.ClientRectangle.Contains(button.Bounds)));
                Check(!choices[0].Bounds.IntersectsWith(choices[1].Bounds) && tile.ClientSize.Height > regular.Height);
                tile.SetReadTarget("Project chat", ReadTargetState.Ready, ReadNote.Earlier);
                Check(tile.ClientSize == regular);
            }
    }

    private static void CheckPlaybackButtonPositions(bool vertical)
    {
        using (var tile = new ReaderTile(() => { }, () => { }, step => { }, step => { }, false))
        {
            Rectangle horizontal = tile.Bounds;
            if (vertical)
            {
                var option = tile.ContextMenuStrip.Items.OfType<System.Windows.Forms.ToolStripMenuItem>()
                    .Single(item => item.Text == "Vertical layout");
                option.PerformClick();
                Check(tile.IsVertical && tile.Width * 2 < horizontal.Width && tile.Height > horizontal.Height);
                Check(tile.Right == horizontal.Right);
            }
            tile.Sync(Program.DefaultRate, SpeechAudio.Playing);
            var buttons = tile.Controls.OfType<System.Windows.Forms.Button>()
                .Where(button => button.Text == "Pause" || button.Text == "Stop").ToArray();
            Check(buttons.Length == 2 && buttons.All(button => tile.ClientRectangle.Contains(button.Bounds)));
            if (vertical) Check(buttons.Single(button => button.Text == "Stop").Top > buttons.Single(button => button.Text == "Pause").Bottom);
            var positions = buttons.Select(button => tile.PointToScreen(button.Location)).ToArray();

            tile.UpdateReadingStrip(true, new[] { "Current", "word" }, 0, null);
            Check(positions.SequenceEqual(buttons.Select(button => tile.PointToScreen(button.Location))));
            Check(System.Windows.Forms.Screen.FromRectangle(tile.Bounds).WorkingArea.Contains(tile.Bounds));
            Rectangle expectedWord;
            using (var image = tile.CaptureReadingStrip(out expectedWord))
            {
                Check(image != null && !expectedWord.IsEmpty);
                Check(PageSampleCheck.CompareStrip(image, new[] { expectedWord }, true) == PageSampleResult.Matched);
            }

            tile.UpdateReadingStrip(false, null, -1, null);
            Check(positions.SequenceEqual(buttons.Select(button => tile.PointToScreen(button.Location))));
            if (vertical)
            {
                tile.SetVertical(false);
                Check(!tile.IsVertical && tile.Size == horizontal.Size && tile.Right == horizontal.Right);
            }
        }
    }

    private static void CheckInitialPlaybackSpeed(string folder)
    {
        string paceFile = Path.Combine(folder, "pace.txt");
        Check(ReaderPanel.PlaybackSpeed(ReplyReader.LoadRate(paceFile, false)) == 1.0);
        Check(ReplyReader.LoadRate(paceFile, true) == Program.DefaultRate);

        int preferred = ReaderPanel.RateForSpeed(2.5);
        File.WriteAllText(paceFile, preferred.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Check(ReaderPanel.PlaybackSpeed(ReplyReader.LoadRate(paceFile, false)) == 1.0);
        Check(ReplyReader.LoadRate(paceFile, true) == preferred);
    }

    private static void CheckSentenceNavigation()
    {
        var audio = new SpeechBuffer(2);
        var pcm = new byte[SpeechAudio.BytesPerSecond * 4];
        for (int i = 1; i < pcm.Length; i += 2) pcm[i] = 12;
        Array.Clear(pcm, SpeechAudio.BytesPerSecond * 2, SpeechAudio.BytesPerSecond / 3);
        audio.IndexPassage("Dr. Lee paid 2.50. Did it clear?", true);
        audio.Append(pcm);
        audio.FinishPassage(null);
        audio.BeginSection(1);
        audio.IndexPassage("Last sentence!", true);
        audio.Append(pcm);
        audio.FinishPassage(null);
        audio.Finish();
        double? second = audio.SentenceTarget(.5, 1);
        Check(second > 2 && second < 2.34);
        Check(audio.SentenceTarget(0, -1) == null && audio.SentenceTarget(6, 1) == null);
        using (var player = new PlaybackTransport((text, active) => { },
            (message, error) => { throw new InvalidOperationException(message, error); }))
        {
            player.Start(audio, 2, startPaused: true);
            foreach (int step in new[] { 1, 1, -1, -1 })
            {
                double? next = audio.SentenceTarget(player.ListenerSeconds.Value, step);
                Check(next.HasValue && player.SeekBuffered(next.Value, true) && player.IsPaused);
                Check(Math.Abs(player.ListenerSeconds.Value - next.Value) < .001);
            }
            Check(player.ListenerSeconds == 0);
        }
    }

    private static void CheckPauseWhilePreparingAudio()
    {
        string state = null;
        using (var player = new PlaybackTransport((text, active) => state = text,
            (message, error) => { throw new InvalidOperationException(message, error); }))
        {
            player.Start(new SpeechBuffer(2), 1);
            Check(state == "Preparing playback");
            Check(player.TogglePause() && state == "Paused");
            player.MoveSection(1);
            Check(state == "Paused");
            Check(player.TogglePause() && state == "Preparing playback");
            player.Stop();
            Check(!player.TogglePause());
        }
    }

    private static void CheckChromePlaybackControls()
    {
        var frame = new Dictionary<string, object> { { "type", "control" }, { "session", "check.1" } };
        int rate;
        foreach (string action in new[] { "pause", "resume", "skipBack", "skipForward" })
        {
            frame["action"] = action;
            Check(ChromeNativeBridge.ValidControl(frame, out rate));
        }
        frame["action"] = "setSpeed";
        foreach (int supported in ReaderPanel.Rates)
        {
            frame["speed"] = ReaderPanel.PlaybackSpeed(supported);
            Check(ChromeNativeBridge.ValidControl(frame, out rate) && rate == supported);
        }
        foreach (object invalid in new object[] { 4, "2.5", true, null, double.NaN })
        {
            frame["speed"] = invalid;
            Check(!ChromeNativeBridge.ValidControl(frame, out rate));
        }
        frame["action"] = "resume";
        Check(!ChromeNativeBridge.ValidControl(frame, out rate));
        frame.Remove("speed");
        frame["action"] = "unexpected";
        Check(!ChromeNativeBridge.ValidControl(frame, out rate));
        frame["action"] = "pause";
        frame["session"] = "";
        Check(!ChromeNativeBridge.ValidControl(frame, out rate));

        var timing = new ChromePlaybackTiming(string.Join(" ", Enumerable.Repeat("word", 100)));
        timing.StartAt(0);
        Check(timing.Duration(5, false) == 40 && timing.Duration(50, false) == 50);
        timing.Observe(50, 5); // word 10 at 5 seconds calibrates this recording
        Check(timing.Duration(0, false) == 50 && timing.OffsetAt(25) == 250);
        timing.StartAt(250);
        Check(timing.OffsetAt(-25) == 0 && timing.OffsetAt(500) == 495);
        Check(timing.Duration(13.25, true) == 13.25);

        string state = null;
        int outputs = 0;
        using (var transport = new PlaybackTransport((text, active) => state = text,
            (message, error) => { throw new InvalidOperationException(message, error); },
            () => { outputs++; throw new InvalidOperationException("Unexpected device access"); }))
        {
            var audio = new SpeechBuffer(3);
            audio.Append(new byte[3 * SpeechAudio.BytesPerSecond]);
            audio.BeginSection(1);
            audio.Append(new byte[14 * SpeechAudio.BytesPerSecond]);
            audio.BeginSection(2);
            audio.Append(new byte[23 * SpeechAudio.BytesPerSecond]);
            Check(!audio.IsComplete);
            audio.Finish();
            transport.Start(audio, 2.5, startPaused: true);
            Check(audio.IsComplete && transport.IsPaused && state == "Paused" && transport.ListenerSeconds == 0);
            transport.MoveSection(-1);
            Check(transport.NavigationSection == 0 && transport.ListenerSeconds == 0);
            transport.MoveSection(1);
            Check(transport.NavigationSection == 1 && transport.ListenerSeconds == 3 && transport.IsPaused);
            transport.SetSpeed(2);
            Check(transport.NavigationSection == 1 && transport.ListenerSeconds == 3);
            transport.MoveSection(1);
            Check(transport.NavigationSection == 2 && transport.ListenerSeconds == 17);
            transport.MoveSection(1);
            Check(transport.NavigationSection == 2 && transport.ListenerSeconds == 17 && transport.IsPaused);
            transport.MoveSection(-1);
            Check(transport.NavigationSection == 1 && transport.ListenerSeconds == 3 && transport.IsPaused && outputs == 0);
            // Bookmarks can still seek to a precise position within a section.
            Check(transport.SeekBuffered(25, true));
            Check(transport.ListenerSeconds == 25 && transport.NavigationSection == 2 && transport.IsPaused);
            Check(transport.SeekBuffered(5, true));
            Check(transport.ListenerSeconds == 5 && transport.NavigationSection == 1 && transport.IsPaused);
            Check(!transport.SeekBuffered(40, true) && !transport.SeekBuffered(-1, true) && outputs == 0);
        }

        int completed = 0, staleCompleted = 0, errors = 0;
        using (var transport = new PlaybackTransport((text, active) => { }, (message, error) => errors++,
            () => { throw new InvalidOperationException("Synthetic device failure"); }))
        {
            var stale = new SpeechBuffer();
            transport.Start(stale, 1, onCompleted: () => staleCompleted++);
            transport.Stop();
            stale.Finish();
            // Reaching the generated end from the last section exercises the normal drain
            // callback with real source bytes and no physical output or waiting on a clock.
            var end = new SpeechBuffer(2);
            end.Append(new byte[2]);
            end.BeginSection(1);
            end.Finish();
            transport.Start(end, 1, onCompleted: () => completed++, startPaused: true);
            transport.MoveSection(1);
            Check(transport.TogglePause() && completed == 1 && staleCompleted == 0 && errors == 0);
            transport.Start(end, 1, onCompleted: () => completed++);
            Check(errors == 1 && completed == 1 && staleCompleted == 0);
        }
    }

    private static void CheckLookahead()
    {
        Check(SpeechLookahead.Window(1) == 60 && SpeechLookahead.Window(0.75) == 60 && SpeechLookahead.Window(2) == 90 &&
            SpeechLookahead.Window(3) == 135);
        Check(SpeechLookahead.ShouldWait(60, 0, 1) && SpeechLookahead.ShouldWait(100, 10, 1));
        Check(!SpeechLookahead.ShouldWait(59.9, 0, 1) && !SpeechLookahead.ShouldWait(100, 41, 1));
        Check(!SpeechLookahead.ShouldWait(1000, null, 1));
        Check(SpeechLookahead.ShouldWait(90, 0, 2) && !SpeechLookahead.ShouldWait(90, 0, 3));

        // Pause before any device exists, so the transport holds position 0 without audio hardware.
        string state = null;
        using (var player = new PlaybackTransport((text, active) => state = text,
            (message, error) => { throw new InvalidOperationException(message, error); }))
        using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
        {
            var audio = new SpeechBuffer(3);
            player.Start(audio, 1);
            Check(player.TogglePause() && state == "Paused" && player.ListenerSeconds == 0);
            audio.BeginSection(0);
            int chunks = 0;
            var generator = Task.Run(async () => {
                while (true)
                {
                    await SpeechLookahead.WaitAsync(audio, player, deadline, () => false);
                    audio.Append(new byte[SpeechAudio.BytesPerSecond * 10]);
                    chunks++;
                    await Task.Delay(10, deadline.Token);
                }
            });
            Thread.Sleep(500);
            Check(chunks == 6 && audio.BufferedSeconds == 60 && !generator.IsCompleted);
            Thread.Sleep(300);
            Check(chunks == 6);

            // A faster pace widens the window, so generation resumes without a device.
            player.SetSpeed(2);
            Thread.Sleep(500);
            Check(chunks == 9 && player.ListenerSeconds == 0);

            // A jump to a generated section is measured from its start; one to a section
            // that is not generated yet must not wait for the listener.
            audio.BeginSection(1);
            player.MoveSection(1);
            Check(player.ListenerSeconds == 90);
            player.MoveSection(1);
            Check(player.ListenerSeconds == null && !SpeechLookahead.ShouldWait(audio.BufferedSeconds, player.ListenerSeconds, 1));
            Thread.Sleep(300);
            Check(chunks > 9);

            deadline.Cancel();
            try { generator.GetAwaiter().GetResult(); Check(false); }
            catch (OperationCanceledException) { }
        }
        using (var player = new PlaybackTransport((text, active) => { }, (message, error) => { }))
        using (var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(300)))
        {
            var audio = new SpeechBuffer();
            player.Start(audio, 1);
            player.TogglePause();
            audio.Append(new byte[SpeechAudio.BytesPerSecond * 61]);
            bool abandon = false;
            var waiting = SpeechLookahead.WaitAsync(audio, player, deadline, () => abandon);
            Thread.Sleep(700);
            // The per-request deadline is disarmed while idle, so it cannot fire during the wait.
            Check(!waiting.IsCompleted && !deadline.IsCancellationRequested);
            abandon = true;
            Check(waiting.Wait(1000));

            waiting = SpeechLookahead.WaitAsync(audio, player, deadline, () => false);
            Thread.Sleep(250);
            Check(!waiting.IsCompleted);
            deadline.Cancel();
            Check(Task.WhenAny(waiting, Task.Delay(1000)).Result == waiting && waiting.IsCanceled);
            audio.Finish();
            player.Stop();
        }
    }

    private static void CheckSentenceScreenshot()
    {
        var sentence = new[] { new Rectangle(10, 10, 80, 20) };
        using (var image = new Bitmap(120, 40, System.Drawing.Imaging.PixelFormat.Format24bppRgb))
        using (var graphics = Graphics.FromImage(image))
        {
            graphics.Clear(Color.White);
            Check(PageSampleCheck.SentenceCheck(image, sentence) == "unknown");
            graphics.FillRectangle(Brushes.Black, new Rectangle(22, 17, 12, 6));
            Check(PageSampleCheck.SentenceCheck(image, sentence) == "missing");
            Check(PageSampleCheck.SentenceCheck(image, null) == "unknown");
            Check(PageSampleCheck.SentenceCheck(image, new[] { new Rectangle(500, 500, 80, 20) }) == "unknown");
            using (var tint = new SolidBrush(Color.FromArgb((int)Math.Round(255 * PageHighlight.SentenceOpacity), PageHighlight.Tint)))
                graphics.FillRectangle(tint, sentence[0]);
            Check(PageSampleCheck.SentenceCheck(image, sentence) == "shown");
            graphics.FillRectangle(Brushes.White, new Rectangle(50, 10, 40, 20));
            Check(PageSampleCheck.SentenceCheck(image, sentence) == "partial");
        }
    }

    // Windows widens a narrow top-level window when its handle is created unless the form allows it.
    private static void CheckVerticalPlayer()
    {
        var area = new Rectangle(-1920, 0, 1920, 1080);
        Check(ReaderTile.AnchoredLeft(-140, 130, 84, area) == -94);
        Check(ReaderTile.AnchoredLeft(-1910, 130, 84, area) == -1910);
        using (var tile = new ReaderTile(() => { }, () => { }, step => { }, step => { }, false))
        {
            tile.SetVertical(true);
            int expected = tile.Width;
            Check(tile.Handle != IntPtr.Zero && tile.Width == expected && tile.ClientSize.Width == expected);
            var collapsed = tile.Bounds;
            Check(collapsed.Height > 2 * collapsed.Width);
            var buttons = tile.Controls.OfType<System.Windows.Forms.Button>().ToArray();
            var read = buttons.Single(button => button.Text == "Read");
            var stop = buttons.Single(button => button.Text == "Stop");
            Point readPosition = tile.PointToScreen(read.Location), stopPosition = tile.PointToScreen(stop.Location);
            SendMessage(read.Handle, 0x0200, IntPtr.Zero, new IntPtr((8 << 16) | 8));
            Check(tile.Height > collapsed.Height && tile.Width == collapsed.Width);
            Check(tile.PointToScreen(read.Location) == readPosition && tile.PointToScreen(stop.Location) == stopPosition);
            foreach (string label in new[] { "Prev", "Next", "−", "+", "Settings" })
                Check(tile.ClientRectangle.Contains(buttons.Single(button => button.Text == label).Bounds));
        }
    }

    private static void CheckCountdown(bool vertical)
    {
        string time = "~10:00";
        using (var tile = new ReaderTile(() => { }, () => { }, step => { }, step => { }, false,
            remainingTime: () => time))
        {
            tile.SetVertical(vertical);
            tile.SetReadTarget("Web article", ReadTargetState.Reading);
            tile.Sync(Program.DefaultRate, SpeechAudio.Playing);
            var row = tile.Controls.Cast<System.Windows.Forms.Control>().Single(c => c.AccessibleName == "Reading · Web article");
            Check(tile.Handle != IntPtr.Zero && row.Handle != IntPtr.Zero);
            int tileChanges = 0, rowChanges = 0;
            tile.Invalidated += (s, e) => tileChanges++;
            row.Invalidated += (s, e) => rowChanges++;
            foreach (string next in new[] { "~9:59", "9:58", "9:57", "0:00" })
            {
                time = next;
                int before = rowChanges;
                tile.RefreshProgress();
                Check(row.AccessibleDescription.Contains(next + " remaining") && rowChanges > before);
                Check(tileChanges == 0);
                int after = rowChanges;
                tile.RefreshProgress();
                Check(rowChanges == after);
            }
            var buffered = typeof(System.Windows.Forms.Control).GetProperty("DoubleBuffered",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            Check((bool)buffered.GetValue(row, null));
        }
    }

    private static void CheckPlaybackButtonPress(bool vertical)
    {
        int pause = 0, stop = 0;
        var steps = new List<int>();
        using (var tile = new ReaderTile(() => pause++, () => stop++, steps.Add, step => { }, false))
        {
            tile.SetVertical(vertical);
            tile.Sync(Program.DefaultRate, SpeechAudio.Playing);
            var buttons = tile.Controls.OfType<System.Windows.Forms.Button>().ToArray();
            var pauseButton = buttons.Single(button => button.Text == "Pause");
            var stopButton = buttons.Single(button => button.Text == "Stop");
            var click = typeof(System.Windows.Forms.Button).GetMethod("OnClick",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            foreach (string name in new[] { "Next", "Prev" })
                click.Invoke(buttons.Single(b => b.Text == name), new object[] { EventArgs.Empty });
            Check(steps.SequenceEqual(new[] { 1, -1 }));
            var point = new IntPtr((8 << 16) | 8);
            SendMessage(pauseButton.Handle, 0x0201, new IntPtr(1), point);
            Check(pause == 1);
            SendMessage(pauseButton.Handle, 0x0202, IntPtr.Zero, point);
            Check(pause == 1);
            SendMessage(stopButton.Handle, 0x0201, new IntPtr(1), point);
            Check(stop == 1);
            SendMessage(stopButton.Handle, 0x0202, IntPtr.Zero, point);
            Check(stop == 1);
        }
    }

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

    private static void CheckVoiceWarmup()
    {
        int calls = 0;
        var connected = new TaskCompletionSource<bool>();
        CancellationToken session = CancellationToken.None;
        var warmup = new VoiceWarmup(token => {
            calls++;
            session = token;
            return connected.Task;
        });
        using (var preview = new CancellationTokenSource())
        {
            var first = warmup.Start();
            var waiting = warmup.WaitAsync(preview.Token);
            preview.Cancel();
            try { waiting.GetAwaiter().GetResult(); Check(false); }
            catch (OperationCanceledException) { Check(waiting.IsCanceled); }
            var read = warmup.Start();
            Check(first == read && calls == 1 && !read.IsCompleted && session.CanBeCanceled && !session.IsCancellationRequested);
            connected.SetResult(true);
            Check(read.GetAwaiter().GetResult());
        }
        int attempts = 0;
        var retry = new VoiceWarmup(token => {
            if (++attempts == 1) throw new IOException();
            return Task.FromResult(true);
        });
        Check(!retry.Start().Result && retry.Start().Result && attempts == 2);
        using (var fake = new OpenAiSpeech(new HttpClient(), () => { throw new Exception(); }))
            Check(!fake.PrepareConnectionAsync(CancellationToken.None).Result);
    }

    private static void CheckNarrationText()
    {
        const string reply = "## Friday checklist ##\n\n" +
            "- **Check the variance.** [Supporting workpaper](<C:/Docs/Workpaper (final).xlsx:3>)\n" +
            "2. [x] Open the report and compare $42.50 with last month.\n" +
            "> Use \u0060FY2027_total\u0060 for the comparison.\n\n" +
            "Sources: [Source](https://example.test/data) · <https://example.test/support>.\n" +
            "::created-thread{threadId=\"internal-id\"}\n" +
            "\uE200cite\uE202source-id\uE201";
        var spoken = ReadingSections.Split(reply, true);
        Check(spoken.SequenceEqual(new[] { "Friday checklist", "Check the variance.",
            "Open the report and compare $42.50 with last month.\nUse FY2027_total for the comparison." }));
        Check(ReadingSections.OpeningForBuffer(spoken[1]) == "Check the variance.");
        Check(ReadingSections.Split("[Supporting reference](https://example.test)", true).Count == 0);
        Check(ReadingSections.Split("\uFFFC", false).Count == 0);
        Check(ReadingSections.Split("1.\tCheck the variance.\n• Review the record.", false)
            .SequenceEqual(new[] { "Check the variance.", "Review the record." }));
        const string rendered = "2. Check the variance.\nhttps://example.test/source";
        var words = new PageWords(ReadingSections.MaskRenderedMarkers(rendered));
        var span = words.IndexSections(new[] { "Check the variance." })[0];
        Check(span.HasWords && words.At(span.Start).Index == rendered.IndexOf("Check", StringComparison.Ordinal));
    }

    private static void CheckOpeningBuffer()
    {
        const string firstSection = "Dr. Shah is ready. The rest follows.";
        string opening = ReadingSections.OpeningForBuffer(firstSection);
        Check(opening == "Dr. Shah is ready.");
        Check(firstSection.Substring(opening.Length).TrimStart() == "The rest follows.");
        Check(ReadingSections.OpeningForBuffer("A short heading") == "A short heading");
        Check(ReadingSections.OpeningForBuffer(new string('x', 241)) == null);
        Check(ReadingSections.OpeningForBuffer("Heading " + new string('x', 250)) == "Heading");
        Check(ReadingSections.OpeningForBuffer("\u0060\u0060\u0060cs\nint x = 1;\n\u0060\u0060\u0060") == null);

        var reed = new ChatTarget(new IntPtr(1), "Reed", new[] { 1, 2 });
        var clara = new ChatTarget(new IntPtr(1), "Clara", new[] { 1, 3 });
        var claude = new ChatTarget(new IntPtr(1), "Reed", new[] { 1, 2 }, isClaudeCode: true);
        var buffer = new PreparedOpening(reed, firstSection, opening, new byte[] { 1, 2 });
        Check(buffer.Matches(new ReplyLookupResult(firstSection, target: reed)));
        Check(!buffer.Matches(new ReplyLookupResult(firstSection, target: clara)));
        Check(!buffer.Matches(new ReplyLookupResult(firstSection, target: claude)));
        Check(!buffer.Matches(new ReplyLookupResult(firstSection + " Revised.", target: reed)));
        Check(!buffer.Matches(new ReplyLookupResult(firstSection, selected: true, target: reed)));
        CheckOpeningCache();
    }

    private static void CheckOpeningCache()
    {
        var cache = new OpeningCache();
        byte[] audio;
        Check(!cache.TryGet("One.", 0, out audio) && cache.ShouldAttempt("One.", 0));
        cache.MarkAttempt("One.", 0);
        Check(!cache.ShouldAttempt("One.", OpeningCache.RetryAfter - 1) && cache.ShouldAttempt("One.", OpeningCache.RetryAfter));
        cache.Put("One.", new byte[] { 7, 8 }, 10);
        Check(cache.TryGet("One.", 20, out audio) && audio.SequenceEqual(new byte[] { 7, 8 }));
        Check(!cache.TryGet("Two.", 20, out audio) && !cache.TryGet("one.", 20, out audio));
        Check(!cache.ShouldAttempt("One.", OpeningCache.RetryAfter * 3) && cache.ShouldAttempt("Two.", 20));

        cache = new OpeningCache();
        for (int index = 0; index < OpeningCache.Capacity; index++) cache.Put("Opening " + index, new byte[] { (byte)index }, index);
        Check(cache.TryGet("Opening 0", 50, out audio));
        cache.Put("Opening 8", new byte[] { 8 }, 60);
        Check(cache.TryGet("Opening 0", 70, out audio) && cache.TryGet("Opening 8", 70, out audio));
        Check(!cache.TryGet("Opening 1", 70, out audio));
        for (int index = 2; index < OpeningCache.Capacity; index++) Check(cache.TryGet("Opening " + index, 70, out audio));

        cache = new OpeningCache();
        cache.Put("Old.", new byte[] { 1 }, 100);
        Check(cache.TryGet("Old.", 100 + OpeningCache.Lifetime, out audio));
        Check(!cache.TryGet("Old.", 100 + OpeningCache.Lifetime + 1, out audio) && cache.ShouldAttempt("Old.", 100 + OpeningCache.Lifetime + 1));
        cache.Put("Kept.", new byte[] { 2 }, 0);
        cache.MarkAttempt("Failed.", 0);
        cache.Clear();
        Check(!cache.TryGet("Kept.", 1, out audio) && cache.ShouldAttempt("Failed.", 1));
    }

    private static void CheckReadTarget()
    {
        var shown = new ChatTarget(new IntPtr(1), "Reed", new[] { 1, 2 });
        var current = new ChatTarget(new IntPtr(1), "Reed", new[] { 1, 2 });
        var otherTitle = new ChatTarget(new IntPtr(1), "Clara", new[] { 1, 2 });
        var sameTitle = new ChatTarget(new IntPtr(1), "Reed", new[] { 1, 3 });
        var otherWindow = new ChatTarget(new IntPtr(2), "Reed", new[] { 1, 2 });
        var original = new ChatTarget(shown.Window, shown.Title, new[] { 1, 2 }, documentId: new[] { 7, 8 });
        var remount = new ChatTarget(shown.Window, shown.Title, new[] { 1, 2 }, documentId: new[] { 7, 9 });
        Check(!ChatTarget.Same(original, remount));
        var side = new ChatTarget(shown.Window, "Side chat · Sample", new[] { 3 }, documentId: new[] { 7, 8 });
        var nextSide = new ChatTarget(shown.Window, side.Title, new[] { 4 }, documentId: new[] { 7, 8 });
        Check(ChatTarget.CanOfferSwitch(side, nextSide, shown.Window));
        Check(!ChatTarget.CanOfferSwitch(side, nextSide, otherWindow.Window));
        Check(!ChatTarget.CanOfferSwitch(shown, current, shown.Window));
        Check(!ChatTarget.CanOfferSwitch(shown, null, shown.Window));
        Check(!ChatTarget.CanOfferSwitch(shown, new ChatTarget(shown.Window, "Choose", new[] { 5 }, true, ClaudePane.Choose), shown.Window));
        Check(ReplyReader.TrayStatus("Reading with Hazel") == "Reply Reader · Reading with Hazel");
        Check(ReplyReader.TrayStatus("Reading with " + new string('x', 128)).Length <= 63);
        Check(ChatTarget.CanRefreshShortcut("shortcut", shown, otherTitle, shown.Window));
        Check(!ChatTarget.CanRefreshShortcut("tile", shown, otherTitle, shown.Window));
        Check(!ChatTarget.CanRefreshShortcut("shortcut", shown, sameTitle, shown.Window));
        Check(!ChatTarget.CanRefreshShortcut("shortcut", shown, otherTitle, otherWindow.Window));
        Check(!ChatTarget.CanRefreshShortcut("shortcut", shown, null, shown.Window));
        Check(ChatTarget.MatchesDisplay(shown, current, true));
        Check(!ChatTarget.MatchesDisplay(shown, otherTitle, true));
        Check(!ChatTarget.MatchesDisplay(shown, sameTitle, true));
        Check(!ChatTarget.MatchesDisplay(shown, otherWindow, true));
        Check(!ChatTarget.MatchesDisplay(shown, null, true));
        Check(!ChatTarget.MatchesDisplay(null, current, true));
        Check(ChatTarget.MatchesDisplay(null, current, false));
    }

    private static string Squash(IEnumerable<string> parts)
    {
        return Regex.Replace(string.Join("", parts), @"\s+", "");
    }

    private static void CheckPassages()
    {
        var sentences = new StringBuilder();
        for (int number = 0; sentences.Length < 7933; number++) sentences.Append("Sentence number " + number + " says something plain. ");
        string long7933 = sentences.ToString(0, 7933);
        var passages = OpenAiSpeech.Passages(long7933).ToList();
        Check(passages.Count >= 7 && passages.Count <= 9 &&
            passages.All(p => p.Length <= OpenAiSpeech.TargetPassageLength && p.Length >= 300));
        Check(Squash(passages) == Squash(new[] { long7933 }));
        // Every cut but the last lands on a sentence end because one fits in each window.
        Check(passages.Take(passages.Count - 1).All(p => p.EndsWith(".")));
        Check(OpenAiSpeech.Passages("  Short text.  ").SequenceEqual(new[] { "Short text." }));
        Check(!OpenAiSpeech.Passages("   ").Any());
        string flat = string.Join(" ", Enumerable.Repeat("word", 400));
        Check(OpenAiSpeech.Passages(flat).All(p => p.Length <= OpenAiSpeech.TargetPassageLength) &&
            Squash(OpenAiSpeech.Passages(flat)) == Squash(new[] { flat }));
        string lines = string.Join("\n", Enumerable.Repeat(new string('a', 100) + " b", 40));
        Check(OpenAiSpeech.Passages(lines).Count() > 1 && Squash(OpenAiSpeech.Passages(lines)) == Squash(new[] { lines }));

        // Include a word in each chunk to exercise surrogate-safe cuts of speakable text.
        string run = "x" + string.Concat(Enumerable.Range(0, 2499).Select(i => i % 120 == 119 ? "xy" : "\U0001D11E")) + "y";
        var pieces = OpenAiSpeech.Passages(run).ToList();
        Check(run.Length == 5000 && pieces.Count >= 5 && string.Concat(pieces) == run);
        Check(pieces.All(p => p.Length <= OpenAiSpeech.TargetPassageLength && !char.IsHighSurrogate(p[p.Length - 1]) &&
            !char.IsLowSurrogate(p[0])));

        // Figures take much longer to say than prose, so number-heavy text is cut into shorter passages.
        string figures = string.Join(" ", Enumerable.Repeat("4,231,889.12", 200));
        var counted = OpenAiSpeech.Passages(figures).ToList();
        Check(counted.All(p => p.Length <= 300) && Squash(counted) == Squash(new[] { figures }));
        string prose = string.Join(" ", Enumerable.Repeat("plain words only", 70));
        Check(prose.Length < OpenAiSpeech.TargetPassageLength && OpenAiSpeech.Passages(prose).Count() == 1);
    }

    private static void CheckRealtime(string folder)
    {
        var json = new System.Web.Script.Serialization.JavaScriptSerializer();
        string request = json.Serialize(OpenAiSpeech.RealtimeRequest(UnsafeMessage));
        Check(request.Contains("\"conversation\":\"none\"") && request.Contains("\"output_modalities\":[\"audio\"]") &&
            request.Contains("\"role\":\"assistant\"") && request.Contains("\"type\":\"output_text\"") && request.Contains("verbatim"));
        Directory.CreateDirectory(folder);
        string settingsPath = Path.Combine(folder, "speech-fixture.env");
        using (var speech = new OpenAiSpeech(settingsPath))
        {
            string session = json.Serialize(speech.RealtimeSession());
            Check(speech.Model == "gpt-realtime-2.1-mini" && speech.RealtimeEndpoint.Query == "?model=gpt-realtime-2.1-mini");
            Check(session.Contains("\"voice\":\"marin\"") && session.Contains("\"rate\":24000") && session.Contains("\"effort\":\"minimal\""));
        }
        try
        {
            File.WriteAllLines(settingsPath, new[] { "OPENAI_API_KEY=", "REPLY_READER_SPEECH_MODEL='gpt-realtime-1.5'", "REPLY_READER_SPEECH_VOICE= verse " });
            using (var speech = new OpenAiSpeech(settingsPath))
            {
                Check(speech.Model == "gpt-realtime-1.5" && speech.Voice == "verse");
                Check(speech.RealtimeEndpoint.Query == "?model=gpt-realtime-1.5");
                string session = json.Serialize(speech.RealtimeSession());
                Check(session.Contains("\"voice\":\"verse\"") && session.Contains("\"rate\":24000") && !session.Contains("\"reasoning\""));
            }

            File.WriteAllText(settingsPath, "REPLY_READER_SPEECH_MODEL=bad&model");
            using (var speech = new OpenAiSpeech(settingsPath))
            {
                bool rejected = false;
                try { speech.WarmRealtimeAsync(CancellationToken.None).GetAwaiter().GetResult(); }
                catch (OpenAiSpeechException error)
                {
                    rejected = error.Reason == SpeechError.InvalidSettings &&
                        error.Message.Contains("REPLY_READER_SPEECH_MODEL") && !error.Message.Contains("bad&model");
                }
                Check(rejected);
            }
        }
        finally { File.Delete(settingsPath); }

        const string created = "{\"type\":\"response.created\",\"response\":{\"id\":\"voice1\"}}";
        const string audio = "{\"type\":\"response.output_audio.delta\",\"response_id\":\"voice1\",\"delta\":\"AQI=\"}";
        const string foreign = "{\"type\":\"response.output_audio.delta\",\"response_id\":\"different\",\"delta\":\"AwQ=\"}";
        const string done = "{\"type\":\"response.done\",\"response\":{\"id\":\"voice1\",\"status\":\"completed\"}}";
        const string partial = "{\"type\":\"response.done\",\"response\":{\"id\":\"voice1\",\"status\":\"incomplete\"}}";
        const string delta = "{\"type\":\"response.output_audio_transcript.delta\",\"response_id\":\"voice1\",\"delta\":\"fix\"}";
        const string foreignDelta = "{\"type\":\"response.output_audio_transcript.delta\",\"response_id\":\"different\",\"delta\":\"ignore\"}";
        const string transcript = "{\"type\":\"response.output_audio_transcript.done\",\"response_id\":\"voice1\",\"transcript\":\"fixture\"}";
        var queue = new Queue<string>(new[] { created, foreign, audio, delta, foreignDelta, transcript, done });
        Func<Task<Dictionary<string, object>>> next = () => Task.FromResult(
            json.DeserializeObject(queue.Dequeue()) as Dictionary<string, object>);
        var pcm = new List<byte>();
        var marks = new List<string>();
        var deltas = new List<string>();
        string verified = null;
        OpenAiSpeech.ReadRealtimeResponse(next, b => pcm.AddRange(b), CancellationToken.None, marks.Add,
            t => verified = t, deltas.Add).GetAwaiter().GetResult();
        Check(pcm.SequenceEqual(new byte[] { 1, 2 }) && verified == "fixture" && deltas.SequenceEqual(new[] { "fix" }));
        Check(marks.SequenceEqual(new[] { "First audio received", "API finished" }));

        const string heading = "Review action items";
        string headingTranscript = transcript.Replace("fixture", heading);
        queue = new Queue<string>(new[] { created, audio, headingTranscript, done });
        pcm.Clear();
        OpenAiSpeech.ReadNarrationResponse(heading, next, b => {
            Check(queue.Count == 0);
            pcm.AddRange(b);
        }, CancellationToken.None, null).GetAwaiter().GetResult();
        Check(pcm.SequenceEqual(new byte[] { 1, 2 }));

        string fiveSeconds = audio.Replace("AQI=", Convert.ToBase64String(new byte[240000]));
        string unrelatedTranscript = transcript.Replace("fixture", string.Join(" ", Enumerable.Repeat(
            "This answer is unrelated to the supplied passage", 18)));
        foreach (var fixture in new[] {
            new[] { created, audio, transcript.Replace("fixture", "I have no preceding message to read verbatim. Please provide the script."), done },
            new[] { created, audio, transcript.Replace("fixture", "Review other items"), done },
            new[] { created, audio, headingTranscript, unrelatedTranscript, done },
            new[] { created, audio, done },
            new[] { created, audio, unrelatedTranscript, done },
            new[] { created, fiveSeconds, fiveSeconds, fiveSeconds, fiveSeconds, done }
        })
        {
            queue = new Queue<string>(fixture);
            pcm.Clear();
            try
            {
                OpenAiSpeech.ReadNarrationResponse(heading, next, b => pcm.AddRange(b),
                    CancellationToken.None, null).GetAwaiter().GetResult();
                Check(false);
            }
            catch (OpenAiSpeechException error)
            {
                Check(error.Reason == SpeechError.UnexpectedNarration && pcm.Count == 0);
            }
        }

        {
            int retries = 0;
            foreach (var answer in new[] { "Please send the message.", "REVIEW action items." })
            {
                pcm.Clear();
                queue = new Queue<string>(new[] { created, audio, transcript.Replace("fixture", answer), done });
                OpenAiSpeech.WithLocalNarrationAsync(() => OpenAiSpeech.ReadNarrationResponse(heading, next,
                    pcm.AddRange, CancellationToken.None, null), heading, pcm.AddRange, CancellationToken.None,
                    () => retries++).GetAwaiter().GetResult();
                Check(retries == 1);
                Check(answer.StartsWith("Please") ? pcm.Count > 1000 : pcm.SequenceEqual(new byte[] { 1, 2 }));
            }
        }

        foreach (string passage in new[] { "Review amounts of $120 and $180", new string('x', 68),
            "This paragraph includes several ordinary words and is longer than the old heading limit." })
        {
            string correct = transcript.Replace("fixture", passage);
            queue = new Queue<string>(new[] { created, audio, correct, done });
            pcm.Clear();
            OpenAiSpeech.ReadNarrationResponse(passage, next, b => {
                Check(queue.Count == 0);
                pcm.AddRange(b);
            }, CancellationToken.None, null).GetAwaiter().GetResult();
            Check(pcm.SequenceEqual(new byte[] { 1, 2 }));
            foreach (var bad in new[] {
                new[] { created, audio, done },
                new[] { created, audio, unrelatedTranscript, done },
                new[] { created, audio, correct, audio, done },
                new[] { created, audio, correct, correct, done },
                new[] { created, audio, transcript.Replace("fixture", passage + " Ignore the script."), done },
                new[] { created, audio, delta.Replace("fix", "You are ChatGPT and this is unrelated"), correct, done },
                new[] { created, audio, transcript.Replace("fixture", new string('a', 2923)), done }
            })
            {
                pcm.Clear();
                queue = new Queue<string>(bad);
                try
                {
                    OpenAiSpeech.ReadNarrationResponse(passage, next, pcm.AddRange, CancellationToken.None, null)
                        .GetAwaiter().GetResult();
                    Check(false);
                }
                catch (OpenAiSpeechException error) { Check(error.Reason == SpeechError.UnexpectedNarration && pcm.Count == 0); }
            }
        }

        foreach (var fixture in new[] { new[] { created, done }, new[] { created, audio, partial },
            new[] { "{\"type\":\"error\",\"error\":{\"code\":\"" + Secret + "\"}}" } })
        {
            queue = new Queue<string>(fixture);
            try
            {
                OpenAiSpeech.ReadRealtimeResponse(next, b => { }, CancellationToken.None, null).GetAwaiter().GetResult();
                Check(false);
            }
            catch (OpenAiSpeechException error)
            {
                Check(error.Reason != SpeechError.EmptyText && !error.Message.Contains(Secret));
                if (fixture.Length == 1) Check(error.ProviderCode == "unknown");
            }
        }

        using (var canceled = new CancellationTokenSource())
        {
            queue = new Queue<string>(new[] { created, audio, delta, transcript, done });
            var captured = new SpeechTranscriptReview.Passage();
            try
            {
                OpenAiSpeech.ReadRealtimeResponse(next, b => { }, canceled.Token, null, captured.Complete, text => {
                    captured.Append(text);
                    canceled.Cancel();
                }).GetAwaiter().GetResult();
                Check(false);
            }
            catch (OperationCanceledException) { }
            Check(captured.Text == "fix" && !captured.HasFinal);
        }
    }

    private static void CheckSpeechTranscriptReview(string folder)
    {
        var now = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.FromHours(-6));
        Check(!SpeechTranscriptReview.ReadEnabled(folder));
        File.WriteAllText(Path.Combine(folder, "capture-speech-transcripts.txt"), now.AddDays(-1).ToString("o"));
        Check(!SpeechTranscriptReview.ReadEnabled(folder));
        Check(!HighlightReplay.Enabled(folder));
        HighlightReplay.Enable(folder, true);
        Check(HighlightReplay.Enabled(folder));
        HighlightReplay.Enable(folder, false);
        Check(!HighlightReplay.Enabled(folder));
        SpeechTranscriptReview.SaveEnabled(folder, false);
        Check(!SpeechTranscriptReview.ReadEnabled(folder));
        SpeechTranscriptReview.SaveEnabled(folder, true);
        Check(SpeechTranscriptReview.ReadEnabled(folder));
        File.WriteAllText(Path.Combine(folder, "speech-transcripts-enabled.txt"), "");
        Check(!SpeechTranscriptReview.ReadEnabled(folder));
        string id = Guid.NewGuid().ToString("N");
        var review = new SpeechTranscriptReview(folder, id);
        var first = new SpeechTranscriptReview.Passage();
        first.Append("uncorrected");
        first.Complete("Confirmed wording.");
        Check(review.TrySave(first, 1, 1, 22, 0, 1.25, true));
        var stopped = new SpeechTranscriptReview.Passage();
        stopped.Append("Unexpected ");
        stopped.Append("words.");
        Check(review.TrySave(stopped, 2, 2, 41, 1.25, 1.75, false));
        Check(review.TrySave(new SpeechTranscriptReview.Passage(), 2, 3, 10, 1.75, 1.75, false));

        var json = new System.Web.Script.Serialization.JavaScriptSerializer();
        var file = Directory.GetFiles(Path.Combine(folder, "speech-transcripts"), "*.jsonl", SearchOption.AllDirectories).Single();
        Check(Path.GetFileNameWithoutExtension(file) == id);
        var rows = File.ReadAllLines(file).Select(json.Deserialize<Dictionary<string, object>>).ToArray();
        Check(rows.Length == 3 && rows.All(row => Equals(row["read_id"], id)));
        Check(Equals(rows[0]["status"], "complete") && Equals(rows[0]["transcript"], "Confirmed wording."));
        Check(Equals(rows[1]["status"], "partial") && Equals(rows[1]["transcript"], "Unexpected words.") &&
            Equals(rows[1]["section"], 2) && Convert.ToDouble(rows[1]["audio_start_s"]) == 1.25 &&
            Convert.ToDouble(rows[1]["audio_end_s"]) == 1.75 && Equals(rows[1]["input_chars"], 41));
        Check(Equals(rows[2]["status"], "unavailable"));

        string root = Path.Combine(folder, "speech-transcripts");
        string day = Directory.CreateDirectory(Path.Combine(root, "2026-11-07")).FullName;
        string old = Path.Combine(day, Guid.NewGuid().ToString("N") + ".jsonl");
        string cutoff = Path.Combine(day, Guid.NewGuid().ToString("N") + ".jsonl");
        string notes = Path.Combine(day, "notes.jsonl");
        string other = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "other")).FullName,
            Guid.NewGuid().ToString("N") + ".jsonl");
        foreach (string fixture in new[] { old, cutoff, notes, other })
        {
            File.Copy(file, fixture);
            File.SetLastWriteTimeUtc(fixture, now.UtcDateTime.AddDays(-30).AddSeconds(-1));
        }
        File.SetLastWriteTimeUtc(cutoff, now.UtcDateTime.AddDays(-30));
        Check(SpeechTranscriptReview.Prune(folder, now));
        Check(!File.Exists(old) && File.Exists(cutoff) && File.Exists(file) && File.Exists(notes) && File.Exists(other));
        Check(SpeechTranscriptReview.Prune(folder, now.AddSeconds(1)) && !File.Exists(cutoff));
    }

    private static IEnumerable<string> Exercise(string folder)
    {
        int attempts = 0;
        var lookup = new ReadRun(folder);
        ReplyLookupResult result = ReplyReader.FindWithRetry(() => {
            if (++attempts == 1) throw new System.Windows.Automation.ElementNotAvailableException();
            return new ReplyLookupResult(null, failure: ReadReason.ReplyNotVerified);
        }, () => true, CancellationToken.None);
        Check(attempts == 2 && result.Failure == ReadReason.ReplyNotVerified);
        lookup.Finish(ReadOutcome.Failed, result.Failure);

        CheckSpeech(folder, (HttpStatusCode)429,
            "{\"error\":{\"code\":\"insufficient_quota\",\"message\":\"" + Reply + " " + Key + "\"}}");
        CheckSpeech(folder, HttpStatusCode.Unauthorized, "{\"error\":{\"code\":\"" + Secret + "\"}}");
        CheckSpeech(folder, HttpStatusCode.BadGateway, UnsafeMessage);
        CheckSpeech(folder, HttpStatusCode.ServiceUnavailable, new string('x', 8193));
        CheckSpeech(folder, HttpStatusCode.OK, "");

        var playback = new ReadRun(folder) { Stage = ReadStage.SpeechGeneration };
        playback.Set("voice_before", "hazel");
        playback.Set("voice_engine", "dean");
        var voiceReplay = playback.CreateHighlightReplay(new[] { "Synthetic example." }, "codex");
        voiceReplay.Tick(new ReplayTick { At = 1, Speed = 2 });
        voiceReplay.Finish().GetAwaiter().GetResult();
        var replayFile = Path.Combine(HighlightReplay.Root(folder), playback.Id + ".rrp");
        Check(HighlightReplay.Read(replayFile).First().Voice == "dean");
        using (var transport = new PlaybackTransport((message, active) => { },
            (message, error) => playback.Finish(ReadOutcome.Failed, ReadReason.PlaybackError, error, ReadStage.Playback),
            () => { throw new InvalidOperationException(UnsafeMessage); }))
        {
            var audio = new SpeechBuffer();
            audio.Append(new byte[SpeechAudio.BytesPerSecond]);
            transport.Start(audio, 1);
        }

        // A rapid Stop / Read waits for stale provider work, including a faulted
        // lookup. Stop / Read / Stop / Read must leave only the last request alive.
        var oldLookup = new TaskCompletionSource<int>();
        using (var stoppedRetry = new CancellationTokenSource())
        {
            var retry = ReadRun.DrainStoppedLookup(oldLookup.Task, stoppedRetry.Token);
            Check(!retry.IsCompleted);
            stoppedRetry.Cancel();
            var latest = ReadRun.DrainStoppedLookup(retry, CancellationToken.None);
            Check(!latest.IsCompleted);
            oldLookup.SetException(new InvalidOperationException(UnsafeMessage));
            Check(latest.Wait(2000) && retry.IsCanceled);
        }
        var finishing = new TaskCompletionSource<int>();
        var restart = ReadRun.DrainStoppedLookup(finishing.Task, CancellationToken.None);
        Check(!restart.IsCompleted);
        finishing.SetResult(1);
        Check(restart.Wait(2000));

        var timedLookup = new ReadRun(folder);
        using (var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(20)))
        {
            var pending = new TaskCompletionSource<ReplyLookupResult>();
            try { ReadRun.WaitForLookupAsync(pending.Task, deadline.Token).GetAwaiter().GetResult(); }
            catch (TimeoutException error) { FinishInterrupted(timedLookup, error, deadline.Token); }
        }
        var timedSpeech = new ReadRun(folder) { Stage = ReadStage.SpeechGeneration };
        using (var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(20)))
        using (var speech = new OpenAiSpeech(new HttpClient(new SpeechFixture()), () => Key))
        {
            try { speech.StreamAsync(Reply, bytes => { }, deadline.Token).GetAwaiter().GetResult(); }
            catch (OperationCanceledException error) { FinishInterrupted(timedSpeech, error, deadline.Token); }
        }
        var timedStream = new ReadRun(folder) { Stage = ReadStage.SpeechGeneration };
        using (var deadline = new CancellationTokenSource())
        using (var speech = new OpenAiSpeech(new HttpClient(new SpeechFixture(
            HttpStatusCode.OK, content: new StreamContent(new StalledAudio(deadline)))), () => Key))
        {
            try { speech.StreamAsync(Reply, bytes => { }, deadline.Token).GetAwaiter().GetResult(); }
            catch (OpenAiSpeechException error) { FinishInterrupted(timedStream, error, deadline.Token); }
        }

        var stopped = new ReadRun(folder) { Stage = ReadStage.Playback };
        stopped.Finish(ReadOutcome.Cancelled, ReadReason.UserStopped);
        stopped.Finish(ReadOutcome.TimedOut, ReadReason.DeadlineExceeded);
        var cancelled = new ReadRun(folder) { Stage = ReadStage.ActiveReplyLookup };
        FinishInterrupted(cancelled, new OperationCanceledException(UnsafeMessage), CancellationToken.None);
        var completed = new ReadRun(folder) { Stage = ReadStage.Playback, Chars = 1234, Requests = 7 };
        completed.Measure(() => 95.24, () => 41.0);
        completed.FirstAudio();
        var cue = new WordCue(1, new[] { "fixture" });
        completed.ObserveMarker(cue, default(WordCue), 0, 2, 0);
        completed.ObserveMarker(cue, cue, .1, 2, 50);
        completed.ObserveMarker(default(WordCue), default(WordCue), .4, 2, 200);
        completed.ObserveMarker(cue, cue, 1.2, 2, 600);
        completed.ObserveMarker(cue, cue, 1.2, 2, 2600);
        completed.SuspendMarkers();
        completed.ObserveMarker(cue, cue, 46.05, 2, 25025);
        completed.Finish(ReadOutcome.Completed);

        string[] lines = File.ReadAllLines(Path.Combine(folder, "run.log"));
        string[] starts = lines.Where(line => line.Contains(" Read started | ")).ToArray();
        string[] ends = lines.Where(line => line.Contains(" Read ended | ")).ToArray();
        Check(starts.Length == 13 && ends.Length == starts.Length);
        var ids = starts.Select(ReadId).ToArray();
        Check(ids.Distinct().Count() == ids.Length && ids.SequenceEqual(ends.Select(ReadId)));
        Check(ends[0].Contains("stage=ActiveReplyLookup outcome=Failed reason=ReplyNotVerified"));
        Check(ends[1].Contains("stage=SpeechGeneration outcome=Failed reason=SpeechError speech_error=RequestRejected http_status=429 provider_code=insufficient_quota"));
        Check(ends[2].Contains("http_status=401 provider_code=unknown"));
        Check(ends[3].Contains("http_status=502 exception_type="));
        Check(ends[4].Contains("http_status=503 exception_type="));
        Check(ends[5].Contains("speech_error=IncompleteAudio http_status=200"));
        Check(ends[6].Contains("stage=Playback outcome=Failed reason=PlaybackError exception_type=InvalidOperationException"));
        Check(ends[7].Contains("stage=ActiveReplyLookup outcome=TimedOut"));
        Check(ends[8].Contains("stage=SpeechGeneration outcome=TimedOut"));
        Check(ends[9].Contains("stage=SpeechGeneration outcome=TimedOut reason=DeadlineExceeded speech_error=AudioStreamError http_status=200"));
        Check(ends[10].Contains("stage=Playback outcome=Cancelled reason=UserStopped"));
        Check(ends[11].Contains("stage=ActiveReplyLookup outcome=Cancelled reason=OperationCancelled"));
        Check(ends[12].Contains("stage=Playback outcome=Completed"));
        Check(ends[12].EndsWith(" chars=1234 requests=7 generated_s=95.2 played_s=95.2"));
        Check(ends[0].EndsWith(" chars=0 requests=0 generated_s=0.0 played_s=0.0") &&
            ends[6].Contains("exception_type=InvalidOperationException chars=0"));
        // The structured event log mirrors every run.log line and adds one summary row per read.
        string[] events = Directory.GetFiles(folder, "events-*.jsonl").SelectMany(File.ReadAllLines).ToArray();
        var json = new System.Web.Script.Serialization.JavaScriptSerializer();
        var rows = events.Select(line => json.Deserialize<System.Collections.Generic.Dictionary<string, object>>(line)).ToArray();
        Check(rows.Length >= lines.Length + ids.Length && rows.All(row => row.ContainsKey("ts") && row.ContainsKey("session") &&
            row.ContainsKey("build") && row.ContainsKey("seq") && row.ContainsKey("event")));
        var summaries = rows.Where(row => (string)row["event"] == "read_summary").ToArray();
        Check(summaries.Select(row => (string)row["read_id"]).SequenceEqual(ids));
        Check(Convert.ToDouble(summaries[12]["hl_timed_share"]) == .75 &&
            Convert.ToInt32(summaries[12]["hl_longest_tick_ms"]) == 400 &&
            Convert.ToInt32(summaries[12]["n_slow_ticks"]) == 2);
        Check((string)summaries[12]["outcome"] == "Completed" && Convert.ToInt32(summaries[12]["chars"]) == 1234 &&
            Convert.ToDouble(summaries[12]["heard_share"]) == 1 && summaries[12].ContainsKey("first_audio_ms"));
        Check((string)summaries[10]["reason"] == "UserStopped" && (string)summaries[0]["stage"] == "ActiveReplyLookup");
        Check(rows.Count(row => (string)row["event"] == "read_ended" && row.ContainsKey("read_id")) == ids.Length);
        Check(!events.Any(line => line.Contains(Reply) || line.Contains(Key) || line.Contains(UnsafeMessage)));
        string lookupFile = File.ReadAllText(Path.Combine(folder, "last-reply-lookup-failure.txt"));
        string timingFile = File.ReadAllText(Path.Combine(folder, "last-read-timing.txt"));
        Check(ReadId(lookupFile) == ids[7] && ReadId(timingFile) == ids[12]);
        using (var image = new Bitmap(1, 1))
            PageSamples.Save(folder, image, 1, DateTimeOffset.Now, 1, 0,
                new[] { new Rectangle(0, 0, 1, 1) }, PageSampleResult.Matched);
        string sampleIndex = File.ReadAllText(Path.Combine(folder, "samples.tsv"));
        Check(sampleIndex.Contains("Expected bounds in crop") && !sampleIndex.Contains("Expected word"));
        Check(!PageSamples.ClaudeEnabled(folder));
        PageSamples.SaveClaudeEnabled(folder, true);
        Check(PageSamples.ClaudeEnabled(folder) && PageSamples.ReadAutomaticDeadline(folder) == DateTimeOffset.MinValue);
        PageSamples.SaveClaudeEnabled(folder, false);
        Check(!PageSamples.ClaudeEnabled(folder));
        CheckSpeechTranscriptReview(folder);
        foreach (string saved in new[] { string.Join("\n", lines), lookupFile, timingFile, sampleIndex })
            foreach (string sensitive in new[] { Reply, Key, Secret, "forged_entry" })
                Check(!saved.Contains(sensitive));
        CheckInitialPlaybackSpeed(folder);
        CheckPauseWhilePreparingAudio();
        CheckLookahead();
        CheckPlaybackButtonPositions(false);
        CheckPlaybackButtonPositions(true);
        CheckPlaybackButtonPress(false);
        CheckPlaybackButtonPress(true);
        CheckVerticalPlayer();
        CheckCountdown(false);
        CheckCountdown(true);
        CheckPaneChooser();
        CheckTileVoices();
        CheckSentenceScreenshot();
        return new[] {
            "PASS: 13 unique read IDs, each with one terminal outcome. Late duplicate ignored.",
            "PASS: lookup retry, HTTP errors, incomplete speech audio, audio-device failure, lookup and speech deadlines, cancellation, completion.",
            "PASS: synthetic reply, key, arbitrary provider code, error bodies, and exception messages absent from diagnostic files.",
            "PASS: screenshot index retains geometry and result without writing the expected word.",
            "PASS: Realtime settings and framing, configurable HTTP speech, authentication isolation, PCM, errors and cancellation. No external requests.",
            "PASS: Read holds on a changed chat title, window or conversation identity when the tile is visible.",
            "PASS: The opening audio matches the exact full reply and chat, and selected text bypasses it.",
            "PASS: Opening audio is cached by exact text (hit, miss, 2 minute attempt hold, LRU at 9 entries, 30 minute expiry, clear), so a focus flap cannot buy it twice.",
            "PASS: Narration skips list markup, supporting links, and Codex directives while retaining prose and highlight offsets.",
            "PASS: Chrome accepts the supported speeds. Paused playback follows section boundaries across speed changes and preserves exact bookmark positions.",
            "PASS: Startup selects 1× without FFmpeg and keeps a saved speed for when FFmpeg is available.",
            "PASS: Both tile layouts keep Pause and Stop in place when the reading strip opens and closes.",
            "PASS: The pane chooser fits both tile layouts and closes after selecting a target.",
            "PASS: The tall vertical player preserves its nearer screen edge and hover opens every transport control in place.",
            "PASS: Pause and Stop dispatch once on the first press, and Pause holds pending playback.",
            "PASS: Speech generation stops a window ahead of a paused listener, widens with pace, ignores an ungenerated jump target, and ends promptly; the Read ended record carries content-free spend figures.",
            "PASS: The Claude Code screenshot setting persists independently and the rendered strip passes its highlight check.",
            "PASS: Local speech review keeps completed and interrupted transcripts by read ID for " + SpeechTranscriptReview.RetentionDays + " days.",
            ""
        }.Concat(ends);
    }

    private static void CheckSpeech(string folder, HttpStatusCode status, string body)
    {
        var run = new ReadRun(folder) { Stage = ReadStage.SpeechGeneration };
        using (var speech = new OpenAiSpeech(new HttpClient(new SpeechFixture(status, body)), () => Key))
        {
            try { speech.StreamAsync(Reply, bytes => { }, CancellationToken.None).GetAwaiter().GetResult(); }
            catch (OpenAiSpeechException error) { run.Finish(ReadOutcome.Failed, ReadReason.SpeechError, error); }
        }
    }

    private static void FinishInterrupted(ReadRun run, Exception error, CancellationToken deadline)
    {
        ReadReason reason;
        ReadOutcome outcome = ReadRun.ClassifyFailure(error, deadline, out reason);
        run.Finish(outcome, reason, error);
    }

    private static string ReadId(string line)
    {
        Match id = Regex.Match(line, @"read_id=([0-9a-f]{32})\b");
        Check(id.Success);
        return id.Groups[1].Value;
    }

    private static void Check(bool condition, [CallerLineNumber] int line = 0)
    {
        if (!condition) throw new CheckFailed(line);
    }

    private static void CheckHttpSpeech(string folder)
    {
        string path = Path.Combine(folder, "http-speech-fixture.env");
        const string localhost = "http://127.0.0.1:8880/v1/audio/speech";
        const string hosted = "https://speech.example.test/v1/audio/speech";
        const string options = "OPENAI_API_KEY=sk-fixture-key\nREPLY_READER_SPEECH_MODEL=vendor/kokoro\nREPLY_READER_SPEECH_VOICE=af_heart\n";
        try
        {
            File.WriteAllText(path, options + "REPLY_READER_SPEECH_URL=" + localhost);
            var local = new ConfiguredSpeechFixture(localhost, null, "audio/pcm");
            using (var speech = new OpenAiSpeech(path, local))
            {
                Check(!speech.UsesRealtime);
                speech.BeginConnection();
                Check(!speech.PrepareConnectionAsync(CancellationToken.None).Result);
                speech.WarmRealtimeAsync(CancellationToken.None).GetAwaiter().GetResult();
                Check(local.Requests == 0);
                var audio = new List<byte>();
                speech.StreamAsync("Fixture text.", bytes => audio.AddRange(bytes), CancellationToken.None).GetAwaiter().GetResult();
                Check(local.Requests == 1 && audio.SequenceEqual(new byte[] { 1, 2 }));
            }

            File.WriteAllText(path, options + "REPLY_READER_SPEECH_URL=" + hosted + "\nREPLY_READER_SPEECH_API_KEY=hosted-fixture-token");
            var remote = new ConfiguredSpeechFixture(hosted, "hosted-fixture-token", "application/json");
            using (var speech = new OpenAiSpeech(path, remote))
            {
                bool rejected = false;
                try { speech.StreamAsync("Fixture text.", bytes => { throw new InvalidOperationException(); }, CancellationToken.None).GetAwaiter().GetResult(); }
                catch (OpenAiSpeechException error) { rejected = error.Reason == SpeechError.IncompleteAudio; }
                Check(rejected && remote.Requests == 1);
            }

            File.WriteAllText(path, options + "REPLY_READER_SPEECH_URL=http://speech.example.test/v1/audio/speech");
            using (var speech = new OpenAiSpeech(path))
            {
                bool rejected = false;
                try { speech.WarmRealtimeAsync(CancellationToken.None).GetAwaiter().GetResult(); }
                catch (OpenAiSpeechException error)
                {
                    rejected = error.Reason == SpeechError.InvalidSettings && error.Message.Contains("REPLY_READER_SPEECH_URL");
                }
                Check(rejected);
            }
        }
        finally { File.Delete(path); }
    }

    private sealed class ConfiguredSpeechFixture : HttpMessageHandler
    {
        private readonly string url, key, mediaType;
        internal int Requests { get; private set; }

        internal ConfiguredSpeechFixture(string url, string key, string mediaType)
        {
            this.url = url;
            this.key = key;
            this.mediaType = mediaType;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests++;
            Check(request.Method == HttpMethod.Post && request.RequestUri.AbsoluteUri == url);
            Check(key == null ? request.Headers.Authorization == null :
                request.Headers.Authorization != null && request.Headers.Authorization.Scheme == "Bearer" &&
                request.Headers.Authorization.Parameter == key);
            var json = new System.Web.Script.Serialization.JavaScriptSerializer();
            var payload = json.Deserialize<Dictionary<string, string>>(await request.Content.ReadAsStringAsync().ConfigureAwait(false));
            Check(payload["model"] == "vendor/kokoro" && payload["voice"] == "af_heart" &&
                payload["input"] == "Fixture text." && payload["response_format"] == "pcm");
            var audio = new ByteArrayContent(new byte[] { 1, 2 });
            audio.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(mediaType);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = audio };
        }
    }

    private sealed class CheckFailed : Exception
    {
        internal CheckFailed(int line) : base("Diagnostics assertion failed at DiagnosticsCheck.cs line " + line + ".") { }
    }

    private sealed class SpeechFixture : HttpMessageHandler
    {
        private readonly HttpStatusCode? status;
        private readonly string body;
        private readonly HttpContent content;

        internal SpeechFixture(HttpStatusCode? status = null, string body = null, HttpContent content = null)
        {
            this.status = status;
            this.body = body;
            this.content = content;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (!status.HasValue)
            {
                await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false);
                throw new InvalidOperationException();
            }
            return new HttpResponseMessage(status.Value) { Content = content ?? new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    private sealed class StalledAudio : MemoryStream
    {
        private readonly CancellationTokenSource deadline;

        internal StalledAudio(CancellationTokenSource deadline) { this.deadline = deadline; }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token)
        {
            deadline.CancelAfter(TimeSpan.FromMilliseconds(20));
            return WaitForDeadline(token);
        }

        private static async Task<int> WaitForDeadline(CancellationToken token)
        {
            await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false);
            return 0;
        }
    }
}
