using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Text.RegularExpressions;

// One immutable OCR snapshot. Match spoken prose to actual OCR boxes before using their screen coordinates.
internal sealed class ScreenshotWordMap
{
    private static readonly Regex Token = new Regex(@"[\p{L}\p{M}\p{N}]+(?:['’][\p{L}\p{M}\p{N}]+)*");
    private readonly PageWords source;
    private readonly PageSection[] sections;
    private readonly PageSection[][] sentences;
    private readonly int[] screenForSource;
    private readonly int[] sourceForScreen;
    private readonly List<VisibleWord> visible = new List<VisibleWord>();
    private readonly bool canScroll;
    private int firstSource;
    private int lastSource;

    private struct VisibleWord
    {
        internal string Key;
        internal Rectangle Bounds;
        internal int Line;
        internal bool WholeWord;
    }

    internal ScreenshotWordMap(IList<string> sections, OcrPageWord[] words, Rectangle crop)
    {
        var script = sections == null ? Array.Empty<string>() : sections.Select(s => s ?? "").ToArray();
        string text = string.Join("\n", script);
        source = new PageWords(text);
        this.sections = source.IndexSections(script);
        sentences = this.sections.Select(s => s.HasWords ? source.Sentences(s) : Array.Empty<PageSection>()).ToArray();
        int count = this.sections.Length == 0 ? 0 : this.sections.Max(s => s.End);
        var keys = new string[count];
        for (int i = 0; i < count; i++) keys[i] = Key(text, source.At(i));

        var bitmap = new Rectangle(Point.Empty, crop.Size);
        foreach (var word in words ?? Array.Empty<OcrPageWord>())
        {
            if (word == null || string.IsNullOrEmpty(word.Text)) continue;
            var bounds = Rectangle.Intersect(bitmap, word.Bounds);
            if (bounds.Width <= 0 || bounds.Height <= 0) continue;
            bounds.Offset(crop.Location);
            var parts = Token.Matches(word.Text);
            foreach (Match part in parts)
                visible.Add(new VisibleWord { Key = Key(word.Text, part), Bounds = bounds, Line = word.Line,
                    WholeWord = parts.Count == 1 });
        }
        var onscreen = visible.Select(word => word.Key).ToArray();
        screenForSource = Enumerable.Repeat(-1, count).ToArray();
        sourceForScreen = Enumerable.Repeat(-1, visible.Count).ToArray();
        // Longer phrases can resolve a repeated short phrase when adjacent words distinguish its occurrence.
        foreach (int width in new[] { 3, 5, 8 })
            MatchPhrases(keys, onscreen, width);
        canScroll = FindVisibleRange();
    }

    private static string Key(string text, Match word)
    {
        string key = word.Value.Replace('’', '\'').ToLowerInvariant();
        if (word.Index > 0 && char.IsDigit(key[0]))
        {
            char sign = text[word.Index - 1];
            if (sign == '+' || sign == '-' || sign == '−') return (sign == '+' ? "+" : "-") + key;
        }
        return key;
    }

