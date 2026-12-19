using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Media;
using System.Speech.AudioFormat;
using System.Speech.Synthesis;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

internal sealed class SpeechAudio
{
    internal const string Playing = "Reading";
    internal const int SampleRate = 24000;
    internal const int BytesPerSecond = SampleRate * 2;
    private readonly byte[] pcm;
    internal void CopyTo(Action<byte[]> append) { append(pcm); }

    private SpeechAudio(byte[] pcm)
    {
        if (pcm.Length == 0 || pcm.Length % 2 != 0)
            throw new InvalidDataException("The voice did not produce complete PCM audio.");
        this.pcm = pcm;
    }

    internal static async Task<SpeechAudio> FromWindowsAsync(string text, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        using (var output = new MemoryStream())
        using (var speech = new SpeechSynthesizer())
        {
            var finished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            speech.SetOutputToAudioStream(output, new SpeechAudioFormatInfo(SampleRate, AudioBitsPerSample.Sixteen, AudioChannel.Mono));
            speech.SpeakCompleted += (sender, args) => {
                if (args.Error != null) finished.TrySetException(args.Error);
                else if (args.Cancelled) finished.TrySetCanceled();
                else finished.TrySetResult(true);
            };
            speech.SpeakAsync(text);
            using (cancellation.Register(speech.SpeakAsyncCancelAll))
                await finished.Task;
            cancellation.ThrowIfCancellationRequested();
            return new SpeechAudio(output.ToArray());
        }
    }

    internal async Task<byte[]> RenderAsync(double position, double speed, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        int offset = (int)(position * SampleRate) * 2;
        int length = pcm.Length - offset;
        if (length <= 0) return new byte[0];
        if (Math.Abs(speed - 1) < 0.0001) return WrapWave(pcm, offset, length);

        using (var process = StartTempo(speed))
        using (var output = new MemoryStream())
        {
            try
            {
                using (cancellation.Register(() => StopTransform(process)))
                {
                    Task read = process.StandardOutput.BaseStream.CopyToAsync(output);
                    Task<string> errors = process.StandardError.ReadToEndAsync();
                    await WriteInput(process, pcm, offset, length, cancellation).ConfigureAwait(false);
                    await Task.WhenAll(read, errors).ConfigureAwait(false);
                    await Task.Run(() => process.WaitForExit()).ConfigureAwait(false);
                    cancellation.ThrowIfCancellationRequested();
                    if (process.ExitCode != 0) throw new InvalidOperationException("FFmpeg could not adjust the playback speed.");
                }
                byte[] adjusted = output.ToArray();
                return adjusted.Length == 0 ? new byte[0] : WrapWave(adjusted, 0, adjusted.Length);
            }
            finally
            {
                StopTransform(process);
            }
        }
    }

    private static async Task WriteInput(Process process, byte[] data, int offset, int length, CancellationToken cancellation)
    {
        using (Stream input = process.StandardInput.BaseStream)
            await input.WriteAsync(data, offset, length, cancellation).ConfigureAwait(false);
    }

    internal static string FindTempoTool()
    {
        const string executable = "ffmpeg.exe";
        string sidecar = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, executable);
        if (File.Exists(sidecar)) return sidecar;

