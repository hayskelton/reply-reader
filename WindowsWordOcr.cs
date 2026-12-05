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
    internal static OcrPageWord[] Read(Bitmap image)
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
                using (var bitmap = CopyPixels(image, area))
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

    private static SoftwareBitmap CopyPixels(Bitmap image, Rectangle area)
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
        return SoftwareBitmap.CreateCopyFromBuffer(pixels.AsBuffer(), BitmapPixelFormat.Bgra8,
            area.Width, area.Height, BitmapAlphaMode.Ignore);
    }
}
