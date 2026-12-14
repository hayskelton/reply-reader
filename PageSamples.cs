using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using System.Windows.Forms;

internal sealed class PageSamples
{
    // Frames every five seconds for the first minute, then every ten, so a long reply is covered
    // past the point where the page starts scrolling.
    private const int SampleLimit = 60;
    private const int SessionMilliseconds = 600000;
    private int IntervalMilliseconds { get { return clock.ElapsedMilliseconds < 60000 ? 5000 : 10000; } }
    private const string DeadlineFile = "page-sampling-until.txt";
    private const string ClaudeSettingFile = "claude-code-screenshots.txt";
    private readonly string settingsFolder;
    private readonly string folder;
    private readonly DateTimeOffset deadline;
    private readonly bool claudeCode;
    private readonly string readId;
    private readonly Action<string> onResult;
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private long nextSample;
    private volatile int count;
    private volatile Task save;
    private volatile bool stopped;

    internal PageSamples(string settingsFolder, DateTimeOffset deadline, string claudeReadId = null,
        string codexReadId = null, Action<string> onResult = null)
    {
        this.settingsFolder = settingsFolder;
        this.deadline = deadline;
        this.onResult = onResult;
        claudeCode = claudeReadId != null;
        readId = claudeReadId ?? codexReadId;
        string name = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss-fff", CultureInfo.InvariantCulture);
        if (claudeReadId != null) name += "-claude-code-" + claudeReadId;
        else if (codexReadId != null) name += "-codex-" + codexReadId;
        folder = Path.Combine(settingsFolder, "page-samples", name);
    }

    internal static DateTimeOffset ReadAutomaticDeadline(string settingsFolder)
    {
        try
        {
            string path = Path.Combine(settingsFolder, DeadlineFile);
            DateTimeOffset until;
            if (File.Exists(path) && DateTimeOffset.TryParseExact(File.ReadAllText(path).Trim(), "o",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out until)) return until;
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return DateTimeOffset.MinValue;
    }

    internal static void SaveAutomaticDeadline(string settingsFolder, DateTimeOffset until)
    {
        Directory.CreateDirectory(settingsFolder);
        File.WriteAllText(Path.Combine(settingsFolder, DeadlineFile),
            until.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture), Encoding.UTF8);
    }

