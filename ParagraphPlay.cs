using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Automation;
using System.Windows.Automation.Text;
using System.Windows.Forms;

internal sealed class ParagraphHit
{
    internal readonly int Section;
    internal readonly Point Anchor;
    internal readonly Rectangle Bounds, ButtonBounds;

    private ParagraphHit(int section, Point anchor, Rectangle bounds, Rectangle button)
    {
        Section = section;
        Anchor = anchor;
        Bounds = bounds;
        ButtonBounds = button;
    }

    internal static ParagraphHit FromRows(int section, Point point, Rectangle[] rows, Rectangle viewport)
    {
        var row = rows.FirstOrDefault(r => r.Contains(point));
        if (row.IsEmpty) return null;
        var bounds = rows.Aggregate(Rectangle.Union);
        int size = Math.Max(22, Math.Min(48, row.Height + 4));
        if (size > viewport.Height) return null;
        int y = Math.Max(viewport.Top, Math.Min(viewport.Bottom - size, row.Top + (row.Height - size) / 2));
        int gap = size / 6;
        int x = bounds.Left - gap - size;
        if (x < viewport.Left) x = bounds.Right + gap;
        var button = new Rectangle(x, y, size, size);
        return viewport.Contains(button) ? new ParagraphHit(section, point, bounds, button) : null;
    }

    internal bool Matches(ParagraphHit other)
    {
        return other != null && Section == other.Section && Bounds == other.Bounds && ButtonBounds == other.ButtonBounds;
    }

    // Keep the control visible while the pointer crosses the gutter.
    internal bool Contains(Point point)
    {
        return ButtonBounds.Contains(point) || (Bounds.Top <= point.Y && point.Y < Bounds.Bottom &&
            Rectangle.Union(Bounds, ButtonBounds).Contains(point));
    }
}

internal sealed partial class PageReply
{
    private IList<string> fullNarration;
    private int firstSection;

    // Keep hover provider calls separate from the tile's preflight and the live tracker.
    internal PageReply HoverPage()
    {
        return selection || body == null || document == null ? null :
            new PageReply(Window, title, reply, document, body, renderedText,
                codexScope: codexScope, anchorsOnly: anchorsOnly);
    }

    internal ParagraphHit ParagraphAt(Point point, IList<string> sections)
    {
        if (selection || body == null || document == null || sections == null || sections.Count == 0 ||
            Native.GetForegroundWindow() != Window || (codexScope != null && !codexScope.Mounted())) return null;
        var view = document.Current;
        if (view.IsOffscreen || view.Name != title || !view.BoundingRectangle.Contains(point.X, point.Y) ||
            body.GetText(renderedText.Length + 1) != renderedText) return null;
        var provider = (TextPattern)document.GetCurrentPattern(TextPattern.Pattern);
        var caret = provider.RangeFromPoint(new System.Windows.Point(point.X, point.Y));
        if (caret == null ||
            caret.CompareEndpoints(TextPatternRangeEndpoint.Start, body, TextPatternRangeEndpoint.Start) < 0 ||
            caret.CompareEndpoints(TextPatternRangeEndpoint.Start, body, TextPatternRangeEndpoint.End) > 0) return null;

        if (words == null)
        {
            Sections = sections;
            IndexBody();
            conversation = ConversationViewport.Find(document, body.GetEnclosingElement());
        }
        var viewport = ViewportBounds(view.BoundingRectangle);
        if (!viewport.Contains(point.X, point.Y)) return null;
        // RangeFromPoint can return the nearest caret in whitespace or in an adjacent
        // control. Only a visible row of a fully mapped spoken section can offer Play.
        int offset = Offset(caret, renderedText.Length + 1);
        for (int i = 0; i < sectionIndex.Length; i++)
        {
            var span = sectionIndex[i];
            if (!span.HasWords || offset < words.At(span.Start).Index) continue;
            var end = words.At(span.End - 1);
            if (offset > end.Index + end.Length + 1) continue;
            var rows = VisibleBounds(ReadBounds(RangeForSpan(span, -1)), viewport);
            var hit = ParagraphHit.FromRows(i, point, rows, ToRectangle(viewport));
            if (hit != null) return hit;
        }
        return null;
    }