        string searchPath = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (string entry in searchPath.Split(Path.PathSeparator))
        {
            string directory = entry.Trim().Trim('"');
            if (directory.Length == 0) continue;
            string candidate = directory + Path.DirectorySeparatorChar + executable;
            if (File.Exists(candidate)) return Path.GetFullPath(candidate);
        }
        return null;
    }

    internal static Process StartTempo(double speed)
    {
        string executable = FindTempoTool();
        if (executable == null)
            throw new System.ComponentModel.Win32Exception(2, "FFmpeg was not found beside Reply Reader or on PATH.");
        // FFmpeg skips samples if an individual atempo stage exceeds 2x.
        string tempo = speed > 2
            ? "atempo=2,atempo=" + (speed / 2).ToString("0.###", CultureInfo.InvariantCulture)
            : "atempo=" + speed.ToString("0.##", CultureInfo.InvariantCulture);
        var start = new ProcessStartInfo(executable,
            "-nostdin -hide_banner -loglevel error -f s16le -ar 24000 -ac 1 -i pipe:0 -af " +
            tempo + " -flush_packets 1 -f s16le pipe:1") {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        return Process.Start(start);
    }

    internal static void StopTransform(Process process)
    {
        try { if (!process.HasExited) process.Kill(); }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }

    internal static byte[] WrapWave(byte[] data, int offset, int length)
    {
        using (var output = new MemoryStream(length + 44))
        using (var writer = new BinaryWriter(output))
        {
            writer.Write(Encoding.ASCII.GetBytes("RIFF"));
            writer.Write(length + 36);
            writer.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
            writer.Write(16);
            writer.Write((short)1);
            writer.Write((short)1);
            writer.Write(SampleRate);
            writer.Write(BytesPerSecond);
            writer.Write((short)2);
            writer.Write((short)16);
            writer.Write(Encoding.ASCII.GetBytes("data"));
            writer.Write(length);
            writer.Write(data, offset, length);
            return output.ToArray();
        }
    }

    internal static async Task VerifyAsync(string reportPath)
    {
        var pcm = new byte[BytesPerSecond * 24];
        for (int frame = 0; frame < pcm.Length / 2; frame++)
        {
            short sample = (short)(Math.Sin(frame * (2 * Math.PI * 440 / SampleRate)) * (frame < SampleRate * 10 ? 1000 : 4000));
            pcm[frame * 2] = (byte)sample;
            pcm[frame * 2 + 1] = (byte)(sample >> 8);
        }
        var clip = new SpeechAudio(pcm);
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
        {
            byte[] slow = await clip.RenderAsync(0, 0.75, timeout.Token).ConfigureAwait(false);
            byte[] fast = await clip.RenderAsync(0, 2, timeout.Token).ConfigureAwait(false);
            byte[] skipped = await clip.RenderAsync(10, 1, timeout.Token).ConfigureAwait(false);
            double slowTime = (slow.Length - 44) / (double)BytesPerSecond;
            double fastTime = (fast.Length - 44) / (double)BytesPerSecond;
            if (Math.Abs(slowTime - 32) > 0.5 || Math.Abs(fastTime - 12) > 0.5 ||
                skipped.Length != 44 + 14 * BytesPerSecond || BitConverter.ToInt16(skipped, 64) != BitConverter.ToInt16(pcm, 10 * BytesPerSecond + 20))
                throw new InvalidDataException("Playback speed or seek did not match the source timeline.");

            var windows = await FromWindowsAsync("This is a short local speech test.", timeout.Token).ConfigureAwait(false);
            var localWave = await windows.RenderAsync(0, 1.35, timeout.Token).ConfigureAwait(false);
            using (var stream = new MemoryStream(localWave, false))
            using (var player = new SoundPlayer(stream)) player.Load();
            File.WriteAllLines(reportPath, new[] {
                string.Format(CultureInfo.InvariantCulture, "24 s clip: slow {0:F2} s, fast {1:F2} s, +10 s seek leaves 14 s.", slowTime, fastTime),
                "Windows speech generated, adjusted, and loaded through the same audio path."
            });
        }
    }
}

// Retains received samples so seeking and speed changes can reuse the same API response.
internal sealed class SpeechBuffer
{
    internal FollowAlong.LocalTimeline LocalTiming;
    private readonly MemoryStream audio = new MemoryStream();
    private readonly int[] sectionOffsets;
    private int availableSections = 1;
    private bool complete;

    internal SpeechBuffer(int sectionCount = 1)
    {
        sectionOffsets = new int[sectionCount];
    }

    // UI thread only. Keep exact offsets for synthesized clips. Within a
    // multi-sentence response, use recognized words and the pauses in the PCM.
    private readonly List<double> starts = new List<double>();
    private double passageStart;
    private string passageText;

    internal void IndexPassage(string text, bool startsSentence)
    {
        passageStart = BufferedSeconds;
        passageText = text;
        if (startsSentence && (starts.Count == 0 || starts[starts.Count - 1] < passageStart))
            starts.Add(passageStart);
    }

    internal void FinishPassage(FollowAlong timing)
    {
        double end = BufferedSeconds;
        string text = passageText;
        passageText = null;
        if (text == null || end <= passageStart) return;
        double previous = passageStart;
        foreach (int split in ReadingSections.SentenceBreaks(text))
        {
            string rest = text.Substring(split).TrimStart();
            if (!NarrationText.HasWords(rest)) break;
            double expected = passageStart + (end - passageStart) * split / text.Length;
            double? matched = timing == null ? null : timing.SentenceOnset(rest, previous, end, expected);
            double onset = matched ?? PauseNear(previous, end, expected);
            if (onset <= previous || onset >= end) continue;
            starts.Add(onset);
            previous = onset;
        }
    }