    // A phrase must occur once on the screen AND once in the complete spoken reply.
    private void MatchPhrases(string[] script, string[] screen, int width)
    {
        if (width > script.Length || width > screen.Length) return;
        var inScreen = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i + width <= screen.Length; i++)
        {
            var phrase = string.Join(" ", screen, i, width);
            if (phrase.Length < 11 || !phrase.Any(char.IsLetter)) continue;
            bool varied = false;
            for (int j = 1; j < width; j++) varied |= screen[i + j] != screen[i];
            if (!varied) continue;
            inScreen[phrase] = inScreen.ContainsKey(phrase) ? -1 : i;
        }
        var inScript = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i + width <= script.Length; i++)
        {
            string phrase = string.Join(" ", script, i, width);
            int at;
            if (inScreen.TryGetValue(phrase, out at) && at >= 0)
                inScript[phrase] = inScript.ContainsKey(phrase) ? -1 : i;
        }
        foreach (var phrase in inScript)
        {
            if (phrase.Value < 0) continue;
            int at = inScreen[phrase.Key];
            for (int j = 0; j < width; j++)
            {
                Record(screenForSource, phrase.Value + j, at + j);
                Record(sourceForScreen, at + j, phrase.Value + j);
            }
        }
    }

    private static void Record(int[] map, int index, int match)
    {
        if (map[index] == -1) map[index] = match;
        else if (map[index] != match) map[index] = -2;
    }

    private int ScreenIndex(int index)
    {
        int screen = screenForSource[index];
        return screen >= 0 && sourceForScreen[screen] == index ? screen : -1;
    }

    private int CueIndex(int section, string[] context)
    {
        if (section < 0 || section >= sections.Length || !sections[section].HasWords ||
            context == null || context.Length == 0) return -1;
        var normalized = new string[context.Length];
        for (int i = 0; i < context.Length; i++)
        {
            if (string.IsNullOrEmpty(context[i])) continue;
            var parts = Token.Matches(context[i]);
            if (parts.Count == 1) normalized[i] = parts[0].Value;
        }
        int center = normalized.Length / 2;
        if (normalized[center] == null) return -1;
        int target = source.FindWord(normalized, sections[section]);
        if (target < 0) return -1;
        bool preceding = center > 0 && normalized[center - 1] != null && target > 0;
        bool following = center + 1 < normalized.Length && normalized[center + 1] != null && target + 1 < screenForSource.Length;
        if (!preceding && !following) return target;
        if (preceding && SameWord(normalized[center - 1], source.At(target - 1).Value)) return target;
        return following && SameWord(normalized[center + 1], source.At(target + 1).Value) ? target : -1;
    }

    private static bool SameWord(string a, string b)
    {
        return string.Equals(a.Replace('’', '\''), b.Replace('’', '\''), StringComparison.OrdinalIgnoreCase);
    }

    internal PageLocation Locate(int section, string[] context)
    {
        int target = CueIndex(section, context);
        int screen = target < 0 ? -1 : ScreenIndex(target);
        if (screen < 0) return new PageLocation { Problem = "The timed word could not be confirmed on screen." };
        var sentence = sentences[section].First(s => s.Start <= target && target < s.End);
        int first = target, last = target;
        while (first > sentence.Start && screen + first - target > 0 &&
            ScreenIndex(first - 1) == screen + first - target - 1) first--;
        while (last + 1 < sentence.End && screen + last - target + 1 < visible.Count &&
            ScreenIndex(last + 1) == screen + last - target + 1) last++;
        var boxes = new List<Rectangle>();
        for (int i = first; i <= last; i++)
        {
            var word = visible[screen + i - target];
            // OCR may put several words in one box. Its individual word boundaries are unknown.
            if (word.WholeWord) boxes.Add(word.Bounds);
        }
        return new PageLocation { Sentence = boxes.ToArray(),
            Word = visible[screen].WholeWord ? new[] { visible[screen].Bounds } : null };
    }

    private bool FindVisibleRange()
    {
        int first = -1, last = -1, run = 0, longest = 0;
        for (int i = 0; i < visible.Count; i++)
        {
            int at = sourceForScreen[i];
            if (at == -2 || (at >= 0 && screenForSource[at] == -2)) return false;
            if (at < 0 || ScreenIndex(at) != i) continue;
            if (last >= 0 && (at <= sourceForScreen[last] ||
                (visible[i].Line != visible[last].Line && visible[i].Bounds.Bottom < visible[last].Bounds.Top)))
                return false;
            run = last >= 0 && last + 1 == i && sourceForScreen[last] + 1 == at ? run + 1 : 1;
            longest = Math.Max(longest, run);
            if (first < 0) first = i;
            last = i;
        }
        if (longest < 5) return false;
        // Unmatched words at a crop edge might include the cue. Allow for them before proposing a scroll.
        firstSource = sourceForScreen[first] - first;
        lastSource = sourceForScreen[last] + visible.Count - 1 - last;
        return true;
    }

    internal int ScrollDirection(int section, string[] context)
    {
        int target = CueIndex(section, context);
        if (!canScroll || target < 0) return 0;
        return target < firstSource ? -1 : target > lastSource ? 1 : 0;
    }
}
