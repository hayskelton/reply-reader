using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

// Both processes load the newly built reader. Their common test exe gives them their
// own credential-free pipe identity, independent of every installed resident.
internal static class CloudNativeControls
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly BlockingCollection<string> Events = new BlockingCollection<string>();
    private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    private static void Expect(string expected, Process host)
    {
        string received;
        if (!Events.TryTake(out received, 5000))
            throw new InvalidOperationException("Timed out waiting for " + expected + ". Native host " +
                (host.HasExited ? "exited with " + host.ExitCode : "is still running") + ".");
        Check(expected == received, "Expected " + expected + ", received " + received);
    }

    private static void OnRead(object request)
    {
        Type type = request.GetType();
        Events.Add("read:" + type.GetField("Session", Instance).GetValue(request) + ":" +
            type.GetField("Source", Instance).GetValue(request));
    }

    private static Process Open(string reader)
    {
        // .NET Framework initializes redirected stdin with Console.InputEncoding and flushes
        // its preamble before the caller can access BaseStream. Chrome sends raw binary frames.
        var original = Console.InputEncoding;
        bool hasPreamble = original.GetPreamble().Length != 0;
        try
        {
            if (hasPreamble) Console.InputEncoding = new System.Text.UTF8Encoding(false);
            return Process.Start(new ProcessStartInfo(Process.GetCurrentProcess().MainModule.FileName,
                "\"" + reader + "\" host") { UseShellExecute = false, RedirectStandardInput = true,
                RedirectStandardOutput = true, CreateNoWindow = true });
        }
        finally { if (hasPreamble) Console.InputEncoding = original; }
    }

    private static void Send(Process host, object frame)
    {
        byte[] bytes = System.Text.Encoding.UTF8.GetBytes(Json.Serialize(frame));
        var input = host.StandardInput.BaseStream;
        input.Write(BitConverter.GetBytes(bytes.Length), 0, 4);
        input.Write(bytes, 0, bytes.Length);
        input.Flush();
    }

    private static Dictionary<string, object> Receive(Process host)
    {
        var task = Task.Run(() => {
            var reader = new BinaryReader(host.StandardOutput.BaseStream);
            int size = reader.ReadInt32();
            Check(size > 0 && size < 65536, "Invalid response size");
            return Json.Deserialize<Dictionary<string, object>>(System.Text.Encoding.UTF8.GetString(reader.ReadBytes(size)));
        });
        Check(task.Wait(5000), "Timed out waiting for native response");
        return task.Result;
    }

    private static void Close(Process host)
    {
        if (host == null) return;
        using (host)
        {
            host.StandardInput.Close();
            if (!host.WaitForExit(3000)) { host.Kill(); host.WaitForExit(); }
        }
    }

    private static void CheckDesktopVisibility(Process host, string scope, string id, bool visible)
    {
        var frame = Receive(host);
        Check(frame.Count == 3 && (string)frame["type"] == "desktopPlayer" &&
            (string)frame[scope] == id && (bool)frame["visible"] == visible,
            "Incorrect native desktop visibility for " + scope);
    }

    private static int Main(string[] args)
    {
        if (args.Length == 0 || args[0] == "--quiet") return 2;
        Assembly reader = Assembly.LoadFrom(args[0]);
        if (args.Length == 2 && args[1] == "host")
            return (int)reader.EntryPoint.Invoke(null, new object[] { new[] { "chrome-extension://ajkdkageimbgbfbcfpjpajlebbejdcek/" } });
        try
        {
            var type = reader.GetType("ChromeNativeBridge", true);
            Action<string> cancel = session => Events.Add("cancel:" + session);
            Action<string, string, int> control = (session, action, rate) => Events.Add(session + ":" + action + ":" + rate);
            using (var bridge = (IDisposable)type.GetConstructors(Instance).Single().Invoke(
                new object[] { new Action<object>(OnRead), cancel, null, null, null, control, "verse" }))
            {
                // Establish that the test resident is listening before asking a native host to connect.
                string pipe = (string)type.GetField("PipeName", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
                using (var ready = new NamedPipeClientStream(".", pipe, PipeDirection.InOut)) ready.Connect(5000);
                Process first = null, second = null, presence = null;
                try
                {
                    var offer = new { type = "presence", target = "fixture-page", source = "docs" };
                    presence = Open(args[0]);
                    Send(presence, offer);
                    CheckDesktopVisibility(presence, "target", offer.target, false);
                    first = Open(args[0]);
                    Send(first, new { type = "read", session = "one", source = "docs", text = "First example." });
                    Expect("read:one:docs", first);
                    var setVisible = type.GetMethod("SetDesktopPlayerVisible", Instance);
                    setVisible.Invoke(bridge, new object[] { true });
                    CheckDesktopVisibility(presence, "target", offer.target, true);
                    CheckDesktopVisibility(first, "session", "one", true);
                    Send(presence, offer);
                    CheckDesktopVisibility(presence, "target", offer.target, true);
                    Close(presence);
                    presence = null;
                    second = Open(args[0]);
                    Send(second, new { type = "read", session = "two", source = "gmail", text = "Second example." });
                    Expect("read:two:gmail", second);
                    Send(first, new { type = "control", session = "two", action = "pause" });
                    Send(first, new { type = "control", session = "one", action = "setSpeed", speed = 4 });
                    Send(first, new { type = "control", session = "one", action = "setSpeed", speed = "2.5" });
                    foreach (string action in new[] { "pause", "resume", "skipBack", "skipForward" })
                    {
                        Send(first, new { type = "control", session = "one", action });
                        Expect("one:" + action + ":-1", first);
                    }
                    Send(second, new { type = "control", session = "two", action = "setSpeed", speed = 2.5 });
                    Expect("two:setSpeed:12", second);
                    type.GetMethod("Status", Instance).Invoke(bridge, new object[] { "two", "paused", null, 2.5, 17, true });
                    var status = Receive(second);
                    Check((string)status["type"] == "status" && (string)status["session"] == "two" &&
                        (string)status["state"] == "paused" && (string)status["voice"] == "verse" &&
                        Convert.ToDouble(status["speed"]) == 2.5 && (int)status["remainingSeconds"] == 17 &&
                        (bool)status["remainingEstimated"] && (bool)status["desktopPlayerVisible"], "Playback status did not round-trip");
                    setVisible.Invoke(bridge, new object[] { false });
                    CheckDesktopVisibility(first, "session", "one", false);
                    CheckDesktopVisibility(second, "session", "two", false);
                    type.GetMethod("Finish", Instance).Invoke(bridge, new object[] { "two", true });
                    var clear = Receive(second);
                    Check((string)clear["type"] == "clear" && (string)clear["session"] == "two" && (bool)clear["completed"],
                        "Missing completion flag");
                    type.GetMethod("Status", Instance).Invoke(bridge, new object[] { "one", "error", "Test error", null, null, false });
                    type.GetMethod("Finish", Instance).Invoke(bridge, new object[] { "one", Type.Missing });
                    Check((string)Receive(first)["state"] == "error", "Missing terminal error");
                    clear = Receive(first);
                    Check((string)clear["type"] == "clear" && !(bool)clear["completed"], "Error offered Replay");
                    Check(first.WaitForExit(5000) && second.WaitForExit(5000) && first.ExitCode == 0 && second.ExitCode == 0,
                        "Native hosts failed to exit cleanly");
                    foreach (object frame in new object[] {
                        new { type = "presence", target = "unknown-page", source = "unknown" },
                        new { type = "read", session = "unknown-session", source = "unknown", text = "Example." } })
                    {
                        using (var host = Open(args[0]))
                        {
                            Send(host, frame);
                            Check(host.WaitForExit(5000) && host.ExitCode == 2, "An unsupported source was accepted.");
                        }
                    }
                    presence = Open(args[0]);
                    Send(presence, new { type = "presence", target = "article-page", source = "article" });
                    CheckDesktopVisibility(presence, "target", "article-page", false);
                    foreach (string ending in new[] { "stop", "disconnect", "cancel" })
                    {
                        using (var host = Open(args[0]))
                        {
                            string source = ending == "stop" ? "article" : "web";
                            Send(host, new { type = "read", session = ending, source, text = "Synthetic example." });
                            Expect("read:" + ending + ":" + source, host);
                            if (ending == "stop")
                            {
                                type.GetMethod("Finish", Instance).Invoke(bridge, new object[] { ending, Type.Missing });
                                clear = Receive(host);
                                Check((string)clear["type"] == "clear" && !(bool)clear["completed"], "Stop offered Replay");
                            }
                            else
                            {
                                if (ending == "cancel") Send(host, new { type = "cancel", session = ending });
                                else host.StandardInput.Close();
                                Expect("cancel:" + ending, host);
                            }
                            Check(host.WaitForExit(5000) && host.ExitCode == 0, "Interrupted host did not exit cleanly");
                        }
                    }
                }
                finally { Close(first); Close(second); Close(presence); }
            }
            Console.WriteLine("PASS: Native hosts accepted article presence and reads, rejected unknown sources, routed selections, Google Docs and Gmail, and preserved transport controls and desktop visibility.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }
}
