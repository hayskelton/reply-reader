using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

// The resident, Chrome native host, player and transport come from the release exe.
// Only the speech service and the audio device are substituted on the sound-card-free VM.
internal static class CloudDesktopSwitch
{
    private sealed class OfflineSpeech : HttpMessageHandler
    {
        internal int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) {
                Content = new ByteArrayContent(new byte[45 * SpeechAudio.BytesPerSecond]) });
        }
    }

    private sealed class SilentDevice : IPlaybackOutput
    {
        private readonly Stopwatch clock = new Stopwatch();
        private int queued;
        public double Position { get { return Math.Min(clock.Elapsed.TotalSeconds, queued / (double)SpeechAudio.BytesPerSecond); } }
        public int PendingBytes { get { return Math.Max(0, queued - (int)(Position * SpeechAudio.BytesPerSecond)); } }
        public void Write(byte[] bytes, int count)
        {
            if (queued == 0) clock.Start();
            queued += count;
        }
        public void Pause() { clock.Stop(); }
        public void Resume() { clock.Start(); }
        public void Dispose() { clock.Stop(); }
    }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, uint flag);
    [DllImport("user32.dll")] private static extern void mouse_event(uint flags, uint x, uint y, uint data, UIntPtr extra);

    private static T Field<T>(ReplyReader app, string name)
    {
        return (T)typeof(ReplyReader).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(app);
    }
    private static void Check(bool value, string error) { if (!value) throw new InvalidOperationException(error); }
    private static async Task Wait(Func<bool> condition, string description, int timeout = 8000)
    {
        var timer = Stopwatch.StartNew();
        while (!condition())
        {
            if (timer.ElapsedMilliseconds > timeout) throw new TimeoutException(description);
            await Task.Delay(45);
        }
    }
    private static Control Named(ReaderTile tile, string name)
    {
        return tile.Controls.Cast<Control>().FirstOrDefault(c => c.Visible && c.AccessibleName == name);
    }
    private static async Task Click(ReaderTile tile, string name, IntPtr appWindow)
    {
        Check(tile.Visible && tile.TopMost && GetForegroundWindow() == appWindow, "Player hidden or other app lost focus before " + name);
        var control = Named(tile, name);
        Check(control != null && control.Enabled, name + " unavailable");
        var center = control.PointToScreen(new Point(control.Width / 2, control.Height / 2));
        Check(GetAncestor(WindowFromPoint(center), 2) == tile.Handle && SetCursorPos(center.X, center.Y),
            name + " is covered by the foreground app");
        mouse_event(2, 0, 0, 0, UIntPtr.Zero);
        mouse_event(4, 0, 0, 0, UIntPtr.Zero);
        await Task.Delay(100); // Let Windows deliver both events before checking activation.
        Check(GetForegroundWindow() == appWindow, name + " stole focus from the other app");
    }
    private static Task Foreground(IntPtr window)
    {
        return Wait(() => {
            SetForegroundWindow(window);
            return GetForegroundWindow() == window;
        }, "Could not switch Windows foreground to the synthetic app");
    }

    private static async Task VerifySwitch(ReplyReader app, OfflineSpeech speech)
    {
        var playback = Field<PlaybackTransport>(app, "playback");
        await Wait(() => File.Exists("switch-read-clicked") && playback.PlayedSeconds > .2,
            "The actual Windows Read button never started the Gmail PCM", 100000);
        var tile = Field<ReaderTile>(app, "tile");
        var run = Field<ReadRun>(app, "activeRun");
        var request = Field<ChromeReadRequest>(app, "chromeRequest");
        var chrome = GetForegroundWindow();
        Check(run != null && request != null && request.Source == "gmail" && Native.IsChromeWindow(chrome),
            "Gmail did not own the original read");
        Func<bool> sameRead = () => run == Field<ReadRun>(app, "activeRun") && request == Field<ChromeReadRequest>(app, "chromeRequest");
        using (var other = Process.Start(new ProcessStartInfo(Application.ExecutablePath, "--other-window")
            { UseShellExecute = false }))
        {
            try
            {
                await Wait(() => {
                    other.Refresh();
                    if (other.MainWindowHandle == IntPtr.Zero) return false;
                    SetForegroundWindow(other.MainWindowHandle);
                    return GetForegroundWindow() == other.MainWindowHandle;
                }, "Could not foreground the second process");
                var otherWindow = other.MainWindowHandle;
                await Task.Delay(950); // Across the resident target timer, not just the immediate focus change.
                Check(sameRead() && Named(tile, "Reading · Gmail message") != null, "Changing apps replaced the playing source");
                await Click(tile, "Pause", otherWindow);
                Check(playback.IsPaused && sameRead() && Named(tile, "Paused · Gmail message") != null,
                    "Pause did not reach the original Gmail read");
                var paused = playback.PlayedSeconds;
                await Task.Delay(1000);
                Check(sameRead() && playback.IsPaused && paused == playback.PlayedSeconds && paused > .2,
                    "Gmail playhead advanced or was replaced while paused");
                await Click(tile, "Resume", otherWindow);
                await Wait(() => playback.PlayedSeconds > paused + .25, "Gmail did not advance after Resume");
                Check(sameRead() && !playback.IsPaused && speech.Calls == 1, "Resume started a different read or speech request");
                // This second foreground really offers another passage via Codex's accessible window and app-server.
                var codexPath = Path.Combine(Environment.CurrentDirectory, "WindowsApps", "OpenAI.Codex_OfflineFixture", "Codex.exe");
                using (var codex = Process.Start(new ProcessStartInfo(codexPath, "--offer-chat") {
                    UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, CreateNoWindow = true }))
                {
                    try
                    {
                        var handleLine = codex.StandardOutput.ReadLineAsync();
                        await Wait(() => handleLine.IsCompleted, "Synthetic Codex did not expose its window");
                        var codexWindow = new IntPtr(long.Parse(await handleLine));
                        await Foreground(codexWindow);
                        await Task.Delay(950);
                        Check(sameRead() && Named(tile, "Reading · Gmail message") != null, "Codex replaced the active Gmail source");
                        await Click(tile, "Pause", codexWindow);
                        Check(sameRead() && playback.IsPaused && Named(tile, "Paused · Gmail message") != null, "Codex stole Pause");
                        await Click(tile, "Stop reading", codexWindow);
                        await Wait(() => Field<ReadRun>(app, "activeRun") == null && Field<ChromeReadRequest>(app, "chromeRequest") == null &&
                            Named(tile, "Ready · Codex · table-only") != null, "Stop did not offer the actual foreground Codex reply", 15000);
                        Check(GetForegroundWindow() == codexWindow && tile.Visible && tile.TopMost, "Stop hid the player or took focus");
                    }
                    finally { codex.StandardInput.Close(); if (!codex.WaitForExit(2000)) codex.Kill(); }
                }
                await Foreground(otherWindow);
                await Wait(() => Named(tile, "No readable text") != null, "The unsupported foreground kept a stale Ready source");
                other.CloseMainWindow();
                await Wait(() => { SetForegroundWindow(chrome); return GetForegroundWindow() == chrome &&
                    Named(tile, "Ready · Gmail message") != null; }, "Returning to Chrome did not restore Gmail readiness");
                Check(speech.Calls == 1, "A second speech request ran while switching");
                File.WriteAllText("switch-result.txt", "PASS Real desktop Read on Gmail, foreground switch to another process, Pause held " +
                    paused.ToString("F2", System.Globalization.CultureInfo.InvariantCulture) + "s for one second, same read resumed, " +
                    "Pause still controlled Gmail over a readable Codex chat, Stop offered that chat, unsupported app had no Ready, " +
                    "and Gmail became Ready again on return. Transport clicks preserved OS focus.");
            }
            finally { if (!other.HasExited) other.Kill(); }
        }
    }
    private static async void StartTest(ReplyReader app, OfflineSpeech speech)
    {
        try { await VerifySwitch(app, speech); }
        catch (Exception error) { File.WriteAllText("switch-result.txt", error.ToString()); }
    }
    // Safe on a developer machine: no resident, device, windows, focus changes or persisted settings.
    private static async Task CheckPcm()
    {
        var buffer = new SpeechBuffer();
        var speech = new OfflineSpeech();
        Exception failed = null;
        using (var voice = new OpenAiSpeech(new HttpClient(speech), () => "synthetic"))
        using (var transport = new PlaybackTransport((state, busy) => { }, (message, ex) => failed = ex, () => new SilentDevice()))
        {
            await voice.StreamAsync("Local test.", buffer.Append, CancellationToken.None);
            buffer.Finish();
            transport.Start(buffer, 1);
            await Wait(() => transport.PlayedSeconds > .25, "Offline PCM never started");
            Check(transport.TogglePause() && transport.IsPaused, "Offline PCM did not pause");
            double position = transport.PlayedSeconds;
            await Task.Delay(300);
            Check(transport.PlayedSeconds == position && transport.TogglePause(), "Offline pause lost its position");
            await Wait(() => transport.PlayedSeconds > position + .2, "Offline PCM did not resume");
            Check(failed == null && speech.Calls == 1, "Offline transport error or unexpected synthesis");
        }
    }
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "--check-pcm")
        {
            SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
            var check = CheckPcm();
            while (!check.IsCompleted) { Application.DoEvents(); Thread.Sleep(10); }
            if (check.IsFaulted) { Console.Error.WriteLine(check.Exception.GetBaseException()); return 1; }
            return 0;
        }
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
            Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted") return 2;
        if (ChromeNativeBridge.IsHostInvocation(args)) return ChromeNativeBridge.RunHost(args);
        Native.SetProcessDPIAware();
        Application.EnableVisualStyles();
        if (args.Length == 1 && args[0] == "--other-window")
        {
            using (var form = new Form { Text = "RR synthetic second application", WindowState = FormWindowState.Maximized })
                Application.Run(form);
            return 0;
        }
        if (args.Length != 1 || args[0] != "--quiet") return 2;
        SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
        var speech = new OfflineSpeech();
        // Only the user-invoked Gmail read gets a fixture key. A later Codex voice
        // preflight must exit before opening a WebSocket or asking for another passage.
        using (var voice = new OpenAiSpeech(new HttpClient(speech), () => {
            if (speech.Calls != 0) throw new InvalidOperationException("Offline fixture has already supplied its speech data.");
            return "synthetic";
        }))
        using (var app = new ReplyReader(true, voice, () => new SilentDevice()))
        {
            app.ShowTile();
            StartTest(app, speech);
            Application.Run(app);
        }
        return 0;
    }
}
