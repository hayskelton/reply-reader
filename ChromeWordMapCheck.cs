using System;

internal static class ChromeWordMapCheck
{
    internal static bool Verify()
    {
        const string original = "📧 Update\r\n\r\n  Approve the draft. Then approve the final.  \r\n" +
            "The client’s note links to https://example.org.\n\nApproval is ready.\nApproval is ready.";
        var sections = ChromeWordMap.Sections(original);
        if (sections.Count != 5 || sections[0] != "Update") return false;
        var map = new ChromeWordMap(original, sections);
        int start, end, first, last;
        if (!map.Locate(0, new WordCue(100, new[] { "update" }), out start, out end, out first, out last) ||
            start != 3 || original.Substring(start, end - start) != "Update") return false;
        var cue = new WordCue(2, new[] { "draft", "then", "approve", "the", "final" });
        if (!map.Locate(1, cue, out start, out end, out first, out last) ||
            start != original.IndexOf("approve the final", StringComparison.Ordinal) ||
            original.Substring(first, last - first) != "Then approve the final.") return false;
        // This cue omits the distinguishing neighbors of the two 'approve' occurrences.
        if (map.Locate(1, new WordCue(9, new[] { null, "approve", "the" }),
            out start, out end, out first, out last)) return false;
        if (!map.Locate(2, new WordCue(3, new[] { "the", "client's", "note" }),
            out start, out end, out first, out last) ||
            original.Substring(start, end - start) != "client’s") return false;
        if (!map.Locate(4, new WordCue(0, new[] { "is", "ready", null }),
            out start, out end, out first, out last) ||
            start != original.LastIndexOf("ready", StringComparison.Ordinal)) return false;
        if (map.Locate(2, new WordCue(0, new[] { "different", "note", "entirely" }),
            out start, out end, out first, out last) || start != -1 || last != -1) return false;
        const string raw = "📧 Hello…again.\r\n|Account|Amount|Rate|\r\n|---|---|---|\r\n" +
            "|[Cash](https://example.test/hidden)|−$25|\r\n|Sales|-$1,234.50|12.5%|\r\n…\r\nWe received −$25 today.";
        var clean = ChromeWordMap.Sections(raw);
        var filtered = new ChromeWordMap(raw, clean);
        if (clean.Count != 5 || !filtered.Locate(4, new WordCue(8, new[] { "received", "25", "today" }),
            out start, out end, out first, out last) || start != raw.LastIndexOf("−$25", StringComparison.Ordinal) ||
            !filtered.Locate(0, new WordCue(2, new[] { "hello", "again", null }),
            out start, out end, out first, out last) || start != raw.IndexOf("again", StringComparison.Ordinal)) return false;
        if (!filtered.Locate(2, new WordCue(1, new[] { "cash", "[unk]", null }),
            out start, out end, out first, out last) || raw.Substring(start, end - start) != "−$25" ||
            first != start || last != end || start != raw.IndexOf("−$25", StringComparison.Ordinal)) return false;
        if (!filtered.Locate(3, new WordCue(3, new[] { "1", "234", "50" }),
            out start, out end, out first, out last) || raw.Substring(start, end - start) != "-$1,234.50" ||
            first != start || last != end) return false;
        string fromCell = NarrationText.Mask(raw).Substring(raw.IndexOf("12.5%", StringComparison.Ordinal));
        var resumed = new ChromeWordMap(fromCell, ChromeWordMap.Sections(fromCell));
        if (!resumed.Locate(0, new WordCue(0, new[] { null, "[unk]", null }),
            out start, out end, out first, out last) || start != 0 || fromCell.Substring(start, end - start) != "12.5%") return false;
        foreach (string name in new[] { "R&eacute;sum&#233;", "Résumé" })
        {
            string source = "| Item | Cost |\r\n|---|---|\r\n| First<br>" + name + " &amp; third | &#8722;$25 | Hidden |";
            var part = ChromeWordMap.Sections(source);
            var m = new ChromeWordMap(source, part);
            if (part.Count != 2 || part[1].Contains("Hidden") || !m.Locate(1, new WordCue(0, new[] { "first", "résumé", "third" }),
                out start, out end, out first, out last) || source.Substring(start, end - start) != name) return false;
            if (!m.Locate(1, new WordCue(0, new[] { "third", "[unk]", null }),
                out start, out end, out first, out last) || source.Substring(start, end - start) != "&#8722;$25") return false;
        }
        const string amount = "Reserve $25 today. Bill $25 tomorrow.";
        var numbers = new ChromeWordMap(amount, ChromeWordMap.Sections(amount));
        if (!numbers.Locate(0, new WordCue(10, new[] { "bill", "[unk]", "tomorrow" }),
            out start, out end, out first, out last) || amount.Substring(start, end - start) != "$25" ||
            start != amount.LastIndexOf("$25", StringComparison.Ordinal)) return false;
        if (!numbers.Locate(0, new WordCue(11, new[] { "today", "bill", "[unk]", "[unk]", "tomorrow" }),
            out start, out end, out first, out last) || start != amount.LastIndexOf("$25", StringComparison.Ordinal)) return false;
        if (!numbers.Locate(0, new WordCue(12, new[] { "bill", "[unk]", "[unk]", "tomorrow", null }),
            out start, out end, out first, out last) || start != amount.LastIndexOf("$25", StringComparison.Ordinal)) return false;
        const string repeated = "Reserve $25 today. Reserve more today.";
        numbers = new ChromeWordMap(repeated, ChromeWordMap.Sections(repeated));
        if (numbers.Locate(0, new WordCue(10, new[] { "reserve", "[unk]", "today" }),
            out start, out end, out first, out last)) return false;
        var wrong = new ChromeWordMap("Another updated invoice", new[] { "updated invoice" });
        return !wrong.Locate(0, new WordCue(0, new[] { "updated" }), out start, out end, out first, out last) &&
            !map.Locate(1, default(WordCue), out start, out end, out first, out last);
    }
}
