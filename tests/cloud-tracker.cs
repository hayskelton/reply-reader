using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Automation;
using System.Windows.Forms;

// Real Chromium accessibility ranges, production tracker, physical overlay
// pixels and independent DOM offsets on a disposable hosted Windows machine.
internal static class HostedTracker
{
    private const BindingFlags M = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private static Assembly reader;
    private static Type T(string name) { return reader.GetType(name, true); }
    private static object New(string name, params object[] args) { return Activator.CreateInstance(T(name), M, null, args, null); }
    private static void Set(object target, string name, object value) { target.GetType().GetField(name, M).SetValue(target, value); }
    private static object Call(object target, string name, params object[] args)
    {
        var type = target as Type ?? target.GetType();
        return type.GetMethod(name, M).Invoke(target is Type ? null : target, args);
    }
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern void mouse_event(uint flags, uint x, uint y, uint data, UIntPtr extra);
    [DllImport("dwmapi.dll")] private static extern int DwmFlush();

    private sealed class Fixture
    {
        public string text { get; set; }
        public string displayed { get; set; }
        public int[][] boxes { get; set; }
        public int[][] timings { get; set; }
        public bool paragraph { get; set; }
    }

    // Use the blank top margin of the synthetic document. Check composited
    // pixels so a window-region seam cannot slip through geometry tests.
    private static void CheckSentencePixels(Point origin)
    {
        var fragments = new[] {
            new Rectangle(0, 0, 32, 20), new Rectangle(40, 0, 30, 20),
            new Rectangle(160, 0, 32, 20), new Rectangle(0, 32, 32, 20)
        };
        for (int i = 0; i < fragments.Length; i++) fragments[i].Offset(origin);
        using (var sentence = (Form)New("PageHighlight", false))
        {
            Call(sentence, "Present", fragments);
            Application.DoEvents();
            DwmFlush();
            var crop = new Rectangle(origin, new Size(192, 52));
            using (var image = (Bitmap)Call(T("PageSamples"), "CopyScreen", crop))
            {
                var tint = image.GetPixel(12, 10);
                if (tint.B - tint.G < 12 || image.GetPixel(110, 10).G < 248 || image.GetPixel(12, 26).G < 248)
                    throw new Exception("Missing sentence wash or spill between columns or lines.");
                for (int x = 32; x < 40; x++)
                    if (Math.Abs(image.GetPixel(x, 10).G - tint.G) > 3)
                        throw new Exception("Visible white seam in sentence highlight.");
            }
            Console.WriteLine("PASS continuous sentence tint across spaces with clear line and column gaps.");
        }
    }

    // Main gates all pointer input to the disposable hosted Windows desktop.
    private static int CheckParagraph(IntPtr window, AutomationElement doc, TextPattern provider, Fixture data)
    {
        var range = provider.DocumentRange;
        var sections = (IList<string>)Call(T("ReadingSections"), "Split", data.text, true);
        if (sections.Count != 3 || !sections[1].StartsWith("Start here")) throw new Exception("Bad hover fixture.");
        var page = New("PageReply", window, doc.Current.Name, data.text, doc, range, range.GetText(-1),
            false, null, false, null, false);
        var view = doc.Current.BoundingRectangle;
        var box = data.boxes[5]; // Independent DOM coordinates of "Start" in paragraph two.
        var start = new Point((int)view.X + box[0] + box[2] / 2, (int)view.Y + box[1] + box[3] / 2);
        Cursor.Position = start;
        var hit = Call(page, "ParagraphAt", start, sections);
        if (hit == null || (int)hit.GetType().GetField("Section", M).GetValue(hit) != 1)
            throw new Exception("Hover did not resolve the middle paragraph.");
        var bounds = (Rectangle)hit.GetType().GetField("ButtonBounds", M).GetValue(hit);
        var center = new Point(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2);
        if (bounds.Contains(start) || (bool)Call(hit, "Contains", new Point((int)view.Left + 2, (int)view.Top + 2)))
            throw new Exception("Paragraph button covers text or captures unrelated space.");
        using (var button = (Form)New("ParagraphPlayButton"))
        {
            int clicks = 0;
            button.MouseClick += (sender, e) => { if (e.Button == MouseButtons.Left) clicks++; };
            Call(button, "ShowAt", bounds);
            for (int i = 1; i <= 12; i++)
            {
                Cursor.Position = new Point(start.X + (center.X - start.X) * i / 12, start.Y + (center.Y - start.Y) * i / 12);
                Application.DoEvents();
                if (!(bool)Call(hit, "Contains", Cursor.Position)) throw new Exception("Hover lost on way to Play.");
            }
            if (!button.Bounds.Contains(Cursor.Position) || GetForegroundWindow() != window ||
                (IntPtr)Call(T("Native"), "WindowAt", Cursor.Position) != button.Handle)
                throw new Exception("Paragraph button moved or took focus.");
            mouse_event(2, 0, 0, 0, UIntPtr.Zero);
            mouse_event(4, 0, 0, 0, UIntPtr.Zero);
            var timer = Stopwatch.StartNew();
            while (clicks == 0 && timer.ElapsedMilliseconds < 1500) { Application.DoEvents(); Thread.Sleep(10); }
            if (clicks != 1 || GetForegroundWindow() != window)
                throw new Exception("Expected one paragraph click without focus change.");
        }
        Console.WriteLine("PASS hosted paragraph hover, pointer crossing, physical click and retained focus.");
        CheckSentencePixels(new Point((int)view.X + 100, (int)view.Y + 10));
        return 0;
    }

