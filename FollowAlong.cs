using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

internal struct WordCue
{
    private readonly int index;
    internal int Index { get { return index; } }
    internal readonly string[] Context;
    internal readonly double StartSeconds;
    internal int Ordinal;
    internal bool BetweenWords;
    internal bool Estimated;

    internal WordCue(int index, string[] context, double startSeconds = 0)
    {
        this.index = index;
        Context = context;
        StartSeconds = startSeconds;
        Ordinal = 0;
        BetweenWords = false;
        Estimated = false;
    }

    internal bool IsSameWord(WordCue other)
    {
        // The recognizer can revise the words around the current one as more audio arrives.
        return Context != null && other.Context != null && index == other.index &&
            string.Equals(Context[Context.Length / 2], other.Context[other.Context.Length / 2], StringComparison.Ordinal);
    }
}

// Ten millisecond mean absolute levels from the very same mono samples sent
// to the recognizer. No second copy of the recording is needed.
internal sealed class VoiceEnvelope
{
    private readonly List<int> levels = new List<int>();
    private int sum, used;

    internal void Append(short[] samples, int count)
    {
        for (int i = 0; i < count; i++)
        {
            sum += Math.Abs((int)samples[i]);
            if (++used < 160) continue;
            levels.Add(sum / 160);
            sum = used = 0;
        }
    }

    // Prefer a distinct 20 ms trough between voiced regions. Never move
    // a recognized onset or infer a new word from a pause alone.
    internal double Boundary(double left, double expected, double right)
    {
        double radius = Math.Min(.09, .35 * Math.Min(expected - left, right - expected));
        int lo = (int)Math.Ceiling((expected - radius) * 100);
        int hi = (int)Math.Floor((expected + radius) * 100);
        if (lo < 5 || hi + 5 > levels.Count || hi <= lo) return expected;
        double best = double.MaxValue, boundary = expected;
        for (int i = lo; i <= hi; i++)
        {
            int before = (levels[i-5] + levels[i-4] + levels[i-3]) / 3;
            int after = (levels[i+2] + levels[i+3] + levels[i+4]) / 3;
            int flank = Math.Min(before, after);
            double low = (levels[i-1] + levels[i]) * .5;
            if (flank < 100 || low > flank * .30) continue;
            double score = low / flank + Math.Abs(i * .01 - expected);
            if (score >= best) continue;
            boundary = i * .01;
            best = score;
        }
        return boundary;
    }
}

// Vosk can collapse several names into one unknown interval. Bound it by
// two recognized words on each side in this section. Never interpolate
// across punctuation, numbers, a second possible match or an open end.
internal sealed class ScriptGap
{
    private static readonly Regex Token = new Regex(@"[a-z]+(?:'[a-z]+)*|[^ \t]");
    private readonly string[] tokens;
    internal ScriptGap(string section)
    {
        var matches = Token.Matches(section.ToLowerInvariant().Replace('’', '\''));
        tokens = new string[matches.Count];
        for (int i = 0; i < matches.Count; i++) tokens[i] = matches[i].Value;
    }

    internal WordCue At(string a, string b, string c, string d, double start, double end, double now, int index,
        VoiceEnvelope envelope = null)
    {
        if (now < start || now >= end || end - start > 2.4) return default(WordCue);
        int first = -1, limit = -1;
        for (int i = 2; i + 2 < tokens.Length; i++)
        {
            if (tokens[i - 2] != a || tokens[i - 1] != b) continue;
            for (int j = i + 1; j <= i + 4 && j + 1 < tokens.Length; j++)
            {
                char ch = tokens[j - 1][0];
                if (ch < 'a' || ch > 'z') break;
                if (tokens[j] != c || tokens[j + 1] != d) continue;
                if (first >= 0) return default(WordCue);
                first = i;
                limit = j;
            }
        }
        if (first < 0 || limit - first < 2 || end - start < .09 * (limit - first)) return default(WordCue);

        // Weight longer words more, with a base duration for short words.
        int total = 0, elapsed = 0;
        for (int i = first; i < limit; i++) total += 4 + tokens[i].Length;
        double onset = start;
        for (int i = first; i < limit; i++)
        {
            elapsed += 4 + tokens[i].Length;
            double stop = start + (end - start) * elapsed / total;
            if (envelope != null && i + 1 < limit)
            {
                double next = stop + (end - start) * (4 + tokens[i + 1].Length) / total;
                stop = envelope.Boundary(onset, stop, next);
            }
            if (now >= stop) { onset = stop; continue; }
            var context = new string[9];
            for (int j = Math.Max(first - 2, i - 4); j <= Math.Min(limit + 1, i + 4); j++)
                context[4 + j - i] = tokens[j];
            return new WordCue(-1 - index * 4 - (i - first), context, onset) { Estimated = true };
        }
        return default(WordCue);
    }
}

