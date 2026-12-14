using System;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Windows.Forms;

internal sealed class ReaderPanel : Form
{
    internal static readonly int[] Rates = { 0, 3, 6, 8, 10, 11, 12, 13 };
    private static readonly double[] Multipliers = { 0.75, 1, 1.35, 1.65, 2, 2.25, 2.5, 3 };
    internal static readonly string[] PaceLabels = Array.ConvertAll(Multipliers,
        speed => speed.ToString("0.##", CultureInfo.InvariantCulture) + "×");

    internal static readonly Color Ink = Color.FromArgb(17, 26, 36);
    internal static readonly Color Card = Color.FromArgb(24, 37, 50);
    internal static readonly Color Edge = Color.FromArgb(60, 79, 98);
    internal static readonly Color Paper = Color.FromArgb(251, 246, 237);
    internal static readonly Color Muted = Color.FromArgb(180, 194, 208);
    internal static readonly Color Peach = Color.FromArgb(255, 184, 121);
    internal static readonly Color Mint = Color.FromArgb(128, 219, 185);

    private readonly Button[] paceButtons = new Button[Rates.Length];
    private readonly Label status;
    private readonly Label voiceName, voiceDetails;
    private readonly Label statusDot;
    private readonly Button stopButton;
    private readonly Bitmap mark;
    private readonly float scale;

    internal static Icon LoadMark(int size)
    {
        using (Stream stream = typeof(ReaderPanel).Assembly.GetManifestResourceStream("ReplyReader.Icon"))
        using (var icon = new Icon(stream, size, size)) return (Icon)icon.Clone();
    }

    internal static double PlaybackSpeed(int rate)
    {
        return Multipliers[PaceIndex(rate)];
    }

    internal static int RateForSpeed(double speed)
    {
        int index = Array.IndexOf(Multipliers, speed);
        return index < 0 ? -1 : Rates[index];
    }

    internal static int PaceIndex(int rate)
    {
        int index = Array.IndexOf(Rates, rate);
        return index < 0 ? Array.IndexOf(Rates, Program.DefaultRate) : index;
    }

    internal static void SavePreview(string path)
    {
        using (Icon icon = LoadMark(32))
        using (var panel = new ReaderPanel(icon, pace => { }, () => { }))
        {
            panel.SetVoice(OpenAiSpeech.DefaultVoice, false, true);
            panel.PerformLayout();
            using (var image = new Bitmap(panel.ClientSize.Width, panel.ClientSize.Height))
            {
                // Only render the app's own controls, without opening a desktop window.
                using (Graphics graphics = Graphics.FromImage(image)) graphics.Clear(Ink);
                DrawControls(panel, image, Point.Empty);
                image.Save(path, System.Drawing.Imaging.ImageFormat.Png);
            }
        }
    }

    internal static void DrawControls(Control parent, Bitmap image, Point origin)
    {
        foreach (Control control in parent.Controls)
        {
            var bounds = new Rectangle(origin.X + control.Left, origin.Y + control.Top, control.Width, control.Height);
            control.DrawToBitmap(image, bounds);
            DrawControls(control, image, bounds.Location);
        }
    }

    internal ReaderPanel(Icon appIcon, Action<int> setRate, Action stop)
    {
        Text = "Codex Reply Reader";
        Icon = appIcon;
        BackColor = Ink;
        ForeColor = Paper;
        Font = new Font("Segoe UI", 10f);
        AutoScaleMode = AutoScaleMode.None;
        using (Graphics display = Graphics.FromHwnd(IntPtr.Zero)) scale = display.DpiX / 96f;
        ClientSize = new Size(Scale(452), Scale(564));
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;

        using (Icon headerIcon = LoadMark(Scale(64))) mark = headerIcon.ToBitmap();
        Controls.Add(new PictureBox { Image = mark, SizeMode = PictureBoxSizeMode.Zoom, Bounds = ScaleBounds(24, 25, 61, 61) });
        AddText(this, "C O D E X   C O M P A N I O N", 100, 24, 310, 17, 8, Peach, FontStyle.Bold);
        AddText(this, "Reply Reader", 98, 41, 320, 40, 24, Paper, FontStyle.Bold);
        AddText(this, "Give your eyes a break.", 101, 82, 302, 24, 10, Muted, FontStyle.Regular);

        Panel voiceCard = AddCard(117, 118);
        AddText(voiceCard, "Voice", 14, 8, 350, 23, 10, Paper, FontStyle.Bold);
        voiceName = AddText(voiceCard, "", 14, 36, 377, 26, 12, Peach, FontStyle.Bold);
        voiceName.AutoEllipsis = true;
        voiceDetails = AddText(voiceCard, "",
            14, 67, 377, 36, 9, Muted, FontStyle.Regular);

        Panel paceCard = AddCard(246, 141);
        AddText(paceCard, "Reading pace", 14, 8, 350, 23, 10, Paper, FontStyle.Bold);
        for (int index = 0; index < Rates.Length; index++)
        {
            int value = Rates[index];
            paceButtons[index] = AddButton(paceCard, PaceLabels[index], 14 + (index % 4) * 96, 34 + (index / 4) * 40,
                88, 33, () => setRate(value));
        }
        AddText(paceCard, "Adjusts playback as you listen.", 14, 112, 377, 21, 9, Muted, FontStyle.Regular);

        Panel shortcutCard = AddCard(398, 104);
        AddText(shortcutCard, "Open a chat in Codex, then press:", 14, 8, 375, 24, 10, Paper, FontStyle.Bold);
        AddKey(shortcutCard, "Ctrl + Shift + F9", 14, 36);
        AddText(shortcutCard, "Read, pause, or resume", 154, 36, 220, 26, 9, Muted, FontStyle.Regular);
        AddKey(shortcutCard, "Ctrl + Shift + F10", 14, 67);
        AddText(shortcutCard, "Stop reading", 154, 67, 220, 26, 9, Muted, FontStyle.Regular);

        statusDot = AddText(this, "●", 27, 514, 19, 29, 11, Mint, FontStyle.Bold);
        status = AddText(this, "", 47, 514, 272, 29, 10, Paper, FontStyle.Regular);
        status.AutoEllipsis = true;
        stopButton = AddButton(this, "Stop audio", 330, 515, 98, 30, stop);
        Sync(Program.DefaultRate);
        SetStatus("Ready to read", false);
    }

