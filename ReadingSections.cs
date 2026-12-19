using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

internal static class ReadingSections
{
    private static readonly Regex Heading = new Regex(@"^[ \t]*#{1,6}(?:[ \t]+|$)");
    private static readonly Regex ListItem = new Regex(@"^[ \t]*(?:[-+*\u2022\u2023\u2043\u25AA\u25CB\u25CF\u25E6]|\d+[.)])[ \t]+(?:\[[xX ]\][ \t]+)?");
    private static readonly Regex Quote = new Regex(@"^[ \t]*(?:>[ \t]*)+");
    private static readonly Regex Fence = new Regex(@"^\s*(`{3,}|~{3,})(.*)$");
    private static readonly Regex Rule = new Regex(@"^\s*(?:=+|(?:-\s*){3,}|(?:\*\s*){3,}|(?:_\s*){3,})\s*$");
    internal static readonly Regex BareLink = new Regex(
        @"<?(?:https?://|file:///|codex://|plugin://|app://|www\.)[^\s<>]+?(?=[,.;:!?]*(?:\s|>|$))>?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex HiddenMarkup = new Regex(
        @"<oai-mem-citation>[\s\S]*?</oai-mem-citation>|^[ \t]*::(?:code-comment|browser-complete|created-thread)\{[^\r\n]*\}[ \t]*$|\uE200[^\r\n]*?\uE201",
        RegexOptions.Multiline | RegexOptions.CultureInvariant);
    private static readonly Regex ReferenceCue = new Regex(
        @"^\s*(?:source(?:s)?|reference(?:s)?|see(?: also)?|supporting (?:links?|documents?))[^\p{L}\p{N}]*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex InlineStyle = new Regex(
        @"(?<!\w)(?<mark>\*{1,3}|_{1,3}|~~)(?=\S)(?<prose>.+?)(?<=\S)\k<mark>(?!\w)");
    private static readonly Regex InlineCode = new Regex(@"([\x60]+)([^\r\n]*?)\1");
    private static readonly Regex ContainsWords = new Regex(@"[\p{L}\p{N}]");
    private static readonly Regex SentenceEnd = new Regex(@"[.!?](?:[""”’')\]]+)?(?=\s|$)");
    private static readonly Regex Abbreviation = new Regex(
        @"(?:\b(?:Mr|Mrs|Ms|Dr|Prof|St|vs|etc|e\.g|i\.e|a\.m|p\.m)|\b[A-Z])\.$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static bool EndsThought(string text)
    {
        text = text.TrimEnd();
        return SentenceBreaks(text).Any(end => end == text.Length);
    }

    internal static IEnumerable<int> SentenceBreaks(string text)
    {
        int start = 0;
        foreach (Match end in SentenceEnd.Matches(text))
        {
            if (text[end.Index] == '.' && Abbreviation.IsMatch(text.Substring(Math.Max(start, end.Index - 12),
                Math.Min(12, end.Index - start) + 1))) continue;
            int limit = end.Index + end.Length;
            if (!ContainsWords.IsMatch(text.Substring(start, limit - start))) continue;
            yield return limit;
            start = limit;
        }
    }

    internal static string OpeningForBuffer(string firstSection)
    {
        if (!NarrationText.HasWords(firstSection)) return null;
        const int limit = 240;
        int newline = firstSection.IndexOf('\n');
        if (Fence.IsMatch(newline < 0 ? firstSection : firstSection.Substring(0, newline))) return null;
        foreach (Match end in SentenceEnd.Matches(firstSection))
        {
            int length = end.Index + end.Length;
            if (length > limit) break;
            if (!NarrationText.HasWords(firstSection.Substring(0, length))) continue;
            if (firstSection[end.Index] == '.' && Abbreviation.IsMatch(firstSection.Substring(0, end.Index + 1)))
                continue;
            return firstSection.Substring(0, length);
        }
        if (firstSection.Length <= limit) return firstSection;
        for (int split = limit; split > 0; split--)
            if (char.IsWhiteSpace(firstSection[split]))
            {
                string opening = firstSection.Substring(0, split).TrimEnd();
                return NarrationText.HasWords(opening) ? opening : null;
            }
        return null;
    }

    internal static List<string> Split(string text, bool markdown)
    {
        var sections = new List<string>();
        var paragraph = new List<string>();
        bool[] tableRows;
        string[] projected = NarrationText.ProjectLines(HiddenMarkup.Replace(text, ""), markdown, out tableRows,
            skipDraftHeaders: markdown);
        string[] lines = projected.Where((line, index) => index % 2 == 0).ToArray();
        ShapeLinks(lines, tableRows, markdown, !markdown);

        for (int index = 0; index < lines.Length; index++)
        {
            string line = lines[index];
            if (string.IsNullOrWhiteSpace(line) || (markdown && Rule.IsMatch(line)))
            {
                Flush(paragraph, sections);
                continue;
            }

            var fence = Fence.Match(line);
            if (markdown && fence.Success)
            {
                Flush(paragraph, sections);
                string marker = fence.Groups[1].Value;
                while (index + 1 < lines.Length)
                {
                    string code = lines[++index];
                    var end = Fence.Match(code);
                    if (end.Success && end.Groups[1].Value.StartsWith(marker, StringComparison.Ordinal) &&
                        string.IsNullOrWhiteSpace(end.Groups[2].Value)) break;
                    paragraph.Add(code);
                }
                var codeSection = BareLink.Replace(string.Join("\n", paragraph).Trim(), " ");
                if (ContainsWords.IsMatch(codeSection)) sections.Add(codeSection);
                paragraph.Clear();
                continue;
            }

            if (!markdown)
            {
                AddCells(sections, ListItem.Replace(line, "").Split('\t'));
            }
            else if (Heading.IsMatch(line))
            {
                Flush(paragraph, sections);
                AddSection(sections, line);
            }
            else
            {
                if (ListItem.IsMatch(line)) Flush(paragraph, sections);
                paragraph.Add(line);
            }
        }

        Flush(paragraph, sections);
        return sections;
    }

    private static void AddSection(List<string> sections, string text)
    {
        var lines = text.Split('\n');
        for (int index = 0; index < lines.Length; index++)
        {
            string original = lines[index];
            string line = Quote.Replace(original, "");
            if (Heading.IsMatch(line))
                line = Regex.Replace(Heading.Replace(line, ""), @"[ \t]+#+[ \t]*$", "");
            line = ListItem.Replace(line, "");
            line = BareLink.Replace(line, " ");
            line = InlineCode.Replace(line, "$2");
            line = InlineStyle.Replace(line, "$2").Replace('\uFFFC', ' ');
            line = Regex.Replace(line, @"[ \t]+", " ");
            line = Regex.Replace(line, @"\(\s*\)|\[\s*\]|\s+([,.!?;:])", "$1");
            line = Regex.Replace(line, @"\s+[·•|]+(?:\s*[·•|]+)*\s*[.!?]*$", "");
            line = line.Trim(' ', '·', '•', '|');
            lines[index] = line != original && ReferenceCue.IsMatch(line) ? "" : line;
        }
        string prose = string.Join("\n", lines.Where(line => ContainsWords.IsMatch(line)));
        if (prose.Length > 0) sections.Add(prose);
    }

    private static void ShapeLinks(string[] lines, bool[] tableRows, bool markdown, bool selected, bool preserveOffsets = false)
    {
        int start = 0;
        string fence = null;
        for (int index = 0; index <= lines.Length; index++)
        {
            bool skip = index == lines.Length || tableRows[index] || fence != null;
            if (index < lines.Length && markdown)
            {
                var bound = Fence.Match(lines[index]);
                if (bound.Success)
                {
                    skip = true;
                    string marker = bound.Groups[1].Value;
                    if (fence == null) fence = marker;
                    else if (marker.StartsWith(fence, StringComparison.Ordinal) && string.IsNullOrWhiteSpace(bound.Groups[2].Value))
                        fence = null;
                }
            }
            if (!skip) continue;
            if (index > start)
            {
                string block = string.Join("\n", lines, start, index - start);
                var shaped = NarrationLinks.Markdown(block, selected, preserveOffsets).Split('\n');
                Array.Copy(shaped, 0, lines, start, shaped.Length);
            }
            start = index + 1;
        }
    }

    // Highlight geometry uses offsets in the untouched Windows text range.
    internal static string MaskRenderedMarkers(string rendered, bool selected = false)
    {
        bool[] tableRows;
        var lines = NarrationText.ProjectLines(rendered, false, out tableRows, skipDraftHeaders: !selected);
        var content = lines.Where((line, index) => index % 2 == 0).ToArray();
        ShapeLinks(content, tableRows, !selected, selected, preserveOffsets: true);
        for (int index = 0; index < lines.Length; index += 2)
        {
            if (tableRows[index / 2]) continue;
            lines[index] = ListItem.Replace(content[index / 2], match => new string(' ', match.Length));
        }
        return string.Concat(lines);
    }

    private static void AddCells(List<string> sections, IEnumerable<string> cells)
    {
        foreach (string cell in cells)
            if (!string.IsNullOrWhiteSpace(cell)) AddSection(sections, cell.Trim());
    }

    private static void Flush(List<string> paragraph, List<string> sections)
    {
        if (paragraph.Count == 0) return;
        AddSection(sections, string.Join("\n", paragraph).Trim());
        paragraph.Clear();
    }
}