internal sealed class FollowDiagnostics
{
    private const long StableMilliseconds = 1250;
    private readonly Action<string, string> write;
    private string candidate;
    private string reported;
    private long candidateSince;

    internal FollowDiagnostics(Action<string, string> write)
    {
        this.write = write;
    }

    internal void Observe(string problem, long milliseconds)
    {
        if (candidate != problem)
        {
            candidate = problem;
            candidateSince = milliseconds;
            return;
        }
        if (reported == problem || milliseconds - candidateSince < StableMilliseconds) return;

        reported = problem;
        if (problem == null) write("Follow-along recovered", "Tracking resumed.");
        else write("Follow-along issue", problem);
    }

    internal void Suspend() { candidate = reported; }

    internal void Reset()
    {
        candidate = null;
        reported = null;
    }
}

internal sealed class FollowAlong : IDisposable
{
    internal sealed class TimedWord
    {
        internal string Text;
        internal double Start, End;
        internal int Ordinal;
    }

    private static readonly Lazy<Task<IntPtr>> Model = new Lazy<Task<IntPtr>>(() => Task.Run(() => Vosk.LoadModel()));
    private static readonly Regex ScriptWord = new Regex(@"[a-z]+(?:'[a-z]+)*");
    private readonly object sync = new object();
    private readonly List<TimedWord> words = new List<TimedWord>();
    private readonly List<TimedWord> partial = new List<TimedWord>();
    private readonly CancellationTokenSource cancellation = new CancellationTokenSource();
    private readonly Task worker;
    private readonly SpeechBuffer audio;
    private bool unavailable;
    private readonly IList<string> script;
    private int gapSection = -1;
    private ScriptGap gap;
    private readonly VoiceEnvelope envelope = new VoiceEnvelope();

    internal static Task WarmUp() { return Model.Value; }

    // A local sentence is complete before it reaches the audio device. Finalize
    // its alignment once, then keep these timestamps stable across seeks.
    internal sealed class LocalClip
    {
        internal byte[] Pcm;
        internal bool ModelTimed;
        internal int TokenCount;
        internal readonly List<TimedWord> Marks = new List<TimedWord>();
    }

    internal sealed class LocalTimeline
    {
        internal readonly List<TimedWord> Marks = new List<TimedWord>();
        internal readonly VoiceEnvelope Energy = new VoiceEnvelope();
        private int section = -1, tokenOffset;
        internal void Publish(SpeechBuffer buffer, LocalClip clip)
        {
            double start = buffer.BufferedSeconds;
            var samples = new short[clip.Pcm.Length / 3];
            int count = Downsample(clip.Pcm, clip.Pcm.Length, samples);
            int current = buffer.SectionAt((int)Math.Round(start * SpeechAudio.BytesPerSecond));
            lock (Marks)
            {
                if (section != current) { section = current; tokenOffset = 0; }
                Energy.Append(samples, count);
                foreach (var mark in clip.Marks)
                    Marks.Add(new TimedWord { Text = mark.Text, Start = start + mark.Start, End = start + mark.End,
                        Ordinal = clip.ModelTimed && tokenOffset >= 0 ? tokenOffset + mark.Ordinal : 0 });
                // Recognition cannot supply reliable ordinals. The script still
                // tells us where the next model-timed clip starts in this section.
                tokenOffset = clip.TokenCount > 0 && tokenOffset >= 0 ? tokenOffset + clip.TokenCount : -1;
            }
            buffer.Append(clip.Pcm);
        }
    }

    internal static Task<LocalClip> AlignLocalAsync(byte[] pcm, string text, CancellationToken token)
    {
        return Task.Run(async () => {
            var clip = new LocalClip { Pcm = pcm, TokenCount = new PageWords(text).Count };
            IntPtr recognizer = IntPtr.Zero;
            try
            {
                IntPtr model = await Model.Value.ConfigureAwait(false);
                if (model == IntPtr.Zero) return clip;
                token.ThrowIfCancellationRequested();
                var json = new JavaScriptSerializer();
                var grammar = BuildGrammar(new[] { text }, json);
                if (grammar != null) recognizer = Vosk.vosk_recognizer_new_grm(model, 16000, grammar);
                if (recognizer == IntPtr.Zero) recognizer = Vosk.vosk_recognizer_new(model, 16000);
                if (recognizer == IntPtr.Zero) return clip;
                Vosk.vosk_recognizer_set_words(recognizer, 1);
                var samples = new short[pcm.Length / 3];
                int count = Downsample(pcm, pcm.Length, samples);
                if (count == 0 || Vosk.vosk_recognizer_accept_waveform_s(recognizer, samples, count) < 0) return clip;
                token.ThrowIfCancellationRequested();
                ParseWords(json, Vosk.vosk_recognizer_final_result(recognizer), true, clip.Marks);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception) { clip.Marks.Clear(); } // Timing failure must never block speech.
            finally { if (recognizer != IntPtr.Zero) Vosk.vosk_recognizer_free(recognizer); }
            return clip;
        }, token);
    }

