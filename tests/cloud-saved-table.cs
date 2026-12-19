using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Automation;

// A fake bundled Codex app-server and a synthetic Codex accessibility window. Both belong
// to this disposable test process tree. The installed reader source is compiled unchanged.
internal static class SavedTableCheck
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;
    private const BindingFlags Static = BindingFlags.Static | BindingFlags.NonPublic;
    private const string Table = "| | **Amount** | Q2 |\n| :--- | ---: | :---: |\n" +
        "| [Service credit](https://example.invalid/credit) | -$1,234.50 | 12.5% |\n| \u0060Reserve\u0060 | | $0.00 |";
    private const string Before = "Review the Dec. 2 figures.";
    private const string After = "The Jan. 3 follow-up stays on schedule.";
    private const string SelectionReport =
        "I tested your selection on the [Sample Project page](https://reader.example.test/how-it-works). " +
        "RR captured “How it works,” the introduction, and all four steps, stopping before “Challenge plans.” " +
        "In a separate **2.5×** test, all 40 words highlighted on time. " +
        "[Windows and Chrome test results](https://ci.example.test/runs/42).";
    private const string ExpectedSelectionReport =
        "I tested your selection on the Sample Project page. " +
        "RR captured “How it works,” the introduction, and all four steps, stopping before “Challenge plans.” " +
        "In a separate 2.5× test, all 40 words highlighted on time.";
    private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int w, int h, uint flags);

    private static string Reply(string id)
    {
        if (id == "table-only") return Table;
        if (id == "draft")
            return "Voice: Friendly\nFrom: Sam (sam@example.org)\nTo: Alex, Blair\nAttachments: None\n\n" +
                Before + "\n\n" + After;
        if (id == "selection-report")
            return SelectionReport + "\n\n<oai-mem-citation>Internal metadata must stay silent.</oai-mem-citation>";
        if (id != "surrounding") throw new ArgumentException("Unknown synthetic thread.");
        return Before + "\n\n" + Table + "\n\n" + After +
            "\n<oai-mem-citation>Internal metadata must stay silent.</oai-mem-citation>";
    }

    private static object History(string id)
    {
        return new { data = new object[] {
            new { status = "inProgress", items = new object[] { new { type = "agentMessage", phase = "commentary", text = "Partial reply." } } },
            new { status = "completed", items = new object[] {
                new { type = "userMessage", text = "User message must stay silent." },
                new { type = "agentMessage", phase = "final_answer", text = Reply(id) },
                new { type = "agentMessage", phase = "commentary", text = "Progress update must stay silent." } } },
            new { status = "completed", items = new object[] { new { type = "agentMessage", phase = "final_answer", text = "Older reply." } } }
        }, nextCursor = (string)null };
    }

    private static int Serve()
    {
        // GetServer launches the app-server with redirected handles and no console. Work
        // directly with those handles; changing the Windows console code page can fail.
        using (var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false)))
        using (var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true })
            return Serve(input, output);
    }

    private static int Serve(TextReader input, TextWriter output)
    {
        string trace = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "rpc-fixture.txt");
        string line;
        bool initialized = false;
        while ((line = input.ReadLine()) != null)
        {
            var rpc = Json.Deserialize<Dictionary<string, object>>(line);
            string method = (string)rpc["method"];
            File.AppendAllText(trace, "received " + method + Environment.NewLine);
            if (method == "initialized") { initialized = true; continue; }
            int requestId = Convert.ToInt32(rpc["id"]);
            var args = (Dictionary<string, object>)rpc["params"];
            object result;
            if (method == "initialize") result = new { userAgent = "synthetic-codex" };
            else if (!initialized) throw new InvalidOperationException("Missing initialization.");
            else if (method == "thread/list")
            {
                string title = (string)args["searchTerm"];
                result = new { data = new[] { new { id = title, name = title } }, nextCursor = (string)null };
            }
            else if (method == "thread/turns/list")
            {
                if ((string)args["itemsView"] != "summary")
                    throw new InvalidOperationException("Full tool history can exceed the reader's JSON limit.");
                // Exercise paging past unfinished work. The separate highlight lookup
                // does not pass a cursor and should not establish a recent match.
                object cursor;
                if (!args.TryGetValue("cursor", out cursor)) result = new { data = new object[0] };
                else if (cursor == null) result = new {
                    data = new[] { new { status = "inProgress", items = new object[0] } }, nextCursor = "older"
                };
                else if (Equals(cursor, "older")) result = History((string)args["threadId"]);
                else throw new InvalidOperationException("Unexpected history cursor.");
            }
            else throw new InvalidOperationException("Unexpected RPC: " + method);
            output.WriteLine(Json.Serialize(new { id = requestId, result }));
            File.AppendAllText(trace, "replied " + requestId + " to " + method + Environment.NewLine);
        }
        return 0;
    }

    private static ClaudeFixtureNode Window(string title)
    {
        // The displayed text deliberately differs from the saved text, so a screen lookup
        // cannot pass this test. The toolbar and assistant marker establish the open chat.
        var doc = new ClaudeFixtureNode(ControlType.Document, title).Add(
            new ClaudeFixtureNode(ControlType.ToolBar).Add(new ClaudeFixtureNode(ControlType.Button, title)),
            new ClaudeFixtureNode(ControlType.Text, "ChatGPT said:") { Content = "ChatGPT said:" },
            new ClaudeFixtureNode(ControlType.Text, "Rendered preview") { Content = "A different visible preview." },
            new ClaudeFixtureNode(ControlType.Button, "Copy") { Content = "Copy" });
        var root = new ClaudeFixtureNode(ControlType.Pane).Add(doc);
        root.IndexText();
        return root;
    }

    private static object Lookup(Assembly reader, string id, bool hosted)
    {
        Type application = reader.GetType("ReplyReader", true);
        var lookup = application.GetMethod("FindReply", Instance);
        if (lookup == null || lookup.GetParameters().Length != 5)
            throw new Exception("Update the saved-table fixture for the current reply lookup.");
        if (!hosted)
        {
            // The portable check covers the same turn selector and narration shaper, without
            // claiming the window/stdio lookup that is exercised by the hosted branch below.
            var history = Json.Deserialize<Dictionary<string, object>>(Json.Serialize(History(id)));
            object[] args = { history, false };
            var answer = reader.GetType("ActiveReply").GetMethod("NewestAnswer", Static).Invoke(null, args);
            if (!Equals(answer, Reply(id)) || !Equals(args[1], true)) throw new Exception("Incorrect saved turn.");
            return application.GetMethod("NarrationResult", Static).Invoke(null, new[] { answer, answer, false, null });
        }
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
            Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted")
            throw new Exception("Real fixture focus requires the disposable hosted desktop.");
        using (var window = new ClaudeFixtureWindow(Window(id)))
        using (var active = (IDisposable)Activator.CreateInstance(reader.GetType("ActiveReply"), true))
        using (var timeout = new CancellationTokenSource(12000))
        {
            SetWindowPos(window.Handle, IntPtr.Zero, 25, 25, 340, 240, 0x0040);
            var elapsed = Stopwatch.StartNew();
            while (GetForegroundWindow() != window.Handle && elapsed.ElapsedMilliseconds < 3500)
            {
                SetForegroundWindow(window.Handle);
                Thread.Sleep(40);
            }
            if (GetForegroundWindow() != window.Handle) throw new Exception("Synthetic Codex window did not receive focus.");
            // FindReply needs only its ActiveReply collaborator. Avoid constructing the
            // resident, which would register global shortcuts and start the native bridge.
            var app = FormatterServices.GetUninitializedObject(application);
            application.GetField("activeReply", Instance).SetValue(app, active);
            var chat = reader.GetType("ChatTarget", true);
            var target = chat.GetMethod("Capture", Static).Invoke(null, new object[] {
                window.Handle, Enum.Parse(reader.GetType("ClaudePane"), "None") });
            if (target == null) throw new Exception("Could not identify the synthetic Codex target.");
            var document = chat.GetProperty("Document", Instance).GetValue(target, null);
            if (document == null) throw new Exception("Missing click-time document.");
            var result = lookup.Invoke(app, new object[] { window.Handle, timeout.Token, target, document, null });
            var type = result.GetType();
            if (!Equals(type.GetField("Source", Instance).GetValue(result), "saved-title") ||
                !Equals(type.GetField("EarlierReply", Instance).GetValue(result), true) ||
                !Equals(type.GetField("Selected", Instance).GetValue(result), false))
                throw new Exception("Read failed to use the uniquely matched saved Codex reply: " +
                    type.GetField("Failure", Instance).GetValue(result) + ", source=" + type.GetField("Source", Instance).GetValue(result));
            return result;
        }
    }

    private sealed class RecordSpeech : HttpMessageHandler
    {
        internal readonly List<string> Scripts = new List<string>();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var body = Json.Deserialize<Dictionary<string, object>>(await request.Content.ReadAsStringAsync());
            Scripts.Add((string)body["input"]);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[1024]) };
        }
    }

    private static void Check(Assembly reader, string id, bool hosted)
    {
        var result = Lookup(reader, id, hosted);
        if (id == "table-only")
        {
            if (result.GetType().GetField("Failure", Instance).GetValue(result).ToString() != "NoReadableText" ||
                result.GetType().GetField("Text", Instance).GetValue(result) != null)
                throw new Exception("A table-only answer must not produce speech or fall back to an older reply.");
            Console.WriteLine("PASS Saved table-only answer stayed silent.");
            return;
        }
        if (!Equals(result.GetType().GetField("Text", Instance).GetValue(result), Reply(id)))
            throw new Exception(id + ": the saved reply did not survive narration lookup.");
        var sections = (IList<string>)result.GetType().GetField("Sections", Instance).GetValue(result);
        var speech = reader.GetType("OpenAiSpeech", true);
        var wire = new RecordSpeech();
        using (var voice = (IDisposable)Activator.CreateInstance(speech, Instance, null,
            new object[] { new HttpClient(wire), (Func<string>)(() => "offline-fixture") }, null))
        {
            foreach (var section in sections)
                foreach (var chunk in (IEnumerable<string>)speech.GetMethod("Passages", Static).Invoke(null, new object[] { section }))
                    ((Task)speech.GetMethod("StreamAsync", Instance).Invoke(voice, new object[] {
                        chunk, (Action<byte[]>)(ignored => {}), CancellationToken.None, null, null, null })).GetAwaiter().GetResult();
        }
        var scripts = new List<string>();
        foreach (var script in wire.Scripts)
        {
            var payload = speech.GetMethod("RealtimeRequest", Static).Invoke(null, new object[] { script });
            var response = (IDictionary)Json.Deserialize<Dictionary<string, object>>(Json.Serialize(payload))["response"];
            var message = (IDictionary)((IList)response["input"])[0];
            var content = (IDictionary)((IList)message["content"])[0];
            if (!Equals(message["role"], "assistant") || !Equals(content["type"], "output_text")) throw new Exception("Unexpected realtime envelope.");
            scripts.Add((string)content["text"]);
        }
        string actual = Regex.Replace(string.Join(" ", scripts), @"\s+", " ").Trim();
        string expected = id == "selection-report" ? ExpectedSelectionReport : Before + " " + After;
        if (actual != expected) throw new Exception(id + ": expected [" + expected + "], got [" + actual + "].");
        Console.WriteLine("PASS " + (hosted ? "Codex app-server saved-title -> FindReply" : "Offline saved turn -> narration") +
            " -> speech payload (" + id + "): " + actual);
    }

    [MTAThread]
    private static int Main(string[] args)
    {
        try
        {
            if (args.Length > 0 && args[0] == "app-server") return Serve();
            if (args.Length == 1 && args[0] == "--offer-chat")
            {
                if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
                    Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted") return 2;
                using (var window = new ClaudeFixtureWindow(Window("surrounding")))
                {
                    SetWindowPos(window.Handle, IntPtr.Zero, 25, 25, 340, 240, 0x0040);
                    Console.WriteLine(window.Handle.ToInt64());
                    Console.Out.Flush();
                    Console.ReadLine(); // The desktop driver keeps this chat open until it has observed Ready.
                }
                return 0;
            }
            if (args.Length != 2 || (args[1] != "hosted" && args[1] != "offline")) return 2;
            var assembly = Assembly.LoadFrom(args[0]);
            Check(assembly, "table-only", args[1] == "hosted");
            Check(assembly, "surrounding", args[1] == "hosted");
            Check(assembly, "selection-report", args[1] == "hosted");
            Check(assembly, "draft", args[1] == "hosted");
            return 0;
        }
        catch (Exception error)
        {
            // Production drains app-server stderr. Preserve this synthetic child's own
            // transport diagnostics in its temp install so the test failure is actionable.
            var folder = AppDomain.CurrentDomain.BaseDirectory;
            if (args.Length > 0 && args[0] == "app-server")
                File.AppendAllText(Path.Combine(folder, "rpc-fixture.txt"), error.GetBaseException() + Environment.NewLine);
            else
            {
                string trace = Path.Combine(folder, "resources", "rpc-fixture.txt");
                if (File.Exists(trace)) Console.Error.WriteLine(File.ReadAllText(trace));
            }
            Console.Error.WriteLine(error.GetBaseException());
            return 1;
        }
    }
}
