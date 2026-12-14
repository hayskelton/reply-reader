using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

internal sealed class ReplayScore
{
    public string App { get; set; }
    public string Build { get; set; }
    public string Voice { get; set; }
    public string EvaluatedBy { get; set; }
    public long Revision { get; set; }
    public double Speed { get; set; }
    public int Words { get; set; }
    public int Shown { get; set; }
    public int Unobserved { get; set; }
    public int Sampled { get; set; }
    public int Drawn { get; set; }
    public int Switched { get; set; }
    public long LongestGapMs { get; set; }
    public long LongestTickMs { get; set; }
    public int GapsOver150Ms { get; set; }
    public int? OnsetP95Ms { get; set; }
    public int Images { get; set; }
    public int NoCue { get; set; }
    public int Unverified { get; set; }
    public int Matched { get; set; }
    public int Missing { get; set; }
    public int Wrong { get; set; }
    public int LocatedOffline { get; set; }
    public int OnReportedBox { get; set; }
    public int OcrAssisted { get; set; }
    public List<PageSampleResult> Checks { get; set; }

    public ReplayScore() { Checks = new List<PageSampleResult>(); }

    private readonly List<int> delays = new List<int>();
    private ReplayTick previous, currentWord;
    private bool seen;
    private ReplayTick lastModelCue;
    private long gap;

    private static bool Timed(ReplayTick t)
    {
        return t != null && t.Cue != null && t.Cue.Length > 0 && !t.Between && t.Speed > 0;
    }

    internal void Observe(ReplayTick t)
    {
        if (t.Speed > 0)
        {
            if (Speed == 0) Speed = t.Speed;
            if (Speed != t.Speed) Speed = -1;
        }
        if (previous != null)
        {
            long interval = t.At - previous.At;
            bool continuous = t.Epoch == previous.Epoch && interval > 0 && previous.Speed > 0 &&
                Math.Abs((t.Position - previous.Position) * 1000 / previous.Speed - interval) <= 80;
            if (continuous) LongestTickMs = Math.Max(LongestTickMs, interval);
            else lastModelCue = null;
            if (continuous && Timed(previous) && !previous.Drawn)
            {
                if (gap <= 150 && gap + interval > 150) GapsOver150Ms++;
                gap += interval;
                LongestGapMs = Math.Max(LongestGapMs, gap);
            }
            else gap = 0;
            if (t.Epoch != previous.Epoch) currentWord = null;
            if (t.View > 0 && previous.View > 0 && previous.View != t.View) Switched++;
        }
        previous = t;
        if (!Timed(t)) return;
        // During uninterrupted local audio an index jump means the UI
        // missed a whole word between observations. Seeks reset the baseline.
        if (lastModelCue != null && t.Ordinal > 0 && t.Index > lastModelCue.Index + 1)
            Unobserved += t.Index - lastModelCue.Index - 1;
        lastModelCue = t.Ordinal > 0 ? t : null;
        Sampled++;
        if (currentWord == null || currentWord.Index != t.Index || currentWord.Section != t.Section ||
            currentWord.Cue[currentWord.Cue.Length / 2] != t.Cue[t.Cue.Length / 2])
        {
            Words++;
            seen = false;
            currentWord = t;
        }
        if (!t.Drawn) return;
        Drawn++;
        if (seen) return;
        seen = true;
        Shown++;
        delays.Add((int)Math.Max(0, Math.Round(1000 * (t.Position - t.Onset) / t.Speed + t.PaintMs)));
    }

    internal void Complete()
    {
        if (delays.Count == 0) return;
        delays.Sort();
        OnsetP95Ms = delays[(int)Math.Ceiling(delays.Count * .95) - 1];
    }

    internal void Inspect(ReplayBlock block, string[] sections)
    {
        var check = CheckImage(block, sections);
        Checks.Add(check);
        Images++;
        switch (check)
        {
            case PageSampleResult.NoWordCue: NoCue++; break;
            case PageSampleResult.Matched: Matched++; break;
            case PageSampleResult.WrongWord: Wrong++; break;
            case PageSampleResult.Missing: Missing++; break;
            default: Unverified++; break;
        }
    }

    private PageSampleResult CheckImage(ReplayBlock block, string[] sections)
    {
        var t = block.Moment;
        if (!Timed(t)) return PageSampleResult.NoWordCue;
        if (t.Source == "ocr") OcrAssisted++;
        using (var image = ReplayReview.Decode(block))
        {
            if (t.Box != null && t.Box.Length == 4)
            {
                var recorded = new Rectangle(t.Box[0] - block.X, t.Box[1] - block.Y, t.Box[2], t.Box[3]);
                if (PageSampleCheck.Compare(image, new[] { recorded }, true) == PageSampleResult.Matched)
                    OnReportedBox++;
            }
            var words = WindowsWordOcr.ReadHighlighted(image);
            if (words.Length == 0) return PageSampleResult.Unverified;
            var map = new ScreenshotWordMap(sections, words, new Rectangle(Point.Empty, image.Size));
            var expected = map.Locate(t.Section, t.Cue);
            if (!expected.HasWord) return PageSampleResult.Unverified;
            LocatedOffline++;
            return PageSampleCheck.CompareOcr(image, expected.Word, words);
        }
    }
}

internal sealed class ReplayReview
{
    private volatile bool idle, enabled;
    private int running;
    private long nextScan;
    private static readonly TimeSpan Retention = TimeSpan.FromDays(SpeechTranscriptReview.RetentionDays);