    internal FollowAlong(SpeechBuffer audio, IList<string> script = null)
    {
        this.audio = audio;
        this.script = script;
        if (audio.LocalTiming != null)
        {
            words = audio.LocalTiming.Marks;
            sync = words;
            envelope = audio.LocalTiming.Energy;
            worker = Task.CompletedTask;
            return;
        }
        var token = cancellation.Token;
        worker = Task.Run(() => ListenAsync(audio, script, token));
    }

    internal bool TryGetLine(double seconds, out string[] line, out int highlight)
    {
        lock (sync)
        {
            line = null;
            highlight = -1;
            int count = words.Count + partial.Count;
            if (count == 0) return false;

            const int lineSize = 6;
            int word = CurrentWord(seconds, count);
            int start = word / lineSize * lineSize;
            line = new string[Math.Min(lineSize, count - start)];
            for (int index = 0; index < line.Length; index++) line[index] = WordAt(start + index).Text;
            var current = WordAt(word);
            if (seconds >= current.Start && seconds < current.End) highlight = word - start;
            return true;
        }
    }

    internal double? SentenceOnset(string rest, double previous, double end, double expected)
    {
        var tokens = ScriptWord.Matches(rest.ToLowerInvariant());
        if (tokens.Count == 0) return null;
        double? best = null;
        double score = double.MinValue;
        lock (sync)
        {
            int count = words.Count + partial.Count;
            if (count == 0) return null;
            for (int i = CurrentWord(previous, count); i < count; i++)
            {
                var word = WordAt(i);
                if (word.Start >= end) break;
                if (word.Start <= previous + .12 || word.Text != tokens[0].Value) continue;
                int matches = 1;
                while (matches < Math.Min(4, tokens.Count) && i + matches < count &&
                    WordAt(i + matches).Text == tokens[matches].Value) matches++;
                if (matches < 2 && tokens.Count > 1) continue;
                double value = matches * 2 - Math.Abs(word.Start - expected);
                if (value <= score) continue;
                score = value;
                best = Math.Max(previous + .01, word.Start - .04);
            }
        }
        return best;
    }

    internal WordCue GetWordCue(double seconds)
    {
        return GetPageWordCue(seconds, 0, -1);
    }

    internal static bool BridgeGap(double end, double nextStart, double speed, double sectionEnd)
    {
        return speed > 0 && nextStart > end && nextStart < sectionEnd && nextStart - end <= 0.080 * speed;
    }

    private const double HalfPcmSampleSeconds = 0.5 / 24000;
    private bool BeforeSectionOnSampleGrid(double seconds, int section)
    {
        double? start = audio.GeneratedSectionSeconds(section);
        return !start.HasValue || seconds + HalfPcmSampleSeconds < start.Value;
    }

    internal WordCue GetPageWordCue(double seconds, double speed, int section)
    {
        lock (sync)
        {
            int count = words.Count + partial.Count;
            if (count == 0) return default(WordCue);
            int index = CurrentWord(seconds, count);
            var current = WordAt(index);
            if (seconds < current.Start) return default(WordCue);
            if (audio.LocalTiming != null && section >= 0 &&
                BeforeSectionOnSampleGrid(current.Start, section))
                return default(WordCue);
            bool between = seconds >= current.End;
            if (between)
            {
                // Bridge only a known, short pause inside the same section. The
                // next onset still switches words immediately, even at high speed.
                if (speed <= 0 || section < 0 || index + 1 >= count ||
                    BeforeSectionOnSampleGrid(current.Start, section) ||
                    !BridgeGap(current.End, WordAt(index + 1).Start, speed,
                        audio.GeneratedSectionSeconds(section + 1) ?? double.MaxValue))
                    return default(WordCue);
            }

            if (!between && current.Text == "[unk]" && script != null && section >= 0 && section < script.Count)
            {
                int first = index, last = index;
                while (first > 0 && WordAt(first - 1).Text == "[unk]" && index - first < 3) first--;
                while (last + 1 < count && WordAt(last + 1).Text == "[unk]" && last - index < 3) last++;
                if (first >= 2 && last + 2 < count && last - first <= 2 &&
                    WordAt(first - 2).Start >= (audio.GeneratedSectionSeconds(section) ?? double.MaxValue) &&
                    WordAt(last + 2).Start < (audio.GeneratedSectionSeconds(section + 1) ?? double.MaxValue))
                {
                    if (gapSection != section)
                    {
                        gap = new ScriptGap(script[section]);
                        gapSection = section;
                    }
                    var estimated = gap.At(WordAt(first - 2).Text, WordAt(first - 1).Text,
                        WordAt(last + 1).Text, WordAt(last + 2).Text,
                        WordAt(first).Start, WordAt(last).End, seconds, first, envelope);
                    if (estimated.Estimated) return estimated;
                }
            }
            var cue = Cue(index, count);
            cue.BetweenWords = between;
            return cue;
        }
    }

