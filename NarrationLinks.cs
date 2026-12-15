using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

// Classify links by their place in the visible prose. UIA supplies real control
// spans. Markdown first supplies the same text and link spans without its targets.
internal static class NarrationLinks
{
    private const char Link = '\uE142';
    private const char Action = '\uE143';
    private const string Cue = @"(?:sources?|references?|citations?|supporting\s+(?:links?|documents?|references?)|further\s+reading|see\s+also)";
    private static readonly Regex Heading = new Regex(@"^\s*(?:[>#*_~]+\s*)*" + Cue + @"[\s#*_~:.,]*$", RegexOptions.IgnoreCase);
    private static readonly Regex ActionHeading = new Regex(@"^\s*(?:[>#*_~]+\s*)*(?:next\s+steps?|action\s+items?|to[- ]?dos?|tasks?|checklist)[\s#*_~:.,]*$", RegexOptions.IgnoreCase);
    private static readonly Regex CueAtEnd = new Regex(@"(?<![\p{L}\p{N}])" + Cue + @"(?:\s*\*{1,3})?\s*:\s*(?:\*{1,3}\s*)?$", RegexOptions.IgnoreCase);
    private static readonly Regex ActionLabel = new Regex(
        @"^(?:(?:please|click\s+to)\s+)?(?:open|read|review|download|view|start|launch|install|enable|disable|create|update|edit|approve|submit|send|upload|choose|select|visit|watch|join|complete|reply|sign\s+(?:in|up)|learn\s+more|click|book|schedule|try|follow|compare|check)(?:[.!?]?$|\s+(?!(?:of|on|from|by)\b))",
        RegexOptions.IgnoreCase);
    private static readonly Regex ListItem = new Regex(@"^\s*(?:(?:[-*+•]|\d+[.)])\s+)(?:\[[ xX]\]\s+)?");
    private static readonly Regex Layout = new Regex(@"^[\s#*>~_\-–—•·:|]*$");
    private static readonly Regex MarkdownHeading = new Regex(@"^\s*(?:>\s*)*#{1,6}(?:\s|$)");
    private static readonly Regex SourceName = new Regex(@"^(?:source|citation|reference)$", RegexOptions.IgnoreCase);
    private static readonly Regex NumericNote = new Regex(@"^\[?\d{1,3}\]?$");
    private static readonly Regex NeedsObject = new Regex(@"\b(?:a|an|the|its|their|this|that|our|your|from|to|as|in|at|with|for|and|or|choose|select|use|read|show|see|check|open|visit|review|view)\s+$", RegexOptions.IgnoreCase);
    private static readonly Regex EndOfThought = new Regex(@"[.!?。！？][\s""'”’)\]*_~]*$");
    private static readonly Regex Abbreviation = new Regex(@"(?:\b(?:[a-z]\.){2,}|\b(?:dr|mr|mrs|ms|prof|st|vs|fig|no)\.)\s*$", RegexOptions.IgnoreCase);
    private static readonly Regex Suffix = new Regex(@"\uE142(?:[ \t.,:;·•|)\](*_~\-–—/&]|\band\b|\uE142)*$", RegexOptions.IgnoreCase);
    private static readonly Regex DetachedSeparator = new Regex(@"[ \t]+[·•|–—][ \t]*$");
    private static readonly Regex LinkAfterStop = new Regex(@"[.!?。！？][\s""'”’)\]*_~]*(?<link>\uE142)");
    private static readonly Regex Parenthetical = new Regex(
        @"\((?<intro>[ \t]*(?:(?:see(?:\s+also)?|cf\.?|" + Cue + @")\s*[:.,]?\s*)?)\uE142" +
        @"(?:[ \t.,;·•|/_*&\-–—]|\band\b|\uE142)*\)", RegexOptions.IgnoreCase);

