using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using System.Windows.Automation.Text;
using System.Windows.Forms;

internal sealed class InkProof
{
    private readonly int width, height;
    private readonly int[] offsets;
    private readonly bool[] rising;
    private InkProof(Bitmap image, List<int> positions, List<bool> signs)
    {
        width = image.Width;
        height = image.Height;
        offsets = positions.ToArray();
        rising = signs.ToArray();
    }

    internal static bool Current(long now, long validated, long witnessed)
    {
        if (validated < 0 || now < validated) return false;
        if (now - validated <= 180) return true;
        return now - validated <= 900 && witnessed >= validated && now >= witnessed && now - witnessed <= 105;
    }

    private static byte[] Pixels(Bitmap image)
    {
        var bounds = new Rectangle(Point.Empty, image.Size);
        var pixels = new byte[checked(image.Width * image.Height * 3)];
        var data = image.LockBits(bounds, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        try
        {
            int bytes = image.Width * 3;
            if (data.Stride == bytes) Marshal.Copy(data.Scan0, pixels, 0, pixels.Length);
            else for (int row = 0; row < image.Height; row++)
                Marshal.Copy(IntPtr.Add(data.Scan0, row * data.Stride), pixels, row * bytes, bytes);
        }
        finally { image.UnlockBits(data); }
        return pixels;
    }

    internal static InkProof Measure(Bitmap image)
    {
        var pixels = Pixels(image);
        var indices = new List<int>();
        var signs = new List<bool>();
        for (int y = 1; y < image.Height; y += 3)
            for (int x = 0; x + 1 < image.Width; x += 2)
            {
                int i = (y * image.Width + x) * 3 + 1;
                int delta = pixels[i+3] - pixels[i];
                if (Math.Abs(delta) < 70) continue;
                indices.Add(i);
                signs.Add(delta > 0);
            }
        return indices.Count < 24 ? null : new InkProof(image, indices, signs);
    }

    internal bool Matches(Bitmap image)
    {
        if (image.Width != width || image.Height != height) return false;
        var pixels = Pixels(image);
        int changed = 0;
        for (int j = 0; j < offsets.Length; j++)
        {
            int i = offsets[j], delta = pixels[i+3] - pixels[i];
            if ((rising[j] ? delta < 22 : delta > -22) && ++changed * 100 > offsets.Length * 3)
                return false;
        }
        return true;
    }
}

internal sealed class ReplyPixels
{
    internal readonly Rectangle[] Lines;
    internal readonly Rectangle Area;
    private readonly IntPtr window;
    private readonly string title, text;
    private readonly AutomationElement document;
    private readonly TextPatternRange range;
    private readonly Func<bool> mounted;
    private readonly System.Windows.Rect view;
    private readonly Func<System.Windows.Rect> bounds;
    private static readonly Condition Covers = new AndCondition(
        new PropertyCondition(AutomationElement.IsOffscreenProperty, false), new OrCondition(
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document),
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit),
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Menu),
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Window),
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ToolTip),
        new PropertyCondition(AutomationElement.IsPasswordProperty, true)));

    internal ReplyPixels(IntPtr window, string title, string text, AutomationElement document,
        TextPatternRange range, Func<bool> mounted, Rectangle[] lines, System.Windows.Rect view,
        Func<System.Windows.Rect> bounds)
    {
        this.window = window;
        this.title = title;
        this.text = text;
        this.document = document;
        this.range = range;
        this.mounted = mounted;
        this.view = view;
        this.bounds = bounds;
        Lines = lines;
        var area = lines.Aggregate(Rectangle.Union);
        Area = Rectangle.Intersect(area, Screen.FromRectangle(area).Bounds);
    }

    internal static void Mask(Bitmap image, Rectangle crop, Rectangle[] lines)
    {
        using (var graphics = Graphics.FromImage(image))
        using (var outside = new Region(new Rectangle(Point.Empty, image.Size)))
        {
            foreach (var row in lines)
            {
                var rect = Rectangle.Intersect(crop, row);
                if (rect.Width <= 0 || rect.Height < 4) continue;
                rect.Offset(-crop.Left, -crop.Top);
                outside.Exclude(rect);
            }
            graphics.FillRegion(Brushes.White, outside);
        }
    }

    internal bool Verified(Rectangle crop)
    {
        if (!Area.Contains(crop) || window != Native.GetForegroundWindow() ||
            document.Current.IsOffscreen || document.Current.Name != title ||
            (mounted != null && !mounted()) || view != bounds() ||
            range.GetText(text.Length + 1) != text) return false;
        var screen = new System.Windows.Rect(crop.X, crop.Y, crop.Width, crop.Height);
        var cache = new CacheRequest();
        cache.Add(AutomationElement.BoundingRectangleProperty);
        using (cache.Activate())
            foreach (AutomationElement element in document.FindAll(TreeScope.Descendants, Covers))
                if (element.Cached.BoundingRectangle.IntersectsWith(screen)) return false;
        return window == Native.GetForegroundWindow() &&
            Lines.SequenceEqual(PageReply.VisibleBounds(range.GetBoundingRectangles(), view));
    }

    internal Rectangle ClearArea(IntPtr sentence, IntPtr word)
    {
        return Native.UncoveredAreaExcept(window, Area, sentence, word);
    }

    internal Bitmap Copy(Rectangle crop, IntPtr sentence, IntPtr word)
    {
        if (crop.Width < 24 || crop.Height < 8 || !Area.Contains(crop) ||
            !Native.IsSampleAreaClear(window, crop, sentence, word) ||
            Native.UncoveredAreaExcept(window, crop, sentence, word) != crop) return null;
        var image = PageSamples.CopyScreen(crop);
        try
        {
            if (!Native.IsSampleAreaClear(window, crop, sentence, word) ||
                Native.UncoveredAreaExcept(window, crop, sentence, word) != crop) return null;
            Mask(image, crop, Lines);
            var result = image;
            image = null;
            return result;
        }
        finally { if (image != null) image.Dispose(); }
    }
}
