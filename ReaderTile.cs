using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Windows.Forms;

internal enum ReadTargetState { Checking, Ready, NoChat, NoReply, Unverified, Reading, NoBrowserPassage, ChooseClaudePane }
// Saved: the reply comes from the chat's saved history because the page could not confirm it.
// Earlier: it is the newest completed reply, but a later turn is still running or was interrupted.
internal enum ReadNote { None, Saved, Earlier }
internal enum TileGlyph { None, Play, Pause, Stop, Previous, Next, SkipBack, SkipForward, More, Minus, Plus, Close, Pin }

// The desktop player keeps transport and source in fixed positions as its extras open.
internal sealed class ReaderTile : Form
{
    private const int NoActivate = 0x08000000;
    private const int ToolWindow = 0x00000080;
    private const int MouseActivate = 0x0021;
    private const int DoNotActivate = 3;
    private const int TileWidth = 300;
    private const int TileHeight = 58;
    private const int VerticalWidth = 84;
    private const int VerticalHeight = 210;
    private int TransportHeight { get { return IsVertical ? 128 : 40; } }
    private static readonly Color TextInk = Color.FromArgb(24, 36, 46);
    private static readonly Color SecondaryInk = Color.FromArgb(76, 87, 101);
    private static readonly Color Edge = Color.FromArgb(214, 220, 226);
    private static readonly Color Hover = Color.FromArgb(237, 241, 244);
    private static readonly Color ReadyInk = Color.FromArgb(31, 126, 89);
    private static readonly Color WarningInk = Color.FromArgb(149, 82, 25);
    internal static readonly Color WordFill = Color.FromArgb(170, 173, 250);
    private const int StripHeight = 35;
    private const int ExtraRow = 26;
    private int ExtraHeight { get { return IsVertical ? ExtraRow + 12 : ExtraRow; } }
    private const int NoteWidth = 156;
    private const float MinZoom = 0.7f;
    private const float MaxZoom = 2f;
    private static readonly string PlacementFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodexReplyReader", "tile-position.txt");

    private readonly float dpiScale;
    private readonly ContextMenuStrip tileMenu;
    private readonly Dictionary<FollowMode, ToolStripMenuItem> followItems = new Dictionary<FollowMode, ToolStripMenuItem>();
    private readonly bool rememberPlacement;
    private readonly Func<int[]> readProgress;
    private readonly Func<string> remainingTime;
    private readonly IconButton readButton;
    private readonly IconButton pinButton;
    private readonly Label paceLabel;
    private readonly Control statusRow;
    private readonly IconButton switchButton;
    private readonly IconButton projectChatButton;
    private readonly IconButton sideThreadButton;
    private readonly Control remedy;
    private readonly Timer dragTimer;
    private readonly Timer progressTimer;
    private readonly Timer problemTimer;
    private readonly Timer collapseTimer;
    private readonly List<Control> secondaryControls = new List<Control>();
    private readonly Control resizeGrip;
    private readonly Panel readingStrip;
    private readonly TileNote note;
    private readonly Dictionary<Control, Rectangle> layout = new Dictionary<Control, Rectangle>();
    private readonly Dictionary<Control, Rectangle> verticalLayout = new Dictionary<Control, Rectangle>();
    private Font statusFont = new Font("Segoe UI", 8.5f);
    private Font buttonFont = new Font("Segoe UI", 9f, FontStyle.Bold);
    private float zoom = 1f;
    private Point dragStart;
    private Point dragOrigin;
    private int dragRight;
    private float dragZoom;
    private bool resizing;
    private bool gripOnLeft;
    private bool stripOpen;
    private string[] stripWords;
    private int stripHighlight = -1;
    private Rectangle paintedStripWord;
    private string stripMessage;

    private string activity = "Ready to read";
    private string targetTitle;
    private ReadTargetState targetState = ReadTargetState.Checking;
    private ReadNote targetNote;
    private string preflightText;
    private string problemHeadline;
    private string problemRemedy;
    private string switchTitle;
    private int section = -1;
    private int sectionCount;
    private string statusText = "", statusSource = "", readyNote = "";
    private string sectionText = "";
    private string countdown = "";
    private Color statusColor = TextInk;
    private Color dotColor = SecondaryInk;
    private bool expanded, disposingPlayer;

    internal bool IsVertical { get; private set; }
    internal event Action PinChanged;
    internal float Zoom { get { return zoom; } }
    private int LayoutWidth { get { return IsVertical ? VerticalWidth : TileWidth; } }
    private int LayoutHeight { get { return IsVertical ? VerticalHeight : TileHeight; } }
    private int Margin0 { get { return IsVertical ? 7 : 9; } }
    private bool RemedyOpen { get { return !IsVertical && problemRemedy != null && switchTitle == null; } }
    private bool PaneChoiceOpen { get { return targetState == ReadTargetState.ChooseClaudePane; } }
    private int ExtraRows { get { return PaneChoiceOpen && IsVertical ? 2 : PaneChoiceOpen || switchTitle != null || RemedyOpen ? 1 : 0; } }
    private int DisplayHeight { get { return LayoutHeight + (expanded ? TransportHeight : 0) + ExtraRows * ExtraHeight + (stripOpen ? StripHeight : 0); } }
    private int ExpandedHeight { get { return LayoutHeight + TransportHeight + Math.Max(1, ExtraRows) * ExtraHeight + StripHeight; } }