    private double PauseNear(double previous, double end, double expected)
    {
        // Score contiguous quiet 10 ms frames, favoring the nearest natural
        // break over a cut inside speech when recognition is unavailable.
        const int frame = SpeechAudio.BytesPerSecond / 100;
        double best = expected, score = double.MinValue;
        int first = (int)(Math.Max(previous + .12, expected - 2.5) * 100);
        int last = (int)(Math.Min(end - .1, expected + 2.5) * 100);
        lock (audio)
        {
            var pcm = audio.GetBuffer();
            int quiet = 0;
            for (int f = first; f < last; f++)
            {
                long energy = 0;
                for (int i = f * frame; i < (f + 1) * frame; i += 8)
                    energy += Math.Abs((int)BitConverter.ToInt16(pcm, i));
                quiet = energy < 140 * (frame / 8) ? quiet + 1 : 0;
                if (quiet < 4) continue;
                double at = (f + 1 - Math.Min(5, quiet / 2)) / 100.0;
                double value = Math.Min(quiet, 50) - 12 * Math.Abs(at - expected);
                if (value > score) { score = value; best = at; }
            }
        }
        return best;
    }

    internal double? SentenceTarget(double position, int step)
    {
        int current = starts.BinarySearch(position + 1.0 / SpeechAudio.SampleRate);
        if (current < 0) current = ~current - 1;
        int target = current + step;
        if (target < 0 || target >= starts.Count || starts[target] >= BufferedSeconds) return null;
        return starts[target];
    }

    internal int SectionCount { get { return sectionOffsets.Length; } }
    internal bool IsComplete { get { lock (audio) return complete; } }

    internal double BufferedSeconds
    {
        get { lock (audio) return audio.Length / (double)SpeechAudio.BytesPerSecond; }
    }

    internal double? GeneratedSectionSeconds(int section)
    {
        lock (audio)
            return section < availableSections ? sectionOffsets[section] / (double)SpeechAudio.BytesPerSecond : (double?)null;
    }

    internal void BeginSection(int section)
    {
        lock (audio)
        {
            sectionOffsets[section] = checked((int)audio.Length);
            availableSections = section + 1;
        }
    }

    internal int SectionAt(int offset)
    {
        lock (audio)
        {
            int section = availableSections - 1;
            while (section > 0 && sectionOffsets[section] > offset) section--;
            return section;
        }
    }

    internal async Task<int> SectionOffsetAsync(int section, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            lock (audio)
            {
                if (section < availableSections) return sectionOffsets[section];
                if (complete) return -1;
            }
            await Task.Delay(20, token).ConfigureAwait(false);
        }
    }

    internal void Append(byte[] bytes)
    {
        lock (audio) audio.Write(bytes, 0, bytes.Length);
    }

    internal void Finish()
    {
        lock (audio) complete = true;
    }

    internal async Task<int> ReadAsync(int position, byte[] bytes, int offset, int count, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            lock (audio)
            {
                int available = Math.Min(count, ((int)audio.Length & ~1) - position);
                if (available > 0)
                {
                    Buffer.BlockCopy(audio.GetBuffer(), position, bytes, offset, available);
                    return available;
                }
                if (complete) return 0;
            }
            await Task.Delay(20, token).ConfigureAwait(false);
        }
    }
}

// Generation runs only a bounded distance ahead of the listener, so Pause and
// Stop stop the spending instead of buying the rest of the reply.
internal static class SpeechLookahead
{
    internal static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(100);

    // Seconds of 1x source audio: 45 s of wall-clock listening, never under 60.
    internal static double Window(double speed) { return Math.Max(60, 45 * speed); }

    // A null listener means the jump target is not generated yet: never wait for it.
    internal static bool ShouldWait(double bufferedSeconds, double? listenerSeconds, double speed)
    {
        return listenerSeconds.HasValue && bufferedSeconds - listenerSeconds.Value >= Window(speed);
    }

    // Disarms the per-request deadline while idle; the caller re-arms it before the next request.
    internal static async Task WaitAsync(SpeechBuffer audio, PlaybackTransport playback,
        CancellationTokenSource deadline, Func<bool> abandoned)
    {
        if (!ShouldWait(audio.BufferedSeconds, playback.ListenerSeconds, playback.Speed)) return;
        deadline.CancelAfter(Timeout.InfiniteTimeSpan);
        while (ShouldWait(audio.BufferedSeconds, playback.ListenerSeconds, playback.Speed))
        {
            if (abandoned()) return;
            await Task.Delay(Poll, deadline.Token);
        }
    }
}

internal sealed class PlaybackTransport : IDisposable
{
    private delegate Task<int> ReadPcm(byte[] buffer, int offset, int count, CancellationToken token);
    private const int ChunkSize = SpeechAudio.BytesPerSecond / 10;
    private readonly Action<string, bool> activity;
    private readonly Action<string, Exception> error;
    private readonly Func<IPlaybackOutput> openOutput;
    private SpeechBuffer source;
    private IPlaybackOutput output;
    private CancellationTokenSource pending;
    private Action firstSound;
    private Action completed;
    private int position;
    private int? requestedSection;
    private double speed = 1;
    private bool paused;

