using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Linq;
using System.Reflection;
using System.Threading;

// Offscreen integration test. The fixture owns the words' expected ink positions independently
// of the shipped Windows OCR, text mapping, highlight colors, and pixel verification in the reader.
internal static class ScreenshotFollowCheck
{
    private const BindingFlags Members = BindingFlags.NonPublic | BindingFlags.Public |
        BindingFlags.Instance | BindingFlags.Static;
    private static MethodInfo read, locate, scrollDirection, compareWord, compareSentence;
    private static ConstructorInfo createMap;
    private static Color sentenceTint, wordTint;
    private static int verifiedWords;

    private static readonly string[] Script = {
        "Distant herons glide above quiet rivers each morning.",
        "Amber lanterns brighten narrow streets during winter.",
        "Copper leaves cover winding paths beside the garden.",
        "Gentle breezes carry silver seeds across the meadow.",
        "Violet petals surround wooden benches near the fountain.",
        "Golden sunlight reaches shaded trails beyond the village.",
        "Patient sailors prepare sturdy ropes before the tide.",
        "Fresh apples fill woven baskets beneath the orchard."
    };

    private sealed class Frame : IDisposable
    {
        internal readonly Bitmap Image;
        internal readonly Rectangle Crop;
        internal readonly Dictionary<int, List<Rectangle>> Words = new Dictionary<int, List<Rectangle>>();
        internal readonly Dictionary<int, List<Rectangle>> Lines = new Dictionary<int, List<Rectangle>>();

        internal Frame(string[] script, int top, int count, int width, Point origin)
        {
            Image = new Bitmap(width, 164, PixelFormat.Format24bppRgb);
            Crop = new Rectangle(origin, Image.Size);
            using (var graphics = Graphics.FromImage(Image))
            using (var font = new Font("Segoe UI", 18, GraphicsUnit.Pixel))
            using (var format = (StringFormat)StringFormat.GenericTypographic.Clone())
            {
                graphics.Clear(Color.White);
                graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                int y = 8;
                for (int section = top; section < Math.Min(top + count, script.Length); section++)
                {
                    Words[section] = new List<Rectangle>();
                    Lines[section] = new List<Rectangle>();
                    int x = 14;
                    var line = Rectangle.Empty;
                    foreach (string word in script[section].Split(' '))
                    {
                        int advance = (int)Math.Ceiling(graphics.MeasureString(word, font, 1000, format).Width);
                        if (x + advance > width - 14)
                        {
                            Lines[section].Add(line);
                            line = Rectangle.Empty;
                            x = 14;
                            y += 29;
                        }
                        Require(y + 26 < Image.Height, "Text fixture exceeds its viewport");
                        graphics.DrawString(word, font, Brushes.Black, new PointF(x, y), format);
                        var ink = FindInk(new Rectangle(x - 1, y, advance + 2, 26));
                        Words[section].Add(ink);
                        line = line.IsEmpty ? ink : Rectangle.Union(line, ink);
                        x += advance + 5;
                    }
                    Lines[section].Add(line);
                    y += 34;
                }
            }
        }

        private Rectangle FindInk(Rectangle cell)
        {
            int left = cell.Right, top = cell.Bottom, right = -1, bottom = -1;
            for (int y = cell.Top; y < cell.Bottom; y++)
                for (int x = cell.Left; x < cell.Right; x++)
                    if (Image.GetPixel(x, y).G < 180)
                    {
                        left = Math.Min(left, x);
                        right = Math.Max(right, x);
                        top = Math.Min(top, y);
                        bottom = Math.Max(bottom, y);
                    }
            Require(right >= left, "No rendered ink in " + cell);
            return Rectangle.FromLTRB(left, top, right + 1, bottom + 1);
        }

        public void Dispose() { Image.Dispose(); }
    }