    internal static string Mask(string text, IList<Tuple<int, int>> anchors, bool selected = false,
        bool keepStandaloneLinks = false)
    {
        if (selected || string.IsNullOrEmpty(text) || anchors == null || anchors.Count == 0) return text;
        char[] shape = text.ToCharArray();
        var sourceNames = new HashSet<int>();
        var numericNotes = new HashSet<int>();
        foreach (var anchor in anchors)
        {
            int at = anchor.Item1, length = anchor.Item2;
            if (at < 0 || length <= 0 || length > shape.Length - at) continue;
            string label = text.Substring(at, length).Trim(' ', '\t', '*', '_');
            bool action = ActionLabel.IsMatch(label);
            if (SourceName.IsMatch(label)) sourceNames.Add(at);
            if (NumericNote.IsMatch(label)) numericNotes.Add(at);
            // A single hyperlink can wrap onto multiple UIA lines. Its entire
            // visible label plays one role in the surrounding sentence.
            for (int n = at; n < at + length; n++) shape[n] = ' ';
            shape[at] = action ? Action : Link;
        }
        var result = text.ToCharArray();
        string outline = new string(shape);
        var lines = Regex.Matches(outline, @"[^\r\n\u2028\u2029]+");
        bool inSources = false;
        bool inActions = false;
        for (int i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            string full = line.Value;
            if (string.IsNullOrWhiteSpace(full)) continue;
            if (ActionHeading.IsMatch(full)) { inActions = true; inSources = false; continue; }
            if (Heading.IsMatch(text.Substring(line.Index, line.Length)))
            {
                inActions = false;
                int next = i + 1;
                while (next < lines.Count && string.IsNullOrWhiteSpace(lines[next].Value)) next++;
                inSources = next < lines.Count && lines[next].Value.IndexOfAny(new[] { Link, Action }) >= 0;
                if (inSources) { Blank(result, line.Index, line.Length); continue; }
            }
            string allLinks = full.Replace(Action, Link);
            var sourceSuffix = Suffix.Match(allLinks);
            string lead = sourceSuffix.Success ? allLinks.Substring(0, sourceSuffix.Index) : "";
            if (inSources && sourceSuffix.Success && Layout.IsMatch(ListItem.Replace(lead, "")))
            {
                Blank(result, line.Index, line.Length);
                continue;
            }
            inSources = false;
            bool standaloneItem = sourceSuffix.Success && Layout.IsMatch(ListItem.Replace(lead, ""));
            if (standaloneItem && (keepStandaloneLinks || inActions || MarkdownHeading.IsMatch(full) ||
                Regex.IsMatch(lead, @"^\s*[-*+]\s+\[[ xX]\]"))) continue;
            if (!ListItem.IsMatch(full)) inActions = false;
            if (sourceSuffix.Success)
            {
                var cue = CueAtEnd.Match(lead);
                if (cue.Success)
                {
                    Blank(result, line.Index + cue.Index, full.Length - cue.Index);
                    continue;
                }
            }

            foreach (Match citation in Parenthetical.Matches(allLinks))
            {
                bool explicitCue = citation.Groups["intro"].Value.Trim().Length > 0;
                bool trailing = !Regex.IsMatch(full.Substring(citation.Index + citation.Length), @"[\p{L}\p{N}\uE142\uE143]");
                if (explicitCue || trailing) Blank(result, line.Index + citation.Index, citation.Length);
            }
            // "View report" can be a navigation label. Keep an actual instruction,
            // checklist item or link-only reply, but skip detached buttons after prose.
            bool detached = sourceSuffix.Success && !EndOfThought.IsMatch(sourceSuffix.Value) &&
                (ClosesStatement(lead) || DetachedSeparator.IsMatch(lead) || LinkAfterStop.IsMatch(sourceSuffix.Value) ||
                 (standaloneItem && i > 0 && !ListItem.IsMatch(full) &&
                  !InlineContinuation(outline, line, lines, i, full, sourceSuffix)));
            var tail = detached ? sourceSuffix : Suffix.Match(full);
            if (!tail.Success) continue;
            int tailStart = tail.Index;
            string before = full.Substring(0, tailStart);
            if (!ClosesStatement(before))
            {
                // The last word of a sentence may itself be a link. Keep it
                // when a separate group of citations follows the sentence.
                var next = LinkAfterStop.Match(tail.Value);
                if (next.Success)
                {
                    tailStart += next.Groups["link"].Index;
                    before = full.Substring(0, tailStart);
                }
            }
            bool standalone = Layout.IsMatch(ListItem.Replace(before, ""));
            if (standalone && InlineContinuation(outline, line, lines, i, full, tail)) continue;
            int firstLink = line.Index + tailStart;
            var separator = DetachedSeparator.Match(before);
            if (!standalone && separator.Success && !NeedsObject.IsMatch(before.Substring(0, separator.Index + 1)))
                Blank(result, line.Index + separator.Index, full.Length - separator.Index);
            else if (standalone || ClosesStatement(before))
                Blank(result, standalone ? line.Index : firstLink, standalone ? full.Length : full.Length - tailStart);
            else if ((sourceNames.Contains(firstLink) && !NeedsObject.IsMatch(before)) ||
                (numericNotes.Contains(firstLink) && before.Length != 0 && char.IsLetterOrDigit(before[before.Length - 1])))
            {
                // In "It worked[1]." the final stop belongs to the prose.
                int stop = full.TrimEnd().Length - 1;
                Blank(result, firstLink, full.Length - tailStart);
                if (stop >= 0 && ".!?".IndexOf(full[stop]) >= 0) result[line.Index + stop] = full[stop];
            }
        }
        return new string(result);
    }

