using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

internal sealed class OcrPageWord
{
    internal readonly string Text;
    internal readonly Rectangle Bounds;
    internal readonly int Line;

    internal OcrPageWord(string text, Rectangle bounds, int line)
    {
        Text = text;
        Bounds = bounds;
        Line = line;
    }
}

internal static class WindowsWordOcr
{
    private static readonly object Sync = new object();
    private static OcrEngine engine;

    // Called on the reader's background page worker. The caller keeps ownership of the screen crop.
    internal static OcrPageWord[] Read(Bitmap image) { return Recognize(image, false); }

    internal static OcrPageWord[] ReadHighlighted(Bitmap image) { return Recognize(image, true); }

    private static OcrPageWord[] Recognize(Bitmap image, bool highlighted)
    {
        if (image == null) return Array.Empty<OcrPageWord>();
        try
        {
            lock (Sync)
            {
                if (image.Width > OcrEngine.MaxImageDimension || image.Height > OcrEngine.MaxImageDimension)
                    return Array.Empty<OcrPageWord>();
                if (engine == null) engine = OcrEngine.TryCreateFromUserProfileLanguages();
                if (engine == null) return Array.Empty<OcrPageWord>();
                var area = new Rectangle(0, 0, image.Width, image.Height);
                using (var bitmap = CopyPixels(image, area, highlighted))
                {
                    var operation = engine.RecognizeAsync(bitmap);
                    OcrResult result;
                    try { result = operation.AsTask().GetAwaiter().GetResult(); }
                    finally { operation.Close(); }
                    var words = new List<OcrPageWord>();
                    int line = 0;
                    foreach (var row in result.Lines)
                    {
                        foreach (var word in row.Words)
                        {
                            var rect = word.BoundingRect;
                            var bounds = Rectangle.Intersect(area, Rectangle.FromLTRB(
                                (int)Math.Floor(rect.X), (int)Math.Floor(rect.Y),
                                (int)Math.Ceiling(rect.X + rect.Width), (int)Math.Ceiling(rect.Y + rect.Height)));
                            if (bounds.Width > 0 && bounds.Height > 0 && !string.IsNullOrWhiteSpace(word.Text))
                                words.Add(new OcrPageWord(word.Text, bounds, line));
                        }
                        line++;
                    }
                    return words.ToArray();
                }
            }
        }
        catch (Exception error)
        {
            // An unavailable language pack, stale crop or failed Windows recognizer must not interrupt playback.
            System.Diagnostics.Debug.WriteLine("Local word recognition unavailable: " + error.GetType().Name);
            return Array.Empty<OcrPageWord>();
        }
    }

    private static bool IsMarker(int red, int blue, double alpha)
    {
        return Math.Abs(blue - (PageHighlight.Tint.B - PageHighlight.Tint.G) * alpha) <= 8 &&
            Math.Abs(red - (PageHighlight.Tint.R - PageHighlight.Tint.G) * alpha) <= 6;
    }

    // Windows OCR often drops the one word under our translucent marker.
    // Undo the blend only in the private OCR buffer, preserving the actual frame.
    internal static void RemoveMarker(byte[] pixels)
    {
        const double sentence = PageHighlight.SentenceOpacity;
        const double word = PageHighlight.WordOpacity;
        const double both = word + sentence * (1 - word);
        for (int i = 0; i + 3 < pixels.Length; i += 4)
        {
            int green = pixels[i + 1];
            int blue = pixels[i] - green;
            if (blue < 20 || blue > 90) continue;
            int red = pixels[i + 2] - green;
            double alpha;
            if (IsMarker(red, blue, sentence)) alpha = sentence;
            else if (IsMarker(red, blue, word)) alpha = word;
            else if (IsMarker(red, blue, both)) alpha = both;
            else continue;
            int restored = (int)Math.Round((green - PageHighlight.Tint.G * alpha) / (1 - alpha));
            pixels[i] = pixels[i + 1] = pixels[i + 2] = (byte)Math.Max(0, Math.Min(255, restored));
        }
    }

    private static SoftwareBitmap CopyPixels(Bitmap image, Rectangle area, bool highlighted)
    {
        int rowBytes = checked(area.Width * 4);
        var pixels = new byte[checked(rowBytes * area.Height)];
        var data = image.LockBits(area, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            if (data.Stride == rowBytes) Marshal.Copy(data.Scan0, pixels, 0, pixels.Length);
            else
                for (int row = 0; row < area.Height; row++)
                    Marshal.Copy(IntPtr.Add(data.Scan0, row * data.Stride), pixels, row * rowBytes, rowBytes);
        }
        finally { image.UnlockBits(data); }
        if (highlighted) RemoveMarker(pixels);
        return SoftwareBitmap.CreateCopyFromBuffer(pixels.AsBuffer(), BitmapPixelFormat.Bgra8,
            area.Width, area.Height, BitmapAlphaMode.Ignore);
    }
}
