using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

// Kept apart from the content-free run and event logs.
internal sealed class SpeechTranscriptReview
{
    private const string Setting = "speech-transcripts-enabled.txt";
    private const string TranscriptFolder = "speech-transcripts";
    internal const int RetentionDays = 30;
    private readonly string path;
    private readonly string readId;
    private readonly JavaScriptSerializer json = new JavaScriptSerializer();
    private bool writeFailed;

    internal sealed class Passage
    {
        internal bool Rejected;
        internal bool LocalInput;
        private readonly StringBuilder partial = new StringBuilder();
        private readonly StringBuilder final = new StringBuilder();

        internal void Append(string text) { partial.Append(text); }
        internal void Complete(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            if (final.Length != 0) final.AppendLine();
            final.Append(text);
            partial.Clear();
        }
        internal string Status(string text, bool completed)
        {
            if (LocalInput) return completed ? "local_input" : "local_input_incomplete";
            if (Rejected) return completed ? "rejected_local_voice" : "rejected";
            if (string.IsNullOrWhiteSpace(text)) return "unavailable";
            return completed && HasFinal ? "complete" : "partial";
        }

        internal bool HasFinal { get { return final.Length != 0 && partial.Length == 0; } }
        internal string Text
        {
            get { return final.Length == 0 ? partial.ToString() :
                partial.Length == 0 ? final.ToString() : final + Environment.NewLine + partial; }
        }
    }

    internal SpeechTranscriptReview(string settingsFolder, string readId)
    {
        this.readId = readId;
        string day = DateTimeOffset.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        path = Path.Combine(settingsFolder, TranscriptFolder, day, readId + ".jsonl");
    }

    internal static bool ReadEnabled(string settingsFolder)
    {
        try
        {
            bool enabled;
            return bool.TryParse(File.ReadAllText(Path.Combine(settingsFolder, Setting)), out enabled) && enabled;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    internal static void SaveEnabled(string settingsFolder, bool enabled)
    {
        Directory.CreateDirectory(settingsFolder);
        File.WriteAllText(Path.Combine(settingsFolder, Setting), enabled.ToString());
    }

    internal static bool Prune(string settingsFolder, DateTimeOffset now)
    {
        var root = new DirectoryInfo(Path.Combine(settingsFolder, TranscriptFolder));
        DateTime cutoff = now.UtcDateTime.AddDays(-RetentionDays);
        bool complete = true;
        try
        {
            if (!root.Exists || (root.Attributes & FileAttributes.ReparsePoint) != 0) return true;
            foreach (DirectoryInfo day in root.EnumerateDirectories())
            {
                DateTime date;
                if (!DateTime.TryParseExact(day.Name, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out date) || (day.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                foreach (FileInfo file in day.EnumerateFiles("*.jsonl"))
                    if (!PruneFile(file, cutoff)) complete = false;
            }
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        return complete;
    }

    private static bool PruneFile(FileInfo file, DateTime cutoff)
    {
        Guid readId;
        if (!string.Equals(file.Extension, ".jsonl", StringComparison.OrdinalIgnoreCase) ||
            !Guid.TryParseExact(Path.GetFileNameWithoutExtension(file.Name), "N", out readId)) return true;
        try
        {
            if ((file.Attributes & FileAttributes.ReparsePoint) == 0 && file.LastWriteTimeUtc < cutoff)
                file.Delete();
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    // A failure is reported once per read and never affects playback.
    internal bool TrySave(Passage capture, int section, int request, int inputCharacters,
        double startSeconds, double endSeconds, bool responseCompleted)
    {
        if (writeFailed) return true;
        string text = capture.Text;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var record = new {
                read_id = readId,
                section,
                request,
                input_chars = inputCharacters,
                audio_start_s = Math.Round(startSeconds, 3),
                audio_end_s = Math.Round(endSeconds, 3),
                status = capture.Status(text, responseCompleted),
                transcript = text
            };
            File.AppendAllText(path, json.Serialize(record) + Environment.NewLine, new UTF8Encoding(false));
            return true;
        }
        catch (IOException) { writeFailed = true; return false; }
        catch (UnauthorizedAccessException) { writeFailed = true; return false; }
    }
}
