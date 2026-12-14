using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Linq;
using System.Runtime.InteropServices;

internal enum PageSampleResult { NoWordCue, Unverified, Matched, Missing, WrongWord }

internal static class PageSampleCheck
{
    internal static PageSampleResult Compare(Bitmap image, Rectangle[] expected, bool hasWordCue)
    {
        if (!hasWordCue) return PageSampleResult.NoWordCue;
        if (expected == null || expected.Length == 0) return PageSampleResult.Unverified;

        var frame = new Rectangle(Point.Empty, image.Size);
        var wordAreas = expected.Select(area => Rectangle.Intersect(frame, area))
            .Where(area => area.Width >= 3 && area.Height >= 6).ToArray();
        if (wordAreas.Length == 0) return PageSampleResult.Unverified;

        int pagePixels;
        bool[] tint = WordTintPixels(image, frame, out pagePixels);
        if (pagePixels < tint.Length / 3) return PageSampleResult.Unverified;

        var result = CompareHighlights(FindHighlights(tint, frame.Width, frame.Height), wordAreas);
        return result == PageSampleResult.Missing && wordAreas.All(area => IsUniform(image, area)) ?
            PageSampleResult.Unverified : result;
    }

    // OCR rectangles hug the glyphs. Browser accessibility rectangles include
    // the full line height. Require a single word center under a single marker.
    internal static PageSampleResult CompareOcr(Bitmap image, Rectangle[] expected, OcrPageWord[] words)
    {
        if (expected == null || expected.Length != 1) return PageSampleResult.Unverified;
        var frame = new Rectangle(Point.Empty, image.Size);
        var word = expected[0];
        if (word.Width < 3 || word.Height < 5 || !frame.Contains(word)) return PageSampleResult.Unverified;
        int pagePixels;
        var mask = WordTintPixels(image, frame, out pagePixels);
        if (pagePixels < mask.Length / 3) return PageSampleResult.Unverified;
        var highlights = FindHighlights(mask, frame.Width, frame.Height);
        if (highlights.Count == 0)
            return IsUniform(image, word) ? PageSampleResult.Unverified : PageSampleResult.Missing;
        if (highlights.Count != 1) return PageSampleResult.Unverified;
        var marker = highlights[0];
        if (!word.IntersectsWith(marker)) return PageSampleResult.WrongWord;
        var overlap = Rectangle.Intersect(marker, word);
        if (!marker.Contains(word.Left + word.Width / 2, word.Top + word.Height / 2) ||
            overlap.Width < word.Width * .65 || overlap.Height < word.Height * .65 ||
            marker.Width > word.Width * 1.65 + 4 || marker.Height > word.Height * 2.6 + 2)
            return PageSampleResult.Unverified;
        int centers = words.Count(w => marker.Contains(w.Bounds.Left + w.Bounds.Width / 2,
            w.Bounds.Top + w.Bounds.Height / 2));
        return centers == 1 ? PageSampleResult.Matched : PageSampleResult.Unverified;
    }