    internal static FileInfo[] Files(string settings)
    {
        var dir = new DirectoryInfo(HighlightReplay.Root(settings));
        if (!dir.Exists || (dir.Attributes & FileAttributes.ReparsePoint) != 0) return new FileInfo[0];
        var start = DateTime.UtcNow - Retention;
        Guid id;
        return dir.EnumerateFiles("*.rrp").Where(f => f.LastWriteTimeUtc >= start &&
            (f.Attributes & FileAttributes.ReparsePoint) == 0 &&
            f.Extension.Equals(".rrp", StringComparison.OrdinalIgnoreCase) &&
            Guid.TryParseExact(Path.GetFileNameWithoutExtension(f.Name), "N", out id))
            .OrderByDescending(f => f.LastWriteTimeUtc).ToArray();
    }

    internal static Bitmap Decode(ReplayBlock block)
    {
        using (var data = new MemoryStream(Convert.FromBase64String(block.Image)))
        using (var frame = new Bitmap(data))
        {
            if (frame.Width > 1200 || frame.Height > 340) throw new InvalidDataException();
            return new Bitmap(frame);
        }
    }

    internal static ReplayScore Evaluate(FileInfo file, Func<bool> proceed)
    {
        string[] sections = null;
        var result = new ReplayScore { EvaluatedBy = EventLog.Build, Revision = file.LastWriteTimeUtc.Ticks };
        foreach (var block in HighlightReplay.Read(file.FullName))
        {
            if (!proceed()) return null;
            if (block.Sections != null)
            {
                sections = block.Sections;
                result.Build = block.Build;
                result.App = block.App;
                result.Voice = block.Voice;
            }
            if (sections == null) throw new InvalidDataException();
            if (block.Ticks != null) foreach (var tick in block.Ticks) result.Observe(tick);
            if (block.Image != null) result.Inspect(block, sections);
        }
        file.Refresh();
        if (!file.Exists || file.LastWriteTimeUtc.Ticks != result.Revision || sections == null) return null;
        result.Complete();
        return result;
    }

    internal static int Benchmark(string settings, string report)
    {
        try
        {
            var scores = new List<ReplayScore>();
            int skipped = 0;
            foreach (var item in Files(settings))
            {
                try
                {
                    var score = Evaluate(item, () => true);
                    if (score == null) skipped++;
                    else scores.Add(score);
                }
                catch (Exception) { skipped++; }
            }
            var json = new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 };
            File.WriteAllText(report, json.Serialize(new { scores = scores, skipped = skipped }));
            return skipped == 0 ? 0 : 2;
        }
        catch (Exception) { return 1; }
    }

    internal void Activity(bool busy) { idle = !busy; }

    internal void Check(string settings, bool allow, bool busy, long now)
    {
        enabled = allow;
        idle = !busy;
        if (!enabled || !idle || now < nextScan || Interlocked.CompareExchange(ref running, 1, 0) != 0) return;
        nextScan = now + 30000;
        Task.Run(() => {
            try
            {
                foreach (var file in Files(settings))
                {
                    if (!enabled) break;
                    if (file.LastWriteTimeUtc > DateTime.UtcNow.AddSeconds(-3)) continue;
                    try { ScoreIfChanged(file); }
                    catch (Exception error) { EventLog.Write("replay_score_failed", "error", error.GetType().Name); }
                }
            }
            catch (Exception error) { EventLog.Write("replay_scan_failed", "error", error.GetType().Name); }
            finally { Volatile.Write(ref running, 0); }
        });
    }

    private bool WaitForIdle()
    {
        while (enabled && !idle) Thread.Sleep(500);
        return enabled;
    }

    internal static ReplayScore Cached(FileInfo file)
    {
        var cached = new FileInfo(Path.ChangeExtension(file.FullName, ".rrs"));
        try
        {
            if (!cached.Exists || (cached.Attributes & FileAttributes.ReparsePoint) != 0 || cached.Length > 8192) return null;
            ReplayScore score;
            using (var input = new FileStream(cached.FullName, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            using (var reader = new StreamReader(input))
                score = new JavaScriptSerializer().Deserialize<ReplayScore>(reader.ReadToEnd());
            if (score != null && score.EvaluatedBy == EventLog.Build && score.Revision == file.LastWriteTimeUtc.Ticks &&
                score.Checks != null && score.Images == score.Checks.Count) return score;
        }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return null;
    }

    private void ScoreIfChanged(FileInfo file)
    {
        if (Cached(file) != null) return;
        string path = Path.ChangeExtension(file.FullName, ".rrs");
        var cached = new FileInfo(path);
        if (cached.Exists && ((cached.Attributes & FileAttributes.ReparsePoint) != 0 || cached.Length > 8192)) return;
        if (!WaitForIdle()) return;
        var result = Evaluate(file, WaitForIdle);
        if (result == null || !enabled || (file.Directory.Attributes & FileAttributes.ReparsePoint) != 0) return;
        SaveScore(file, result);
    }

    // The viewer can read a score as the idle scan updates it. Publish the
    // finished file with the replay's original expiry in one rename.
    internal static void SaveScore(FileInfo file, ReplayScore result)
    {
        string path = Path.ChangeExtension(file.FullName, ".rrs");
        string staging = Path.Combine(file.DirectoryName, Guid.NewGuid().ToString("N") + ".tmp");
        var data = System.Text.Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(result));
        var output = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (output) output.Write(data, 0, data.Length);
            File.SetLastWriteTimeUtc(staging, new DateTime(result.Revision, DateTimeKind.Utc));
            file.Refresh();
            if (!file.Exists || file.LastWriteTimeUtc.Ticks != result.Revision) return;
            var current = new FileInfo(path);
            if (!current.Exists) File.Move(staging, path);
            else if ((current.Attributes & FileAttributes.ReparsePoint) == 0 && current.Length <= 8192)
                File.Replace(staging, path, null);
        }
        finally { if (File.Exists(staging)) File.Delete(staging); }
    }
}
