using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

internal static class NarrationText
{
    private static readonly Regex Word = new Regex(@"[\p{L}\p{N}]");
    private static readonly Regex Ellipsis = new Regex(@"[…⋯]+|\.{3,}|\.(?:[ \t]+\.){2,}");
    // Unicode 17 Emoji ranges (generated with Node /\p{Emoji}/u), expressed as
    // UTF-16 pairs for .NET Framework. Keep ordinary digits and text symbols.
    private static readonly Regex Emoji = new Regex(
        @"(?:[#*0-9]\uFE0F?\u20E3|[\u00A9\u00AE\u2122\u203C\u2049]\uFE0F|" +
        @"[\u2139\u2194-\u2199\u21A9-\u21AA\u231A-\u231B\u2328\u23CF\u23E9-\u23F3\u23F8-\u23FA]|" +
        @"[\u24C2\u25AA-\u25AB\u25B6\u25C0\u25FB-\u25FE\u2600-\u2604\u260E\u2611\u2614-\u2615\u2618]|" +
        @"[\u261D\u2620\u2622-\u2623\u2626\u262A\u262E-\u262F\u2638-\u263A\u2640\u2642\u2648-\u2653]|" +
        @"[\u265F-\u2660\u2663\u2665-\u2666\u2668\u267B\u267E-\u267F\u2692-\u2697\u2699\u269B-\u269C]|" +
        @"[\u26A0-\u26A1\u26A7\u26AA-\u26AB\u26B0-\u26B1\u26BD-\u26BE\u26C4-\u26C5\u26C8\u26CE-\u26CF]|" +
        @"[\u26D1\u26D3-\u26D4\u26E9-\u26EA\u26F0-\u26F5\u26F7-\u26FA\u26FD\u2702\u2705\u2708-\u270D]|" +
        @"[\u270F\u2712\u2714\u2716\u271D\u2721\u2728\u2733-\u2734\u2744\u2747\u274C\u274E\u2753-\u2755]|" +
        @"[\u2757\u2763-\u2764\u2795-\u2797\u27A1\u27B0\u27BF\u2934-\u2935\u2B05-\u2B07\u2B1B-\u2B1C]|" +
        @"[\u2B50\u2B55\u3030\u303D\u3297\u3299]|" +
        @"\uD83C[\uDC04\uDCCF\uDD70-\uDD71\uDD7E-\uDD7F\uDD8E\uDD91-\uDD9A\uDDE6-\uDDFF\uDE01-\uDE02\uDE1A]|" +
        @"\uD83C[\uDE2F\uDE32-\uDE3A\uDE50-\uDE51\uDF00-\uDF21\uDF24-\uDF93\uDF96-\uDF97\uDF99-\uDF9B\uDF9E-\uDFF0]|" +
        @"\uD83C[\uDFF3-\uDFF5\uDFF7-\uDFFF]|" +
        @"\uD83D[\uDC00-\uDCFD\uDCFF-\uDD3D\uDD49-\uDD4E\uDD50-\uDD67\uDD6F-\uDD70\uDD73-\uDD7A\uDD87\uDD8A-\uDD8D]|" +
        @"\uD83D[\uDD90\uDD95-\uDD96\uDDA4-\uDDA5\uDDA8\uDDB1-\uDDB2\uDDBC\uDDC2-\uDDC4\uDDD1-\uDDD3\uDDDC-\uDDDE]|" +
        @"\uD83D[\uDDE1\uDDE3\uDDE8\uDDEF\uDDF3\uDDFA-\uDE4F\uDE80-\uDEC5\uDECB-\uDED2\uDED5-\uDED8\uDEDC-\uDEE5]|" +
        @"\uD83D[\uDEE9\uDEEB-\uDEEC\uDEF0\uDEF3-\uDEFC\uDFE0-\uDFEB\uDFF0]|" +
        @"\uD83E[\uDD0C-\uDD3A\uDD3C-\uDD45\uDD47-\uDDFF\uDE70-\uDE7C\uDE80-\uDE8A\uDE8E-\uDEC6\uDEC8\uDECD-\uDEDC]|" +
        @"\uD83E[\uDEDF-\uDEEA\uDEEF-\uDEF8]" +
        @")[\uFE0E\uFE0F]?(?:\uDB40[\uDC20-\uDC7F])*\u200D?");
    private static readonly Regex LineBreak = new Regex(@"(\r\n|[\r\n\u2028\u2029])");
    private static readonly Regex ColumnRule = new Regex(@"^:?-+:?$");
    private static readonly Regex NumericCell = new Regex(@"^\(?[+\-−]?\p{Sc}?\s*\d[\d.,:/\-]*[%)]?$");
    private static readonly Regex ListPrefix = new Regex(@"^(?:[-+*•]|\d+[.)])\s");
    private static readonly Regex Columns = new Regex(@" {2,}");
    private static readonly Regex Fence = new Regex(@"^\s*(?:\x60{3,}|~{3,})\s*$");
    private static readonly Regex QuotePrefix = new Regex(@"^(?:>[ \t]*)+");
    private static readonly Regex BlockStart = new Regex(@"^(?:#{1,6}(?:\s|$)|>|~{3,}|\x60{3,}|[-+*]\s|\d+[.)]\s)");
    private const string BoxVerticals = "│┃║┆┇┊┋╎╏";
    internal static bool HasWords(string text) { return !string.IsNullOrEmpty(text) && Word.IsMatch(text); }