    // Whether the sentence tint is on screen where the reader placed it: "shown", "partial",
    // "missing", or "unknown" when the sentence is outside the frame or its position was not known.
    internal static string SentenceCheck(Bitmap image, Rectangle[] sentence)
    {
        if (sentence == null || sentence.Length == 0) return "unknown";
        var frame = new Rectangle(Point.Empty, image.Size);
        var areas = sentence.Select(area => Rectangle.Intersect(frame, area))
            .Where(area => area.Width >= 6 && area.Height >= 6).ToArray();
        if (areas.Length == 0) return "unknown";

        double sentenceOpacity = PageHighlight.SentenceOpacity;
        double wordOpacity = PageHighlight.WordOpacity;
        double stacked = wordOpacity + sentenceOpacity * (1 - wordOpacity);
        int redGreen = PageHighlight.Tint.R - PageHighlight.Tint.G;
        int blueGreen = PageHighlight.Tint.B - PageHighlight.Tint.G;
        long tinted = 0, total = 0;
        var data = image.LockBits(frame, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        try
        {
            var row = new byte[frame.Width * 3];
            foreach (var area in areas)
                for (int y = area.Top; y < area.Bottom; y++)
                {
                    Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), row, 0, row.Length);
                    for (int x = area.Left; x < area.Right; x++)
                    {
                        int offset = x * 3;
                        int red = row[offset + 2] - row[offset + 1];
                        int blue = row[offset] - row[offset + 1];
                        total++;
                        if (MatchesTint(red, blue, redGreen, blueGreen, sentenceOpacity) ||
                            MatchesTint(red, blue, redGreen, blueGreen, stacked) ||
                            MatchesTint(red, blue, redGreen, blueGreen, wordOpacity)) tinted++;
                    }
                }
        }
        finally { image.UnlockBits(data); }
        if (total < 36) return "unknown";
        double share = tinted / (double)total;
        if (share >= 0.6) return "shown";
        if (share > 0.1) return "partial";
        return areas.All(area => IsUniform(image, area)) ? "unknown" : "missing";
    }

    private static bool IsUniform(Bitmap image, Rectangle area)
    {
        Color first = image.GetPixel(area.Left, area.Top);
        for (int y = area.Top; y < area.Bottom; y++)
            for (int x = area.Left; x < area.Right; x++)
                if (image.GetPixel(x, y) != first) return false;
        return true;
    }

    internal static PageSampleResult CompareStrip(Bitmap image, Rectangle[] expected, bool hasWordCue)
    {
        if (!hasWordCue) return PageSampleResult.NoWordCue;
        if (expected == null || expected.Length == 0) return PageSampleResult.Unverified;
        var tint = new bool[image.Width * image.Height];
        int fill = ReaderTile.WordFill.ToArgb();
        for (int y = 0; y < image.Height; y++)
            for (int x = 0; x < image.Width; x++)
                tint[y * image.Width + x] = image.GetPixel(x, y).ToArgb() == fill;
        return CompareHighlights(FindHighlights(tint, image.Width, image.Height), expected);
    }

    private static PageSampleResult CompareHighlights(List<Rectangle> highlights, Rectangle[] wordAreas)
    {
        if (highlights.Count == 0) return PageSampleResult.Missing;
        if (highlights.All(highlight => wordAreas.Any(word => MatchesWord(highlight, word))))
            return PageSampleResult.Matched;
        if (highlights.Count == 1 && wordAreas.All(word => !word.IntersectsWith(highlights[0])))
            return PageSampleResult.WrongWord;

        return PageSampleResult.Unverified;
    }

    private static bool MatchesWord(Rectangle highlight, Rectangle word)
    {
        var overlap = Rectangle.Intersect(highlight, word);
        return overlap.Width >= word.Width * 0.50 && overlap.Height >= word.Height * 0.50 &&
            overlap.Width * overlap.Height >= highlight.Width * highlight.Height * 0.70;
    }

    private static bool[] WordTintPixels(Bitmap image, Rectangle frame, out int pagePixels)
    {
        var mask = new bool[frame.Width * frame.Height];
        pagePixels = 0;
        var data = image.LockBits(frame, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        try
        {
            var row = new byte[frame.Width * 3];
            double sentence = PageHighlight.SentenceOpacity;
            double word = PageHighlight.WordOpacity;
            double stacked = word + sentence * (1 - word);
            int redGreen = PageHighlight.Tint.R - PageHighlight.Tint.G;
            int blueGreen = PageHighlight.Tint.B - PageHighlight.Tint.G;
            for (int y = 0; y < frame.Height; y++)
            {
                Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), row, 0, row.Length);
                for (int x = 0; x < frame.Width; x++)
                {
                    int offset = x * 3;
                    int red = row[offset + 2] - row[offset + 1];
                    int blue = row[offset] - row[offset + 1];
                    bool wordTint = MatchesTint(red, blue, redGreen, blueGreen, word) ||
                        MatchesTint(red, blue, redGreen, blueGreen, stacked);
                    mask[y * frame.Width + x] = wordTint;
                    if (wordTint || (Math.Abs(red) <= 7 && Math.Abs(blue) <= 7) ||
                        MatchesTint(red, blue, redGreen, blueGreen, sentence))
                        pagePixels++;
                }
            }
        }
        finally { image.UnlockBits(data); }
        return mask;
    }

    private static bool MatchesTint(int red, int blue, int redGreen, int blueGreen, double opacity)
    {
        // For a neutral background, the overlay creates the same channel differences
        // in light and dark themes. The sentence-only tint has a lower opacity.
        return Math.Abs(red - redGreen * opacity) <= 4 && Math.Abs(blue - blueGreen * opacity) <= 6;
    }

    private static List<Rectangle> FindHighlights(bool[] mask, int width, int height)
    {
        var highlights = new List<Rectangle>();
        var queue = new int[mask.Length];
        for (int start = 0; start < mask.Length; start++)
        {
            if (!mask[start]) continue;
            int count = 0;
            AddPixel(mask, queue, start, ref count);
            int left = width, top = height, right = 0, bottom = 0;
            for (int current = 0; current < count; current++)
            {
                int pixel = queue[current];
                int x = pixel % width;
                int y = pixel / width;
                left = Math.Min(left, x);
                top = Math.Min(top, y);
                right = Math.Max(right, x);
                bottom = Math.Max(bottom, y);
                if (x > 0) AddPixel(mask, queue, pixel - 1, ref count);
                if (x + 1 < width) AddPixel(mask, queue, pixel + 1, ref count);
                if (y > 0) AddPixel(mask, queue, pixel - width, ref count);
                if (y + 1 < height) AddPixel(mask, queue, pixel + width, ref count);
            }
            var bounds = Rectangle.FromLTRB(left, top, right + 1, bottom + 1);
            if (bounds.Width >= 3 && bounds.Height >= 6 &&
                count >= 18 && count >= bounds.Width * bounds.Height * 0.45)
                highlights.Add(bounds);
        }
        // Anti-aliased glyph edges can isolate a tinted counter (e.g. the
        // hole in "o") entirely inside the same marker. Never join neighbors.
        if (highlights.Count > 1 && highlights.All(part => highlights[0].Contains(part)))
            highlights.RemoveRange(1, highlights.Count - 1);
        return highlights;
    }

    private static void AddPixel(bool[] mask, int[] queue, int pixel, ref int count)
    {
        if (!mask[pixel]) return;
        mask[pixel] = false;
        queue[count++] = pixel;
    }
}
