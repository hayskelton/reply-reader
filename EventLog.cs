using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

// A structured record of what the reader did and what the listener pressed, one JSON object per
// line in events-YYYY-MM.jsonl beside run.log. Every line carries the time, this launch's session,
// the build, and a sequence number, so a review can follow one read, one session or one build.
// run.log lines are mirrored here, so this file alone tells the whole story.
// Never pass reply text, chat titles, credentials or exception messages. Chats appear as a short hash.
internal static class EventLog
{
    private const int Schema = 1;
    private static readonly object Gate = new object();
    private static readonly string Session = Guid.NewGuid().ToString("N").Substring(0, 8);
    private static long sequence;
    private static string build;

    // Set once by the running reader. Previews and checks leave it empty, so they write nothing.
    internal static string Folder { get; set; }

    internal static string Build
    {
        get
        {
            if (build != null) return build;
            try
            {
                using (var hash = SHA256.Create())
                using (var file = File.OpenRead(Assembly.GetExecutingAssembly().Location))
                    build = Hex(hash.ComputeHash(file), 12);
            }
            catch (IOException) { build = "unknown"; }
            catch (UnauthorizedAccessException) { build = "unknown"; }
            return build;
        }
    }

    // A stable stand-in for a chat, so events about the same chat line up without storing its title.
    internal static string Key(string text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        using (var hash = SHA256.Create()) return Hex(hash.ComputeHash(Encoding.UTF8.GetBytes(text)), 8);
    }

    // Fields are name, value pairs. A null value is left out.
    internal static void Write(string name, params object[] fields)
    {
        if (Folder != null) WriteTo(Folder, name, fields);
    }

    internal static void WriteTo(string folder, string name, params object[] fields)
    {
        try
        {
            DateTimeOffset now = DateTimeOffset.Now;
            var line = new StringBuilder(256);
            line.Append("{\"v\":").Append(Schema);
            Append(line, "ts", now.ToString("o", CultureInfo.InvariantCulture));
            Append(line, "session", Session);
            Append(line, "build", Build);
            lock (Gate)
            {
                Append(line, "seq", ++sequence);
                Append(line, "event", name);
                for (int index = 0; fields != null && index + 1 < fields.Length; index += 2)
                    Append(line, Convert.ToString(fields[index], CultureInfo.InvariantCulture), fields[index + 1]);
                line.Append('}').Append(Environment.NewLine);
                Directory.CreateDirectory(folder);
                File.AppendAllText(Path.Combine(folder, "events-" + now.ToString("yyyy-MM", CultureInfo.InvariantCulture) + ".jsonl"),
                    line.ToString(), new UTF8Encoding(false));
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    // Mirrors a run.log line. "key=value" parts become fields and the rest stays as detail.
    internal static void FromRunLog(string folder, string stage, string detail)
    {
        string name = stage ?? "";
        string rest = detail;
        int bar = name.IndexOf(" | ", StringComparison.Ordinal);
        if (bar >= 0)
        {
            rest = name.Substring(bar + 3) + (detail == null ? "" : " | " + detail);
            name = name.Substring(0, bar);
        }
        var fields = new List<object>();
        var text = new List<string>();
        if (rest != null)
            foreach (string token in rest.Split(' '))
            {
                int equals = token.IndexOf('=');
                if (equals > 0 && IsFieldName(token, equals))
                {
                    fields.Add(token.Substring(0, equals));
                    fields.Add(Typed(token.Substring(equals + 1)));
                }
                else if (token.Length > 0 && token != "|") text.Add(token);
            }
        if (text.Count > 0)
        {
            fields.Add("detail");
            fields.Add(string.Join(" ", text));
        }
        WriteTo(folder, Slug(name), fields.ToArray());
    }

    private static bool IsFieldName(string token, int length)
    {
        for (int index = 0; index < length; index++)
            if (!(token[index] >= 'a' && token[index] <= 'z') && token[index] != '_') return false;
        return true;
    }

    private static object Typed(string value)
    {
        long whole;
        double number;
        // A 32-character id is hex text, not a number, even when it has no letters.
        if (value.Length < 16 && long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out whole)) return whole;
        if (value.Length < 16 && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out number) &&
            !double.IsNaN(number) && !double.IsInfinity(number)) return number;
        return value;
    }

    private static string Slug(string name)
    {
        var slug = new StringBuilder(name.Length);
        foreach (char letter in name.ToLowerInvariant())
        {
            if ((letter >= 'a' && letter <= 'z') || (letter >= '0' && letter <= '9')) slug.Append(letter);
            else if (slug.Length > 0 && slug[slug.Length - 1] != '_') slug.Append('_');
        }
        return slug.ToString().TrimEnd('_');
    }

    private static string Hex(byte[] bytes, int length)
    {
        var text = new StringBuilder(length);
        for (int index = 0; text.Length < length && index < bytes.Length; index++)
            text.Append(bytes[index].ToString("x2", CultureInfo.InvariantCulture));
        return text.ToString();
    }

    private static void Append(StringBuilder line, string name, object value)
    {
        if (value == null || string.IsNullOrEmpty(name)) return;
        var body = new StringBuilder();
        if (value is bool) body.Append((bool)value ? "true" : "false");
        else if (value is int || value is long || value is short || value is byte)
            body.Append(Convert.ToInt64(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture));
        else if (value is double || value is float || value is decimal)
        {
            double number = Convert.ToDouble(value, CultureInfo.InvariantCulture);
            if (double.IsNaN(number) || double.IsInfinity(number)) return;
            body.Append(number.ToString("0.###", CultureInfo.InvariantCulture));
        }
        else Quote(body, Convert.ToString(value, CultureInfo.InvariantCulture));
        line.Append(',');
        Quote(line, name);
        line.Append(':').Append(body);
    }

    private static void Quote(StringBuilder line, string text)
    {
        line.Append('"');
        foreach (char letter in text)
        {
            if (letter == '"' || letter == '\\') line.Append('\\').Append(letter);
            else if (letter == '\n') line.Append("\\n");
            else if (letter == '\r') line.Append("\\r");
            else if (letter == '\t') line.Append("\\t");
            else if (letter < ' ') line.Append("\\u").Append(((int)letter).ToString("x4", CultureInfo.InvariantCulture));
            else line.Append(letter);
        }
        line.Append('"');
    }
}