    internal PlaybackTransport(Action<string, bool> activity, Action<string, Exception> error,
        Func<IPlaybackOutput> openOutput = null)
    {
        this.activity = activity;
        this.error = error;
        this.openOutput = openOutput ?? (() => new WaveOutput());
    }

    private int CurrentPosition
    {
        get { return position + (output == null ? 0 : (int)(output.Position * speed * SpeechAudio.SampleRate) * 2); }
    }

    internal double Speed { get { return speed; } }
    internal bool IsPaused { get { return paused; } }

    internal int SectionCount { get { return source == null ? 0 : source.SectionCount; } }
    internal int NavigationSection
    {
        get { return source == null ? -1 : requestedSection ?? source.SectionAt(CurrentPosition); }
    }

    internal double PlayedSeconds { get { return CurrentPosition / (double)SpeechAudio.BytesPerSecond; } }

    // Where the listener is in source seconds: playing, paused (the device holds its
    // position) or waiting on a section jump, whose target may not be generated yet.
    internal double? ListenerSeconds
    {
        get
        {
            if (source == null) return null;
            if (requestedSection.HasValue) return source.GeneratedSectionSeconds(requestedSection.Value);
            return CurrentPosition / (double)SpeechAudio.BytesPerSecond;
        }
    }

    internal double? PlayheadSeconds
    {
        get { return output == null ? (double?)null : CurrentPosition / (double)SpeechAudio.BytesPerSecond; }
    }

    internal int ReadPlayheadSection(out double seconds)
    {
        seconds = 0;
        if (output == null || source == null) return -1;
        int offset = CurrentPosition;
        seconds = offset / (double)SpeechAudio.BytesPerSecond;
        return source.SectionAt(offset);
    }

    internal void Start(SpeechBuffer audio, double pace, Action onFirstSound = null, Action onCompleted = null,
        bool startPaused = false)
    {
        Stop();
        source = audio;
        speed = pace;
        firstSound = onFirstSound;
        completed = onCompleted;
        if (startPaused)
        {
            paused = true;
            activity("Paused", true);
        }
        else Queue(0);
    }

    internal void MoveSection(int direction)
    {
        if (source == null) return;
        int target = NavigationSection + direction;
        if (target < 0 || target >= source.SectionCount) return;
        if (paused)
        {
            CancelOutput();
            requestedSection = target;
        }
        else Queue(0, target);
    }

    internal bool SeekBuffered(double seconds, bool preservePause = false)
    {
        if (source == null || seconds < 0 || seconds >= source.BufferedSeconds) return false;
        int offset = checked((int)(seconds * SpeechAudio.SampleRate) * 2);
        if (paused && preservePause)
        {
            CancelOutput();
            requestedSection = null;
            position = offset;
        }
        else
        {
            paused = false;
            Queue(offset);
        }
        return true;
    }

    internal void SetSpeed(double pace)
    {
        if (source == null || speed == pace) return;
        int resume = CurrentPosition;
        speed = pace;
        if (paused)
        {
            position = resume;
            CancelOutput();
        }
        else if (!requestedSection.HasValue) Queue(resume);
    }

    internal bool TogglePause()
    {
        if (source == null) return false;
        try
        {
            if (paused)
            {
                if (output == null)
                {
                    paused = false;
                    Queue(position, requestedSection);
                }
                else
                {
                    output.Resume();
                    paused = false;
                    activity(SpeechAudio.Playing, true);
                }
            }
            else
            {
                if (output != null) output.Pause();
                else CancelOutput();
                paused = true;
                activity("Paused", true);
            }
        }
        catch (InvalidOperationException failure) { error("Windows could not pause or resume playback.", failure); }
        return true;
    }

    private async void Queue(int offset, int? section = null)
    {
        CancelOutput();
        requestedSection = section;
        if (!section.HasValue) position = offset;
        SpeechBuffer audio = source;
        using (var operation = new CancellationTokenSource())
        {
            pending = operation;
            activity("Preparing playback", true);
            try
            {
                if (section.HasValue) offset = await audio.SectionOffsetAsync(section.Value, operation.Token);
                operation.Token.ThrowIfCancellationRequested();
                if (offset < 0)
                {
                    Complete();
                    return;
                }
                requestedSection = null;
                position = offset;
                if (speed == 1)
                {
                    await PlayAsync(async (bytes, start, count, token) => {
                        int received = await audio.ReadAsync(offset, bytes, start, count, token);
                        offset += received;
                        return received;
                    }, operation.Token);
                }
                else await PlayAtTempoAsync(audio, offset, speed, operation.Token);
                if (pending != operation) return;
                Complete();
            }
            catch (Exception failure)
            {
                if (pending != operation) return;
                source = null;
                error(failure is System.ComponentModel.Win32Exception
                    ? "FFmpeg is unavailable. Select 1× in the tray to read at normal speed."
                    : "The selected audio could not be played.", failure);
            }
            finally
            {
                if (pending == operation)
                {
                    pending = null;
                    requestedSection = null;
                    CloseOutput();
                }
            }
        }
    }

