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
    private static double PlaybackSpeed = 2.5;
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
            throw new InvalidDataException("PCM output did not match the source speech duration.");
        Console.WriteLine("Production {2}x audio transform returned {0:F3}s of PCM (expected {1:F3}s).", actual, expected, PlaybackSpeed);
    }

    private static List<byte[]> LocalPassages(Assembly reader, string name, List<Marker> marks, object buffer)
    {
        var result = new List<byte[]>();
        var type = reader.GetType("LocalVoice", true);
        var align = type.GetMethod("GenerateAlignedAsync", Members);
        var timeline = buffer.GetType().GetField("LocalTiming", Members);
        var track = Create(timeline.FieldType);
        timeline.SetValue(buffer, track);
        var publish = track.GetType().GetMethod("Publish", Members);
        string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodexReplyReader", "voices");
        using (var voice = (IDisposable)Create(type, root, name))
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90)))
        {
            var generate = type.GetMethod("GenerateAsync", Members);
            var preload = type.GetMethod("PreloadAsync", Members);
            var startup = Stopwatch.StartNew();
            var first = (Task<bool>)preload.Invoke(voice, null);
            var second = (Task<bool>)preload.Invoke(voice, null);
            if (!first.GetAwaiter().GetResult() || !second.GetAwaiter().GetResult())
                throw new InvalidOperationException("Voice did not preload");
            Console.WriteLine("{0} silent preload {1}ms", name, startup.ElapsedMilliseconds);
            var installed = Path.Combine(root, "hazel-timing-v1", "ready.txt");
            bool requireTiming = name == "hazel" && File.Exists(installed) && File.ReadAllText(installed).Trim() == "1";
            int modelParts = 0;
            double elapsed = 0;
            foreach (string section in Fixture)
            {
                buffer.GetType().GetMethod("BeginSection", Members).Invoke(buffer, new object[] { result.Count });
                var pcm = new List<byte>();
                foreach (string part in (IEnumerable<string>)type.GetMethod("Parts", Members).Invoke(null, new object[] { section }))
                {
                    var clock = Stopwatch.StartNew();
                    Task task;
                    if (result.Count == 0 && pcm.Count == 0)
                    {
                        type.GetMethod("PrepareOpening", Members).Invoke(voice, new object[] { part });
                        var lookup = type.GetMethod("OpeningFor", Members);
                        if (lookup.Invoke(voice, new object[] { part + " changed" }) != null)
                            throw new Exception("Stale opening reused");
                        task = (Task)lookup.Invoke(voice, new object[] { part });
                        task.GetAwaiter().GetResult();
                        Console.WriteLine("Preflight generation and alignment {0}ms", clock.ElapsedMilliseconds);
                        clock.Restart();
                    }
                    else
                    {
                        task = (Task)align.Invoke(voice, new object[] { part, timeout.Token, false });
                        task.GetAwaiter().GetResult();
                    }
                    var clip = task.GetType().GetProperty("Result").GetValue(task, null);
                    var bytes = (byte[])clip.GetType().GetField("Pcm", Members).GetValue(clip);
                    publish.Invoke(track, new[] { buffer, clip });
                    var timings = (System.Collections.IList)clip.GetType().GetField("Marks", Members).GetValue(clip);
                    int cues = timings.Count;
                    if ((bool)clip.GetType().GetField("ModelTimed", Members).GetValue(clip))
                    {
                        modelParts++;
                        double last = 0;
                        foreach (object point in timings)
                        {
                            double begin = (double)point.GetType().GetField("Start", Members).GetValue(point);
                            double endTime = (double)point.GetType().GetField("End", Members).GetValue(point);
                            if (begin < last || endTime <= begin || endTime * BytesPerSecond > bytes.Length + .01)
                                throw new Exception("Direct timing is outside its PCM block.");
                            last = endTime;
                        }
                    }
                    if (cues == 0) throw new Exception("No timing before playback");
                    double seconds = bytes.Length / (double)BytesPerSecond;
                    if (seconds < 0.3 || !bytes.Any(b => b != 0)) throw new InvalidDataException("Empty speech");
                    Console.WriteLine("{0} ready {1:F2}s in {2}ms, {3} cues", name, seconds, clock.ElapsedMilliseconds, cues);
                    pcm.AddRange(bytes);
                }
                // Neural engines provide no independent word markers. Measure section coverage only.
                double end = elapsed + pcm.Count / (double)BytesPerSecond;
                marks.Add(new Marker { Section = result.Count, Onset = elapsed, Until = end, End = section.Length });
                elapsed = end;
                result.Add(pcm.ToArray());
            }
            if (requireTiming && modelParts < Fixture.Length)
                throw new Exception("Installed Hazel model did not return timings for the reference passages.");
            Console.WriteLine("Direct model timing on {0} parts.", modelParts);
            using (var stop = new CancellationTokenSource())
            {
                var cancelled = (Task<byte[]>)generate.Invoke(voice, new object[] { Fixture[0], stop.Token });
                stop.Cancel();
                try { cancelled.GetAwaiter().GetResult(); throw new Exception("Cancellation did not stop synthesis"); }
                catch (OperationCanceledException) { }
                if (!((Task<bool>)preload.Invoke(voice, null)).GetAwaiter().GetResult())
                    throw new InvalidOperationException("Voice did not rewarm after cancellation");
                var fresh = (Task<byte[]>)generate.Invoke(voice, new object[] { "New read.", timeout.Token });
                if (fresh.GetAwaiter().GetResult().Length == 0) throw new Exception("No audio after cancellation");
            }
        }
        return result;
    }

    private static int Run(string path, int pollMilliseconds, bool verifyPcm, bool desktop, string local, bool prealign)
    {
        var reader = Assembly.LoadFrom(path);
        var followType = reader.GetType("FollowAlong", true);
        var bufferType = reader.GetType("SpeechBuffer", true);
        var mapType = reader.GetType("ChromeWordMap", true);
        var marks = new List<Marker>();
        var buffer = Create(bufferType, Fixture.Length);
        var passages = local == null ? Synthesize(marks) : LocalPassages(reader, local, marks, buffer);
        if (prealign && local == null)
        {
            var field = bufferType.GetField("LocalTiming", Members);
            var track = Create(field.FieldType);
            field.SetValue(buffer, track);
            for (int i = 0; i < passages.Count; i++)
            {
                bufferType.GetMethod("BeginSection", Members).Invoke(buffer, new object[] { i });
                var task = (Task)followType.GetMethod("AlignLocalAsync", Members).Invoke(null,
                    new object[] { passages[i], Fixture[i], CancellationToken.None });
                task.GetAwaiter().GetResult();
                var clip = task.GetType().GetProperty("Result").GetValue(task, null);
                field.FieldType.GetMethod("Publish", Members).Invoke(track, new[] { buffer, clip });
            }
        }
        if (prealign || local != null) bufferType.GetMethod("Finish", Members).Invoke(buffer, null);
        var positions = new HashSet<int>();
        if (verifyPcm) VerifyPcm(reader, passages);
        var locate = mapType.GetMethod("Locate", Members);
        var getCue = followType.GetMethod("GetWordCue", Members);
        var sectionAt = bufferType.GetMethod("SectionAt", Members);
        string text = string.Join("\n", Fixture);
        var sections = (IList<string>)mapType.GetMethod("Sections", Members).Invoke(null, new object[] { text });
        var map = Create(mapType, text, sections);
        var wordsType = reader.GetType("PageWords", true);
        var words = Create(wordsType, text, null, null);
        var spans = (Array)wordsType.GetMethod("IndexSections", Members).Invoke(words, new object[] { sections });
        var pageCue = followType.GetMethod("GetPageWordCue", Members);
        var find = wordsType.GetMethod("FindPageWord", Members);
        var token = wordsType.GetMethod("At", Members);
        var figure = wordsType.GetMethod("FigureAt", Members);
        ((Task)followType.GetMethod("WarmUp", Members).Invoke(null, null)).GetAwaiter().GetResult();

        int timed = 0, timedLocated = 0, distant = 0, located = 0, samples = 0, exact = 0;
        using (var follow = (IDisposable)Create(followType, buffer, sections))
        {
            var clock = Stopwatch.StartNew();
            var feeder = local == null && !prealign ? Task.Run(() => Feed(buffer, passages)) : Task.FromResult(true);
            double duration = passages.Sum(p => p.Length) / (double)BytesPerSecond;
            while (true)
            {
                // Sample the simulated source clock without playing system audio.
                double seconds = (clock.Elapsed.TotalSeconds - 0.3) * PlaybackSpeed;
                if (seconds >= duration) break;
                int current = marks.FindLastIndex(m => m.Onset <= seconds);
                if (current >= 0 && seconds < marks[current].Until)
                {
                    samples++;
                    bool hasTiming = false;
                    int section = (int)sectionAt.Invoke(buffer, new object[] { (int)(seconds * BytesPerSecond) });
                    int start = -1, end = -1;
                    if (desktop)
                    {
                        var cue = pageCue.Invoke(follow, new object[] { seconds, PlaybackSpeed, section });
                        var context = cue.GetType().GetField("Context", Members).GetValue(cue);
                        hasTiming = context != null && !(bool)cue.GetType().GetField("BetweenWords", Members).GetValue(cue);
                        if (hasTiming) timed++;
                        int index = context == null ? -1 : (int)find.Invoke(words, new[] { context, spans.GetValue(section) });
                        if (index >= 0)
                        {
                            var offset = new object[] { index };
                            var match = (System.Text.RegularExpressions.Match)(figure.Invoke(words, offset) ?? token.Invoke(words, offset));
                            start = match.Index;
                            end = start + match.Length;
                        }
                    }
                    else
                    {
                        var cue = getCue.Invoke(follow, new object[] { seconds });
                        object[] args = { section, cue, -1, -1, -1, -1 };
                        if ((bool)locate.Invoke(map, args)) { start = (int)args[2]; end = (int)args[3]; }
                    }
                    if (end > start)
                    {
                        if (hasTiming) timedLocated++;
                        positions.Add(start);
                        int seen = marks.FindIndex(m => m.Section == section && m.Start <= start && m.End >= end && end > start);
                        located++;
                        if (seen == current) exact++;
                        if (seen < 0 || Math.Abs(seen - current) > 1) distant++;
                        if (seen == current && !marks[current].FirstHighlightMs.HasValue)
                            marks[current].FirstHighlightMs = (seconds - marks[current].Onset) * 1000 / PlaybackSpeed;
                    }
                }
                Thread.Sleep(current < 0 ? 3 : pollMilliseconds);
            }
            feeder.GetAwaiter().GetResult();
        }
        if (local != null)
        {
            Console.WriteLine("{0} at {1}x: {2}/{3} samples located, {4} distinct offsets.", local, PlaybackSpeed, located, samples, positions.Count);
            if (desktop) Console.WriteLine("Mapped {0}/{1} active cue samples.", timedLocated, timed);
            return samples > 0 && located > samples * 0.80 && positions.Count >= (desktop ? 54 : 35) && (!desktop || (timed > 0 && timedLocated >= timed * 0.98)) ? 0 : 1;
        }
        var prose = marks.Where(m => !m.Currency).ToList();
        var delays = prose.Where(m => m.FirstHighlightMs.HasValue).Select(m => m.FirstHighlightMs.Value).OrderBy(ms => ms).ToList();
        if (delays.Count == 0) throw new InvalidOperationException("No recognized words. Check the local English Vosk model.");
        double p95 = delays[(int)Math.Ceiling(delays.Count * 0.95) - 1];
        int amounts = marks.Count(m => m.Currency);
        int matchedAmounts = marks.Count(m => m.Currency && m.FirstHighlightMs.HasValue);
        Console.WriteLine("Timed {0}x {1} at {2} ms against Windows speech markers. Exact samples {3}/{4}, blank {5}.",
            PlaybackSpeed, desktop ? "desktop" : "browser", pollMilliseconds, exact, samples, samples-located);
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
        bool desktop = args.Contains("--desktop");
        if (desktop) PlaybackSpeed = 2.0;
        try { return Run(Path.GetFullPath(args[0]), int.Parse(args[1]), args.Contains("--verify-pcm"), desktop,
            args.FirstOrDefault(a => new[] { "piper", "hazel", "willow", "ivy" }.Contains(a)), args.Contains("--prealign")); }
        catch (Exception error) { Console.Error.WriteLine(error.GetBaseException().Message); return 1; }
    }
}
