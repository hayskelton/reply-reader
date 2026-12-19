using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

// The browser and .NET both address strings in UTF-16. Keep offsets in the exact
// passage supplied by the browser, even when the narration is split across lines.
internal sealed class ChromeWordMap
{
    private sealed class Segment
    {
        internal readonly int Offset;
        internal readonly string Text;
        internal readonly PageWords Words;
        internal readonly PageSection All;
        internal readonly PageSection[] SentenceForWord;

        internal Segment(string text, int offset)
        {
            Text = text;
            Offset = offset;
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
        }

        internal int SourceIndex(int index) { return Offset + index; }
    }

    private readonly Segment[] segments;

    internal static IList<string> Sections(string original)
    {
        var sections = new List<string>();
        if (string.IsNullOrEmpty(original)) return sections;
        foreach (string line in NarrationText.Mask(original).Split(new[] { '\r', '\n', '\u2028', '\u2029' },
            StringSplitOptions.RemoveEmptyEntries))
        {
            string section = line.Trim();
            if (section.Length != 0) sections.Add(section);
        }
        return sections;
    }

    internal ChromeWordMap(string original, IList<string> sections)
    {
        segments = Array.Empty<Segment>();
        if (original == null || sections == null) return;
        original = NarrationText.Mask(original);
        var mapped = new Segment[sections.Count];
        int offset = 0;
        for (int i = 0; i < sections.Count; i++)
        {
            string text = sections[i];
            while (offset < original.Length && char.IsWhiteSpace(original[offset])) offset++;
            if (string.IsNullOrEmpty(text) || text.Length > original.Length - offset ||
                string.CompareOrdinal(original, offset, text, 0, text.Length) != 0) return;
            mapped[i] = new Segment(text, offset);
            offset += text.Length;
        }
        while (offset < original.Length && char.IsWhiteSpace(original[offset])) offset++;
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
        int index = segment.Words.FindWord(context, segment.All);
        if (index < 0) return false;
        bool left = index > 0 && center > 0 && !string.IsNullOrEmpty(context[center - 1]);
        bool right = index + 1 < segment.All.End && center + 1 < context.Length && !string.IsNullOrEmpty(context[center + 1]);
        if (!unknown && (left || right) &&
            !(left && EqualWord(segment.Words.At(index - 1).Value, context[center - 1])) &&
            !(right && EqualWord(segment.Words.At(index + 1).Value, context[center + 1]))) return false;

        var word = segment.Words.FigureAt(index) ?? segment.Words.At(index);
        start = segment.SourceIndex(word.Index);
        end = segment.SourceIndex(word.Index + word.Length);
        var sentence = segment.SentenceForWord[index];
        var first = segment.Words.FigureAt(sentence.Start) ?? segment.Words.At(sentence.Start);
        sentenceStart = segment.SourceIndex(first.Index);
        var last = segment.Words.FigureAt(sentence.End - 1) ?? segment.Words.At(sentence.End - 1);
        int limit = last.Index + last.Length;
        while (limit < segment.Text.Length && char.IsPunctuation(segment.Text[limit])) limit++;
        sentenceEnd = segment.SourceIndex(limit);
        return true;
    }

    private static bool EqualWord(string written, string spoken)
    {
        return string.Equals(written.Replace('’', '\''), spoken.Replace('’', '\''), StringComparison.OrdinalIgnoreCase);
    }
}