    private WordCue Cue(int index, int count)
    {
        const int radius = 4;
        var context = new string[2 * radius + 1];
        for (int offset = -radius; offset <= radius; offset++)
            if (index + offset >= 0 && index + offset < count)
                context[offset + radius] = WordAt(index + offset).Text;
        return new WordCue(index, context, WordAt(index).Start) { Ordinal = WordAt(index).Ordinal };
    }

    internal WordCue UpcomingWord(double seconds, double speed, int section, int offset, out int nextSection)
    {
        lock (sync)
        {
            nextSection = section;
            int count = words.Count + partial.Count;
            if (count == 0 || offset < 1 || section < 0) return default(WordCue);
            int next = CurrentWord(seconds, count) + offset;
            if (seconds < WordAt(0).Start) next--;
            if (next >= count) return default(WordCue);
            double onset = WordAt(next).Start;
            double horizon = audio.LocalTiming == null ? .18 : 2.4;
            if (onset <= seconds || onset - seconds > horizon * speed) return default(WordCue);
            while (!BeforeSectionOnSampleGrid(onset, nextSection + 1))
                nextSection++;
            return Cue(next, count);
        }
    }

    private int CurrentWord(double seconds, int count)
    {
        int low = 0, high = count;
        while (low < high)
        {
            int middle = low + (high - low) / 2;
            if (WordAt(middle).Start <= seconds) low = middle + 1;
            else high = middle;
        }
        return Math.Max(0, low - 1);
    }

    private TimedWord WordAt(int index) { return index < words.Count ? words[index] : partial[index - words.Count]; }

    internal bool Unavailable { get { lock (sync) return unavailable; } }

    internal bool TimingIsBehind(double seconds)
    {
        lock (sync)
        {
            int count = words.Count + partial.Count;
            return count == 0 || seconds > WordAt(count - 1).End + 1.5;
        }
    }

    private async Task ListenAsync(SpeechBuffer audio, IList<string> script, CancellationToken token)
    {
        IntPtr recognizer = IntPtr.Zero;
        try
        {
            IntPtr model = await Model.Value.ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (model == IntPtr.Zero) { lock (sync) unavailable = true; return; }
            var json = new JavaScriptSerializer();
            byte[] grammar = BuildGrammar(script, json);
            if (grammar != null) recognizer = Vosk.vosk_recognizer_new_grm(model, 16000, grammar);
            if (recognizer == IntPtr.Zero) recognizer = Vosk.vosk_recognizer_new(model, 16000);
            if (recognizer == IntPtr.Zero) { lock (sync) unavailable = true; return; }
            Vosk.vosk_recognizer_set_words(recognizer, 1);
            Vosk.vosk_recognizer_set_partial_words(recognizer, 1);

            var input = new byte[SpeechAudio.BytesPerSecond / 10];
            var samples = new short[input.Length / 3];
            int offset = 0, filled = 0;
            for (;;)
            {
                int received = await audio.ReadAsync(offset, input, filled, input.Length - filled, token).ConfigureAwait(false);
                offset += received;
                filled += received;
                if (received != 0 && filled < input.Length) continue;
                int count = Downsample(input, filled, samples);
                if (count > 0)
                {
                    if (script != null) lock (sync) envelope.Append(samples, count);
                    int status = Vosk.vosk_recognizer_accept_waveform_s(recognizer, samples, count);
                    if (status < 0) throw new InvalidDataException("Could not time the audio.");
                    Update(json, status == 1 ? Vosk.vosk_recognizer_result(recognizer) : Vosk.vosk_recognizer_partial_result(recognizer), status == 1);
                }
                if (received == 0) break;
                filled = 0;
            }
            Update(json, Vosk.vosk_recognizer_final_result(recognizer), true);
        }
        catch (OperationCanceledException) { }
        catch (Exception) { lock (sync) unavailable = true; }
        finally { if (recognizer != IntPtr.Zero) Vosk.vosk_recognizer_free(recognizer); }
    }