    internal static bool ClaudeEnabled(string settingsFolder)
    {
        try
        {
            bool enabled;
            return bool.TryParse(File.ReadAllText(Path.Combine(settingsFolder, ClaudeSettingFile)), out enabled) && enabled;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    internal static void SaveClaudeEnabled(string settingsFolder, bool enabled)
    {
        Directory.CreateDirectory(settingsFolder);
        File.WriteAllText(Path.Combine(settingsFolder, ClaudeSettingFile), enabled.ToString(), Encoding.UTF8);
    }

    internal bool IsFinished
    {
        get
        {
            return stopped || count >= SampleLimit || clock.ElapsedMilliseconds >= SessionMilliseconds ||
                DateTimeOffset.UtcNow >= deadline;
        }
    }

    internal bool IsDue
    {
        get
        {
            long elapsed = clock.ElapsedMilliseconds;
            var previous = save;
            return !IsFinished && elapsed >= Interlocked.Read(ref nextSample) &&
                (previous == null || previous.IsCompleted);
        }
    }

    internal void Stop() { stopped = true; }

    internal void Defer() { Interlocked.Exchange(ref nextSample, clock.ElapsedMilliseconds + 500); }

    // The page worker and the fallback tile can see the same due sample.
    private bool Reserve()
    {
        long due = Interlocked.Read(ref nextSample);
        return IsDue && Interlocked.CompareExchange(ref nextSample,
            clock.ElapsedMilliseconds + IntervalMilliseconds, due) == due;
    }

    internal static void CaptureAttempt(string settings, string readId, IntPtr window,
        DateTimeOffset pressed, DateTimeOffset until, bool claudeCode = false, ClaudePane requestedPane = ClaudePane.None,
        ChatTarget expectedTarget = null)
    {
        string detail = "read_id=" + readId;
        if (claudeCode) detail += " source=ClaudeCode";
        try
        {
            if (window == IntPtr.Zero || (claudeCode ? !Native.IsClaudeDesktopWindow(window) : Native.FindBundledCodex(window) == null))
            {
                ReadTiming.LogEvent(settings, claudeCode ? "Read attempt screenshot skipped: no Claude Desktop window" :
                    "Read attempt screenshot skipped: no Codex window", detail);
                return;
            }
            AutomationElement document;
            AutomationElement scope;
            Rectangle area;
            ChatTarget target = null;
            if (claudeCode)
            {
                target = expectedTarget;
                scope = ClaudeCodeReply.FindCaptureScope(window, target == null ? ClaudePane.None : target.Pane, out document);
                area = target == null || scope == null ? Rectangle.Empty : ClaudeAttemptArea(document, scope);
            }
            else
            {
                document = ActiveReply.OpenDocument(window);
                scope = null;
                area = document == null ? Rectangle.Empty : AttemptArea(document, out scope);
            }
            string title = document == null ? null : document.Current.Name;
            Rectangle clear = Native.UncoveredArea(window, area);
            Rectangle crop = Crop(clear, Rectangle.Empty);
            if (crop.Width < 32 || crop.Height < 16)
            {
                ReadTiming.LogEvent(settings, "Read attempt screenshot skipped: no visible conversation area", detail);
                return;
            }

            if (!AttemptViewCurrent(window, document, scope, title, crop, pressed, target, requestedPane) ||
                !AttemptEnabled(settings, until, claudeCode))
            {
                ReadTiming.LogEvent(settings, "Read attempt screenshot skipped: view or review changed", detail);
                return;
            }
            using (Bitmap image = CopyScreen(crop))
            {
                if (!AttemptViewCurrent(window, document, scope, title, crop, pressed, target, requestedPane) ||
                    !AttemptEnabled(settings, until, claudeCode))
                {
                    ReadTiming.LogEvent(settings, "Read attempt screenshot skipped: view or review changed", detail);
                    return;
                }
                string day = pressed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                string directory = Path.Combine(settings, "page-samples", "attempts", day);
                string name = pressed.ToString("HH-mm-ss-fff", CultureInfo.InvariantCulture) + "-" + readId + ".png";
                Directory.CreateDirectory(directory);
                image.Save(Path.Combine(directory, name), ImageFormat.Png);
                ReadTiming.LogEvent(settings, "Read attempt screenshot saved", detail + " file=attempts/" + day + "/" + name);
            }
        }
        catch (Exception error)
        {
            ReadTiming.LogEvent(settings, "Read attempt screenshot failed", detail + " error=" + error.GetType().Name);
        }
    }

    private static bool AttemptEnabled(string settings, DateTimeOffset until, bool claudeCode)
    {
        return DateTimeOffset.UtcNow < until && (claudeCode ? ClaudeEnabled(settings) : DateTimeOffset.UtcNow < ReadAutomaticDeadline(settings));
    }

    internal static Rectangle ClaudeAttemptArea(AutomationElement document, AutomationElement scope)
    {
        var bounds = scope.Current.BoundingRectangle;
        var walker = TreeWalker.RawViewWalker;
        for (var parent = walker.GetParent(scope); parent != null; parent = walker.GetParent(parent))
        {
            bounds.Intersect(parent.Current.BoundingRectangle);
            if (parent.Equals(document) || bounds.IsEmpty) break;
        }
        var viewport = ConversationViewport.Find(document, scope);
        if (viewport != null) bounds.Intersect(viewport.Bounds(document.Current.BoundingRectangle));
        return ScreenArea(bounds);
    }

    private static bool AttemptViewCurrent(IntPtr window, AutomationElement document, AutomationElement scope, string title,
        Rectangle crop, DateTimeOffset pressed, ChatTarget target, ClaudePane requestedPane)
    {
        if (DateTimeOffset.Now - pressed >= TimeSpan.FromSeconds(3) || document.Current.Name != title ||
            !Native.CanReadWindow(window) || Native.UncoveredArea(window, crop) != crop) return false;
        if (target != null && (!ChatTarget.Same(target, ChatTarget.Capture(window, requestedPane)) ||
            !ClaudeAttemptArea(document, scope).Contains(crop))) return false;
        // Codex can display another app in a pane inside the same native window.
        // Recheck the conversation bounds and exclude embedded documents before saving any pixels.
        if (!scope.Current.BoundingRectangle.Contains(new System.Windows.Rect(crop.X, crop.Y, crop.Width, crop.Height)))
            return false;
        var children = document.FindAll(TreeScope.Descendants, new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document),
            new PropertyCondition(AutomationElement.IsOffscreenProperty, false)));
        var bounds = new System.Windows.Rect(crop.X, crop.Y, crop.Width, crop.Height);
        foreach (AutomationElement child in children)
            if (bounds.IntersectsWith(child.Current.BoundingRectangle)) return false;
        return true;
    }

