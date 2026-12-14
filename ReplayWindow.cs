using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

// Opened on demand. Decoded frames stay in this process and never go to a
// browser, a temporary image file or a speaker.
internal sealed class ReplayWindow : Form
{
    private readonly string settings;
    private readonly ComboBox read = new ComboBox();
    private readonly PictureBox picture = new PictureBox();
    private readonly TrackBar position = new TrackBar();
    private readonly Label message, details, identity, status, frameNumber;
    private readonly Label confirmed, coverage, lag;
    private readonly Button back, play, next;
    private readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
    private FileInfo[] files = new FileInfo[0];
    private ReplayBlock[] frames = new ReplayBlock[0];
    private ReplayScore score;
    private int generation;

    internal ReplayWindow(string settings)
    {
        this.settings = settings;
        SuspendLayout();
        Text = "Reply Reader \u00b7 Highlight review";
        Icon = ReaderPanel.LoadMark(32);
        BackColor = ReaderPanel.Ink;
        ForeColor = ReaderPanel.Paper;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96, 96);
        ClientSize = new Size(864, 570);
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        KeyPreview = true;
        Font = new Font("Segoe UI", 10f);
        Line(24, 13, 300, 37, 18, ReaderPanel.Paper, "Highlight review");
        identity = Line(25, 52, 425, 23, 10, ReaderPanel.Muted, "");
        read.SetBounds(475, 24, 259, 30);
        read.DropDownStyle = ComboBoxStyle.DropDownList;
        read.ForeColor = ReaderPanel.Ink;
        read.BackColor = ReaderPanel.Paper;
        read.AccessibleName = "Saved read";
        read.SelectedIndexChanged += (s, e) => SelectRead();
        Controls.Add(read);
        ActionButton("Refresh", 746, 21, 94, Reload);