    private static void BindReader(string path)
    {
        var assembly = Assembly.LoadFrom(path);
        read = assembly.GetType("WindowsWordOcr", true).GetMethod("Read", Members);
        var map = assembly.GetType("ScreenshotWordMap", true);
        createMap = map.GetConstructor(Members, null, new[] {typeof(IList<string>), read.ReturnType, typeof(Rectangle)}, null);
        locate = map.GetMethod("Locate", Members);
        scrollDirection = map.GetMethod("ScrollDirection", Members);
        var checks = assembly.GetType("PageSampleCheck", true);
        compareWord = checks.GetMethod("Compare", Members);
        compareSentence = checks.GetMethod("SentenceCheck", Members);
        var highlight = assembly.GetType("PageHighlight", true);
        var tint = (Color)highlight.GetField("Tint", Members).GetValue(null);
        sentenceTint = LayerColor(highlight, "SentenceOpacity", tint);
        wordTint = LayerColor(highlight, "WordOpacity", tint);
    }

    private static Color LayerColor(Type highlight, string field, Color tint)
    {
        double opacity = (double)highlight.GetField(field, Members).GetValue(null);
        return Color.FromArgb((int)Math.Round(255 * opacity), tint);
    }

    private static object Map(string[] script, Frame frame)
    {
        var words = (Array)read.Invoke(null, new object[] {frame.Image});
        Require(words.Length > 0, "Windows OCR read no English words from the synthetic fixture");
        return createMap.Invoke(new object[] {script, words, frame.Crop});
    }

    private static object[] Cue(string[] script, int section, int index)
    {
        var words = script[section].Split(' ');
        var context = new string[9]; // The timed word and the four neighbors on either side.
        for (int offset = -4; offset <= 4; offset++)
            if (index + offset >= 0 && index + offset < words.Length)
                context[offset + 4] = words[index + offset];
        return new object[] {section, context};
    }

    private static Rectangle[] LocalBoxes(object result, string field, Rectangle crop)
    {
        var boxes = (Rectangle[])result.GetType().GetField(field, Members).GetValue(result);
        return (boxes ?? new Rectangle[0]).Select(r =>
            new Rectangle(r.X - crop.X, r.Y - crop.Y, r.Width, r.Height)).ToArray();
    }

    private static void CheckWord(object map, Frame frame, string[] script, int section, int index,
        Rectangle stale = default(Rectangle))
    {
        var result = locate.Invoke(map, Cue(script, section, index));
        var words = LocalBoxes(result, "Word", frame.Crop);
        var sentence = LocalBoxes(result, "Sentence", frame.Crop);
        var expected = frame.Words[section][index];
        string label = string.Format("Section {0}, word {1} ({2})", section, index, script[section].Split(' ')[index]);
        Require(words.Length == 1 && sentence.Length > 0, label + " was missing");
        using (var marked = new Bitmap(frame.Image))
        {
            using (var graphics = Graphics.FromImage(marked))
            using (var sentenceBrush = new SolidBrush(sentenceTint))
            using (var wordBrush = new SolidBrush(wordTint))
            {
                graphics.FillRectangles(sentenceBrush, sentence);
                graphics.FillRectangles(wordBrush, words);
            }
            Require(WordResult(marked, expected) == "Matched", label + " was highlighted in the wrong place");
            var lines = frame.Lines[section].ToArray();
            Require((string)compareSentence.Invoke(null, new object[] {marked, lines}) == "shown",
                label + " did not highlight the visible sentence");
            if (!stale.IsEmpty)
            {
                Require(!stale.IntersectsWith(expected), "Resize fixture did not move the word");
                Require(WordResult(marked, stale) == "WrongWord", label + " reused coordinates after reflow");
            }
        }
        verifiedWords++;
    }

    private static string WordResult(Bitmap marked, Rectangle expected)
    {
        return compareWord.Invoke(null, new object[] {marked, new[] {expected}, true}).ToString();
    }

