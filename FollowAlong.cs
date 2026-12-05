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
    internal readonly string[] Context;
    internal readonly double StartSeconds;

    internal WordCue(int index, string[] context, double startSeconds = 0)
    {
        this.index = index;
        Context = context;
        StartSeconds = startSeconds;
    }

    internal bool IsSameWord(WordCue other)
    {
        // The recognizer can revise the words around the current one as more audio arrives.
        return Context != null && other.Context != null && index == other.index &&
            string.Equals(Context[Context.Length / 2], other.Context[other.Context.Length / 2], StringComparison.Ordinal);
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
    private sealed class TimedWord
    {
        internal string Text;
        internal double Start, End;
    }

    private static readonly Lazy<Task<IntPtr>> Model = new Lazy<Task<IntPtr>>(() => Task.Run(() => Vosk.LoadModel()));
    private static readonly Regex ScriptWord = new Regex(@"[a-z]+(?:'[a-z]+)*");
    private readonly object sync = new object();
    private readonly List<TimedWord> words = new List<TimedWord>();
    private readonly List<TimedWord> partial = new List<TimedWord>();
    private readonly CancellationTokenSource cancellation = new CancellationTokenSource();
    private readonly Task worker;
    private bool unavailable;

    internal static Task WarmUp() { return Model.Value; }

    internal FollowAlong(SpeechBuffer audio, IList<string> script = null)
    {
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

    internal WordCue GetWordCue(double seconds)
    {
        lock (sync)
        {
            int count = words.Count + partial.Count;
            if (count == 0) return default(WordCue);
            int index = CurrentWord(seconds, count);
            var current = WordAt(index);
            if (seconds < current.Start || seconds >= current.End) return default(WordCue);

            const int radius = 4;
            var context = new string[2 * radius + 1];
            for (int offset = -radius; offset <= radius; offset++)
                if (index + offset >= 0 && index + offset < count)
                    context[offset + radius] = WordAt(index + offset).Text;
            return new WordCue(index, context, current.Start);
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
        var result = json.Deserialize<Dictionary<string, object>>(Marshal.PtrToStringAnsi(response));
        object value;
        var entries = result.TryGetValue(final ? "result" : "partial_result", out value) ? value as System.Collections.IEnumerable : null;
        lock (sync)
        {
            partial.Clear();
            if (entries == null) return;
            var destination = final ? words : partial;
            foreach (var entry in entries)
            {
                var row = (Dictionary<string, object>)entry;
                destination.Add(new TimedWord { Text = (string)row["word"], Start = Convert.ToDouble(row["start"]), End = Convert.ToDouble(row["end"]) });
            }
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