        confirmed = Stat(24, "Correct word in reviewed frames");
        coverage = Stat(299, "Timed words shown");
        lag = Stat(574, "Draw delay at 95th percentile");
        details = Line(25, 164, 814, 28, 10, ReaderPanel.Muted, "");
        picture.SetBounds(24, 199, 816, 237);
        picture.BackColor = ReaderPanel.Card;
        picture.SizeMode = PictureBoxSizeMode.Zoom;
        picture.AccessibleName = "Cropped reply at the selected moment";
        Controls.Add(picture);
        message = Line(24, 199, 816, 237, 12, ReaderPanel.Muted, "");
        message.BackColor = ReaderPanel.Card;
        message.TextAlign = ContentAlignment.MiddleCenter;
        message.BringToFront();
        status = Line(24, 444, 620, 27, 11, ReaderPanel.Paper, "");
        frameNumber = Line(647, 444, 193, 27, 10, ReaderPanel.Muted, "");
        frameNumber.TextAlign = ContentAlignment.MiddleRight;
        position.SetBounds(17, 475, 830, 30);
        position.AutoSize = false;
        position.TickStyle = TickStyle.None;
        position.AccessibleName = "Captured frame";
        position.ValueChanged += (s, e) => ShowFrame();
        Controls.Add(position);
        back = ActionButton("Previous", 24, 514, 96, () => Step(-1));
        play = ActionButton("Play frames", 129, 514, 119, Toggle);
        next = ActionButton("Next", 257, 514, 84, () => Step(1));
        Line(351, 514, 489, 34, 9, ReaderPanel.Muted,
            "Silent samples   \u00b7   Long pauses shortened   \u00b7   On this PC for 30 days").TextAlign = ContentAlignment.MiddleRight;
        timer.Tick += (s, e) => {
            if (position.Value < position.Maximum) position.Value++;
            if (position.Value == position.Maximum) Pause();
        };
        Shown += (s, e) => Reload();
        KeyDown += (s, e) => { if (e.KeyCode == Keys.Escape) Close(); };
        ResetView("Loading saved reads\u2026");
        ResumeLayout(false);
    }

    private Label Line(int x, int y, int width, int height, float size, Color color, string text)
    {
        var label = new Label { Text = text, ForeColor = color, Font = new Font("Segoe UI", size),
            AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft, UseMnemonic = false };
        label.SetBounds(x, y, width, height);
        Controls.Add(label);
        return label;
    }

    private Label Stat(int x, string title)
    {
        var value = Line(x, 87, 266, 41, 17, ReaderPanel.Mint, "");
        value.BackColor = ReaderPanel.Card;
        value.Padding = new Padding(13, 4, 0, 0);
        var caption = Line(x, 128, 266, 31, 9, ReaderPanel.Muted, title);
        caption.Padding = new Padding(14, 0, 0, 5);
        caption.BackColor = ReaderPanel.Card;
        return value;
    }

    private Button ActionButton(string text, int x, int y, int width, Action click)
    {
        var button = new Button { Text = text, BackColor = ReaderPanel.Card, ForeColor = ReaderPanel.Paper,
            FlatStyle = FlatStyle.Flat, UseVisualStyleBackColor = false };
        button.SetBounds(x, y, width, 34);
        button.FlatAppearance.BorderColor = ReaderPanel.Edge;
        button.Click += (s, e) => click();
        Controls.Add(button);
        return button;
    }

    private void ResetView(string note)
    {
        Pause();
        frames = new ReplayBlock[0];
        score = null;
        ReplaceImage(null);
        identity.Text = details.Text = status.Text = frameNumber.Text = "";
        confirmed.Text = coverage.Text = lag.Text = "\u2014";
        position.Value = position.Maximum = 0;
        back.Enabled = next.Enabled = play.Enabled = position.Enabled = false;
        message.Text = note;
        picture.Visible = false;
        message.Visible = true;
    }

    private async void Reload()
    {
        int token = Interlocked.Increment(ref generation);
        ResetView("Loading saved reads\u2026");
        read.Items.Clear();
        read.Enabled = false;
        try
        {
            var found = await Task.Run(() => ReplayReview.Files(settings));
            if (token != generation) return;
            files = found;
            foreach (var file in files) read.Items.Add(file.LastWriteTime.ToString("ddd, MMM d   h:mm:ss tt"));
            read.Enabled = files.Length > 0;
            if (read.Enabled) read.SelectedIndex = 0;
            else message.Text = "No highlight replays yet.\r\nUse On page with screenshot and transcript capture enabled.";
        }
        catch (Exception) { if (token == generation) message.Text = "Could not open the local replay folder."; }
    }

    private async void SelectRead()
    {
        if (read.SelectedIndex < 0 || read.SelectedIndex >= files.Length) return;
        var file = files[read.SelectedIndex];
        int token = Interlocked.Increment(ref generation);
        ResetView("Checking this read\u2026");
        try
        {
            var clips = new List<ReplayBlock>();
            var result = await Task.Run(() => {
                file.Refresh();
                if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0 ||
                    file.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-SpeechTranscriptReview.RetentionDays)) return null;
                var summary = ReplayReview.Cached(file) ??
                    ReplayReview.Evaluate(file, () => token == Volatile.Read(ref generation));
                if (summary == null) return null;
                foreach (var block in HighlightReplay.Read(file.FullName))
                {
                    if (token != Volatile.Read(ref generation)) return null;
                    if (block.Image != null) clips.Add(block);
                }
                file.Refresh();
                return file.Exists && file.LastWriteTimeUtc.Ticks == summary.Revision &&
                    clips.Count == summary.Checks.Count ? summary : null;
            });
            if (token != generation) return;
            if (result == null) { message.Text = "This read changed or expired. Refresh the list."; return; }
            Display(result, clips.ToArray());
        }
        catch (Exception) { if (token == generation) ResetView("Could not open this replay. Try another read."); }
    }

    internal void Display(ReplayScore result, ReplayBlock[] clips)
    {
        score = result;
        frames = clips;
        string pace = result.Speed > 0 ? result.Speed.ToString("0.##") + "\u00d7" : "Variable speed";
        string app = result.App == "claude" ? "Claude" : result.App == "codex" ? "Codex" : "Test";
        string voice = CultureInfo.CurrentCulture.TextInfo.ToTitleCase(result.Voice ?? "Voice unknown");
        identity.Text = app + "   \u00b7   " + voice + "   \u00b7   " + pace + "   \u00b7   Build " + result.Build;
        int reviewed = result.Matched + result.Wrong + result.Missing;
        confirmed.Text = Ratio(result.Matched, reviewed);
        coverage.Text = Ratio(result.Shown, result.Words + result.Unobserved);
        lag.Text = result.OnsetP95Ms.HasValue ? result.OnsetP95Ms + " ms" : "\u2014";
        details.Text = string.Format("{0} wrong word   \u00b7   {1} missing   \u00b7   {2} unclear   \u00b7   {3} pauses   \u00b7   {4} skipped between frames   \u00b7   Longest gap {5} ms",
            result.Wrong, result.Missing, result.Unverified, result.NoCue, result.Unobserved, result.LongestGapMs);
        if (clips.Length == 0) { message.Text = "Timing only. No verified image was available for this read."; return; }
        message.Visible = false;
        picture.Visible = true;
        position.Maximum = clips.Length - 1;
        play.Enabled = position.Enabled = clips.Length > 1;
        ShowFrame();
    }

    private static string Ratio(int count, int total)
    {
        if (total <= 0) return "\u2014";
        return string.Format("{0:0.#}%   ({1}/{2})", count * 100.0 / total, count, total);
    }

    private void ShowFrame()
    {
        int i = position.Value;
        if (i >= frames.Length || score == null) return;
        try
        {
            var tick = frames[i].Moment;
            var verdict = score.Checks[i];
            ReplaceImage(ReplayReview.Decode(frames[i]));
            string check = verdict == PageSampleResult.Matched ? "Correct word" :
                verdict == PageSampleResult.WrongWord ? "Wrong word" :
                verdict == PageSampleResult.Missing ? "Marker missing" :
                verdict == PageSampleResult.NoWordCue ? "Pause" : "Unclear";
            status.ForeColor = verdict == PageSampleResult.Matched ? ReaderPanel.Mint :
                verdict == PageSampleResult.WrongWord || verdict == PageSampleResult.Missing ? ReaderPanel.Peach : ReaderPanel.Muted;
            status.Text = check + (verdict == PageSampleResult.NoWordCue || tick.Cue == null || tick.Cue.Length == 0
                ? "" : "   \u00b7   Expected \u201c" + tick.Cue[tick.Cue.Length / 2] + "\u201d");
            frameNumber.Text = string.Format("{0:0.0}s   \u00b7   Frame {1} of {2}",
                (tick.At - frames[0].Moment.At) / 1000.0, i + 1, frames.Length);
            back.Enabled = i > 0;
            next.Enabled = i + 1 < frames.Length;
            if (next.Enabled) timer.Interval = (int)Math.Max(65, Math.Min(750, frames[i + 1].Moment.At - tick.At));
        }
        catch (Exception) { ResetView("Could not decode this sample. Try another read."); }
    }

    private void Step(int step)
    {
        Pause();
        position.Value = Math.Max(0, Math.Min(position.Maximum, position.Value + step));
    }

    private void Toggle()
    {
        if (timer.Enabled) { Pause(); return; }
        if (position.Value == position.Maximum) position.Value = 0;
        if (frames.Length < 2) return;
        play.Text = "Pause";
        timer.Start();
    }

    private void Pause() { timer.Stop(); play.Text = "Play frames"; }

    private void ReplaceImage(Image nextImage)
    {
        var previous = picture.Image;
        picture.Image = nextImage;
        if (previous != null) previous.Dispose();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !IsDisposed)
        {
            Interlocked.Increment(ref generation);
            timer.Dispose();
            ReplaceImage(null);
            frames = new ReplayBlock[0];
        }
        base.Dispose(disposing);
    }
}
