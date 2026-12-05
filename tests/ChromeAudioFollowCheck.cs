using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Speech.AudioFormat;
using System.Speech.Synthesis;
using System.Threading;
using System.Threading.Tasks;

internal static class ChromeAudioFollowCheck
{
    private const double PlaybackSpeed = 2.5;
    private const int BytesPerSecond = 48000;
    private const BindingFlags Members = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
    private static readonly string[] Fixture = {
        "Please review the updated schedule before Thursday afternoon. The morning team will send the figures after lunch.",
        "The issue occurs when the status panel opens twice. Check the first report and compare the second report before closing the window.",
        "The first payment is $25 and the second payment is $25. Enter both amounts and mark the review complete."
    };

    private sealed class Marker
    {
        internal int Section, Start, End;
        internal double Onset, Until;
        internal double? FirstHighlightMs;
        internal bool Currency;
    }

    private static object Create(Type type, params object[] args)
    {
        return Activator.CreateInstance(type, Members, null, args, null);
    }

    // Ask SAPI for 16 kHz so its word-progress timestamps have their native time base.
    // Convert the same samples to the reader's 24 kHz mono PCM input.
    private static byte[] ReaderPcm(byte[] raw)
    {
        byte[] pcm = new byte[(raw.Length / 4) * 6];
        for (int n = 0; n < pcm.Length / 2; n++)
        {
            double index = n * 2.0 / 3;
            int left = (int)index;
            short first = BitConverter.ToInt16(raw, left * 2);
            short second = BitConverter.ToInt16(raw, Math.Min(left + 1, raw.Length / 2 - 1) * 2);
            short sample = (short)Math.Round(first + (second - first) * (index - left));
            pcm[2 * n] = (byte)sample;
            pcm[2 * n + 1] = (byte)(sample >> 8);
        }
        return pcm;
    }

    private static List<byte[]> Synthesize(List<Marker> markers)
    {
        var passages = new List<byte[]>();
        double elapsed = 0;
        int textStart = 0;
        foreach (string passage in Fixture)
        {
            using (var synth = new SpeechSynthesizer())
            using (var output = new MemoryStream())
            {
                synth.SelectVoice("Microsoft David Desktop");
                synth.SetOutputToAudioStream(output, new SpeechAudioFormatInfo(16000, AudioBitsPerSample.Sixteen, AudioChannel.Mono));
                synth.SpeakProgress += (sender, e) => {
                    int start = textStart + e.CharacterPosition;
                    // SAPI reports multiple spoken words ("twenty five dollars") for one printed token.
                    if (markers.Count > 0 && markers[markers.Count - 1].Start == start) return;
                    markers.Add(new Marker { Section = passages.Count, Start = start, End = start + e.CharacterCount,
                        Onset = elapsed + e.AudioPosition.TotalSeconds, Currency = e.Text.StartsWith("$", StringComparison.Ordinal) });
                };
                synth.Speak(passage);
                var pcm = ReaderPcm(output.ToArray());
                passages.Add(pcm);
                elapsed += pcm.Length / (double)BytesPerSecond;
                textStart += passage.Length + 1;
            }
        }
        for (int i = 0; i < markers.Count; i++)
        {
            var marker = markers[i];
            double next = i + 1 < markers.Count ? markers[i + 1].Onset : elapsed;
            // Onsets do not mark the end of speech, particularly before a paragraph break.
            marker.Until = Math.Min(next, marker.Onset + 0.48);
        }
        return passages;
    }

    private static void Feed(object buffer, IList<byte[]> passages)
    {
        const double deliverySpeed = 3.0;
        var timer = Stopwatch.StartNew();
        Type type = buffer.GetType();
        int sent = 0;
        for (int section = 0; section < passages.Count; section++)
        {
            type.GetMethod("BeginSection", Members).Invoke(buffer, new object[] { section });
            var bytes = passages[section];
            for (int pos = 0; pos < bytes.Length; pos += BytesPerSecond / 10)
            {
                double wait = (sent / (double)BytesPerSecond - 0.8) / deliverySpeed - timer.Elapsed.TotalSeconds;
                if (wait > 0) Thread.Sleep((int)(wait * 1000));
                var chunk = new byte[Math.Min(BytesPerSecond / 10, bytes.Length - pos)];
                Buffer.BlockCopy(bytes, pos, chunk, 0, chunk.Length);
                type.GetMethod("Append", Members).Invoke(buffer, new object[] { chunk });
                sent += chunk.Length;
            }
        }
        type.GetMethod("Finish", Members).Invoke(buffer, null);
    }