    internal ReaderTile(Action read, Action stop, Action<int> moveSection, Action<int> changePace,
        bool restorePlacement = true, Action<FollowMode> changeFollowMode = null,
        Func<int[]> progress = null, Action readOther = null, Action<int> skipSeconds = null,
        Func<string> remainingTime = null, Action bookmark = null, Func<string> bookmarkLabel = null, Action clearBookmark = null,
        Action<ClaudePane> pickPane = null)
    {
        using (Graphics display = Graphics.FromHwnd(IntPtr.Zero)) dpiScale = display.DpiX / 96f;
        rememberPlacement = restorePlacement;
        readProgress = progress;
        this.remainingTime = remainingTime;
        Text = "Reply Reader Tile";
        AutoScaleMode = AutoScaleMode.None;
        ClientSize = new Size(Scale(TileWidth), Scale(TileHeight));
        FormBorderStyle = FormBorderStyle.None;
        // Without this, Windows widens a narrow tile to its default minimum when the window is created.
        MinimumSize = new Size(1, 1);
        ShowInTaskbar = true;
        StartPosition = FormStartPosition.Manual;
        BackColor = Color.White;
        DoubleBuffered = true;
        tileMenu = new ContextMenuStrip { ShowItemToolTips = false };
        var follow = new ToolStripMenuItem("Follow along");
        follow.DropDown.ShowItemToolTips = false;
        foreach (FollowMode mode in new[] { FollowMode.Page, FollowMode.Strip, FollowMode.Off })
        {
            FollowMode choice = mode;
            var item = new ToolStripMenuItem(FollowModeLabel(choice));
            item.Click += (sender, args) => {
                if (changeFollowMode == null) SetFollowMode(choice);
                else changeFollowMode(choice);
            };
            followItems.Add(choice, item);
            follow.DropDownItems.Add(item);
        }
        tileMenu.Items.Add(follow);
        var vertical = new ToolStripMenuItem("Vertical layout");
        vertical.Click += (sender, args) => SetVertical(!IsVertical);
        tileMenu.Opening += (sender, args) => vertical.Checked = IsVertical;
        tileMenu.Items.Add(vertical);
        if (skipSeconds != null)
        {
            tileMenu.Items.Add(new ToolStripSeparator());
            tileMenu.Items.Add("Previous section", null, (sender, args) => moveSection(-1));
            tileMenu.Items.Add("Next section", null, (sender, args) => moveSection(1));
        }
        if (bookmark != null && bookmarkLabel != null)
        {
            var mark = tileMenu.Items.Add("Bookmark position", null, (sender, args) => bookmark());
            var clear = clearBookmark == null ? null : tileMenu.Items.Add("Clear bookmark", null, (sender, args) => clearBookmark());
            tileMenu.Opening += (sender, args) => {
                string caption = bookmarkLabel();
                mark.Visible = caption != null;
                if (caption != null) mark.Text = caption;
                if (clear != null) clear.Visible = caption == "Return to bookmark";
            };
        }
        ContextMenuStrip = tileMenu;
        dragTimer = new Timer { Interval = 16 };
        dragTimer.Tick += (sender, args) => {
            if ((Control.MouseButtons & MouseButtons.Left) == 0) EndDrag();
            else DragTo(Cursor.Position);
        };

        readButton = AddIcon(TileGlyph.Play, "Read", 10, 11, 36, 36, new Rectangle(17, 34, 50, 45), read, "Read the latest reply");
        readButton.BackColor = Color.FromArgb(241, 240, 252);
        readButton.HoverColor = Color.FromArgb(226, 225, 250);
        AddIcon(TileGlyph.Stop, "Stop", 49, 13, 32, 32, new Rectangle(26, 84, 32, 28), stop, "Stop reading").ActivateOnPress = true;
        secondaryControls.Add(AddIcon(skipSeconds == null ? TileGlyph.Previous : TileGlyph.SkipBack, "Prev", 15, 59, 32, 30, new Rectangle(9, VerticalHeight, 31, 29),
            () => { if (skipSeconds == null) moveSection(-1); else skipSeconds(-10); }, skipSeconds == null ? "Previous section" : "Back ten seconds"));
        secondaryControls.Add(AddIcon(skipSeconds == null ? TileGlyph.Next : TileGlyph.SkipForward, "Next", 50, 59, 32, 30, new Rectangle(44, VerticalHeight, 31, 29),
            () => { if (skipSeconds == null) moveSection(1); else skipSeconds(10); }, skipSeconds == null ? "Next section" : "Forward ten seconds"));
        secondaryControls.Add(AddIcon(TileGlyph.Minus, "−", 105, 59, 28, 30, new Rectangle(9, VerticalHeight + 56, 31, 28), () => changePace(-1), "Slower"));
        paceLabel = new Label {
            ForeColor = TextInk, Font = buttonFont, TextAlign = ContentAlignment.MiddleCenter,
            AccessibleName = "Reading speed"
        };
        Place(paceLabel, 134, 59, 48, 30, new Rectangle(9, VerticalHeight + 31, 66, 24));
        secondaryControls.Add(paceLabel);
        secondaryControls.Add(AddIcon(TileGlyph.Plus, "+", 183, 59, 28, 30, new Rectangle(44, VerticalHeight + 56, 31, 28), () => changePace(1), "Faster"));
        var more = AddIcon(TileGlyph.More, "Settings", 252, 59, 34, 30, new Rectangle(24, VerticalHeight + 87, 36, 27), null, "Player settings");
        more.Click += (sender, args) => tileMenu.Show(more, new Point(0, more.Height));
        secondaryControls.Add(more);
        pinButton = AddIcon(TileGlyph.Pin, "Pin", 239, 15, 24, 26, new Rectangle(9, 6, 25, 23), TogglePin, null);
        pinButton.AccessibleName = "Always on top";
        var hide = AddIcon(TileGlyph.Close, "×", 267, 15, 24, 26, new Rectangle(50, 6, 25, 23), () => { EventLog.Write("tile", "action", "hide"); Hide(); },
            "Hide the tile. Click its taskbar icon or the tray bubble to bring it back.");
        hide.ForeColor = SecondaryInk;
        hide.AccessibleName = "Hide floating tile";

        statusRow = new Control { AccessibleRole = AccessibleRole.StaticText };
        statusRow.Paint += PaintStatus;
        Place(statusRow, 90, 8, 145, 41, new Rectangle(5, 116, 74, 77));

        switchButton = new IconButton {
            Glyph = TileGlyph.None, BackColor = Color.FromArgb(241, 240, 252), ForeColor = TextInk, Font = statusFont,
            HoverColor = Hover, Cursor = Cursors.Hand, Visible = false,
            Unit = () => dpiScale * zoom
        };
        switchButton.Click += (sender, args) => { if (readOther != null) readOther(); };
        Controls.Add(switchButton);
        projectChatButton = AddPaneChoice("Project chat", ClaudePane.ProjectChat, pickPane);
        sideThreadButton = AddPaneChoice("Side thread", ClaudePane.SideThread, pickPane);
        remedy = new Control {
            ForeColor = SecondaryInk, Font = statusFont,
            AccessibleRole = AccessibleRole.StaticText, Visible = false
        };
        // Label.AutoEllipsis also creates a hover popup. Paint the clipped text directly.
        remedy.Paint += (sender, args) => TextRenderer.DrawText(args.Graphics, remedy.Text, remedy.Font,
            remedy.ClientRectangle, remedy.ForeColor, TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter |
            TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        Controls.Add(remedy);
        readingStrip = new Panel { BackColor = Color.White, Visible = false, AccessibleName = "Reading strip" };
        Controls.Add(readingStrip);
        readingStrip.Paint += PaintReadingStrip;
        resizeGrip = new Control { AccessibleName = "Resize tile" };
        Controls.Add(resizeGrip);
        resizeGrip.Paint += PaintGrip;
        foreach (Control handle in new Control[] { this, statusRow, paceLabel, remedy, readingStrip }) AddDragHandle(handle, false);
        AddDragHandle(resizeGrip, true);

        note = new TileNote();
        progressTimer = new Timer { Interval = 250 };
        progressTimer.Tick += (sender, args) => RefreshProgress();
        problemTimer = new Timer { Interval = 30000 };
        problemTimer.Tick += (sender, args) => SetProblem(null);

        collapseTimer = new Timer { Interval = 220 };
        collapseTimer.Tick += (sender, args) => {
            collapseTimer.Stop();
            if (!Bounds.Contains(Cursor.Position) && !ContainsFocus && !tileMenu.Visible && !dragTimer.Enabled)
                SetExpanded(false);
        };
        foreach (Control control in Controls) WatchTransport(control);
        WatchTransport(this);
        tileMenu.Closed += (sender, args) => collapseTimer.Start();

        TopMost = true;
        Rectangle area = Screen.PrimaryScreen.WorkingArea;
        Location = new Point(area.Right - Width - Scale(18), area.Bottom - Height - Scale(18));
        if (restorePlacement) RestorePlacement();
        ApplyLayout();
        FitToScreen();
        UpdatePinButton();
        SetFollowMode(FollowMode.Strip);
        Sync(Program.DefaultRate, "Ready to read");
    }

    internal static string FollowModeLabel(FollowMode mode)
    {
        if (mode == FollowMode.Page) return "On page";
        return mode == FollowMode.Strip ? "In tile" : "Off";
    }

    internal void SetFollowMode(FollowMode mode)
    {
        foreach (var entry in followItems) entry.Value.Checked = entry.Key == mode;
        UpdateStatus();
    }

    internal void SetVertical(bool vertical)
    {
        if (IsVertical == vertical) return;
        Rectangle area = Screen.FromRectangle(Bounds).WorkingArea;
        int oldWidth = Width;
        IsVertical = vertical;
        SetZoom(zoom, area);
        ApplyLayout();
        Left = AnchoredLeft(Left, oldWidth, Width, area);
        FitToScreen(area);
        SavePlacement();
        UpdateStatus();
        EventLog.Write("tile", "action", "layout", "vertical", IsVertical, "zoom", zoom, "width", Width, "height", Height);
    }

    internal void Sync(int rate, string current, bool pageFallback = false)
    {
        activity = current ?? "Ready to read";
        paceLabel.Text = ReaderPanel.PaceLabels[ReaderPanel.PaceIndex(rate)];
        bool idle = activity == "Ready to read" || activity == "Needs attention";
        bool preparingPlayback = activity == "Preparing playback";
        string action = activity == PlaybackTransport.ReadingActivity || preparingPlayback ? "Pause" : activity == "Paused" ? "Resume" : "Read";
        readButton.AccessibleDescription = action + " the current passage (Ctrl+Shift+F9)";
        if (readButton.Text != action)
        {
            readButton.Text = action;
            readButton.AccessibleName = action;
            readButton.Glyph = action == "Pause" ? TileGlyph.Pause : TileGlyph.Play;
            readButton.Invalidate();
        }
        readButton.ActivateOnPress = action == "Pause";
        // Finding the reply and waiting for the first audio cannot be paused yet.
        readButton.Enabled = idle || action != "Read" || preparingPlayback;
        if (!idle && problemHeadline != null) ClearProblem();
        if (idle) { section = -1; sectionCount = 0; }
        progressTimer.Enabled = !idle && (readProgress != null || remainingTime != null);
        countdown = idle || remainingTime == null ? "" : remainingTime() ?? "";
        UpdateStatus();
    }

    internal void SetReadTarget(string title, ReadTargetState state, ReadNote targetNoteValue = ReadNote.None)
    {
        bool choiceWasOpen = PaneChoiceOpen;
        if (problemHeadline != null && !string.Equals(title, targetTitle, StringComparison.Ordinal)) ClearProblem();
        targetTitle = title;
        targetState = state;
        targetNote = targetNoteValue;
        if (choiceWasOpen != PaneChoiceOpen) FitContent();
        else UpdateStatus();
    }

    private IconButton AddPaneChoice(string label, ClaudePane pane, Action<ClaudePane> pickPane)
    {
        var button = new IconButton {
            Text = label, AccessibleName = "Read " + label, Glyph = TileGlyph.None,
            BackColor = Color.FromArgb(241, 240, 252), ForeColor = TextInk, Font = statusFont,
            HoverColor = Hover, Cursor = Cursors.Hand, Visible = false, Unit = () => dpiScale * zoom
        };
        if (pickPane != null) button.Click += (sender, args) => pickPane(pane);
        Controls.Add(button);
        return button;
    }

    internal void SetPreflight(string text)
    {
        preflightText = string.IsNullOrEmpty(text) ? null : text;
        UpdateStatus();
    }

    // A failed read says what went wrong on the status line and what to do next beside it.
    internal void SetProblem(string message)
    {
        problemTimer.Stop();
        if (string.IsNullOrWhiteSpace(message)) { ClearProblem(); UpdateStatus(); return; }
        string text = message.Trim();
        int split = text.IndexOf(". ", StringComparison.Ordinal);
        problemHeadline = (split < 0 ? text : text.Substring(0, split)).TrimEnd('.');
        problemRemedy = split < 0 ? null : text.Substring(split + 2);
        problemTimer.Start();
        UpdateStatus();
        FitContent();
        ShowNote();
    }

    private void ClearProblem()
    {
        problemTimer.Stop();
        if (problemHeadline == null) return;
        problemHeadline = null;
        problemRemedy = null;
        note.Hide();
        FitContent();
    }

    // While paused, offers the chat that is open now when it is not the one being read.
    internal void SetSwitchOffer(string title)
    {
        if (string.Equals(switchTitle, title, StringComparison.Ordinal)) return;
        switchTitle = string.IsNullOrWhiteSpace(title) ? null : title;
        FitContent();
    }

    private void RefreshProgress()
    {
        if (activity == "Ready to read" || activity == "Needs attention") return;
        int[] current = readProgress == null ? null : readProgress();
        int count = current == null ? 0 : current[1];
        int next = current == null ? -1 : current[0] >= 0 ? current[0] : count == sectionCount ? section : -1;
        string time = remainingTime == null ? "" : remainingTime() ?? "";
        if (count == sectionCount && next == section && time == countdown) return;
        countdown = time;
        sectionCount = count;
        section = next;
        UpdateStatus();
    }

    private void UpdateStatus()
    {
        if (statusRow == null) return;
        bool idle = activity == "Ready to read" || activity == "Needs attention";
        bool readable = targetState == ReadTargetState.Ready || targetState == ReadTargetState.Reading;
        statusSource = targetTitle ?? "";
        readyNote = "";
        dotColor = SecondaryInk;
        statusColor = TextInk;
        if (idle && problemHeadline != null)
        {
            statusText = problemHeadline;
            dotColor = statusColor = WarningInk;
        }
        else if (activity == "Paused") statusText = "Paused";
        else if (activity == PlaybackTransport.ReadingActivity)
        {
            statusText = "Reading";
            dotColor = ReadyInk;
        }
        else if (!idle)
            statusText = activity == "Finding reply" || activity == "Opening passage" ? activity : "Preparing audio";
        else if (activity == "Needs attention")
        {
            statusText = "Needs attention";
            dotColor = WarningInk;
        }
        else if (readable)
        {
            statusText = "Ready";
            readyNote = targetNote == ReadNote.Earlier ? "Earlier reply" : targetNote == ReadNote.Saved ? "Saved reply" : "";
            dotColor = ReadyInk;
        }
        else if (targetState == ReadTargetState.NoChat)
        {
            statusText = "No readable text";
            statusSource = "";
        }
        else if (targetState == ReadTargetState.NoBrowserPassage)
        {
            statusText = "Select text";
            statusSource = "Chrome";
        }
        else if (targetState == ReadTargetState.ChooseClaudePane) statusText = "Choose a pane";
        else if (targetState == ReadTargetState.NoReply) statusText = "No reply yet";
        else if (targetState == ReadTargetState.Unverified) statusText = "Checking reply";
        else statusText = "Checking…";

        sectionText = idle || sectionCount == 0 || section < 0 ? "" :
            (section + 1).ToString(CultureInfo.InvariantCulture) + "/" + sectionCount.ToString(CultureInfo.InvariantCulture);
        string label = statusText + (statusSource.Length == 0 ? "" : " · " + statusSource);
        statusRow.AccessibleName = label;
        statusRow.AccessibleDescription = label + (readyNote.Length == 0 ? "" : ", " + readyNote) +
            (sectionText.Length == 0 ? "" : ", section " + sectionText) +
            (countdown.Length == 0 ? "" : ", " + countdown + " remaining") +
            (problemRemedy != null && idle ? "\n" + problemRemedy : "") +
            (preflightText != null && idle && problemHeadline == null ? "\n" + preflightText : "");

        switchButton.Text = switchTitle == null ? "" : IsVertical ? "Read new" : "Read " + switchTitle + " instead";
        switchButton.AccessibleName = switchTitle == null ? "" : "Read " + switchTitle + " instead";
        switchButton.AccessibleDescription = switchTitle == null ? "" : "Stop this reply and read " + switchTitle;
        remedy.Text = problemRemedy ?? "";
        remedy.AccessibleName = remedy.Text;
        remedy.Invalidate();
        statusRow.Invalidate();
        Invalidate(new Rectangle(0, 0, ClientSize.Width, Scale(4)));
    }

    private void PaintStatus(object sender, PaintEventArgs args)
    {
        string progress = readyNote.Length > 0 ? readyNote : countdown.Length > 0 ? countdown : sectionText;
        if (IsVertical)
        {
            PaintVerticalStatus(args.Graphics, progress);
            return;
        }
        const TextFormatFlags flags = TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix |
            TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis;
        Graphics g = args.Graphics;
        Rectangle area = statusRow.ClientRectangle;
        int lineHeight = statusSource.Length == 0 ? area.Height : area.Height / 2;
        int dot = Scale(7), start = dot + Scale(5);
        int progressWidth = progress.Length == 0 ? 0 : TextRenderer.MeasureText(g, progress, statusFont, Size.Empty, flags).Width + Scale(3);
        // Retain the playback state on small tiles; the countdown can use the right edge when it fits.
        int stateWidth = TextRenderer.MeasureText(g, statusText, buttonFont, Size.Empty, flags).Width;
        if (start + stateWidth + Scale(4) + progressWidth > area.Width)
        {
            if (readyNote.Length > 0)
            {
                progress = targetNote == ReadNote.Earlier ? "Earlier" : "Saved";
                progressWidth = TextRenderer.MeasureText(g, progress, statusFont, Size.Empty, flags).Width + Scale(3);
            }
            else progressWidth = 0;
        }
        var renderState = g.Save();
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var brush = new SolidBrush(dotColor)) g.FillEllipse(brush, 0, (lineHeight - dot) / 2, dot, dot);
        g.Restore(renderState);
        TextRenderer.DrawText(g, statusText, buttonFont, new Rectangle(start, 0, area.Width - start - progressWidth, lineHeight), statusColor, flags);
        if (progressWidth > 0)
            TextRenderer.DrawText(g, progress, statusFont, new Rectangle(0, 0, area.Width, lineHeight), SecondaryInk,
                (flags & ~TextFormatFlags.EndEllipsis) | TextFormatFlags.Right);
        if (statusSource.Length > 0)
            TextRenderer.DrawText(g, statusSource, statusFont, new Rectangle(0, lineHeight, area.Width, area.Height - lineHeight), SecondaryInk, flags);
    }

