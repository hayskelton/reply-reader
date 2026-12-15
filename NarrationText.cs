using System;
using System.Linq;
using System.Text.RegularExpressions;

internal static class NarrationText
{
    private static readonly Regex Word = new Regex(@"[\p{L}\p{N}]");
    private static readonly Regex Ellipsis = new Regex(@"[…⋯]+|\.{3,}|\.(?:[ \t]+\.){2,}");
    private static readonly Regex LineBreak = new Regex(@"(\r\n|[\r\n\u2028\u2029])");
    private static readonly Regex ColumnRule = new Regex(@"^:?-+:?$");
    private static readonly Regex NumericCell = new Regex(@"^\(?[+\-−]?\p{Sc}?\s*\d[\d.,:/\-]*[%)]?$");
    private static readonly Regex ListPrefix = new Regex(@"^(?:[-+*•]|\d+[.)])\s");
    private static readonly Regex Columns = new Regex(@" {2,}");
    private static readonly Regex Fence = new Regex(@"^\s*(?:\x60{3,}|~{3,})\s*$");
    private static readonly Regex CellStyle = new Regex(@"(?<!\w)(?<mark>\*{1,3}|_{1,3}|~~|\x60+)(?=\S)(?<body>.+?)(?<=\S)\k<mark>(?!\w)");
    private static readonly Regex InlineHtml = new Regex(
        @"(?<code>\x60+)[^\r\n]*?\k<code>|<!--.*?-->|<br\s*/?\s*>|(?<entity>&(?:#[0-9]+|#x[0-9a-f]+|[a-z][a-z0-9]+);)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex BlockStart = new Regex(@"^(?:#{1,6}(?:\s|$)|>|~{3,}|\x60{3,}|[-+*]\s|\d+[.)]\s)");
    private const string BoxVerticals = "│┃║┆┇┊┋╎╏";
    // An invisible separator reserves the original space taken by an HTML entity.
    // It is removed for speech but retained for page coordinates.
    internal const char EntityPadding = '\u2063';

    internal static string WithoutPadding(string text) { return text.Replace(EntityPadding.ToString(), ""); }

    internal static bool HasWords(string text) { return !string.IsNullOrEmpty(text) && Word.IsMatch(text); }

    // Both Windows and Chrome use UTF-16 offsets in the original text. Replace table
    // boundaries with tabs to retain these offsets and identify cell bounds for seeking.
    internal static string Mask(string text, bool keepFences = false)
    {
        bool[] unused;
        return string.Concat(ProjectLines(text, keepFences, out unused));
    }

    // Alternating original lines and line breaks. The predicates are indexed by logical row.
    internal static string[] ProjectLines(string text, bool keepFences, out bool[] tableRows,
        bool filterTableCitations = false, bool skipDraftHeaders = false)
    {
        string[] lines = LineBreak.Split(Ellipsis.Replace(text ?? "", Blank));
        if (skipDraftHeaders) MaskDraftHeaders(lines);
        tableRows = new bool[(lines.Length + 1) / 2];
        for (int i = 0; i < lines.Length; i += 2)
        {
            string line = lines[i].Trim();
            if (!HasWords(line))
            {
                if (!(keepFences && Fence.IsMatch(line))) lines[i] = new string(' ', lines[i].Length);
                continue;
            }

            char delimiter = line.Contains("\t") ? '\t' : line.Contains("|") ? '|' : ' ';
            bool framed = delimiter == '|' && Framed(line);
            bool boxed = line.Length > 1 && BoxVerticals.Contains(line[0]) && BoxVerticals.Contains(line[line.Length - 1]);
            int columnLimit = 0;
            int last = boxed ? i : TableEnd(lines, i, delimiter, framed, out columnLimit);
            if (!boxed && !framed && last == i && delimiter != '\t') continue;
            // A Markdown list separates its marker from text with a tab on some UIA surfaces.
            if (last == i && delimiter == '\t' && ListPrefix.IsMatch(line)) continue;
            for (int n = i; n <= last; n += 2)
            {
                tableRows[n / 2] = true;
                lines[n] = MaskRow(lines[n], boxed ? '│' : delimiter, columnLimit, filterTableCitations);
            }
            i = last;
        }
        return lines;
    }

    private static readonly Regex DraftField = new Regex(
        @"^(?:>\s*|[-*]\s+)?(?:\*\*|__)?(to|cc|bcc|subject)(?:\*\*|__)?(?:\s*:(?:\*\*|__)?\s*|\s+)(?=\S)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Require a cluster of distinct fields. A line like "To confirm..." or
    // "Subject to approval" by itself is prose. Keep original UIA offsets.
    private static void MaskDraftHeaders(string[] lines)
    {
        int first = -1, last = -1, fields = 0;
        string fence = null;
        for (int i = 0; i <= lines.Length + 1; i += 2)
        {
            string line = i < lines.Length ? lines[i].Trim() : null;
            if (line == "") continue;
            if (line != null && (line.StartsWith("```", StringComparison.Ordinal) || line.StartsWith("~~~", StringComparison.Ordinal)))
            {
                if (fence == null) fence = line.Substring(0, 3);
                else if (line.StartsWith(fence, StringComparison.Ordinal)) fence = null;
            }
            var match = fence == null && line != null ? DraftField.Match(line) : Match.Empty;
            string name = match.Groups[1].Value.ToLowerInvariant();
            int field = name == "to" ? 1 : name == "cc" ? 2 : name == "bcc" ? 4 : name == "subject" ? 8 : 0;
            if (field != 0 && !line.StartsWith("Subject to ", StringComparison.OrdinalIgnoreCase) && (fields & field) == 0)
            {
                if (first < 0) first = i;
                last = i;
                fields |= field;
                if (field != 8) continue;
            }
            if (last > first)
                for (int j = first; j <= last; j += 2) lines[j] = new string(' ', lines[j].Length);
            first = last = -1;
            fields = 0;
        }
    }

    private static string Blank(Match match) { return new string(' ', match.Length); }

    private static bool Escaped(string line, int index)
    {
        int slashes = 0;
        while (index > 0 && line[--index] == '\\') slashes++;
        return (slashes & 1) != 0;
    }

    private static bool Framed(string line)
    {
        return line.Length >= 2 && line[0] == '|' && line[line.Length - 1] == '|' && !Escaped(line, line.Length - 1);
    }

    private static string MaskRow(string original, char delimiter, int columnLimit, bool filterCitations)
    {
        if (!HasWords(original)) return new string(' ', original.Length);
        string line = ActiveReply.MaskMarkdownLinkTargets(original);
        char[] projected = line.ToCharArray();
        int first = 0, column = 0;
        while (first < line.Length && char.IsWhiteSpace(line[first])) first++;
        for (int i = 0; i < line.Length; i++)
        {
            if (delimiter == '|' && line[i] == '|')
            {
                if (Escaped(line, i)) projected[i - 1] = ' ';
                else if (i != first && ++column == columnLimit)
                {
                    // GFM renders only the columns declared by the header.
                    for (int k = i; k < projected.Length; k++) projected[k] = ' ';
                    break;
                }
                else projected[i] = '\t';
            }
            else if (delimiter == '│' && BoxVerticals.Contains(line[i])) projected[i] = '\t';
        }
        if (delimiter == ' ')
            foreach (Match space in Columns.Matches(line)) projected[space.Index] = '\t';

        // Preserve meaningful signs and punctuation in authored values, including
        // accounting negatives. Blank empty-cell decoration and paired style markers.
        string[] cells = new string(projected).Split('\t');
        bool hasLinkMarkup = filterCitations && original.IndexOf('[') >= 0;
        int offset = 0;
        for (int i = 0; i < cells.Length; i++)
        {
            if (hasLinkMarkup && HasWords(cells[i]))
            {
                // Apply the prose rules within each cell. A link with a cell of
                // its own is a table value, even when the previous cell ends a sentence.
                var anchors = ActiveReply.MarkdownLink.Matches(original.Substring(offset, cells[i].Length))
                    .Cast<Match>().Select(match => match.Groups[1])
                    .Where(label => HasWords(cells[i].Substring(label.Index, label.Length)))
                    .Select(label => Tuple.Create(label.Index, label.Length)).ToArray();
                cells[i] = NarrationLinks.Mask(cells[i], anchors, keepStandaloneLinks: true);
            }
            offset += cells[i].Length + 1;
            cells[i] = InlineHtml.Replace(cells[i], match => {
                if (match.Groups["code"].Success) return match.Value;
                if (!match.Groups["entity"].Success) return Blank(match);
                return System.Net.WebUtility.HtmlDecode(match.Value).PadRight(match.Length, EntityPadding);
            });
            if (!HasWords(cells[i])) cells[i] = new string(' ', cells[i].Length);
            else cells[i] = CellStyle.Replace(cells[i], m =>
                new string(' ', m.Groups["mark"].Length) + m.Groups["body"].Value + new string(' ', m.Groups["mark"].Length));
        }
        return string.Join("\t", cells);
    }

    private static int TableEnd(string[] lines, int start, char delimiter, bool framed, out int columnLimit)
    {
        columnLimit = 0;
        if (start + 2 >= lines.Length) return start;
        string header = lines[start].Trim();
        if (ListPrefix.IsMatch(header) && delimiter != '|') return start;
        var columns = Cells(header, delimiter);
        if (columns.Length < (framed ? 1 : 2)) return start;

        string secondLine = lines[start + 2].Trim();
        var second = Cells(secondLine, delimiter);
        bool ruled = delimiter == '|' && secondLine.Contains("|") &&
            second.Length == columns.Length && second.All(c => ColumnRule.IsMatch(c));
        if (ruled) columnLimit = columns.Length;
        if (!ruled && columns.Any(c => !HasWords(c))) return start;
        int end = ruled ? start + 2 : start;
        bool hasNumber = false;
        int[] alignment = delimiter == ' ' ? ColumnStarts(header) : null;
        for (int i = end + 2; i < lines.Length; i += 2)
        {
            string line = lines[i].Trim();
            if (line.Length == 0 || (delimiter == ' ' && ListPrefix.IsMatch(line))) break;
            var row = Cells(line, delimiter);
            if (!row.Any(HasWords) || (!ruled && row.Length != columns.Length)) break;
            if (delimiter == '|')
            {
                if (ruled && (BlockStart.IsMatch(line) || (row.Length < 2 && line.IndexOf('|') < 0))) break;
                bool framedRow = Framed(line);
                bool proseEnd = Regex.IsMatch(line, @"[.!?][)""'”’]*$");
                if ((!ruled && framedRow != framed) || (!framedRow && (!ruled || framed) && proseEnd)) break;
            }
            if (alignment != null && !alignment.SequenceEqual(ColumnStarts(line))) break;
            bool numericRow = row.Any(c => NumericCell.IsMatch(c));
            if (!ruled && !framed && delimiter != '\t' && hasNumber && !numericRow) break;
            hasNumber |= numericRow;
            if (!ruled && !framed && delimiter != '\t' && !hasNumber && i == start + 4) return start;
            end = i;
        }
        if (ruled || (end > start && (framed || delimiter == '\t'))) return end;
        // A single bare pipe may be intentional prose. Use aligned rows and numeric
        // evidence before treating multiple unframed, unruled lines as a table.
        return end >= start + 4 && hasNumber ? end : start;
    }

    private static string[] Cells(string line, char delimiter)
    {
        if (delimiter == '\t') return line.Split('\t').Select(c => c.Trim()).ToArray();
        if (delimiter == ' ') return Columns.Split(line);
        char[] cells = line.ToCharArray();
        for (int i = 0; i < cells.Length; i++)
            if (cells[i] == '|' && !Escaped(line, i)) cells[i] = '\t';
        string content = new string(cells);
        if (content.StartsWith("\t", StringComparison.Ordinal)) content = content.Substring(1);
        if (content.EndsWith("\t", StringComparison.Ordinal)) content = content.Substring(0, content.Length - 1);
        return content.Split('\t').Select(c => c.Trim()).ToArray();
    }

    private static int[] ColumnStarts(string line)
    {
        return Columns.Matches(line).Cast<Match>().Select(m => m.Index + m.Length).ToArray();
    }

    internal static string ForVoice(string text)
    {
        return Regex.Replace(WithoutPadding(Mask(text)), @"[ \t]+", " ").Trim();
    }
}