    private static void VerifyPcm(Assembly reader, List<byte[]> passages)
    {
        var pcm = passages.SelectMany(section => section).ToArray();
        Type type = reader.GetType("SpeechAudio", true);
        object audio = Create(type, (object)pcm);
        byte[] wave;
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
        {
            var rendering = (Task<byte[]>)type.GetMethod("RenderAsync", Members).Invoke(audio,
                new object[] { 0.0, PlaybackSpeed, timeout.Token });
            wave = rendering.GetAwaiter().GetResult();
        }
        double expected = pcm.Length / (double)BytesPerSecond / PlaybackSpeed;
        double actual = (wave.Length - 44) / (double)BytesPerSecond;
        if (wave.Length < 44 || BitConverter.ToInt32(wave, 24) != 24000 ||
            BitConverter.ToInt32(wave, 40) != wave.Length - 44 || Math.Abs(actual - expected) > 0.15)
            throw new InvalidDataException("The 2.5x PCM output did not match the source speech duration.");
        Console.WriteLine("Production 2.5x audio transform returned {0:F3}s of PCM (expected {1:F3}s).", actual, expected);
    }

    private static int Run(string path, int pollMilliseconds, bool verifyPcm)
    {
        var reader = Assembly.LoadFrom(path);
        var followType = reader.GetType("FollowAlong", true);
        var bufferType = reader.GetType("SpeechBuffer", true);
        var mapType = reader.GetType("ChromeWordMap", true);
        var marks = new List<Marker>();
        var passages = Synthesize(marks);
        if (verifyPcm) VerifyPcm(reader, passages);
        var locate = mapType.GetMethod("Locate", Members);
        var getCue = followType.GetMethod("GetWordCue", Members);
        var sectionAt = bufferType.GetMethod("SectionAt", Members);
        var buffer = Create(bufferType, Fixture.Length);
        string text = string.Join("\n", Fixture);
        var sections = (IList<string>)mapType.GetMethod("Sections", Members).Invoke(null, new object[] { text });
        var map = Create(mapType, text, sections);
        ((Task)followType.GetMethod("WarmUp", Members).Invoke(null, null)).GetAwaiter().GetResult();

        int distant = 0, located = 0;
        using (var follow = (IDisposable)Create(followType, buffer, sections))
        {
            var clock = Stopwatch.StartNew();
            var feeder = Task.Run(() => Feed(buffer, passages));
            double duration = passages.Sum(p => p.Length) / (double)BytesPerSecond;
            while (true)
            {
                // Match the source time the production device clock reports at 2.5x, with zero device output.
                double seconds = (clock.Elapsed.TotalSeconds - 0.3) * PlaybackSpeed;
                if (seconds >= duration) break;
                int current = marks.FindLastIndex(m => m.Onset <= seconds);
                if (current >= 0 && seconds < marks[current].Until)
                {
                    var cue = getCue.Invoke(follow, new object[] { seconds });
                    int section = (int)sectionAt.Invoke(buffer, new object[] { (int)(seconds * BytesPerSecond) });
                    object[] args = { section, cue, -1, -1, -1, -1 };
                    if ((bool)locate.Invoke(map, args))
                    {
                        int start = (int)args[2], end = (int)args[3];
                        int seen = marks.FindIndex(m => m.Section == section && m.Start <= start && m.End >= end && end > start);
                        located++;
                        if (seen < 0 || Math.Abs(seen - current) > 1) distant++;
                        if (seen == current && !marks[current].FirstHighlightMs.HasValue)
                            marks[current].FirstHighlightMs = (seconds - marks[current].Onset) * 1000 / PlaybackSpeed;
                    }
                }
                Thread.Sleep(current < 0 ? 3 : pollMilliseconds);
            }
            feeder.GetAwaiter().GetResult();
        }
        var prose = marks.Where(m => !m.Currency).ToList();
        var delays = prose.Where(m => m.FirstHighlightMs.HasValue).Select(m => m.FirstHighlightMs.Value).OrderBy(ms => ms).ToList();
        if (delays.Count == 0) throw new InvalidOperationException("No recognized words. Check the local English Vosk model.");
        double p95 = delays[(int)Math.Ceiling(delays.Count * 0.95) - 1];
        int amounts = marks.Count(m => m.Currency);
        int matchedAmounts = marks.Count(m => m.Currency && m.FirstHighlightMs.HasValue);
        Console.WriteLine("Timed 2.5x playback with a {0} ms browser cue timer and independent Windows speech word markers.", pollMilliseconds);
        Console.WriteLine("Prose words highlighted during their spoken interval: {0}/{1}; onset delay median {2:F0} ms, p95 {3:F0} ms.",
            delays.Count, prose.Count, delays[delays.Count / 2], p95);
        Console.WriteLine("Distant word jumps: {0}/{1} located samples. Currency tokens with a matching highlight: {2}/{3}.",
            distant, located, matchedAmounts, amounts);
        // The UI cadence can skip very short words at 2.5x; ASR boundaries are approximate.
        return delays.Count >= prose.Count * 0.90 && matchedAmounts == 2 && amounts == 2 &&
            distant == 0 && p95 < 110 ? 0 : 1;
    }

    public static int Main(string[] args)
    {
        try { return Run(Path.GetFullPath(args[0]), int.Parse(args[1]), args.Length == 3 && args[2] == "--verify-pcm"); }
        catch (Exception error) { Console.Error.WriteLine(error.GetBaseException().Message); return 1; }
    }
}