    internal void Sync(int rate)
    {
        for (int index = 0; index < Rates.Length; index++) SetSelected(paceButtons[index], Rates[index] == rate);
    }

    internal void SetVoice(string name, bool local, bool usesRealtime)
    {
        voiceName.Text = (local ? "Local · " : usesRealtime ? "OpenAI · " : "Speech API · ") +
            ReplyReader.VoiceName(name);
        voiceDetails.Text = local ? "Speech runs on this computer. Change voices in the tray menu between reads." :
            usesRealtime ? "AI-generated voice. The text you read goes to OpenAI and uses API billing." :
            "AI-generated voice. The text you read goes to your configured speech provider.";
    }

    internal void SetStatus(string text, bool active)
    {
        status.Text = text;
        statusDot.ForeColor = active ? Peach : Mint;
        stopButton.ForeColor = active ? Paper : Muted;
    }

    // A hidden process launch can override the first normal ShowWindow call.
    // WinForms uses a non-activating show here, even after a hidden tray launch.
    protected override bool ShowWithoutActivation { get { return true; } }

    protected override void OnFormClosing(FormClosingEventArgs args)
    {
        base.OnFormClosing(args);
        if (args.CloseReason == CloseReason.UserClosing)
        {
            args.Cancel = true;
            Hide();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && mark != null) mark.Dispose();
        base.Dispose(disposing);
    }

    private Panel AddCard(int top, int height)
    {
        var panel = new Panel { BackColor = Card, Bounds = ScaleBounds(24, top, 404, height) };
        Controls.Add(panel);
        return panel;
    }

    private int Scale(int value) { return (int)Math.Round(value * scale); }

    private Rectangle ScaleBounds(int x, int y, int width, int height)
    {
        return new Rectangle(Scale(x), Scale(y), Scale(width), Scale(height));
    }

    private Label AddText(Control parent, string text, int x, int y, int w, int h, float size, Color color, FontStyle style)
    {
        var label = new Label {
            Text = text, ForeColor = color, Font = new Font("Segoe UI", size, style),
            Bounds = ScaleBounds(x, y, w, h), TextAlign = ContentAlignment.MiddleLeft
        };
        parent.Controls.Add(label);
        return label;
    }

    private Button AddButton(Control parent, string text, int x, int y, int w, int h, Action click)
    {
        var button = new Button {
            Text = text, Bounds = ScaleBounds(x, y, w, h), FlatStyle = FlatStyle.Flat,
            BackColor = Card, ForeColor = Paper, Font = new Font("Segoe UI", 9f, FontStyle.Bold),
            Cursor = Cursors.Hand, UseVisualStyleBackColor = false
        };
        button.FlatAppearance.BorderColor = Edge;
        button.FlatAppearance.MouseOverBackColor = Edge;
        button.Click += (sender, args) => click();
        parent.Controls.Add(button);
        return button;
    }

    private static void SetSelected(Button button, bool selected)
    {
        button.BackColor = selected ? Peach : Card;
        button.ForeColor = selected ? Ink : Paper;
        button.FlatAppearance.BorderColor = selected ? Peach : Edge;
        button.FlatAppearance.MouseOverBackColor = selected ? Color.FromArgb(255, 203, 157) : Edge;
        button.AccessibleDescription = selected ? "Selected" : "";
    }

    private void AddKey(Control parent, string text, int x, int y)
    {
        var key = AddText(parent, text, x, y, 127, 26, 9, Peach, FontStyle.Bold);
        key.BackColor = Ink;
        key.TextAlign = ContentAlignment.MiddleCenter;
    }
}