    private static bool InlineContinuation(string outline, Match line, MatchCollection lines, int index, string full, Match tail)
    {
        if (ListItem.IsMatch(full)) return false;
        if (index > 0 && SameParagraph(outline, lines[index - 1], line))
        {
            string previous = lines[index - 1].Value.TrimEnd();
            if (Regex.IsMatch(previous, @"[\p{L}\p{N}]") && !ClosesStatement(previous) &&
                !Heading.IsMatch(previous) && !previous.EndsWith(":", StringComparison.Ordinal)) return true;
        }
        if (index + 1 < lines.Count && SameParagraph(outline, line, lines[index + 1]) &&
            !EndOfThought.IsMatch(tail.Value) && Regex.IsMatch(lines[index + 1].Value, @"^\s*\p{Ll}")) return true;
        return false;
    }

    private static bool ClosesStatement(string text) { return EndOfThought.IsMatch(text) && !Abbreviation.IsMatch(text); }

    private static bool SameParagraph(string outline, Match first, Match next)
    {
        string gap = outline.Substring(first.Index + first.Length, next.Index - first.Index - first.Length);
        return gap == "\n" || gap == "\r\n" || gap == "\r" || gap == "\u2028";
    }

    private static void Blank(char[] text, int start, int length)
    {
        for (int i = start; i < start + length; i++)
            if (text[i] != '\r' && text[i] != '\n' && text[i] != '\u2028' && text[i] != '\u2029') text[i] = ' ';
    }

    internal static string Markdown(string text, bool selected, bool preserveOffsets = false)
    {
        var matches = ActiveReply.MarkdownLink.Matches(text);
        if (matches.Count == 0 && !ReadingSections.BareLink.IsMatch(text)) return text;
        var visible = new StringBuilder(text.Length);
        var spans = new List<Tuple<int, int>>();
        var positions = preserveOffsets ? new List<int>(text.Length) : null;
        int original = 0;
        foreach (Match match in matches)
        {
            Group label = match.Groups[1];
            int open = label.Index - 1, end = match.Index + match.Length - match.Groups["after"].Length;
            visible.Append(text, original, open - original);
            if (positions != null) for (int i = original; i < open; i++) positions.Add(i);
            spans.Add(Tuple.Create(visible.Length, label.Length));
            visible.Append(label.Value);
            if (positions != null) for (int i = label.Index; i < label.Index + label.Length; i++) positions.Add(i);
            original = end;
        }
        visible.Append(text, original, text.Length - original);
        if (positions != null) for (int i = original; i < text.Length; i++) positions.Add(i);
        string words = visible.ToString();
        foreach (Match url in ReadingSections.BareLink.Matches(words)) spans.Add(Tuple.Create(url.Index, url.Length));
        string filtered = ReadingSections.BareLink.Replace(Mask(words, spans, selected), m => new string(' ', m.Length));
        if (!preserveOffsets) return filtered;
        char[] result = new string(' ', text.Length).ToCharArray();
        for (int i = 0; i < positions.Count; i++) result[positions[i]] = filtered[i];
        return new string(result);
    }
}
