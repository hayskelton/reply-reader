using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;

internal static class ScreenshotWordMapCheck
{
    private static readonly Rectangle Crop = new Rectangle(-640, 140, 980, 240);

    internal static bool Playback()
    {
        var sections = new[] { "The scheduled review begins today." };
        var follow = new ScreenshotFollowAlong(null, sections);
        var nativeWord = new PageLocation { Word = new[] { new Rectangle(1, 1, 10, 10) } };
        if (follow.NeedsFallback(nativeWord, true)) return false;
        for (int i = 0; i < 3; i++) follow.ObserveNativeWord(false, 120);
        if (!follow.Preferred) return false;
        var map = new ScreenshotWordMap(sections, Rows(sections[0]), Crop);
        var cue = new[] { "scheduled", "review", "begins" };
        var spoken = follow.AtPlayhead(map, 0, cue);
        var gap = follow.AtPlayhead(map, 0, null);
        if (!spoken.HasWord || !gap.HasSentence || gap.HasWord) return false;
        var moved = new ScreenshotWordMap(sections, Rows(sections[0]), new Rectangle(50, 50, 500, 200));
        return !follow.AtPlayhead(moved, 0, null).HasSentence;
    }

    internal static bool Verify()
    {
        var sections = new[] { "Beginning section outlines the reading order.",
            "For each HOME, read the current project guide before continuing. Then verify the notes.",
            "The final review lists the remaining actions." };
        var middle = Rows("EACH Home, read the", "current project guide before continuing. Then verify the notes.");
        var map = new ScreenshotWordMap(sections, middle, Crop);
        var cue = new[] { "for", "each", "home", "read", "the" };
        var at = map.Locate(1, cue);
        if (!at.HasWord || at.Word[0] != OnScreen(middle[1]) || !at.HasSentence ||
            at.Sentence[0] != OnScreen(middle[0]) || at.Sentence.Last() != OnScreen(middle[8])) return false;
        if (map.ScrollDirection(0, new[] { "section", "outlines", "the" }) != -1 ||
            map.ScrollDirection(2, new[] { "review", "lists", "the" }) != 1 || map.ScrollDirection(1, cue) != 0 ||
            map.Locate(1, null).HasWord || map.ScrollDirection(0, null) != 0 ||
            map.Locate(1, new[] { "some", "home", "repairs" }).HasWord) return false;
        var end = Rows("THE final review lists the remaining actions.");
        var next = new ScreenshotWordMap(sections, end, Crop);
        var nextCue = new[] { "review", "lists", "the" };
        if (!HasBox(next.Locate(2, nextCue), end[3]) ||
            next.ScrollDirection(1, cue) != -1 || next.ScrollDirection(2, nextCue) != 0) return false;

        var repeated = new[] { "The first review is ready now.", "The second review is ready now." };
        var fragment = new ScreenshotWordMap(repeated, Rows("review is ready now."), Crop);
        if (fragment.Locate(1, new[] { "is", "ready", "now" }).HasSentence ||
            fragment.ScrollDirection(0, new[] { "the", "first", "review" }) != 0) return false;
        var twice = new ScreenshotWordMap(new[] { repeated[0] }, Rows(repeated[0], repeated[0]), Crop);
        if (twice.Locate(0, new[] { "is", "ready", "now" }).HasWord) return false;
        var longer = Rows(repeated[0], repeated[1]);
        var distinct = new ScreenshotWordMap(repeated, longer, Crop);
        if (!HasBox(distinct.Locate(1, new[] { "is", "ready", "now" }), longer[10])) return false;

        // OCR reads this two-column table by row; each cell remains its own spoken section.
        var cells = new[] { "Team", "Amount", "North", "42", "South", "63" };
        var table = Rows("Team Amount", "North 42", "South 63");
        var grid = new ScreenshotWordMap(cells, table, Crop);
        var cell = grid.Locate(3, new[] { "north", "42", "south" });
        if (!HasBox(cell, table[3]) || !cell.HasSentence || cell.Sentence.Length != 1 ||
            cell.Sentence[0] != OnScreen(table[3])) return false;
        var numeric = new ScreenshotWordMap(new[] { "A total of -500 points was posted today." },
            Rows("A total of 500 points was posted today."), Crop);
        if (numeric.Locate(0, new[] { "of", "500", "points" }).HasWord) return false;
        var missing = new ScreenshotWordMap(new[] { "Alpha and bravo before the missing word then several other helpful words." },
            Rows("Alpha and bravo before the unknown word then several other helpful words."), Crop);
        if (missing.Locate(0, new[] { "the", "missing", "word" }).HasWord ||
            missing.ScrollDirection(0, new[] { "the", "missing", "word" }) != 0) return false;
        var joined = Rows("Review each tax-ready document before filing.");
        var compound = new ScreenshotWordMap(new[] { "Review each tax-ready document before filing." }, joined, Crop);
        var part = compound.Locate(0, new[] { "each", "tax", "ready" });
        if (part.HasWord || !part.HasSentence || part.Sentence.Contains(OnScreen(joined[2]))) return false;
        return true;
    }

    private static bool HasBox(PageLocation location, OcrPageWord expected)
    {
        return location.HasWord && location.Word.Length == 1 && location.Word[0] == OnScreen(expected);
    }

    private static OcrPageWord[] Rows(params string[] lines)
    {
        var words = new List<OcrPageWord>();
        for (int line = 0; line < lines.Length; line++)
        {
            int x = 8;
            foreach (string text in lines[line].Split(' '))
            {
                var bounds = new Rectangle(x, 8 + line * 24, text.Length * 8, 18);
                words.Add(new OcrPageWord(text, bounds, line));
                x = bounds.Right + 5;
            }
        }
        return words.ToArray();
    }

    private static Rectangle OnScreen(OcrPageWord word)
    {
        var bounds = word.Bounds;
        bounds.Offset(Crop.Location);
        return bounds;
    }
}