    // Rebinding after a scroll must find the same occurrence of repeated prose.
    // Always map the full reply before trimming to the spoken suffix.
    internal PageSection[] IndexNarration(PageWords indexed)
    {
        var all = fullNarration ?? Sections;
        var spans = anchorsOnly ? indexed.UniqueSections(all) : indexed.IndexSections(all);
        return firstSection == 0 ? spans : spans.Skip(firstSection).ToArray();
    }

    internal void StartParagraph(IList<string> all, int first)
    {
        PreparedLayout = null;
        fullNarration = all;
        firstSection = first;
        Sections = all.Skip(first).ToArray();
        if (sectionIndex != null) sectionIndex = sectionIndex.Skip(first).ToArray();
    }
}

internal sealed class ParagraphRequest
{
    internal readonly ReplyLookupResult Preview;
    internal readonly ParagraphHit Hit;

    internal ParagraphRequest(ReplyLookupResult preview, ParagraphHit hit)
    {
        Preview = preview;
        Hit = hit;
    }

    internal ReplyLookupResult Apply(ReplyLookupResult fresh, ParagraphHit confirmed)
    {
        if (!Hit.Matches(confirmed) || fresh.Selected || fresh.Page == null ||
            fresh.Target == null || fresh.Target.IsClaudeCode || !ChatTarget.Same(Preview.Target, fresh.Target) ||
            fresh.Text != Preview.Text || fresh.Page.CodexThreadId != Preview.Page.CodexThreadId ||
            fresh.Sections == null || Hit.Section >= fresh.Sections.Count ||
            !fresh.Sections.SequenceEqual(Preview.Sections)) return null;
        fresh.Page.StartParagraph(fresh.Sections, Hit.Section);
        return new ReplyLookupResult(fresh.Text, page: fresh.Page, target: fresh.Target, sections: fresh.Page.Sections)
            { Source = fresh.Source, EarlierReply = fresh.EarlierReply };
    }
}

internal sealed partial class ReplyReader
{
    private Timer paragraphTimer;
    private ParagraphPlayButton paragraphButton;
    private ParagraphRequest paragraphRequest;
    private ReplyLookupResult paragraphPreview;
    private PageReply hoverPage;
    private bool probingParagraph;
    private Point lastProbe;
    private long nextProbe;

    private void WatchParagraphs(ReplyLookupResult result)
    {
        hoverPage = result == null || result.Selected || result.Target == null ||
            result.Target.IsClaudeCode || result.Page == null ? null : result.Page.HoverPage();
        paragraphPreview = hoverPage == null ? null : result;
        nextProbe = 0;
        if (hoverPage == null)
        {
            if (paragraphTimer != null && !closing) paragraphTimer.Stop();
            HideParagraph();
            return;
        }
        if (paragraphTimer == null)
        {
            paragraphTimer = new Timer { Interval = 75 };
            paragraphTimer.Tick += (sender, args) => ProbeParagraph();
            paragraphButton = new ParagraphPlayButton();
            paragraphButton.MouseClick += (sender, args) => {
                var request = paragraphRequest;
                if (args.Button != MouseButtons.Left || request == null || !CanPlayParagraph()) return;
                // Force a new reply range. A prepared layout or opening belongs to a full read.
                ClearPreflight();
                nextTargetCheck = 0;
                Read("paragraph", paragraph: request);
            };
        }
        paragraphTimer.Start();
    }

    private bool CanPlayParagraph()
    {
        return !closing && !reading && !targetStale && targetState == ReadTargetState.Ready &&
            paragraphPreview != null && ChatTarget.Same(displayedTarget, paragraphPreview.Target) &&
            Native.GetForegroundWindow() == paragraphPreview.Target.Window;
    }

