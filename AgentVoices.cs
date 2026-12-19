using System;
using System.IO;

// The local roster is optional. Only fixed local speaker IDs can be assigned.
internal sealed class AgentVoices
{
    internal static readonly Lazy<AgentVoices> Current = new Lazy<AgentVoices>(() =>
        new AgentVoices(ReplyReader.SettingsFolder, Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodexAgentContext", "bindings")));

    // Saved Markdown and the rendered selection have different emphasis markers.
    // Leave the original reply intact for thread matching and on-page tracking.
    internal string NarrationBody(string text)
    {
        if (Entries.Length == 0 || string.IsNullOrWhiteSpace(text)) return text;
        string start = text.TrimStart();
        int end = start.IndexOfAny(new[] { '\r', '\n', '\u2028', '\u2029' });
        string line = (end < 0 ? start : start.Substring(0, end)).Trim();
        // UI Automation may drop variation selectors or expose surrogate pairs.
        // Strip only decorative symbols, never punctuation such as a question mark.
        const string edges = @"^[\p{So}\p{Cs}\uFE0F\u200D\s]+|[\p{So}\p{Cs}\uFE0F\u200D\s]+$";
        line = System.Text.RegularExpressions.Regex.Replace(line, edges, "");
        if (line.Length >= 4 && line.StartsWith("**", StringComparison.Ordinal) &&
            line.EndsWith("**", StringComparison.Ordinal))
            line = System.Text.RegularExpressions.Regex.Replace(line.Substring(2, line.Length - 4), edges, "");
        foreach (var item in Entries)
        {
            string name = System.Text.RegularExpressions.Regex.Replace(item.Title, @"^[^\p{L}\p{N}]+|[^\p{L}\p{N}]+$", "");
            if (line == name && name.Length > 0)
                return end < 0 ? "" : start.Substring(end).TrimStart();
        }
        return text;
    }

    internal static readonly string[] Speakers = {
        "amber", "blake", "brook", "dawn", "dean", "finn", "glen", "jade", "kent", "pearl", "rose", "wade"
    };
    internal sealed class Entry
    {
        public string Role { get; set; }
        public string Title { get; set; }
        public string Primary { get; set; }
        public string Voice { get; set; }
        public string[] Aliases { get; set; }
    }
    private readonly string folder, bindings;
    internal readonly Entry[] Entries = new Entry[0];

    internal AgentVoices(string folder, string bindings)
    {
        this.folder = folder;
        this.bindings = bindings;
        try
        {
            var list = new System.Web.Script.Serialization.JavaScriptSerializer()
                .Deserialize<Entry[]>(File.ReadAllText(Path.Combine(folder, "agent-voices.json")));
            if (list == null) return;
            foreach (var item in list)
                if (item == null || string.IsNullOrWhiteSpace(item.Title) || item.Role == null ||
                    !System.Text.RegularExpressions.Regex.IsMatch(item.Role, @"\A[a-zA-Z0-9_]+\z") ||
                    Array.IndexOf(Speakers, item.Voice) < 0) return;
            Entries = list;
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }
        catch (FormatException) { }
    }

    internal string Choice(Entry item)
    {
        try
        {
            string voice = File.ReadAllText(Setting(item)).Trim();
            if (voice == "default" || Array.IndexOf(Speakers, voice) >= 0) return voice;
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return item.Voice;
    }

    internal string Setting(Entry item) { return Path.Combine(folder, "speaker-" + item.Role + ".txt"); }

    private static bool Matches(string title, string label)
    {
        if (string.IsNullOrWhiteSpace(label)) return false;
        string prefix = label.Replace(" ", "");
        return title.Equals(prefix, StringComparison.OrdinalIgnoreCase) ||
            title.StartsWith(prefix + ":", StringComparison.OrdinalIgnoreCase);
    }

    internal string Resolve(string thread, string title)
    {
        if (Entries.Length == 0) return null;
        Guid id;
        if (Guid.TryParseExact(thread, "D", out id))
        {
            foreach (var item in Entries)
                if (item.Primary == thread) return Choice(item);
            try
            {
                string json = File.ReadAllText(Path.Combine(bindings, id.ToString("D") + ".json"));
                var record = new System.Web.Script.Serialization.JavaScriptSerializer()
                    .Deserialize<System.Collections.Generic.Dictionary<string, string>>(json);
                string role;
                if (record != null && record.TryGetValue("role", out role))
                    foreach (var item in Entries) if (item.Role == role) return Choice(item);
                return null;
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            catch (ArgumentException) { return null; }
            catch (InvalidOperationException) { return null; }
            catch (FormatException) { return null; }
        }
        string name = (title ?? "").Replace(" ", "");
        foreach (var item in Entries)
        {
            if (Matches(name, item.Title)) return Choice(item);
            if (item.Aliases != null)
                foreach (string alias in item.Aliases) if (Matches(name, alias)) return Choice(item);
        }
        return null;
    }
}