    private static void CheckOffscreen(object map, Frame frame, object[] cue, int direction)
    {
        var result = locate.Invoke(map, cue);
        Require(LocalBoxes(result, "Word", frame.Crop).Length == 0, "Guessed a word outside the confirmed viewport");
        Require((int)scrollDirection.Invoke(map, cue) == direction, "Incorrect scroll direction for section " + cue[0]);
    }

    private static void CheckScrolling()
    {
        // 400 ms of source speech per word gives 160 ms between cues at 2.5x.
        // Assert every cue's position. Wall-clock throughput varies with the Windows OCR installation.
        int next = 0, count = 0, moves = 0;
        var playback = new Stopwatch();
        for (int top = 0; top < Script.Length; top += 2)
        {
            using (var frame = new Frame(Script, top, 3, 650, new Point(120 + top, 93 + top)))
            {
                var map = Map(Script, frame);
                playback.Start();
                for (; next < Math.Min(top + 3, Script.Length); next++)
                    for (int word = 0; word < frame.Words[next].Count; word++)
                    {
                        int delay = (int)(count * 160 - playback.ElapsedMilliseconds);
                        if (delay > 0) Thread.Sleep(delay);
                        CheckWord(map, frame, Script, next, word);
                        count++;
                    }
                if (next < Script.Length)
                {
                    CheckOffscreen(map, frame, Cue(Script, next, 2), 1);
                    moves++;
                }
                else CheckOffscreen(map, frame, Cue(Script, 0, 2), -1);
            }
        }
        using (var first = new Frame(Script, 0, 3, 650, new Point(144, 109)))
            CheckWord(Map(Script, first), first, Script, 0, 2);
        Console.WriteLine("{0} synthetic cues at 2.5x, {1} forward scrolls and one backward seek.", count, moves);
    }

    private static void CheckReflow()
    {
        string[] script = {"Rusty lanterns guided patient sailors home while heavy clouds gathered beyond the harbor."};
        List<Rectangle> previous = null;
        int staleChecks = 0;
        int firstLineCount = 0;
        foreach (int width in new[] {525, 285})
            using (var frame = new Frame(script, 0, 1, width, new Point(30 + width / 8, 70)))
            {
                int lines = frame.Lines[0].Count;
                if (firstLineCount > 0) Require(lines > firstLineCount, "Narrowing the fixture did not wrap more lines");
                var map = Map(script, frame);
                var imageBounds = new Rectangle(Point.Empty, frame.Image.Size);
                for (int i = 0; i < frame.Words[0].Count; i++)
                {
                    // An old location can distinguish a wrong word only while it lies inside the smaller crop.
                    var stale = Rectangle.Empty;
                    if (previous != null && imageBounds.Contains(previous[i]) &&
                        !previous[i].IntersectsWith(frame.Words[0][i]))
                    {
                        stale = previous[i];
                        staleChecks++;
                    }
                    CheckWord(map, frame, script, 0, i, stale);
                }
                previous = frame.Words[0];
                firstLineCount = lines;
            }
        Require(staleChecks > 0, "Resize fixture must displace a word to another visible position");
    }

    private static void CheckAmbiguity()
    {
        const string repeat = "Please check the address before you leave tomorrow.";
        string[] duplicated = {repeat, Script[2], repeat};
        using (var frame = new Frame(duplicated, 0, 1, 640, new Point(53, 78)))
        {
            CheckOffscreen(Map(duplicated, frame), frame, Cue(duplicated, 2, 4), 0);
            CheckOffscreen(Map(Script, frame), frame, Cue(Script, 0, 2), 0);
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static int Main(string[] args)
    {
        try
        {
            BindReader(args[0]);
            CheckScrolling();
            CheckReflow();
            CheckAmbiguity();
            Console.WriteLine("Passed {0} word and sentence pixel checks, resize, and ambiguous/unrelated page controls.", verifiedWords);
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }
}