    private static Rectangle AttemptArea(AutomationElement document, out AutomationElement scope)
    {
        scope = null;
        var walker = TreeWalker.RawViewWalker;
        var markers = document.FindAll(TreeScope.Descendants, new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text),
            new OrCondition(new PropertyCondition(AutomationElement.NameProperty, "ChatGPT said:"),
                new PropertyCondition(AutomationElement.NameProperty, "You said:"))));
        for (int index = markers.Count - 1; index >= 0; index--)
        {
            var marker = markers[index];
            if (ActiveReply.HasDocumentParent(marker, document)) continue;
            var group = walker.GetParent(marker);
            if (group == null || group.Current.ControlType != ControlType.Group) continue;
            var bounds = group.Current.BoundingRectangle;
            for (var parent = walker.GetParent(group); parent != null; parent = walker.GetParent(parent))
            {
                bounds.Intersect(parent.Current.BoundingRectangle);
                if (parent.Equals(document) || bounds.IsEmpty) break;
            }
            var view = ConversationViewport.Find(document, marker);
            if (view != null) bounds.Intersect(view.Bounds(document.Current.BoundingRectangle));
            var area = ScreenArea(bounds);
            if (area.Width >= 32 && area.Height >= 16)
            {
                scope = group;
                return area;
            }
        }

        // The chat composer can identify its scroll region before the first author marker exists.
        var editors = document.FindAll(TreeScope.Descendants, new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit),
            new PropertyCondition(AutomationElement.ClassNameProperty, "ProseMirror"),
            new PropertyCondition(AutomationElement.IsOffscreenProperty, false)));
        AutomationElement composer = null;
        foreach (AutomationElement editor in editors)
        {
            if (editor.Current.IsPassword || ActiveReply.HasDocumentParent(editor, document)) continue;
            if (composer != null) return Rectangle.Empty;
            composer = editor;
        }
        if (composer == null) return Rectangle.Empty;
        var region = ConversationViewport.Find(document, composer);
        if (region == null) return Rectangle.Empty;
        var chat = region.Bounds(document.Current.BoundingRectangle);
        var top = composer.Current.BoundingRectangle.Top;
        if (top <= chat.Top) return Rectangle.Empty;
        scope = region.Element;
        return ScreenArea(ConversationViewport.ClipAboveComposer(chat, top));
    }

    private static Rectangle ScreenArea(System.Windows.Rect bounds)
    {
        if (bounds.IsEmpty || bounds.Width < 32 || bounds.Height < 16) return Rectangle.Empty;
        var area = Rectangle.FromLTRB((int)Math.Ceiling(bounds.Left), (int)Math.Ceiling(bounds.Top),
            (int)Math.Floor(bounds.Right), (int)Math.Floor(bounds.Bottom));
        return Rectangle.Intersect(area, Screen.FromRectangle(area).Bounds);
    }

    internal void Capture(IntPtr window, Rectangle crop, IntPtr sentenceOverlay, IntPtr wordOverlay,
        int section, double playhead, WordCue word, Rectangle[] wordBounds,
        Rectangle[] sentenceBounds = null, string wordGap = null)
    {
        if (!IsDue) return;
        if (!Native.IsSampleAreaClear(window, crop, sentenceOverlay, wordOverlay))
        {
            Defer();
            return;
        }

        if (!Reserve()) return;
        Bitmap image;
        try
        {
            DateTimeOffset time = DateTimeOffset.Now;
            image = CopyScreen(crop);
            if (Native.GetForegroundWindow() != window)
            {
                image.Dispose();
                return;
            }
            SavePage(image, crop, time, section, playhead, word.Context != null, wordBounds, sentenceBounds,
                wordGap, sentenceOverlay != IntPtr.Zero, wordOverlay != IntPtr.Zero);
        }
        catch (Exception error)
        {
            ReadTiming.LogEvent(settingsFolder, "Page sample failed", error.GetType().Name);
        }
    }

    internal void CaptureTracked(Bitmap masked, Rectangle crop, DateTimeOffset time, ReplayTick tick,
        PageLocation location)
    {
        if (tick == null || tick.Between || !tick.Drawn || !location.HasWord ||
            !crop.Contains(location.Word[0]) || crop.Size != masked.Size || !Reserve()) return;
        SavePage(new Bitmap(masked), crop, time, tick.Section, tick.Position, true, location.Word,
            location.Sentence, null, location.HasSentence, true);
    }

    private void SavePage(Bitmap image, Rectangle crop, DateTimeOffset time, int section, double playhead,
        bool hasCue, Rectangle[] wordBounds, Rectangle[] sentenceBounds, string gap, bool sentence, bool word)
    {
        Func<Rectangle, Rectangle> relative = box =>
            new Rectangle(box.X - crop.X, box.Y - crop.Y, box.Width, box.Height);
        save = SaveAsync(image, ++count, time, section + 1, playhead, hasCue,
            wordBounds == null ? null : wordBounds.Select(relative).ToArray(), false,
            sentenceBounds == null ? null : sentenceBounds.Select(relative).ToArray(), gap, sentence, word);
    }

    internal static Rectangle Crop(Rectangle viewport, Rectangle focus)
    {
        if (viewport.Width <= 0 || viewport.Height <= 0) return Rectangle.Empty;
        if (focus.IsEmpty) focus = viewport;
        int width = Math.Min(viewport.Width, 1000);
        int height = Math.Min(viewport.Height, 300);
        int x = focus.Left + focus.Width / 2 - width / 2;
        int y = focus.Top + focus.Height / 2 - height / 2;
        x = Math.Max(viewport.Left, Math.Min(x, viewport.Right - width));
        y = Math.Max(viewport.Top, Math.Min(y, viewport.Bottom - height));
        return new Rectangle(x, y, width, height);
    }

    internal void CaptureClaudeStrip(IntPtr window, ReaderTile tile, int section, double playhead, bool hasWordCue)
    {
        if (!IsDue || !tile.Visible || Native.GetForegroundWindow() != window) return;
        if (!Reserve()) return;
        try
        {
            Rectangle word;
            Bitmap image = tile.CaptureReadingStrip(out word);
            if (image == null) return;
            if (Native.GetForegroundWindow() != window)
            {
                image.Dispose();
                return;
            }
            Rectangle[] expected = word.IsEmpty ? null : new[] { word };
            save = SaveAsync(image, ++count, DateTimeOffset.Now, section + 1, playhead,
                hasWordCue, expected, strip: true);
        }
        catch (Exception error)
        {
            ReadTiming.LogEvent(settingsFolder, "Claude Code strip sample failed", error.GetType().Name);
        }
    }

    private async Task SaveAsync(Bitmap image, int number, DateTimeOffset time, int section, double playhead,
        bool hasWordCue, Rectangle[] expected, bool strip = false, Rectangle[] sentence = null, string wordGap = null,
        bool readerDrewSentence = false, bool readerDrewWord = false)
    {
        try
        {
            PageSampleResult result;
            string sentenceCheck = null;
            using (image)
            {
                result = await Task.Run(() => {
                    PageSampleResult check;
                    if (!strip)
                    {
                        try { sentenceCheck = PageSampleCheck.SentenceCheck(image, sentence); }
                        catch (ArgumentException) { sentenceCheck = "unknown"; }
                        catch (ExternalException) { sentenceCheck = "unknown"; }
                    }
                    try { check = strip ? PageSampleCheck.CompareStrip(image, expected, hasWordCue) :
                        PageSampleCheck.Compare(image, expected, hasWordCue); }
                    catch (ArgumentException) { check = PageSampleResult.Unverified; }
                    catch (ExternalException) { check = PageSampleResult.Unverified; }
                    Save(folder, image, number, time, section, playhead, expected, check,
                        claudeCode ? (strip ? "Reply Reader tile" : "Claude Code page") : null);
                    return check;
                });
            }
            if (number == 1) ReadTiming.LogEvent(settingsFolder, claudeCode ? "Claude Code samples saved" : "Page samples saved", folder);
            // What the screen showed, tied to the read: the pixel check's verdict and the frame behind it.
            EventLog.WriteTo(settingsFolder, "highlight_sample", "read_id", readId, "n", number, "result", result.ToString(),
                "section", section, "playhead_s", Math.Round(playhead, 1), "had_word_cue", hasWordCue,
                "surface", strip ? "tile_strip" : claudeCode ? "claude_page" : "codex_page",
                "sentence", sentenceCheck, "word_gap", wordGap,
                "reader_drew_sentence", strip ? (object)null : readerDrewSentence,
                "reader_drew_word", strip ? (object)null : readerDrewWord,
                "file", Path.Combine(folder, ImageName(number)));
            if (onResult != null)
            {
                onResult(result.ToString());
                if (sentenceCheck != null) onResult("sentence_" + sentenceCheck);
            }
            if (result == PageSampleResult.Missing || result == PageSampleResult.WrongWord)
            {
                string detail = string.Format(CultureInfo.InvariantCulture, "Section {0} at {1:0.000}s | {2}",
                    section, playhead, Path.Combine(folder, ImageName(number)));
                string kind = strip ? "Claude Code strip screenshot" : "Page screenshot";
                ReadTiming.LogEvent(settingsFolder, kind + (result == PageSampleResult.Missing ?
                    ": word highlight missing" : ": wrong word highlighted"), detail);
            }
        }
        catch (Exception error)
        {
            ReadTiming.LogEvent(settingsFolder, "Page sample could not be saved", error.GetType().Name);
        }
    }

    internal static void Save(string folder, Bitmap image, int number, DateTimeOffset time,
        int section, double playhead, Rectangle[] expected, PageSampleResult result, string surface = null)
    {
        Directory.CreateDirectory(folder);
        string file = ImageName(number);
        image.Save(Path.Combine(folder, file), ImageFormat.Png);
        string index = Path.Combine(folder, "samples.tsv");
        if (!File.Exists(index))
            File.WriteAllText(index, "Image\tCaptured\tSection\tPlayhead seconds\tExpected bounds in crop\tHighlight check" +
                (surface == null ? "" : "\tSurface") +
                Environment.NewLine, Encoding.UTF8);
        string bounds = expected == null ? "" : string.Join("|", expected.Select(area =>
            string.Format(CultureInfo.InvariantCulture, "{0},{1},{2},{3}", area.X, area.Y, area.Width, area.Height)));
        string line = string.Join("\t", file, time.ToString("o"), section.ToString(CultureInfo.InvariantCulture),
            playhead.ToString("0.000", CultureInfo.InvariantCulture), bounds, ResultLabel(result));
        if (surface != null) line += "\t" + surface;
        File.AppendAllText(index, line + Environment.NewLine, Encoding.UTF8);
    }

    private static string ImageName(int number)
    {
        return "sample-" + number.ToString("00", CultureInfo.InvariantCulture) + ".png";
    }

    private static string ResultLabel(PageSampleResult result)
    {
        switch (result)
        {
            case PageSampleResult.NoWordCue: return "No word cue";
            case PageSampleResult.Matched: return "Matched";
            case PageSampleResult.Missing: return "Missing";
            case PageSampleResult.WrongWord: return "Wrong word";
            default: return "Unverified";
        }
    }

    internal static Bitmap CopyScreen(Rectangle crop)
    {
        IntPtr screen = GetDC(IntPtr.Zero);
        if (screen == IntPtr.Zero) throw new Win32Exception();
        try { return CopyPixels(screen, crop); }
        finally { ReleaseDC(IntPtr.Zero, screen); }
    }

    internal static Bitmap CopyPixels(IntPtr source, Rectangle crop)
    {
        var image = new Bitmap(crop.Width, crop.Height, PixelFormat.Format24bppRgb);
        try
        {
            using (Graphics graphics = Graphics.FromImage(image))
            {
                IntPtr destination = graphics.GetHdc();
                try
                {
                    const uint sourceCopyWithLayeredWindows = 0x40CC0020;
                    if (!BitBlt(destination, 0, 0, crop.Width, crop.Height,
                        source, crop.X, crop.Y, sourceCopyWithLayeredWindows))
                        throw new Win32Exception();
                }
                finally { graphics.ReleaseHdc(destination); }
            }
            return image;
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr GetDC(IntPtr window);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr window, IntPtr dc);
    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool BitBlt(IntPtr destination, int x, int y, int width, int height,
        IntPtr source, int sourceX, int sourceY, uint operation);
}