    private void Complete()
    {
        source = null;
        paused = false;
        Action onCompleted = completed;
        completed = null;
        firstSound = null;
        if (onCompleted != null) onCompleted();
        activity("Ready to read", false);
    }

    private async Task PlayAsync(ReadPcm read, CancellationToken token)
    {
        var bytes = new byte[ChunkSize];
        int filled = 0;
        while (true)
        {
            int received = await read(bytes, filled, bytes.Length - filled, token);
            token.ThrowIfCancellationRequested();
            filled += received;
            if (received == 0 && filled == 0) break;
            if (received > 0 && filled < bytes.Length) continue;
            if (filled % 2 != 0) throw new InvalidDataException("Incomplete playback sample.");

            bool starting = output == null;
            if (starting) output = openOutput();
            output.Write(bytes, filled);
            if (starting)
            {
                activity(SpeechAudio.Playing, true);
                if (firstSound != null) ObserveFirstSound(output, token);
            }
            filled = 0;
            // Let the device consume queued samples before sending more.
            while (output.PendingBytes >= ChunkSize * 6)
            {
                await Task.Delay(20, token);
                token.ThrowIfCancellationRequested();
            }
            if (received == 0) break;
        }
        while (output != null && output.PendingBytes > 0)
        {
            await Task.Delay(20, token);
            token.ThrowIfCancellationRequested();
        }
    }

    private async void ObserveFirstSound(IPlaybackOutput device, CancellationToken token)
    {
        try
        {
            while (device == output && !token.IsCancellationRequested)
            {
                if (device.Position > 0)
                {
                    Action onFirstSound = firstSound;
                    firstSound = null;
                    if (onFirstSound != null) onFirstSound();
                    return;
                }
                await Task.Delay(10, token);
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task PlayAtTempoAsync(SpeechBuffer audio, int offset, double pace, CancellationToken token)
    {
        using (var process = await Task.Run(() => SpeechAudio.StartTempo(pace), token))
        using (var feed = CancellationTokenSource.CreateLinkedTokenSource(token))
        using (token.Register(() => SpeechAudio.StopTransform(process)))
        {
            token.ThrowIfCancellationRequested();
            Task write = FeedTempoAsync(audio, offset, process.StandardInput.BaseStream, feed.Token);
            Task<string> errors = process.StandardError.ReadToEndAsync();
            Exception failure = null;
            try
            {
                await PlayAsync(process.StandardOutput.BaseStream.ReadAsync, token);
                await Task.Run(() => process.WaitForExit());
                token.ThrowIfCancellationRequested();
                if (process.ExitCode != 0) throw new InvalidOperationException("FFmpeg could not adjust the playback speed.");
                await Task.WhenAll(write, errors);
            }
            catch (Exception error) { failure = error; }
            finally
            {
                feed.Cancel();
                SpeechAudio.StopTransform(process);
            }
            if (failure == null) return;
            // Observe any secondary pipe failure before disposing the process.
            try { await Task.WhenAll(write, errors); } catch (Exception) { }
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    private static async Task FeedTempoAsync(SpeechBuffer audio, int offset, Stream input, CancellationToken token)
    {
        using (input)
        {
            var bytes = new byte[8192];
            int count;
            while ((count = await audio.ReadAsync(offset, bytes, 0, bytes.Length, token).ConfigureAwait(false)) > 0)
            {
                await input.WriteAsync(bytes, 0, count, token).ConfigureAwait(false);
                offset += count;
            }
        }
    }

    internal void Stop()
    {
        CancelOutput();
        source = null;
        firstSound = null;
        completed = null;
        position = 0;
        requestedSection = null;
        paused = false;
    }

    private void CancelOutput()
    {
        var old = pending;
        pending = null;
        if (old != null) old.Cancel();
        CloseOutput();
    }

    private void CloseOutput()
    {
        if (output == null) return;
        output.Dispose();
        output = null;
    }

    public void Dispose() { Stop(); }
}