    private void PaintVerticalStatus(Graphics g, string progress)
    {
        const TextFormatFlags text = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix;
        const TextFormatFlags wrap = text | TextFormatFlags.WordBreak | TextFormatFlags.HorizontalCenter;
        Rectangle area = statusRow.ClientRectangle;
        string state = statusText == problemHeadline ? "Read issue" : statusText;
        int dot = Scale(6), gap = Scale(4);
        int titleRoom = Math.Max(1, area.Width - dot - gap);
        Size title = TextRenderer.MeasureText(g, state, buttonFont, new Size(titleRoom, int.MaxValue), wrap);
        int titleWidth = Math.Min(title.Width, titleRoom);
        int detailHeight = progress.Length == 0 ? 0 : TextRenderer.MeasureText(g, progress, statusFont, Size.Empty, text).Height + gap;
        int sourceHeight = statusSource.Length == 0 ? 0 : Math.Max(0, Math.Min(
            TextRenderer.MeasureText(g, statusSource, statusFont, new Size(area.Width, int.MaxValue), wrap).Height,
            area.Height - title.Height - detailHeight - gap));
        int blockHeight = title.Height + (sourceHeight > 0 ? gap + sourceHeight : 0) + detailHeight;
        int y = Math.Max(0, (area.Height - blockHeight) / 2);
        int x = (area.Width - titleWidth - dot - gap) / 2;
        GraphicsState drawing = g.Save();
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var brush = new SolidBrush(dotColor)) g.FillEllipse(brush, x, y + (buttonFont.GetHeight(g) - dot) / 2, dot, dot);
        g.Restore(drawing);
        TextRenderer.DrawText(g, state, buttonFont, new Rectangle(x + dot + gap, y, titleWidth, title.Height), statusColor, wrap);
        y += title.Height;
        if (sourceHeight > 0)
        {
            y += gap;
            TextRenderer.DrawText(g, statusSource, statusFont, new Rectangle(0, y, area.Width, sourceHeight), SecondaryInk,
                wrap | TextFormatFlags.EndEllipsis);
            y += sourceHeight;
        }
        if (detailHeight > 0)
            TextRenderer.DrawText(g, progress, statusFont, new Rectangle(0, y + gap, area.Width, detailHeight - gap),
                SecondaryInk, text | TextFormatFlags.SingleLine | TextFormatFlags.HorizontalCenter);
    }

    private void WatchTransport(Control control)
    {
        control.MouseEnter += (sender, args) => { collapseTimer.Stop(); SetExpanded(true); };
        control.MouseLeave += (sender, args) => collapseTimer.Start();
        control.Enter += (sender, args) => { collapseTimer.Stop(); SetExpanded(true); };
        control.Leave += (sender, args) => collapseTimer.Start();
    }

    private void SetExpanded(bool value)
    {
        if (expanded == value || disposingPlayer) return;
        expanded = value;
        ApplyLayout();
    }

    private void FitContent()
    {
        ApplyLayout();
        FitToScreen();
        UpdateStatus();
    }

    internal void Present()
    {
        FitToScreen();
        if (!Visible) Show();
        Native.ShowTileWithoutActivation(Handle, TopMost);
    }

    internal void UpdateReadingStrip(bool show, string[] words, int highlight, string message)
    {
        if (stripOpen != show)
        {
            stripOpen = show;
            readingStrip.Visible = show;
            FitContent();
        }
        if (!show) return;
        if (stripHighlight == highlight && stripMessage == message && SameWords(stripWords, words)) return;
        stripWords = words;
        stripHighlight = highlight;
        stripMessage = message;
        readingStrip.Invalidate();
    }

    private static bool SameWords(string[] a, string[] b)
    {
        if (a == b) return true;
        if (a == null || b == null || a.Length != b.Length) return false;
        for (int index = 0; index < a.Length; index++) if (a[index] != b[index]) return false;
        return true;
    }

    internal Bitmap CaptureReadingStrip(out Rectangle word)
    {
        word = Rectangle.Empty;
        if (!stripOpen || readingStrip.ClientSize.IsEmpty) return null;
        var image = new Bitmap(readingStrip.Width, readingStrip.Height);
        try
        {
            readingStrip.DrawToBitmap(image, readingStrip.ClientRectangle);
            word = paintedStripWord;
            return image;
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    private void PaintReadingStrip(object sender, PaintEventArgs args)
    {
        paintedStripWord = Rectangle.Empty;
        const TextFormatFlags flags = TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix;
        var area = readingStrip.ClientRectangle;
        if (stripWords == null || stripWords.Length == 0)
        {
            TextRenderer.DrawText(args.Graphics, stripMessage, statusFont, area, SecondaryInk,
                flags | TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            return;
        }

        int gap = Scale(4), available = area.Width - 2 * Scale(IsVertical ? 2 : 7);
        var widths = new int[stripWords.Length];
        for (int index = 0; index < widths.Length; index++)
            widths[index] = TextRenderer.MeasureText(args.Graphics, stripWords[index], statusFont, Size.Empty, flags).Width + gap;
        int start = Math.Max(0, stripHighlight), end = start + 1;
        int width = Math.Min(available, widths[start]);
        while (start > 0 && width + widths[start - 1] <= available) width += widths[--start];
        while (end < widths.Length && width + widths[end] <= available) width += widths[end++];
        int left = (area.Width - width) / 2;
        for (int index = start; index < end; index++)
        {
            int wordWidth = Math.Min(available, widths[index]);
            var bounds = new Rectangle(left, Scale(4), wordWidth, area.Height - 2 * Scale(4));
            bool active = index == stripHighlight;
            if (active)
            {
                paintedStripWord = bounds;
                using (var brush = new SolidBrush(WordFill)) args.Graphics.FillRectangle(brush, bounds);
            }
            TextRenderer.DrawText(args.Graphics, stripWords[index], statusFont, bounds, TextInk,
                flags | TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            left += wordWidth;
        }
    }

    protected override bool ShowWithoutActivation { get { return true; } }

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams style = base.CreateParams;
            style.ExStyle |= NoActivate;
            return style;
        }
    }

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == MouseActivate) { message.Result = new IntPtr(DoNotActivate); return; }
        base.WndProc(ref message);
    }

    protected override void OnFormClosing(FormClosingEventArgs args)
    {
        base.OnFormClosing(args);
        if (args.CloseReason == CloseReason.UserClosing)
        {
            args.Cancel = true;
            Hide();
        }
    }

    protected override void OnVisibleChanged(EventArgs args)
    {
        base.OnVisibleChanged(args);
        if (note == null) return;
        if (Visible) ShowNote();
        else note.Hide();
    }

    protected override void OnLocationChanged(EventArgs args)
    {
        base.OnLocationChanged(args);
        if (note != null && note.Visible) ShowNote();
    }

    protected override void OnPaint(PaintEventArgs args)
    {
        base.OnPaint(args);
        args.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using (var outline = Rounded(new Rectangle(0, 0, Width - 1, Height - 1), Scale(18)))
        using (var border = new Pen(Edge))
            args.Graphics.DrawPath(border, outline);
        if (expanded)
            using (var separator = new Pen(Edge))
                args.Graphics.DrawLine(separator, Scale(13), Scale(LayoutHeight - 4), Width - Scale(13), Scale(LayoutHeight - 4));
    }

    private static GraphicsPath Rounded(Rectangle bounds, float radius)
    {
        var path = new GraphicsPath();
        float d = Math.Min(2 * radius, Math.Min(bounds.Width, bounds.Height));
        if (d <= 1) { path.AddRectangle(bounds); return path; }
        path.AddArc(bounds.Left, bounds.Top, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Top, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.Left, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        if (Width <= 0 || Height <= 0) return;
        using (var shape = Rounded(ClientRectangle, Scale(18)))
        {
            var previous = Region;
            Region = new Region(shape);
            if (previous != null) previous.Dispose();
        }
    }

    // In the narrow layout a problem opens beside the tile, on the side with more room.
    private void ShowNote()
    {
        if (!IsVertical || problemHeadline == null || !Visible)
        {
            note.Hide();
            return;
        }
        Rectangle area = Screen.FromRectangle(Bounds).WorkingArea;
        note.Show(problemHeadline, problemRemedy, statusFont, Scale(NoteWidth), Scale(7));
        int left = Left - area.Left > area.Right - Right ? Left - note.Width + 1 : Right - 1;
        int top = Math.Max(area.Top, Math.Min(Top + Scale(LayoutHeight) - note.Height, area.Bottom - note.Height));
        note.Location = new Point(left, top);
        Native.ShowTileWithoutActivation(note.Handle, true);
    }

    private void TogglePin()
    {
        TopMost = !TopMost;
        if (TopMost) Native.ShowTileWithoutActivation(Handle, true);
        UpdatePinButton();
        SavePlacement();
        var changed = PinChanged;
        if (changed != null) changed();
        EventLog.Write("tile", "action", "pin", "pinned", TopMost);
    }

    private void UpdatePinButton()
    {
        pinButton.ForeColor = TopMost ? Color.FromArgb(91, 70, 134) : SecondaryInk;
        pinButton.Filled = TopMost;
        pinButton.AccessibleDescription = TopMost ? "Always on top is on. Unpin from the top." :
            "Always on top is off. Keep the tile above other windows.";
        pinButton.Invalidate();
    }

    private void PaintGrip(object sender, PaintEventArgs args)
    {
        int edge = gripOnLeft ? Scale(2) : resizeGrip.ClientSize.Width - Scale(2);
        int direction = gripOnLeft ? 1 : -1;
        int bottom = resizeGrip.ClientSize.Height - Scale(2);
        using (var pen = new Pen(SecondaryInk))
        {
            args.Graphics.DrawLine(pen, edge + direction * Scale(7), bottom, edge, bottom - Scale(7));
            args.Graphics.DrawLine(pen, edge + direction * Scale(3), bottom, edge, bottom - Scale(3));
        }
    }

    private void AddDragHandle(Control control, bool resize)
    {
        control.Cursor = resize ? Cursors.SizeNWSE : Cursors.SizeAll;
        if (resize) control.AccessibleDescription = "Drag to resize the tile";
        control.MouseDown += (sender, args) => {
            if (args.Button != MouseButtons.Left) return;
            resizing = resize;
            dragStart = Cursor.Position;
            dragOrigin = Location;
            dragRight = Right;
            dragZoom = zoom;
            dragTimer.Start();
        };
        control.MouseUp += (sender, args) => { if (args.Button == MouseButtons.Left) EndDrag(); };
    }

    private void DragTo(Point cursor)
    {
        int dx = cursor.X - dragStart.X;
        int dy = cursor.Y - dragStart.Y;
        if (resizing)
        {
            // Project the pointer movement onto the tile's diagonal to keep its proportions.
            int outward = gripOnLeft ? -dx : dx;
            float change = (LayoutWidth * outward + LayoutHeight * dy) /
                (dpiScale * (LayoutWidth * LayoutWidth + LayoutHeight * LayoutHeight));
            Rectangle area = Screen.FromPoint(dragOrigin).WorkingArea;
            SetZoom(dragZoom + change, area);
            int left = gripOnLeft ? dragRight - Width : dragOrigin.X;
            Location = KeepOnScreen(new Point(left, dragOrigin.Y), area);
        }
        else Location = new Point(dragOrigin.X + dx, dragOrigin.Y + dy);
    }

    private void EndDrag()
    {
        if (!dragTimer.Enabled) return;
        dragTimer.Stop();
        DragTo(Cursor.Position);
        FitToScreen();
        SavePlacement();
        if (resizing ? zoom != dragZoom : Location != dragOrigin)
            EventLog.Write("tile", "action", resizing ? "resize" : "move", "vertical", IsVertical, "zoom", zoom,
                "x", Left, "y", Top, "width", Width, "height", Height);
    }

    private void FitToScreen()
    {
        FitToScreen(Screen.FromRectangle(Bounds).WorkingArea);
    }

    private void FitToScreen(Rectangle area)
    {
        SetZoom(zoom, area);
        Location = KeepOnScreen(Location, area);
        gripOnLeft = Left - area.Left > area.Right - Right;
        PlaceResizeGrip();
        resizeGrip.Cursor = gripOnLeft ? Cursors.SizeNESW : Cursors.SizeNWSE;
        resizeGrip.Invalidate();
    }

    private void PlaceResizeGrip()
    {
        resizeGrip.Bounds = ScaleBounds(new Rectangle(gripOnLeft ? 6 : LayoutWidth - 18, DisplayHeight - 13, 12, 10));
        resizeGrip.BringToFront();
    }

    private Point KeepOnScreen(Point position, Rectangle area)
    {
        return new Point(
            Math.Max(area.Left, Math.Min(position.X, area.Right - Width)),
            // Leave room for the optional rows so they never move the playback buttons.
            Math.Max(area.Top, Math.Min(position.Y, area.Bottom - Scale(ExpandedHeight))));
    }

    internal static int AnchoredLeft(int left, int previousWidth, int width, Rectangle area)
    {
        return left - area.Left > area.Right - (left + previousWidth) ? left + previousWidth - width : left;
    }

    private void RestorePlacement()
    {
        try
        {
            if (!File.Exists(PlacementFile)) return;
            string[] values = File.ReadAllText(PlacementFile).Split(',');
            int x, y;
            bool pinned;
            if (values.Length >= 3 && int.TryParse(values[0], out x) && int.TryParse(values[1], out y) && bool.TryParse(values[2], out pinned))
            {
                var position = new Point(x, y);
                float savedZoom;
                bool vertical;
                IsVertical = values.Length >= 5 && bool.TryParse(values[4], out vertical) && vertical;
                Rectangle area = Screen.FromPoint(position).WorkingArea;
                if (values.Length >= 4 && float.TryParse(values[3], NumberStyles.Float, CultureInfo.InvariantCulture, out savedZoom)
                    && !float.IsNaN(savedZoom) && !float.IsInfinity(savedZoom))
                    SetZoom(savedZoom, area);
                if (IsVertical)
                {
                    // Five-field saves used the 130-unit player. Keep its nearer edge when changing widths.
                    int previousWidth = Scale(130);
                    if (values.Length == 5 || (int.TryParse(values[5], out previousWidth) && previousWidth > 0 && previousWidth <= area.Width))
                        position.X = AnchoredLeft(position.X, previousWidth, Scale(VerticalWidth), area);
                }
                Location = position;
                TopMost = pinned;
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void SavePlacement()
    {
        if (!rememberPlacement) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(PlacementFile));
            File.WriteAllText(PlacementFile, string.Format(CultureInfo.InvariantCulture,
                "{0},{1},{2},{3:0.###},{4},{5}", Left, Top, TopMost, zoom, IsVertical, Width));
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    internal static void SavePreview(string path, bool vertical)
    {
        using (var tile = PreviewTile(vertical, 0)) SaveImage(tile, path);
    }

    // Renders each state of both layouts without opening a desktop window.
    internal static void SavePreviewStates(string folder)
    {
        Directory.CreateDirectory(folder);
        string[] names = { "playing", "paused-other-chat", "problem", "ready" };
        foreach (bool vertical in new[] { false, true })
            for (int state = 0; state < names.Length; state++)
                using (var tile = PreviewTile(vertical, state))
                {
                    string name = (vertical ? "vertical-" : "horizontal-") + names[state];
                    SaveImage(tile, Path.Combine(folder, name + ".png"));
                    if (!vertical || state != 2) continue;
                    tile.note.Show(tile.problemHeadline, tile.problemRemedy, tile.statusFont, tile.Scale(NoteWidth), tile.Scale(7), false);
                    using (var image = new Bitmap(tile.note.Width, tile.note.Height))
                    {
                        tile.note.DrawToBitmap(image, new Rectangle(Point.Empty, tile.note.Size));
                        image.Save(Path.Combine(folder, name + "-note.png"), System.Drawing.Imaging.ImageFormat.Png);
                    }
                }
    }

    private static ReaderTile PreviewTile(bool vertical, int state)
    {
        int[] progress = state == 0 || state == 1 ? new[] { 2, 8 } : null;
        var tile = new ReaderTile(() => { }, () => { }, step => { }, step => { }, false, null, () => progress,
            skipSeconds: seconds => { }, remainingTime: () => state == 1 ? "0:37" : "1:09");
        tile.SetVertical(vertical);
        tile.SetFollowMode(FollowMode.Page);
        tile.SetReadTarget(state == 1 ? "Google Docs" : "Gmail message", state == 3 ? ReadTargetState.Ready : ReadTargetState.Reading);
        tile.SetPreflight("Highlight ready · Voice buffered");
        if (state == 0) tile.Sync(10, PlaybackTransport.ReadingActivity);
        else if (state == 1)
        {
            tile.Sync(10, "Paused");
            tile.SetSwitchOffer("November close pilot");
        }
        else if (state == 2)
        {
            tile.Sync(10, "Needs attention");
            tile.SetProblem("Could not confirm the latest reply. Highlight it and press Read.");
        }
        else tile.Sync(10, "Ready to read");
        tile.RefreshProgress();
        tile.SetExpanded(state == 1);
        return tile;
    }

    private static void SaveImage(ReaderTile tile, string path)
    {
        using (var image = new Bitmap(tile.ClientSize.Width, tile.ClientSize.Height))
        {
            tile.DrawToBitmap(image, new Rectangle(Point.Empty, tile.ClientSize));
            // The form is never shown here, so leave out the rows that are closed in this state.
            foreach (Control control in tile.Controls)
            {
                if (!tile.expanded && tile.secondaryControls.Contains(control)) continue;
                if (control == tile.switchButton && tile.switchTitle == null) continue;
                if ((control == tile.projectChatButton || control == tile.sideThreadButton) && !tile.PaneChoiceOpen) continue;
                if (control == tile.remedy && !tile.RemedyOpen) continue;
                if (control == tile.readingStrip && !tile.stripOpen) continue;
                control.DrawToBitmap(image, control.Bounds);
            }
            image.Save(path, System.Drawing.Imaging.ImageFormat.Png);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            disposingPlayer = true;
            if (collapseTimer != null) collapseTimer.Dispose();
            if (tileMenu != null) tileMenu.Dispose();
            if (dragTimer != null) dragTimer.Dispose();
            if (progressTimer != null) progressTimer.Dispose();
            if (problemTimer != null) problemTimer.Dispose();
            if (note != null) note.Dispose();
        }
        base.Dispose(disposing);
        if (disposing)
        {
            statusFont.Dispose();
            buttonFont.Dispose();
        }
    }

    private int Scale(int value) { return (int)Math.Round(value * dpiScale * zoom); }

    private Rectangle ScaleBounds(Rectangle bounds)
    {
        return Rectangle.FromLTRB(Scale(bounds.Left), Scale(bounds.Top), Scale(bounds.Right), Scale(bounds.Bottom));
    }

    private void Place(Control control, int x, int y, int width, int height, Rectangle vertical)
    {
        var bounds = new Rectangle(x, y, width, height);
        layout.Add(control, bounds);
        verticalLayout.Add(control, vertical);
        control.Bounds = ScaleBounds(bounds);
        Controls.Add(control);
    }

    private void ApplyLayout()
    {
        SuspendLayout();
        ClientSize = new Size(Scale(LayoutWidth), Scale(DisplayHeight));
        foreach (var entry in IsVertical ? verticalLayout : layout)
            entry.Key.Bounds = ScaleBounds(entry.Value);
        foreach (var control in secondaryControls) control.Visible = expanded;
        int top = LayoutHeight + (expanded ? TransportHeight : 0) - 3;
        var slot = ScaleBounds(new Rectangle(Margin0, top, LayoutWidth - 2 * Margin0, ExtraHeight - 4));
        switchButton.Bounds = slot;
        switchButton.Visible = switchTitle != null && !PaneChoiceOpen;
        remedy.Bounds = slot;
        remedy.Visible = RemedyOpen && !PaneChoiceOpen;
        int paneWidth = LayoutWidth - 2 * Margin0;
        int half = (paneWidth - 4) / 2;
        projectChatButton.Bounds = IsVertical ? slot : ScaleBounds(new Rectangle(Margin0, top, half, ExtraHeight - 4));
        sideThreadButton.Bounds = IsVertical ? ScaleBounds(new Rectangle(Margin0, top + ExtraHeight, paneWidth, ExtraHeight - 4)) :
            ScaleBounds(new Rectangle(Margin0 + half + 4, top, paneWidth - half - 4, ExtraHeight - 4));
        projectChatButton.Visible = PaneChoiceOpen;
        sideThreadButton.Visible = PaneChoiceOpen;
        top += ExtraRows * ExtraHeight;
        readingStrip.Bounds = ScaleBounds(new Rectangle(Margin0, top, LayoutWidth - 2 * Margin0, 31));
        PlaceResizeGrip();
        ResumeLayout();
        Invalidate(true);
    }

    private void SetZoom(float requested, Rectangle area)
    {
        float fit = Math.Min(area.Width / (LayoutWidth * dpiScale), area.Height / (ExpandedHeight * dpiScale));
        float next = Math.Min(Math.Min(fit, MaxZoom), Math.Max(MinZoom, requested));
        if (next == zoom) return;
        zoom = next;

        SuspendLayout();
        Font oldStatusFont = statusFont;
        Font oldButtonFont = buttonFont;
        statusFont = new Font("Segoe UI", 8.5f * zoom);
        buttonFont = new Font("Segoe UI", 9f * zoom, FontStyle.Bold);
        paceLabel.Font = buttonFont;
        switchButton.Font = statusFont;
        projectChatButton.Font = statusFont;
        sideThreadButton.Font = statusFont;
        remedy.Font = statusFont;
        oldStatusFont.Dispose();
        oldButtonFont.Dispose();
        ResumeLayout();
        ApplyLayout();
    }

    private IconButton AddIcon(TileGlyph glyph, string text, int x, int y, int width, int height, Rectangle vertical,
        Action click, string description)
    {
        var button = new IconButton {
            Glyph = glyph, Text = text, BackColor = Color.White, ForeColor = TextInk,
            HoverColor = Hover, Cursor = Cursors.Hand,
            Unit = () => dpiScale * zoom
        };
        if (click != null) button.Click += (sender, args) => click();
        if (description != null) button.AccessibleName = description;
        Place(button, x, y, width, height, vertical);
        return button;
    }

    // Draws its own icon and keeps Text as the control's name, so the label is not painted.
    private sealed class IconButton : Button
    {
        private const int LeftButtonDown = 0x0201;
        private bool hover;
        internal bool ActivateOnPress { get; set; }
        internal TileGlyph Glyph { get; set; }
        internal bool Filled { get; set; }


        internal Color HoverColor { get; set; }
        internal Func<float> Unit { get; set; }

        protected override void OnMouseEnter(EventArgs args) { hover = true; Invalidate(); base.OnMouseEnter(args); }
        protected override void OnMouseLeave(EventArgs args) { hover = false; Invalidate(); base.OnMouseLeave(args); }
        protected override void OnEnabledChanged(EventArgs args) { Invalidate(); base.OnEnabledChanged(args); }

        protected override void OnPaint(PaintEventArgs args)
        {
            Graphics graphics = args.Graphics;
            graphics.Clear(Color.White);
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var shape = Rounded(new Rectangle(0, 0, Width, Height), Height / 2f))
            using (var back = new SolidBrush(hover && Enabled ? HoverColor : BackColor))
                graphics.FillPath(back, shape);
            if (Focused && ShowFocusCues)
                ControlPaint.DrawFocusRectangle(graphics, Rectangle.Inflate(ClientRectangle, -3, -3), TextInk, Color.White);
            Color ink = Enabled ? ForeColor : SecondaryInk;
            float unit = Unit == null ? 1f : Unit();
            if (Glyph == TileGlyph.None)
            {
                // A text button: a small play mark and the label when there is room, the label alone when not.
                const TextFormatFlags flags = TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding |
                    TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis;
                int pad = (int)Math.Round(7 * unit);
                bool wide = Width > 90 * unit;
                int textLeft = wide ? pad + (int)Math.Round(12 * unit) : 0;
                if (wide)
                {
                    GraphicsState mark = graphics.Save();
                    graphics.SmoothingMode = SmoothingMode.AntiAlias;
                    graphics.TranslateTransform(pad + 3.5f * unit, Height / 2f);
                    graphics.ScaleTransform(unit, unit);
                    using (var mint = new SolidBrush(Enabled ? ReadyInk : SecondaryInk))
                        graphics.FillPolygon(mint, new[] { new PointF(-3f, -4.5f), new PointF(4f, 0f), new PointF(-3f, 4.5f) });
                    graphics.Restore(mark);
                }
                if (wide)
                    TextRenderer.DrawText(graphics, Text, Font, new Rectangle(textLeft, 0, Width - textLeft - pad, Height), ink, flags);
                else
                    TextRenderer.DrawText(graphics, Text, Font, ClientRectangle, ink, TextFormatFlags.WordBreak |
                        TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                return;
            }
            GraphicsState state = graphics.Save();
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.TranslateTransform(Width / 2f, Height / 2f);
            graphics.ScaleTransform(unit, unit);
            using (var brush = new SolidBrush(ink))
            using (var pen = new Pen(ink, 1.5f) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                switch (Glyph)
                {
                    case TileGlyph.Play:
                        graphics.FillPolygon(brush, new[] { new PointF(-3.5f, -6f), new PointF(5.5f, 0f), new PointF(-3.5f, 6f) });
                        break;
                    case TileGlyph.Pause:
                        graphics.FillRectangle(brush, -5f, -6f, 3.5f, 12f);
                        graphics.FillRectangle(brush, 1.5f, -6f, 3.5f, 12f);
                        break;
                    case TileGlyph.Stop:
                        graphics.FillRectangle(brush, -5f, -5f, 10f, 10f);
                        break;
                    case TileGlyph.Previous:
                        graphics.FillRectangle(brush, -5.5f, -5f, 2f, 10f);
                        graphics.FillPolygon(brush, new[] { new PointF(5.5f, -5.5f), new PointF(-2.5f, 0f), new PointF(5.5f, 5.5f) });
                        break;
                    case TileGlyph.Next:
                        graphics.FillRectangle(brush, 3.5f, -5f, 2f, 10f);
                        graphics.FillPolygon(brush, new[] { new PointF(-5.5f, -5.5f), new PointF(2.5f, 0f), new PointF(-5.5f, 5.5f) });
                        break;
                    case TileGlyph.SkipBack:
                    case TileGlyph.SkipForward:
                        bool back = Glyph == TileGlyph.SkipBack;
                        graphics.DrawArc(pen, -7f, -7f, 14f, 14f, back ? -150f : -30f, back ? 280f : -280f);
                        float dx = back ? -1 : 1;
                        graphics.DrawLines(pen, new[] { new PointF(dx * 1.5f, -4f), new PointF(dx * 6.5f, -4f), new PointF(dx * 6.5f, -9f) });
                        using (var ten = new Font("Segoe UI", 7f, FontStyle.Bold, GraphicsUnit.Pixel))
                            graphics.DrawString("10", ten, brush, -6f, -4.5f);
                        break;
                    case TileGlyph.More:
                        for (int i = -1; i <= 1; i++) graphics.FillEllipse(brush, i * 5 - 1.5f, -1.5f, 3, 3);
                        break;
                    case TileGlyph.Minus:
                        graphics.DrawLine(pen, -4f, 0f, 4f, 0f);
                        break;
                    case TileGlyph.Plus:
                        graphics.DrawLine(pen, -4f, 0f, 4f, 0f);
                        graphics.DrawLine(pen, 0f, -4f, 0f, 4f);
                        break;
                    case TileGlyph.Close:
                        graphics.DrawLine(pen, -4f, -4f, 4f, 4f);
                        graphics.DrawLine(pen, -4f, 4f, 4f, -4f);
                        break;
                    case TileGlyph.Pin:
                        var head = new[] {
                            new PointF(-4f, -6f), new PointF(4f, -6f), new PointF(2f, -4f), new PointF(2f, -1f),
                            new PointF(5f, 2f), new PointF(-5f, 2f), new PointF(-2f, -1f), new PointF(-2f, -4f)
                        };
                        pen.Width = 1.25f;
                        if (Filled) graphics.FillPolygon(brush, head);
                        graphics.DrawPolygon(pen, head);
                        graphics.DrawLine(pen, 0f, 2f, 0f, 7f);
                        break;
                }
            }
            graphics.Restore(state);
        }

        protected override void WndProc(ref Message message)
        {
            if (message.Msg == LeftButtonDown && ActivateOnPress && Enabled)
            {
                // The tile keeps the chat in the foreground. Handle Pause and Stop
                // without depending on mouse capture or hitting the button again on release.
                int coordinates = unchecked((int)message.LParam.ToInt64());
                var point = new Point(unchecked((short)coordinates), unchecked((short)(coordinates >> 16)));
                if (ClientRectangle.Contains(point)) OnClick(EventArgs.Empty);
                return;
            }
            base.WndProc(ref message);
        }
    }

    // A small companion window for the narrow layout, which has no room for a sentence.
    private sealed class TileNote : Form
    {
        private const TextFormatFlags Wrap = TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding;
        private string headline;
        private string remedy;
        private Font font;
        private int pad;
        private int headlineHeight;

        internal TileNote()
        {
            FormBorderStyle = FormBorderStyle.None;
            MinimumSize = new Size(1, 1);
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            BackColor = Color.White;
            DoubleBuffered = true;
            TopMost = true;
        }

        internal void Show(string title, string detail, Font textFont, int width, int padding, bool display = true)
        {
            headline = title;
            remedy = detail;
            font = textFont;
            pad = padding;
            var room = new Size(width - 2 * pad, int.MaxValue);
            headlineHeight = TextRenderer.MeasureText(headline, font, room, Wrap).Height;
            int remedyHeight = string.IsNullOrEmpty(remedy) ? 0 : TextRenderer.MeasureText(remedy, font, room, Wrap).Height + pad / 2;
            ClientSize = new Size(width, headlineHeight + remedyHeight + 2 * pad);
            Invalidate();
            if (display && !Visible) Show();
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams style = base.CreateParams;
                style.ExStyle |= NoActivate | ToolWindow;
                return style;
            }
        }

        protected override void WndProc(ref Message message)
        {
            if (message.Msg == MouseActivate) { message.Result = new IntPtr(DoNotActivate); return; }
            base.WndProc(ref message);
        }

        protected override void OnPaint(PaintEventArgs args)
        {
            base.OnPaint(args);
            using (var border = new Pen(Edge))
                args.Graphics.DrawRectangle(border, 0, 0, ClientSize.Width - 1, ClientSize.Height - 1);
            if (font == null || headline == null) return;
            int width = ClientSize.Width - 2 * pad;
            TextRenderer.DrawText(args.Graphics, headline, font, new Rectangle(pad, pad, width, headlineHeight), WarningInk, Wrap);
            if (!string.IsNullOrEmpty(remedy))
                TextRenderer.DrawText(args.Graphics, remedy, font,
                    new Rectangle(pad, pad + headlineHeight + pad / 2, width, ClientSize.Height - headlineHeight - 2 * pad),
                    SecondaryInk, Wrap);
        }
    }
}