    [STAThread]
    private static int Main(string[] args)
    {
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
            Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted" ||
            Environment.GetEnvironmentVariable("RUNNER_OS") != "Windows") return 2;
        try
        {
            reader = Assembly.LoadFrom(args[0]);
            var data = new JavaScriptSerializer().Deserialize<Fixture>(File.ReadAllText(Path.Combine(args[1], "tracking.json")));
            using ((IDisposable)Call(T("Native+PhysicalPixelScope"), "Enter"))
                return Check(data, args[1]);
        }
        catch (Exception error) { Console.Error.WriteLine(error.GetBaseException()); return 1; }
    }

    private static Task<int> CheckPixels(Stopwatch playback, Rectangle expected, int index, int wordMs)
    {
        return Task.Run(() => {
            using ((IDisposable)Call(T("Native+PhysicalPixelScope"), "Enter"))
            {
                var crop = Rectangle.Inflate(expected, 18, 6);
                var local = new Rectangle(18, 6, expected.Width, expected.Height);
                DwmFlush();
                long started = playback.ElapsedMilliseconds;
                using (var shot = (Bitmap)Call(T("PageSamples"), "CopyScreen", crop))
                {
                    long completed = playback.ElapsedMilliseconds;
                    string outcome = Call(T("PageSampleCheck"), "Compare", shot, new[] { local }, true).ToString();
                    if (outcome == "Matched" && started / wordMs == index && completed / wordMs == index)
                        return (int)(completed - index * wordMs);
                    object[] input = { shot, new Rectangle(Point.Empty, shot.Size), 0 };
                    var mask = (bool[])Call(T("PageSampleCheck"), "WordTintPixels", input);
                    var areas = (IEnumerable<Rectangle>)Call(T("PageSampleCheck"), "FindHighlights", mask, shot.Width, shot.Height);
                    Console.WriteLine("Pixel miss on {0}: {1}, ink {2} on {3}, capture from {4} to {5} ms",
                        index, outcome, string.Join(",", areas), local, started - index * wordMs, completed - index * wordMs);
                    return -1;
                }
            }
        });
    }

    private static void ReviewFrames(string folder)
    {
        // Use the same message loop and async dispatch as the resident reader.
        // DoEvents alone can remove the integration with async continuations.
        Control.CheckForIllegalCrossThreadCalls = true;
        SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
        Exception failure = null;
        using (var review = (Form)New("ReplayWindow", folder))
        {
            SynchronizationContext.Current.Post(async ignored => {
                try
                {
                    review.Show();
                    await ExerciseReview(review);
                    // Close with a reload outstanding, as users can from the tray.
                    review.Controls.OfType<Button>().Single(b => b.Text == "Refresh").PerformClick();
                    review.Close();
                    await Task.Delay(150);
                    if (!review.IsDisposed) throw new Exception("Replay window did not close.");
                }
                catch (Exception error) { failure = error; }
                finally { Application.ExitThread(); }
            }, null);
            Application.Run();
        }
        if (failure != null) throw new Exception("Replay window failed.", failure);
        Console.WriteLine("Replay window passed: saved read, frame playback, step back, change reads, close while reloading.");
    }

    private static async Task ExerciseReview(Form review)
    {
        var picker = review.Controls.OfType<ComboBox>().Single();
        var position = review.Controls.OfType<TrackBar>().Single();
        var image = review.Controls.OfType<PictureBox>().Single();
        var play = review.Controls.OfType<Button>().Single(b => b.Text == "Play frames");
        var timer = Stopwatch.StartNew();
        while (image.Image == null && timer.ElapsedMilliseconds < 12000) await Task.Delay(10);
        if (picker.Items.Count < 2 || string.IsNullOrWhiteSpace(picker.Text) ||
            image.Image == null || position.Maximum < 1 || !play.Enabled)
            throw new Exception("Replay picker or cropped frame unavailable.");
        play.PerformClick();
        timer.Restart();
        while (position.Value == 0 && timer.ElapsedMilliseconds < 3000) await Task.Delay(10);
        if (position.Value == 0 || !image.Visible) throw new Exception("Replay did not advance.");
        var first = review.Controls.OfType<Button>().Single(b => b.Text == "Previous");
        var before = position.Value;
        first.PerformClick();
        if (position.Value != before - 1 || play.Text != "Play frames")
            throw new Exception("Could not step back through paused replay.");
        picker.SelectedIndex = 1;
        timer.Restart();
        while (image.Image == null && timer.ElapsedMilliseconds < 12000) await Task.Delay(10);
        if (image.Image == null || position.Value != 0) throw new Exception("Could not review the earlier read.");
    }

    private static int Check(Fixture data, string folder)
    {
        IntPtr window = IntPtr.Zero;
        AutomationElement doc = null;
        var search = Stopwatch.StartNew();
        while (search.ElapsedMilliseconds < 7000 && doc == null)
        {
            Thread.Sleep(100);
            window = GetForegroundWindow();
            if (window == IntPtr.Zero) continue;
            doc = AutomationElement.FromHandle(window).FindFirst(TreeScope.Descendants, new AndCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document),
                new PropertyCondition(AutomationElement.NameProperty, "Reply tracking fixture")));
        }
        if (doc == null) throw new Exception("Synthetic Chromium document was not foreground.");
        var provider = (TextPattern)doc.GetCurrentPattern(TextPattern.Pattern);
        if (data.paragraph) return CheckParagraph(window, doc, provider, data);
        var node = doc.FindFirst(TreeScope.Descendants, new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text),
            new PropertyCondition(AutomationElement.NameProperty, data.displayed)));
        var literal = provider.DocumentRange.FindText(data.displayed, false, false);
        var range = node == null ? literal : provider.RangeFromChild(node);
        if (range == null) throw new Exception("Synthetic article range unavailable.");
        var view = doc.Current.BoundingRectangle;
        var rendered = range.GetText(-1);
        Console.WriteLine("UIA text node: {0}. FindText boundary character codes: {1}", node != null,
            literal == null ? "unavailable" : string.Join(" ", literal.GetText(-1).Where(c => c < 32 || c > 126).Select(c => (int)c)));
        Console.WriteLine("UIA range: {0} chars vs {1}, {2} rows. Document {3}, offscreen {4}.",
            rendered.Length, data.text.Length, range.GetBoundingRectangles().Length, view, doc.Current.IsOffscreen);
        if (rendered.Replace("\uFFFC", "").Trim() != data.displayed)
            throw new Exception("Unexpected text in synthetic article range: " + new JavaScriptSerializer().Serialize(rendered));
        var script = new[] { data.text };
        var words = Regex.Matches(data.text.ToLowerInvariant(), "[a-z]+").Cast<Match>().Select(m => m.Value).ToArray();
        if (words.Length != data.boxes.Length) throw new Exception("Fixture offset mismatch.");
        bool scrolling = data.timings != null;
        var clock = Stopwatch.StartNew();
        int delayed = 0;
        Func<bool> stillMounted = () => {
            if (!scrolling && clock.ElapsedMilliseconds > 2000 && Interlocked.CompareExchange(ref delayed, 1, 0) == 0) Thread.Sleep(300);
            return true;
        };
        bool changed = data.text != data.displayed;
        Console.WriteLine("Extra display label: {0}", changed);
        var page = New("PageReply", window, doc.Current.Name, data.text, doc, range, rendered, false, stillMounted, false, null, changed);
        Set(page, "ForwardOnly", true);
        if (scrolling)
        {
            var denied = Call(page, "RevealOpening", new Func<bool>(() => false));
            if ((string)denied != "inactive") throw new Exception("Inactive read requested a scroll.");
            var opened = Call(page, "RevealOpening", new Func<bool>(() => window == GetForegroundWindow()));
            Console.WriteLine("Opening alignment: " + opened);
        }
        T("PageReply").GetProperty("Sections", M).SetValue(page, script, null);
        var audio = New("SpeechBuffer", 1);
        var timeline = New("FollowAlong+LocalTimeline");
        Set(audio, "LocalTiming", timeline);
        var marks = (IList)timeline.GetType().GetField("Marks", M).GetValue(timeline);
        Call(audio, "BeginSection", 0);
        const int wordMs = 145;
        for (int i = 0; i < words.Length; i++)
        {
            var mark = New("FollowAlong+TimedWord");
            Set(mark, "Text", words[i]);
            Set(mark, "Start", scrolling ? data.timings[i][0] / 24000.0 : i * wordMs / 500.0);
            Set(mark, "End", scrolling ? data.timings[i][1] / 24000.0 : (i + 1) * wordMs / 500.0);
            if (scrolling || changed) Set(mark, "Ordinal", i + 1);
            marks.Add(mark);
        }
        int durationMs = scrolling ? (data.timings.Last()[1] + 47) / 48 : words.Length * wordMs;
        Call(audio, "Append", new byte[durationMs * 96]);
        Call(audio, "Finish");
        var run = New("ReadRun", folder);
        var id = (string)run.GetType().GetProperty("Id", M).GetValue(run, null);
        var writer = New("HighlightReplay", folder, id, script, "hosted");
        int reviewed = 0;
        var snapshots = New("PageSamples", folder, DateTimeOffset.MaxValue, null, id,
            new Action<string>(verdict => { if (verdict == "Matched") Interlocked.Increment(ref reviewed); }));
        using (var speech = (IDisposable)New("FollowAlong", audio, script))
        using (var tracker = (IDisposable)New("ReplyTracker", page, speech, run, clock, writer))
        using (var sentence = (Form)New("PageHighlight", false))
        using (var overlay = (Form)New("PageHighlight", true))
        {
            var reasons = new Dictionary<string,int>();
            Call(tracker, "Prime");
            var preparation = Stopwatch.StartNew();
            while (preparation.ElapsedMilliseconds < 650) { Application.DoEvents(); Thread.Sleep(5); }
            var trace = new List<long[]>();
            var playback = Stopwatch.StartNew();
            var samples = new List<Task<int>>();
            int tested = 0, exact = 0, drawn = 0, slow = 0;
            int[] first = Enumerable.Repeat(-1, words.Length).ToArray();
            while (playback.ElapsedMilliseconds < durationMs)
            {
                long now = playback.ElapsedMilliseconds;
                int i = (int)(now / wordMs);
                if (now >= durationMs) break;
                double seconds = (now + .001) / 500.0;
                object cue = Call(speech, "GetPageWordCue", seconds, 2.0, 0);
                object[] request = { 0, cue, seconds, 2.0, true, sentence.Handle, overlay.Handle, null, snapshots };
                var result = Call(tracker, "Render", request);
                string reason = (string)request[7];
                int count;
                reasons.TryGetValue(reason, out count);
                reasons[reason] = count + 1;
                var boxes = (Rectangle[])result.GetType().GetField("Word", M).GetValue(result);
                tested++;
                var b = data.boxes[scrolling ? 0 : i];
                var expected = new Rectangle((int)view.X + b[0], (int)view.Y + b[1], b[2], b[3]);
                if (boxes != null && boxes.Length == 1)
                {
                    drawn++;
                    var rows = (Rectangle[])result.GetType().GetField("Sentence", M).GetValue(result);
                    if (rows != null && rows.Length != 0) Call(sentence, "Present", rows);
                    else sentence.Hide();
                    Call(overlay, "PresentWord", boxes);
                    Call(tracker, "Presented", cue, boxes);
                    if (!scrolling && overlay.Visible && overlay.Bounds.Contains(expected.X + expected.Width / 2, expected.Y + expected.Height / 2))
                    {
                        exact++;
                        if (first[i] < 0)
                        {
                            first[i] = (int)(playback.ElapsedMilliseconds - i * wordMs);
                            samples.Add(CheckPixels(playback, expected, i, wordMs));
                        }
                    }
                }
                else
                {
                    overlay.Hide();
                    Call(tracker, "Presented", Activator.CreateInstance(T("WordCue")), null);
                }
                if (scrolling)
                {
                    var box = overlay.Visible ? overlay.Bounds : Rectangle.Empty;
                    trace.Add(new long[] { DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), now, playback.ElapsedMilliseconds,
                        box.X - (int)view.X, box.Y - (int)view.Y, box.Width, box.Height });
                }
                Application.DoEvents();
                if (playback.ElapsedMilliseconds - now > 70) slow++;
                Thread.Sleep(12);
            }
            overlay.Hide();
            sentence.Hide();
            Call(tracker, "Suspend");
            // Return at a different word. A suspended frame must be discarded,
            // and the fresh layout must prioritize the live word.
            if (!scrolling)
            {
                int target = words.Length / 2;
                var box = data.boxes[target];
                var center = new Point((int)view.X + box[0] + box[2] / 2, (int)view.Y + box[1] + box[3] / 2);
                double position = (target + .25) * wordMs / 500.0;
                var marker = Call(speech, "GetPageWordCue", position, 2.0, 0);
                var resume = Stopwatch.StartNew();
                bool firstFrame = true;
                while (true)
                {
                    object[] request = { 0, marker, position, 2.0, true, sentence.Handle, overlay.Handle, null, null };
                    var location = Call(tracker, "Render", request);
                    var hits = (Rectangle[])location.GetType().GetField("Word", M).GetValue(location);
                    if (hits != null && hits.Length > 0)
                    {
                        if (firstFrame || !hits.Any(rect => rect.Contains(center)))
                            throw new Exception("Stale or incorrect word after suspension.");
                        Console.WriteLine("Resumed on expected word in {0} ms.", resume.ElapsedMilliseconds);
                        break;
                    }
                    if (resume.ElapsedMilliseconds > 1500) throw new Exception("No word after suspension.");
                    firstFrame = false;
                    Application.DoEvents();
                    Thread.Sleep(12);
                }
                Call(tracker, "Suspend");
            }
            ((Task)Call(writer, "Finish")).GetAwaiter().GetResult();
            Console.WriteLine("Tracker sources {0} | injected delay {1} | still in front {2}", new JavaScriptSerializer().Serialize(reasons), delayed, window == GetForegroundWindow());
            foreach (var key in new[] { "facts", "counts" })
                Console.WriteLine("Tracker {0} {1}", key, new JavaScriptSerializer().Serialize(run.GetType().GetField(key, M).GetValue(run)));
            if (drawn == 0)
            {
                var layout = Call(page, "WarmLayout", new Func<bool>(() => true), 450, null);
                Console.WriteLine("Hosted layout after playback: " + (layout == null ? "unbound" :
                    ((IDictionary)layout.GetType().GetField("Positions", M).GetValue(layout)).Count + " positions"));
            }
            int clips = 0;
            string file = Path.Combine(folder, "highlight-replays", id + ".rrp");
            foreach (var block in (IEnumerable)Call(T("HighlightReplay"), "Read", file))
                if (block.GetType().GetProperty("Image").GetValue(block, null) != null) clips++;
            var score = Call(T("ReplayReview"), "Evaluate", new FileInfo(file), new Func<bool>(() => true));
            if (score == null || clips == 0 || (int)score.GetType().GetProperty("Images").GetValue(score, null) != clips)
                throw new Exception("Incomplete replay review.");
            Console.WriteLine("Offline review " + new JavaScriptSerializer().Serialize(score));
            Console.WriteLine("Background page samples matched: {0}", reviewed);
            if (reviewed < 1) throw new Exception("No verified background page sample.");
            if (scrolling)
            {
                File.WriteAllText(Path.Combine(folder, "trace.json"), new JavaScriptSerializer().Serialize(trace));
                ReviewFrames(folder);
                return 0;
            }
            int[] readbacks = Task.WhenAll(samples).GetAwaiter().GetResult().Where(t => t >= 0).OrderBy(t => t).ToArray();
            int ink = readbacks.Length;
            if (ink > 0) Console.WriteLine("First screen capture completed p95: {0} ms.", readbacks[(int)Math.Ceiling(ink * .95) - 1]);
            int[] times = first.Where(v => v >= 0).OrderBy(v => v).ToArray();
            Console.WriteLine("Hosted 2x: {0}/{1} exact DOM samples, {2} drawn. {3}/{4} first-word pixel matches, {5} encrypted frames, {6} slow ticks.",
                exact, tested, drawn, ink, words.Length, clips, slow);
            if (times.Length > 0) Console.WriteLine("First highlighted frame p95: {0} ms.", times[(int)Math.Ceiling(.95 * times.Length) - 1]);
            if (delayed == 0 || clips == 0 || tested < words.Length || exact < tested * .95 || ink < words.Length * .95 ||
                times.Length < words.Length * .95 || times[(int)Math.Ceiling(.95 * times.Length) - 1] > 50)
                throw new Exception("Hosted predictive tracker lost word coverage.");
            return 0;
        }
    }
}
