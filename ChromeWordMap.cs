using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

// The browser and .NET both address strings in UTF-16. Keep offsets in the exact
// passage supplied by the browser, even when the narration is split across lines.
internal sealed class ChromeWordMap
{
    private sealed class Segment
    {
        private static readonly Regex Figure = new Regex(
            @"(?<![\p{L}\p{N}_])(?<parens>\()?(?:[+\-−]\p{Sc}?|\p{Sc}[+\-−]?)?\d+(?:[.,/]\d+)*[%‰]?(?(parens)\))(?![\p{L}\p{N}_])");
        internal readonly int Offset;
        internal readonly string Text;
        internal readonly PageWords Words;
        internal readonly PageSection All;
        internal readonly PageSection[] SentenceForWord;
        internal readonly Match[] FigureForWord;
        private readonly int[] sourceIndices;

        internal Segment(string text, int offset, int[] sourceIndices)
        {
            Text = text;
            Offset = offset;
            this.sourceIndices = sourceIndices;
            Words = new PageWords(text);
            All = new PageSection { Start = 0, End = Words.Count };
            SentenceForWord = new PageSection[Words.Count];
            foreach (var sentence in Words.Sentences(All))
            {
                int first = sentence.Start;
                for (int i = first + 1; i <= sentence.End; i++)
                {
                    if (i < sentence.End && text.IndexOf('\t', Words.At(i - 1).Index,
                        Words.At(i).Index - Words.At(i - 1).Index) < 0) continue;
                    var span = new PageSection { Start = first, End = i };
                    for (int k = first; k < i; k++) SentenceForWord[k] = span;
                    first = i;
                }
            }
            FigureForWord = new Match[Words.Count];
            int word = 0;
            foreach (Match figure in Figure.Matches(text))
            {
                while (word < Words.Count && Words.At(word).Index < figure.Index) word++;
                while (word < Words.Count && Words.At(word).Index < figure.Index + figure.Length) FigureForWord[word++] = figure;
            }
        }

        internal int SourceIndex(int index) { return Offset + (sourceIndices == null ? index : sourceIndices[index]); }
    }

    private readonly Segment[] segments;

    internal static IList<string> Sections(string original)
    {
        var sections = new List<string>();
        if (string.IsNullOrEmpty(original)) return sections;
        foreach (string line in NarrationText.Mask(original).Split(new[] { '\r', '\n', '\u2028', '\u2029' },
            StringSplitOptions.RemoveEmptyEntries))
        {
            string section = NarrationText.WithoutPadding(line).Trim();
            if (section.Length != 0) sections.Add(section);
        }
        return sections;
    }

    internal ChromeWordMap(string original, IList<string> sections)
    {
        segments = Array.Empty<Segment>();
        if (original == null || sections == null) return;
        original = NarrationText.Mask(original);
        bool hasEntities = original.IndexOf(NarrationText.EntityPadding) >= 0;
        var mapped = new Segment[sections.Count];
        int offset = 0;
        for (int i = 0; i < sections.Count; i++)
        {
            string text = sections[i];
            while (offset < original.Length && (char.IsWhiteSpace(original[offset]) ||
                original[offset] == NarrationText.EntityPadding)) offset++;
            if (string.IsNullOrEmpty(text) || text.Length > original.Length - offset) return;
            int start = offset;
            int[] indices = hasEntities ? new int[text.Length + 1] : null;
            for (int n = 0; n < text.Length; n++)
            {
                if (offset >= original.Length || original[offset] != text[n]) return;
                if (indices != null) indices[n] = offset - start;
                offset++;
                while (offset < original.Length && original[offset] == NarrationText.EntityPadding) offset++;
            }
            if (indices != null) indices[text.Length] = offset - start;
            mapped[i] = new Segment(text, start, indices);
        }
        while (offset < original.Length && (char.IsWhiteSpace(original[offset]) ||
            original[offset] == NarrationText.EntityPadding)) offset++;
        if (offset == original.Length) segments = mapped;
    }

    internal bool Locate(int section, WordCue cue, out int start, out int end,
        out int sentenceStart, out int sentenceEnd)
    {
        start = end = sentenceStart = sentenceEnd = -1;
        string[] context = cue.Context;
        if (section < 0 || section >= segments.Length || context == null || context.Length == 0) return false;
        int center = context.Length / 2;
        if (string.IsNullOrEmpty(context[center])) return false;
        var segment = segments[section];
        if (!segment.All.HasWords) return false;

        // The cue index counts recognized words across the entire audio stream.
        // Dropped or expanded spoken words make it unsuitable as a document index.
        bool unknown = context[center] == "[unk]";
        int index = unknown ? BracketedNumber(segment, context, center) :
            segment.Words.FindWord(context, segment.All);
        if (index < 0) return false;
        bool left = index > 0 && center > 0 && !string.IsNullOrEmpty(context[center - 1]);
        bool right = index + 1 < segment.All.End && center + 1 < context.Length && !string.IsNullOrEmpty(context[center + 1]);
        if (!unknown && (left || right) &&
            !(left && EqualWord(segment.Words.At(index - 1).Value, context[center - 1])) &&
            !(right && EqualWord(segment.Words.At(index + 1).Value, context[center + 1]))) return false;

        var word = segment.FigureForWord[index] ?? segment.Words.At(index);
        start = segment.SourceIndex(word.Index);
        end = segment.SourceIndex(word.Index + word.Length);
        var sentence = segment.SentenceForWord[index];
        var first = segment.FigureForWord[sentence.Start] ?? segment.Words.At(sentence.Start);
        sentenceStart = segment.SourceIndex(first.Index);
        var last = segment.FigureForWord[sentence.End - 1] ?? segment.Words.At(sentence.End - 1);
        int limit = last.Index + last.Length;
        while (limit < segment.Text.Length && char.IsPunctuation(segment.Text[limit])) limit++;
        sentenceEnd = segment.SourceIndex(limit);
        return true;
    }

    private static int BracketedNumber(Segment segment, string[] context, int center)
    {
        // Vosk can report the several syllables of one amount as adjacent [unk] cues.
        // Use the known surrounding words and section edges. A decimal figure can
        // span multiple PageWords tokens but describes just one visible value.
        int left = center - 1, right = center + 1;
        while (left >= 0 && context[left] == "[unk]") left--;
        while (right < context.Length && context[right] == "[unk]") right++;
        string before = left < 0 ? null : context[left];
        string after = right >= context.Length ? null : context[right];
        int found = -1;
        for (int i = 0; i < segment.All.End; i++)
        {
            var figure = segment.FigureForWord[i];
            int first = i;
            while (figure != null && i + 1 < segment.All.End && segment.FigureForWord[i + 1] == figure) i++;
            if (first > 0 && (before == null || !EqualWord(segment.Words.At(first - 1).Value, before))) continue;
            if (i + 1 < segment.All.End && (after == null || !EqualWord(segment.Words.At(i + 1).Value, after))) continue;
            if (found >= 0) return -1;
            found = first;
        }
        return found >= 0 && segment.FigureForWord[found] != null ? found : -1;
    }

    private static bool EqualWord(string written, string spoken)
    {
        return string.Equals(written.Replace('’', '\''), spoken.Replace('’', '\''), StringComparison.OrdinalIgnoreCase);
    }
}