    private void HideParagraph()
    {
        paragraphRequest = null;
        if (!closing && paragraphButton != null && paragraphButton.Visible) paragraphButton.Hide();
    }

    private async void ProbeParagraph()
    {
        if (!CanPlayParagraph()) { HideParagraph(); return; }
        var page = hoverPage;
        var preview = paragraphPreview;
        Point point;
        using (Native.PhysicalPixelScope.Enter())
        {
            point = Cursor.Position;
            var window = Native.WindowAt(point);
            if (window != page.Window && (!paragraphButton.Visible || window != paragraphButton.Handle))
            {
                HideParagraph();
                return;
            }
        }
        if (paragraphRequest != null && !paragraphRequest.Hit.Contains(point)) HideParagraph();
        if (probingParagraph || Control.MouseButtons != MouseButtons.None) return;
        // Recheck the original text, even when the cursor is crossing to the button
        // or a wheel scroll changes the page underneath a stationary mouse.
        var prior = paragraphRequest;
        if (prior != null) point = prior.Hit.Anchor;
        if (point == lastProbe && followClock.ElapsedMilliseconds < nextProbe) return;
        probingParagraph = true;
        try
        {
            var hit = await Task.Run(() => {
                using (Native.PhysicalPixelScope.Enter()) return page.ParagraphAt(point, preview.Sections);
            });
            if (page != hoverPage || !CanPlayParagraph() || prior != paragraphRequest) return;
            lastProbe = point;
            nextProbe = followClock.ElapsedMilliseconds + (hit == null ? 800 : 300);
            using (Native.PhysicalPixelScope.Enter())
            {
                // A scroll must never silently retarget Play under the pointer.
                if (hit == null || !hit.Contains(Cursor.Position) ||
                    (prior != null && !prior.Hit.Matches(hit)) || Native.WindowAt(point) != page.Window)
                {
                    HideParagraph();
                    return;
                }
                if (Control.MouseButtons != MouseButtons.None) return;
                paragraphRequest = new ParagraphRequest(preview, hit);
                paragraphButton.ShowAt(hit.ButtonBounds);
            }
        }
        catch (Exception)
        {
            // A detached accessibility provider must not interfere with ordinary Read.
            if (!closing && page == hoverPage)
            {
                lastProbe = point;
                nextProbe = followClock.ElapsedMilliseconds + 800;
                HideParagraph();
            }
        }
        finally { probingParagraph = false; }
    }
}

internal sealed class ParagraphPlayButton : Form
{
    internal ParagraphPlayButton()
    {
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        DoubleBuffered = true;
        Cursor = Cursors.Hand;
        AccessibleName = "Read from this paragraph";
        AccessibleRole = AccessibleRole.PushButton;
        BackColor = Color.FromArgb(94, 72, 204);
    }

    protected override bool ShowWithoutActivation { get { return true; } }
    protected override CreateParams CreateParams
    {
        get
        {
            var style = base.CreateParams;
            style.ExStyle |= 0x08000080; // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
            return style;
        }
    }

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == 0x21) { message.Result = new IntPtr(3); return; } // MA_NOACTIVATE
        base.WndProc(ref message);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        float d = ClientSize.Width;
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        e.Graphics.FillPolygon(Brushes.White, new[] {
            new PointF(d * .38f, d * .25f), new PointF(d * .38f, d * .75f), new PointF(d * .76f, d * .5f) });
    }

    internal void ShowAt(Rectangle bounds)
    {
        using (Native.PhysicalPixelScope.Enter())
        {
            if (!IsHandleCreated) CreateHandle();
            if (Bounds != bounds)
            {
                Bounds = bounds;
                using (var circle = new GraphicsPath())
                {
                    circle.AddEllipse(ClientRectangle);
                    Region = new Region(circle);
                }
            }
            if (!Visible) Show();
        }
    }
}