    private static byte[] BuildGrammar(IList<string> script, JavaScriptSerializer json)
    {
        if (script == null) return null;
        var phrases = new List<string>();
        int totalWords = 0;
        int letters = 0, scriptLetters = 0;
        foreach (string section in script)
        {
            if (section.Length > 12000) return null;
            var tokens = ScriptWord.Matches(section.Replace('’', '\'').ToLowerInvariant());
            foreach (char character in section)
                if (char.IsLetter(character)) letters++;
            foreach (Match token in tokens) scriptLetters += token.Length;
            totalWords += tokens.Count;
            if (totalWords > 1400) return null;
            for (int start = 0; start < tokens.Count; start += 10)
            {
                // Overlap adjacent snippets so they retain the phrase at their boundary.
                var phrase = new StringBuilder();
                for (int index = start; index < Math.Min(start + 12, tokens.Count); index++)
                {
                    if (phrase.Length > 0) phrase.Append(' ');
                    phrase.Append(tokens[index].Value);
                }
                phrases.Add(phrase.ToString());
            }
        }
        if (totalWords < 4 || scriptLetters < letters * 0.75) return null;
        phrases.Add("[unk]");
        return Encoding.UTF8.GetBytes(json.Serialize(phrases) + "\0");
    }

    private static int Downsample(byte[] input, int count, short[] samples)
    {
        // 24 kHz to 16 kHz, with each output sample covering part of a three-sample group.
        int output = 0;
        for (int index = 0; index + 5 < count; index += 6)
        {
            int first = BitConverter.ToInt16(input, index);
            int middle = BitConverter.ToInt16(input, index + 2);
            int last = BitConverter.ToInt16(input, index + 4);
            samples[output++] = (short)((first * 2 + middle) / 3);
            samples[output++] = (short)((middle + last * 2) / 3);
        }
        return output;
    }

    private void Update(JavaScriptSerializer json, IntPtr response, bool final)
    {
        lock (sync)
        {
            partial.Clear();
            ParseWords(json, response, final, final ? words : partial);
        }
    }

    private static void ParseWords(JavaScriptSerializer json, IntPtr response, bool final, List<TimedWord> destination)
    {
        var result = json.Deserialize<Dictionary<string, object>>(Marshal.PtrToStringAnsi(response));
        object value;
        var entries = result.TryGetValue(final ? "result" : "partial_result", out value) ? value as System.Collections.IEnumerable : null;
        if (entries == null) return;
        foreach (var entry in entries)
        {
            var row = (Dictionary<string, object>)entry;
            destination.Add(new TimedWord { Text = (string)row["word"], Start = Convert.ToDouble(row["start"]), End = Convert.ToDouble(row["end"]) });
        }
    }

    public void Dispose()
    {
        cancellation.Cancel();
        worker.ContinueWith(ignored => cancellation.Dispose(), TaskScheduler.Default);
    }

    private static class Vosk
    {
        private const string Library = "libvosk.dll";

        internal static IntPtr LoadModel()
        {
            try
            {
                string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "CodexReplyReader", "follow-along");
                // Resolve the recognizer's private DLL dependencies without modifying PATH.
                if (LoadLibraryEx(Path.Combine(folder, Library), IntPtr.Zero, 0x1100) == IntPtr.Zero) return IntPtr.Zero;
                vosk_set_log_level(-1);
                return vosk_model_new(Path.Combine(folder, "vosk-model-small-en-us-0.15"));
            }
            catch (Exception) { return IntPtr.Zero; }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr LoadLibraryEx(string fileName, IntPtr reserved, uint flags);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern void vosk_set_log_level(int level);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr vosk_model_new(string path);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern IntPtr vosk_recognizer_new(IntPtr model, float sampleRate);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern IntPtr vosk_recognizer_new_grm(IntPtr model, float sampleRate, byte[] grammar);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern void vosk_recognizer_set_words(IntPtr recognizer, int words);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern void vosk_recognizer_set_partial_words(IntPtr recognizer, int words);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int vosk_recognizer_accept_waveform_s(IntPtr recognizer, short[] data, int length);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern IntPtr vosk_recognizer_result(IntPtr recognizer);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern IntPtr vosk_recognizer_partial_result(IntPtr recognizer);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern IntPtr vosk_recognizer_final_result(IntPtr recognizer);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern void vosk_recognizer_free(IntPtr recognizer);
    }
}
