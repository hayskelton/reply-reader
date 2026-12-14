using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

// The high-rate timeline and cropped images stay in a single per-read,
// current-Windows-user encrypted file. Never send their payload to EventLog.
internal sealed class ReplayTick
{
    public long At { get; set; }
    public double Position { get; set; }
    public double Speed { get; set; }
    public double Onset { get; set; }
    public int Section { get; set; }
    public int Index { get; set; }
    public int Ordinal { get; set; }
    public int Epoch { get; set; }
    public int View { get; set; }
    public bool Drawn { get; set; }
    public bool Between { get; set; }
    public string Source { get; set; }
    public string[] Cue { get; set; }
    public int[] Box { get; set; }
    public int Age { get; set; }
    public int PaintMs { get; set; }
}

internal sealed class ReplayBlock
{
    public string[] Sections { get; set; }
    public string App { get; set; }
    public string Voice { get; set; }
    public string Build { get; set; }
    public ReplayTick[] Ticks { get; set; }
    public ReplayTick Moment { get; set; }
    public int X { get; set; }
    public int Y { get; set; }
    public string Image { get; set; }
}

internal sealed class HighlightReplay
{
    private const string Setting = "highlight-replay-enabled.txt";
    private const int Limit = 12 * 1024 * 1024;
    private const int MaxBlock = 4 * 1024 * 1024;
    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("RRPL1");
    private readonly string folder, file;
    private readonly object sync = new object();
    private readonly List<ReplayTick> pending = new List<ReplayTick>();
    private readonly ReplayBlock info;
    private Task tail = Task.CompletedTask;
    private bool finished, started;
    private volatile bool failed, full;
    private int queued, images;
    private long first = -1, nextImage, nextFlush, burstUntil, nextBurst;
    private long bytes;

    internal static string Root(string settings) { return Path.Combine(settings, "highlight-replays"); }