    // Keep the original UTF-16 offsets for both desktop and browser highlights.
    internal static string Mask(string text, bool keepFences = false)
    {
        bool[] unused;
        return string.Concat(ProjectLines(text, keepFences, out unused));
    }

    // Alternating original lines and line breaks. The predicates are indexed by logical row.
    internal static string[] ProjectLines(string text, bool keepFences, out bool[] tableRows,
        bool skipDraftHeaders = false)
    {
        string[] lines = LineBreak.Split(Ellipsis.Replace(text ?? "", Blank));
        if (skipDraftHeaders) MaskDraftHeaders(lines);
        tableRows = new bool[(lines.Length + 1) / 2];
        for (int i = 0; i < lines.Length; i += 2)
        {
            string line = QuotePrefix.Replace(lines[i].Trim(), "");
            if (!HasWords(line))
            {
                if (!(keepFences && Fence.IsMatch(line))) lines[i] = new string(' ', lines[i].Length);
                continue;
            }

            char delimiter = line.Contains("\t") ? '\t' : line.Contains("|") ? '|' : ' ';
            // UIA also uses tabs between a list marker or draft field and its prose.
            if (delimiter == '\t' && (ListPrefix.IsMatch(line) || DraftField.IsMatch(line))) continue;
            bool framed = delimiter == '|' && Framed(line);
            bool boxed = line.Length > 1 && BoxVerticals.Contains(line[0]) && BoxVerticals.Contains(line[line.Length - 1]);
            int last = boxed ? i : TableEnd(lines, i, line, delimiter, framed);
            if (!boxed && !framed && last == i && delimiter != '\t') continue;
            for (int n = i; n <= last; n += 2)
            {
                tableRows[n / 2] = true;
                lines[n] = new string(' ', lines[n].Length);
            }
            i = last;
        }
        // Apply after table detection so a wide emoji cannot create a new column.
        // Equal-length blanks keep browser and desktop highlight offsets intact.
        for (int i = 0; i < lines.Length; i += 2)
            lines[i] = Emoji.Replace(lines[i], Blank);
        return lines;
    }

    private static readonly char[] FieldMarkers = { ':', '*', '_', '\t' };
    private static readonly Regex DraftField = new Regex(
        @"^(?:>\s*|[-*]\s+)?(?:\*\*|__)?(to|cc|bcc|subject|(?:from|voice|attachments?)(?=\s*:|\*\*|__|\t))(?:\*\*|__)?(?:\s*:(?:\*\*|__)?\s*|\s+)(?=\S)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Only treat Voice and Attachments as metadata inside an addressing block.
    // A standalone sender needs an address. Keep original UIA offsets.
    private static void MaskDraftHeaders(string[] lines)
    {
        int first = -1, last = -1, addressing = 0;
        var fields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool senderAddress = false;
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
            bool extra = name == "voice" || name == "attachments" || name == "attachment";
            bool explicitLabel = match.Success && match.Value.IndexOfAny(FieldMarkers) >= 0;
            if (match.Success && !line.StartsWith("Subject to ", StringComparison.OrdinalIgnoreCase) &&
                (explicitLabel || (!fields.Contains("subject") && !senderAddress)) && fields.Add(name))
            {
                if (first < 0) first = i;
                last = i;
                if (!extra) addressing++;
                if (name == "from") senderAddress = Regex.IsMatch(line, @"[\w.+-]+@[\w.-]+\.\w+");
                continue;
            }
            if (senderAddress || addressing >= 2)
                for (int j = first; j <= last; j += 2) lines[j] = new string(' ', lines[j].Length);
            first = last = -1;
            addressing = 0;
            fields.Clear();
            senderAddress = false;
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

    private static int TableEnd(string[] lines, int start, string header, char delimiter, bool framed)
    {
        if (start + 2 >= lines.Length) return start;
        if (ListPrefix.IsMatch(header) && delimiter != '|') return start;
        var columns = Cells(header, delimiter);
        if (columns.Length < (framed ? 1 : 2)) return start;

        string secondLine = QuotePrefix.Replace(lines[start + 2].Trim(), "");
        var second = Cells(secondLine, delimiter);
        bool ruled = delimiter == '|' && secondLine.Contains("|") &&
            second.Length == columns.Length && second.All(c => ColumnRule.IsMatch(c));
        if (!ruled && columns.Any(c => !HasWords(c))) return start;
        int end = ruled ? start + 2 : start;
        bool hasNumber = false;
        int[] alignment = delimiter == ' ' ? ColumnStarts(header) : null;
        for (int i = end + 2; i < lines.Length; i += 2)
        {
            string line = QuotePrefix.Replace(lines[i].Trim(), "");
            if (line.Length == 0 || (delimiter == ' ' && ListPrefix.IsMatch(line))) break;
            var row = Cells(line, delimiter);
            if (!ruled && (!row.Any(HasWords) || row.Length != columns.Length)) break;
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
        return Regex.Replace(Mask(text), @"[ \t]+", " ").Trim();
    }
}