    internal static bool Enabled(string settings)
    {
        try
        {
            bool flag;
            return bool.TryParse(File.ReadAllText(Path.Combine(settings, Setting)), out flag) && flag;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    internal static void Enable(string settings, bool enabled)
    {
        Directory.CreateDirectory(settings);
        File.WriteAllText(Path.Combine(settings, Setting), enabled.ToString());
    }

    internal HighlightReplay(string settings, string id, IList<string> sections, string app)
        : this(settings, id, sections, app, null) { }

    internal HighlightReplay(string settings, string id, IList<string> sections, string app, string voice)
    {
        Guid valid;
        if (!Guid.TryParseExact(id, "N", out valid)) throw new ArgumentException("Invalid read id");
        folder = Root(settings);
        file = Path.Combine(folder, id + ".rrp");
        info = new ReplayBlock { App = app, Voice = voice, Build = EventLog.Build, Sections = sections.ToArray() };
    }

    // UI thread. Copy only immutable data. Keep a bounded queue if storage stalls.
    internal void Tick(ReplayTick value)
    {
        lock (sync)
        {
            if (finished || failed || full) return;
            if (first < 0) { first = value.At; nextFlush = first + 1000; }
            if (value.At - first > 600000) return;
            if (pending.Count >= 240 && queued < 4)
            {
                Flush();
                nextFlush = value.At + 1000;
            }
            if (pending.Count >= 240) return;
            pending.Add(value);
            if (value.At >= nextFlush && queued < 4)
            {
                Flush();
                nextFlush = value.At + 1000;
            }
        }
    }

    internal bool NeedsImage(ReplayTick tick)
    {
        if (tick == null) return false;
        lock (sync)
        {
            if (finished || failed || full || first < 0 || tick.At < nextImage || images >= 160 ||
                tick.At - first > 600000 || queued >= 3) return false;
            if (tick.At >= nextBurst && !tick.Drawn && tick.Cue != null && !tick.Between)
            {
                burstUntil = tick.At + 2000;
                nextBurst = tick.At + 6000;
            }
            long elapsed = tick.At - first;
            return elapsed < 5000 || tick.At < burstUntil || elapsed % 12000 < 2000;
        }
    }

    // Already masked, independently validated crop. Never retain a desktop bitmap.
    internal void Image(ReplayTick tick, Bitmap image, Rectangle crop)
    {
        if (image.Width > 1200 || image.Height > 340 || image.Size != crop.Size) return;
        lock (sync)
        {
            if (finished || failed || full || queued >= 3 || images >= 160 || tick.At < nextImage) return;
            var copy = image.Clone(new Rectangle(Point.Empty, image.Size), PixelFormat.Format24bppRgb);
            nextImage = tick.At + 145;
            images++;
            Enqueue(new ReplayBlock { Moment = tick, X = crop.Left, Y = crop.Top }, copy);
        }
    }

    internal Task Finish()
    {
        lock (sync)
        {
            if (!finished) { finished = true; Flush(); }
            return tail;
        }
    }

    private void Flush()
    {
        if (pending.Count == 0) return;
        Enqueue(new ReplayBlock { Ticks = pending.ToArray() }, null);
        pending.Clear();
    }

    private void Enqueue(ReplayBlock block, Bitmap image)
    {
        queued++;
        tail = tail.ContinueWith(_ => {
            try
            {
                if (failed || full) return;
                if (!started)
                {
                    if (new DriveInfo(Path.GetPathRoot(folder)).AvailableFreeSpace < 1024L*1024*1024) { full = true; return; }
                    Directory.CreateDirectory(folder);
                    if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0) { failed = true; return; }
                    using (var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
                        output.Write(Magic, 0, Magic.Length);
                    started = true;
                    Write(info);
                }
                if (image != null)
                {
                    using (var data = new MemoryStream())
                    {
                        image.Save(data, ImageFormat.Png);
                        block.Image = Convert.ToBase64String(data.ToArray());
                    }
                }
                Write(block);
            }
            catch (Exception ex)
            {
                failed = true;
                EventLog.Write("highlight_replay_write_failed", "error", ex.GetType().Name);
            }
            finally
            {
                if (image != null) image.Dispose();
                lock (sync) queued--;
            }
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    private static JavaScriptSerializer Json() { return new JavaScriptSerializer { MaxJsonLength = MaxBlock }; }

    private void Write(ReplayBlock block)
    {
        byte[] payload;
        using (var compressed = new MemoryStream())
        {
            byte[] raw = Encoding.UTF8.GetBytes(Json().Serialize(block));
            if (raw.Length > MaxBlock) return;
            using (var gzip = new GZipStream(compressed, CompressionLevel.Fastest, true))
                gzip.Write(raw, 0, raw.Length);
            payload = ProtectedData.Protect(compressed.ToArray(), Magic, DataProtectionScope.CurrentUser);
        }
        if (bytes + payload.Length + 4 > Limit || payload.Length > MaxBlock) { full = true; return; }
        if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0 ||
            (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) throw new IOException();
        using (var stream = new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.Read))
        using (var writer = new BinaryWriter(stream))
        {
            writer.Write(payload.Length);
            writer.Write(payload);
            bytes = stream.Position;
        }
    }

    internal static IEnumerable<ReplayBlock> Read(string file)
    {
        using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (var input = new BinaryReader(stream))
        {
            if (stream.Length > Limit || !input.ReadBytes(Magic.Length).SequenceEqual(Magic)) throw new InvalidDataException();
            while (stream.Length - stream.Position >= 4)
            {
                int size = input.ReadInt32();
                if (size <= 0 || size > MaxBlock) throw new InvalidDataException();
                if (stream.Length - stream.Position < size) yield break;
                var plain = ProtectedData.Unprotect(input.ReadBytes(size), Magic, DataProtectionScope.CurrentUser);
                using (var gzip = new GZipStream(new MemoryStream(plain), CompressionMode.Decompress))
                using (var data = new MemoryStream())
                {
                    byte[] chunk = new byte[8192];
                    int n;
                    while ((n = gzip.Read(chunk, 0, chunk.Length)) > 0)
                    {
                        if (data.Length + n > MaxBlock) throw new InvalidDataException();
                        data.Write(chunk, 0, n);
                    }
                    yield return Json().Deserialize<ReplayBlock>(Encoding.UTF8.GetString(data.ToArray()));
                }
            }
        }
    }

    internal static bool Prune(string settings, DateTimeOffset now)
    {
        try
        {
            var dir = new DirectoryInfo(Root(settings));
            if (!dir.Exists || (dir.Attributes & FileAttributes.ReparsePoint) != 0) return true;
            var cutoff = now.UtcDateTime.AddDays(-SpeechTranscriptReview.RetentionDays);
            bool complete = true;
            foreach (var item in dir.EnumerateFiles("*.rr?"))
            {
                Guid id;
                if ((!item.Extension.Equals(".rrp", StringComparison.OrdinalIgnoreCase) &&
                    !item.Extension.Equals(".rrs", StringComparison.OrdinalIgnoreCase)) ||
                    !Guid.TryParseExact(Path.GetFileNameWithoutExtension(item.Name), "N", out id) ||
                    (item.Attributes & FileAttributes.ReparsePoint) != 0 || item.LastWriteTimeUtc >= cutoff) continue;
                try { item.Delete(); }
                catch (IOException) { complete = false; }
                catch (UnauthorizedAccessException) { complete = false; }
            }
            return complete;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }
}
