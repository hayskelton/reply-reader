using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Microsoft.Win32.SafeHandles;

// Identity is scoped to one connected, focused Chrome passage. No page metadata or text is needed.
internal sealed class ChromeToolbarTarget
{
    internal readonly string Target, Source;
    internal ChromeToolbarTarget(string target, string source) { Target = target; Source = source; }
}

internal sealed class ChromeReadRequest
{
    internal readonly string Session, Text, Source;
    internal readonly int Offset;
    internal readonly string RequestId, TargetId;
    internal ChromeToolbarTarget ToolbarTarget { get; set; }
    internal ChromeReadRequest(string session, string text, string source, int offset,
        string requestId = null, string targetId = null)
    {
        Session = session;
        Text = text;
        Source = source;
        Offset = offset;
        RequestId = requestId;
        TargetId = targetId;
    }
}

// Chrome starts a stdio host per port. A presence port carries only a target token and source.
// Passage text and cues travel over a separate user-invoked reading port.
internal sealed class ChromeNativeBridge : IDisposable
{
    internal volatile string Voice;
    internal const string Origin = "chrome-extension://ajkdkageimbgbfbcfpjpajlebbejdcek/";
    private const int MaxText = 64000;
    private const int MaxFrame = 400000;
    private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
    private static readonly string Executable = Process.GetCurrentProcess().MainModule.FileName;
    private static readonly SecurityIdentifier User = WindowsIdentity.GetCurrent().User;
    private static readonly string PipeName = MakePipeName();
    private static readonly Regex SessionKey = new Regex(@"\A[a-zA-Z0-9_.:+\-]{1,96}\z");
    private readonly object gate = new object();
    private readonly Dictionary<string, Connection> sessions = new Dictionary<string, Connection>();
    private readonly HashSet<NamedPipeServerStream> pipes = new HashSet<NamedPipeServerStream>();
    private readonly Action<ChromeReadRequest> onRead;
    private readonly Action<string> onCancel;
    private readonly Action<string, int> onSeek;
    private readonly Action<string, string, int> onControl;
    private readonly Action onToolbarChanged;
    private readonly Action<string> onToolbarReadFailed;
    private readonly Stopwatch toolbarClock = Stopwatch.StartNew();
    private const long PresenceLifetime = 12000, RequestLifetime = 8000;
    private readonly List<Presence> presences = new List<Presence>();
    private string pendingRequest, pendingSession;
    private ChromeToolbarTarget pendingTarget;
    private long requestExpires;
    private bool closed, desktopPlayerVisible;

    internal ChromeNativeBridge(Action<ChromeReadRequest> onRead, Action<string> onCancel, Action<string, int> onSeek = null,
        Action onToolbarChanged = null, Action<string> onToolbarReadFailed = null,
        Action<string, string, int> onControl = null, string voice = OpenAiSpeech.DefaultVoice)
    {
        this.onRead = onRead;
        this.onCancel = onCancel;
        this.onSeek = onSeek;
        this.onControl = onControl;
        this.onToolbarChanged = onToolbarChanged;
        this.onToolbarReadFailed = onToolbarReadFailed;
        Voice = voice;
        Task.Run((Action)Listen);
    }

    internal static bool IsHostInvocation(string[] args)
    {
        return args.Length != 0 && (args[0] == "--chrome-native-host" ||
            args[0].StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase));
    }

    internal static int RunHost(string[] args)
    {
        int originIndex = args.Length > 0 && args[0] == "--chrome-native-host" ? 1 : 0;
        if (args.Length <= originIndex) return 2;
        string caller = args[originIndex];
        if (caller != Origin && caller != Origin.TrimEnd('/')) return 2;
        try
        {
            var input = Console.OpenStandardInput();
            var output = Console.OpenStandardOutput();
            var first = ReadMessage(input);
            bool ping = Field(first, "type") == "ping";
            var presence = ReadPresence(first);
            var request = Request(first);
            if (!ping && presence == null && request == null) return 2;
            using (var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut,
                PipeOptions.Asynchronous, TokenImpersonationLevel.Identification))
            {
                try { pipe.Connect(250); }
                catch (TimeoutException)
                {
                    // A toolbar reply belongs to an existing resident. Only an independent browser
                    // Read should start it if the user has since closed the Windows application.
                    if (presence != null || (request != null && request.RequestId != null)) return 0;
                    Process.Start(new ProcessStartInfo(Executable, "--quiet") {
                        WorkingDirectory = Path.GetDirectoryName(Executable), UseShellExecute = true,
                        WindowStyle = ProcessWindowStyle.Hidden
                    });
                    pipe.Connect(7000);
                }
                uint process;
                if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out process) || !SameExecutable(process)) return 2;
                if (presence != null)
                {
                    WriteMessage(pipe, new { type = "presence", target = presence.Target, source = presence.Source });
                    RelayPresence(pipe, input, output, presence);
                    return 0;
                }
                WriteMessage(pipe, first);
                if (ping)
                {
                    var answer = ReadMessage(pipe);
                    if (Field(answer, "type") != "pong") return 2;
                    WriteMessage(output, answer);
                    return 0;
                }
                string session = Field(first, "session");
                // Either endpoint closing ends the port. Do not wait on Chrome's stdin
                // after a normal final clear; Chrome may keep it open until the host exits.
                var incoming = Task.Run(() => {
                    for (;;)
                    {
                        var message = ReadMessage(input);
                        if (message == null) return;
                        if (Field(message, "session") != session) continue;
                        string type = Field(message, "type");
                        int rate;
                        if ((type == "seek" && Offset(message, request.Text.Length) >= 0) || ValidControl(message, out rate))
                            WriteMessage(pipe, message);
                        if (type == "cancel")
                        {
                            WriteMessage(pipe, message);
                            return;
                        }
                    }
                });
                var outgoing = Task.Run(() => {
                    for (;;)
                    {
                        var message = ReadMessage(pipe);
                        if (message == null || Field(message, "session") != session) return;
                        string type = Field(message, "type");
                        if (type != "cue" && type != "clear" && type != "status" &&
                            !(type == "desktopPlayer" && message.ContainsKey("visible") && message["visible"] is bool)) return;
                        WriteMessage(output, message);
                        if (type == "clear") return;
                    }
                });
                Task.WhenAny(incoming, outgoing).GetAwaiter().GetResult().GetAwaiter().GetResult();
            }
            return 0;
        }
        catch (Exception error) { if (!Expected(error)) throw; return 1; }
    }

    private static void RelayPresence(Stream pipe, Stream input, Stream output, ChromeToolbarTarget presence)
    {
        var incoming = Task.Run(() => {
            for (;;)
            {
                var message = ReadMessage(input);
                if (Field(message, "target") != presence.Target) return;
                var beat = ReadPresence(message);
                if (beat != null && beat.Source == presence.Source)
                    WriteMessage(pipe, new { type = "presence", target = presence.Target, source = presence.Source });
                else if (Field(message, "type") == "toolbarRejected" && ValidKey(Field(message, "requestId")))
                    WriteMessage(pipe, new { type = "toolbarRejected", target = presence.Target, requestId = Field(message, "requestId") });
                else return;
            }
        });
        var outgoing = Task.Run(() => {
            for (;;)
            {
                var message = ReadMessage(pipe);
                if (Field(message, "target") != presence.Target) return;
                if (Field(message, "type") == "desktopPlayer" && message.ContainsKey("visible") && message["visible"] is bool)
                {
                    WriteMessage(output, new { type = "desktopPlayer", target = presence.Target, visible = (bool)message["visible"] });
                    continue;
                }
                string requestId = Field(message, "requestId");
                if (Field(message, "type") != "toolbarRead" || !ValidKey(requestId)) return;
                WriteMessage(output, new { type = "toolbarRead", target = presence.Target, requestId });
            }
        });
        Task.WhenAny(incoming, outgoing).GetAwaiter().GetResult().GetAwaiter().GetResult();
    }

    private sealed class Presence
    {
        internal readonly Connection Port;
        internal ChromeToolbarTarget Target;
        internal long Seen;
        internal Presence(Connection port, ChromeToolbarTarget target, long seen)
        {
            Port = port; Target = target; Seen = seen;
        }
    }

    // Callers hold gate; two concurrently focused profiles are deliberately ambiguous.
    private Presence CurrentPresence()
    {
        Presence result = null;
        long now = toolbarClock.ElapsedMilliseconds;
        foreach (var candidate in presences)
        {
            if (now - candidate.Seen >= PresenceLifetime) continue;
            if (result != null) return null;
            result = candidate;
        }
        return result;
    }

    internal ChromeToolbarTarget ToolbarTarget
    {
        get { lock (gate) { var current = CurrentPresence(); return current == null ? null : current.Target; } }
    }

    // Called on the window thread. Pipe threads only read the published value.
    internal void SetDesktopPlayerVisible(bool visible)
    {
        lock (gate)
        {
            if (closed || desktopPlayerVisible == visible) return;
            desktopPlayerVisible = visible;
            foreach (var presence in presences) ReportDesktopPlayer(presence);
            foreach (var session in sessions)
                session.Value.Queue(new { type = "desktopPlayer", session = session.Key, visible }, playerMessage: true);
        }
    }

    private void ReportDesktopPlayer(Presence presence)
    {
        presence.Port.Queue(new { type = "desktopPlayer", target = presence.Target.Target, visible = desktopPlayerVisible },
            playerMessage: true);
    }

    internal string TryToolbarRead(ChromeToolbarTarget expected)
    {
        lock (gate)
        {
            var current = CurrentPresence();
            if (closed || current == null || current.Target != expected) return null;
            DropPending();
            pendingTarget = expected;
            pendingRequest = Guid.NewGuid().ToString("N");
            requestExpires = toolbarClock.ElapsedMilliseconds + RequestLifetime;
            current.Port.Queue(new { type = "toolbarRead", target = expected.Target, requestId = pendingRequest }, true);
            return pendingRequest;
        }
    }

    // For toolbar reads this final check consumes the single-use request on the playback UI thread.
    internal bool CanBegin(ChromeReadRequest request)
    {
        lock (gate)
        {
            if (request == null || closed || !sessions.ContainsKey(request.Session)) return false;
            if (request.RequestId == null) return true;
            if (pendingSession != request.Session) return false;
            if (!PendingMatches(request))
            {
                DropPending();
                return false;
            }
            pendingRequest = pendingSession = null;
            pendingTarget = null;
            return true;
        }
    }

    private bool PendingMatches(ChromeReadRequest request)
    {
        var current = CurrentPresence();
        return pendingTarget != null && current != null && current.Target == pendingTarget &&
            request.RequestId == pendingRequest && request.TargetId == pendingTarget.Target &&
            request.Source == pendingTarget.Source && toolbarClock.ElapsedMilliseconds < requestExpires;
    }

    internal void CancelToolbarRead(string requestId)
    {
        lock (gate) if (requestId != null && requestId == pendingRequest) DropPending();
    }

    private string DropPending()
    {
        string failed = pendingRequest;
        if (pendingSession != null) Finish(pendingSession);
        pendingRequest = pendingSession = null;
        pendingTarget = null;
        return failed;
    }

    internal bool IsActive(string session)
    {
        lock (gate) return session != null && sessions.ContainsKey(session);
    }

    internal void Status(string session, string state, string message = null, double? speed = null,
        int? remainingSeconds = null, bool remainingEstimated = false)
    {
        lock (gate)
        {
            Connection target;
            if (session == null || !sessions.TryGetValue(session, out target)) return;
            target.Queue(new { type = "status", session, state, message, speed, remainingSeconds, remainingEstimated,
                voice = Voice, desktopPlayerVisible }, controlMessage: state == "error", statusMessage: state != "error");
        }
    }

    internal void Cue(string session, int start, int end, int sentenceStart = -1, int sentenceEnd = -1)
    {
        lock (gate)
        {
            Connection target;
            if (session == null || !sessions.TryGetValue(session, out target)) return;
            target.Queue(new { type = "cue", session, start, end, sentenceStart, sentenceEnd });
        }
    }

    internal void Finish(string session, bool completed = false)
    {
        lock (gate)
        {
            Connection target;
            if (session == null || !sessions.TryGetValue(session, out target)) return;
            sessions.Remove(session);
            target.Queue(new { type = "clear", session, completed }, true);
        }
    }

    private static string MakePipeName()
    {
        using (var hash = SHA256.Create())
        {
            var location = hash.ComputeHash(Utf8.GetBytes(Executable.ToUpperInvariant()));
            return "ReplyReader.Chrome." + User.Value + "." + Process.GetCurrentProcess().SessionId +
                "." + BitConverter.ToString(location, 0, 12).Replace("-", "");
        }
    }

    private void Listen()
    {
        var access = new PipeSecurity();
        access.SetAccessRuleProtection(true, false);
        access.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        access.AddAccessRule(new PipeAccessRule(User, PipeAccessRights.FullControl, AccessControlType.Allow));
        for (;;)
        {
            NamedPipeServerStream pipe = null;
            try
            {
                lock (gate)
                {
                    if (closed) return;
                    pipe = new NamedPipeServerStream(PipeName, PipeDirection.InOut, 8,
                        PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 4096, 4096, access);
                    pipes.Add(pipe);
                }
                pipe.WaitForConnection();
                var connected = pipe;
                Task.Run(() => Serve(connected));
            }
            catch (Exception error)
            {
                if (!Expected(error)) throw;
                if (pipe != null) Release(pipe);
                lock (gate) if (closed) return;
                Thread.Sleep(100);
            }
        }
    }

    private void Serve(NamedPipeServerStream pipe)
    {
        ChromeReadRequest request = null;
        var connection = new Connection(pipe);
        try
        {
            uint process;
            if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out process) || !SameExecutable(process)) return;
            var message = ReadMessage(pipe);
            if (Field(message, "type") == "ping")
            {
                WriteMessage(pipe, new { type = "pong" });
                return;
            }
            var target = ReadPresence(message);
            if (target != null)
            {
                ServePresence(pipe, new Presence(connection, target, toolbarClock.ElapsedMilliseconds));
                return;
            }
            request = Request(message);
            if (request == null) return;
            lock (gate)
            {
                if (closed || sessions.ContainsKey(request.Session)) return;
                if (request.RequestId != null)
                {
                    if (pendingSession != null || !PendingMatches(request)) return;
                    request.ToolbarTarget = pendingTarget;
                    pendingSession = request.Session;
                }
                sessions.Add(request.Session, connection);
                onRead(request);
            }
            // Only this read can be moved or cancelled over this port.
            for (;;)
            {
                var control = ReadMessage(pipe);
                if (control == null) return;
                if (Field(control, "session") != request.Session) continue;
                string type = Field(control, "type");
                if (type == "cancel") return;
                int offset = type == "seek" ? Offset(control, request.Text.Length) : -1;
                int rate;
                bool command = ValidControl(control, out rate);
                if (offset < 0 && !command) continue;
                lock (gate)
                {
                    Connection current;
                    if (!sessions.TryGetValue(request.Session, out current) || current != connection) continue;
                    if (command && onControl != null) onControl(request.Session, Field(control, "action"), rate);
                    else if (offset >= 0 && onSeek != null) onSeek(request.Session, offset);
                }
            }
        }
        catch (Exception error) { if (!Expected(error)) throw; }
        finally
        {
            string failed = null;
            lock (gate)
            {
                Connection active;
                if (request != null && sessions.TryGetValue(request.Session, out active) && active == connection)
                {
                    sessions.Remove(request.Session);
                    if (pendingSession == request.Session) failed = DropPending();
                    if (!closed) onCancel(request.Session);
                }
            }
            if (failed != null && onToolbarReadFailed != null) onToolbarReadFailed(failed);
            Release(pipe);
        }
    }

    private void ServePresence(Stream pipe, Presence presence)
    {
        try
        {
            lock (gate)
            {
                if (closed) return;
                presences.Add(presence);
                ReportDesktopPlayer(presence);
            }
            PresenceChanged();
            for (;;)
            {
                var update = ReadMessage(pipe);
                if (Field(update, "target") != presence.Target.Target) return;
                if (Field(update, "type") == "toolbarRejected")
                {
                    string failed;
                    lock (gate)
                    {
                        if (pendingTarget != presence.Target || pendingRequest != Field(update, "requestId")) continue;
                        failed = DropPending();
                    }
                    if (onToolbarReadFailed != null) onToolbarReadFailed(failed);
                    continue;
                }
                var beat = ReadPresence(update);
                if (beat == null || beat.Source != presence.Target.Source) return;
                bool revived;
                lock (gate)
                {
                    long now = toolbarClock.ElapsedMilliseconds;
                    revived = now - presence.Seen >= PresenceLifetime;
                    if (revived) presence.Target = beat;
                    presence.Seen = now;
                    ReportDesktopPlayer(presence);
                }
                if (revived) PresenceChanged();
            }
        }
        finally
        {
            lock (gate) presences.Remove(presence);
            PresenceChanged();
        }
    }

    private void PresenceChanged()
    {
        string failed = null;
        lock (gate)
        {
            if (closed) return;
            var current = CurrentPresence();
            if (pendingTarget != null && (current == null || pendingTarget != current.Target))
                failed = DropPending();
        }
        if (failed != null && onToolbarReadFailed != null) onToolbarReadFailed(failed);
        if (onToolbarChanged != null) onToolbarChanged();
    }

    private void Release(NamedPipeServerStream pipe)
    {
        lock (gate) pipes.Remove(pipe);
        pipe.Dispose();
    }

    public void Dispose()
    {
        NamedPipeServerStream[] all;
        lock (gate)
        {
            if (closed) return;
            closed = true;
            presences.Clear();
            DropPending();
            sessions.Clear();
            all = new List<NamedPipeServerStream>(pipes).ToArray();
        }
        foreach (var pipe in all) pipe.Dispose();
    }

    // Coalesce unsent cues. A slow/disconnecting tab must never hold the UI thread
    // or leave a queue of obsolete word positions ahead of the current playhead.
    private sealed class Connection
    {
        private readonly NamedPipeServerStream pipe;
        private readonly object gate = new object();
        private readonly Queue<object> control = new Queue<object>();
        private object pending;
        private object status;
        private object player;
        private bool sending;
        internal Connection(NamedPipeServerStream pipe) { this.pipe = pipe; }
        internal void Queue(object message, bool controlMessage = false, bool statusMessage = false, bool playerMessage = false)
        {
            lock (gate)
            {
                if (controlMessage)
                {
                    pending = null;
                    status = null;
                    control.Enqueue(message);
                }
                else if (statusMessage) status = message;
                else if (playerMessage) player = message;
                else pending = message;
                if (sending) return;
                sending = true;
            }
            Task.Run((Action)Drain);
        }
        private void Drain()
        {
            try
            {
                for (;;)
                {
                    object next;
                    lock (gate)
                    {
                        if (control.Count != 0) next = control.Dequeue();
                        else if (status != null) { next = status; status = null; }
                        else if (player != null) { next = player; player = null; }
                        else { next = pending; pending = null; }
                        if (next == null) { sending = false; return; }
                    }
                    WriteMessage(pipe, next);
                }
            }
            catch (Exception error) { if (!Expected(error)) throw; pipe.Dispose(); }
        }
    }

    private static string Field(IDictionary<string, object> message, string name)
    {
        object value;
        return message != null && message.TryGetValue(name, out value) ? value as string : null;
    }

    private static ChromeReadRequest Request(IDictionary<string, object> message)
    {
        string session = Field(message, "session"), text = Field(message, "text"), source = Field(message, "source");
        if (Field(message, "type") != "read" || !ValidKey(session) ||
            string.IsNullOrWhiteSpace(text) || text.Length > MaxText || text.IndexOf('\0') >= 0 ||
            !ValidSource(source)) return null;
        int offset = message.ContainsKey("offset") ? Offset(message, text.Length) : 0;
        string requestId = Field(message, "requestId"), targetId = Field(message, "target");
        if ((message.ContainsKey("requestId") || message.ContainsKey("target")) &&
            (!ValidKey(requestId) || !ValidKey(targetId))) return null;
        return offset >= 0 ? new ChromeReadRequest(session, text, source, offset, requestId, targetId) : null;
    }

    private static bool ValidKey(string key) { return key != null && SessionKey.IsMatch(key); }
    private static bool ValidSource(string source)
    {
        return source == "gmail" || source == "jira" || source == "confluence" ||
            source == "docs" || source == "web" || source == "article";
    }

    internal static bool ValidControl(IDictionary<string, object> message, out int rate)
    {
        rate = -1;
        if (Field(message, "type") != "control" || !ValidKey(Field(message, "session"))) return false;
        string action = Field(message, "action");
        if (action != "setSpeed") return message.Count == 3 &&
            (action == "pause" || action == "resume" || action == "skipBack" || action == "skipForward");
        object value;
        if (message.Count != 4 || !message.TryGetValue("speed", out value) ||
            !(value is int || value is long || value is decimal || value is double)) return false;
        rate = ReaderPanel.RateForSpeed(Convert.ToDouble(value));
        return rate >= 0;
    }

    private static ChromeToolbarTarget ReadPresence(IDictionary<string, object> message)
    {
        string target = Field(message, "target"), source = Field(message, "source");
        return Field(message, "type") == "presence" && message.Count == 3 && ValidKey(target) && ValidSource(source)
            ? new ChromeToolbarTarget(target, source) : null;
    }

    private static int Offset(IDictionary<string, object> message, int length)
    {
        object value;
        if (!message.TryGetValue("offset", out value) || !(value is int)) return -1;
        int offset = (int)value;
        return offset >= 0 && offset < length ? offset : -1;
    }

    private static IDictionary<string, object> ReadMessage(Stream stream)
    {
        var header = new byte[4];
        int first = stream.Read(header, 0, 4);
        if (first == 0) return null;
        ReadRest(stream, header, first);
        int length = BitConverter.ToInt32(header, 0);
        if (length <= 0 || length > MaxFrame) throw new InvalidDataException();
        var data = new byte[length];
        ReadRest(stream, data, 0);
        var serializer = new JavaScriptSerializer { MaxJsonLength = MaxFrame, RecursionLimit = 5 };
        return serializer.DeserializeObject(Utf8.GetString(data)) as IDictionary<string, object>;
    }

    private static void ReadRest(Stream stream, byte[] bytes, int offset)
    {
        while (offset < bytes.Length)
        {
            int n = stream.Read(bytes, offset, bytes.Length - offset);
            if (n == 0) throw new EndOfStreamException();
            offset += n;
        }
    }

    private static void WriteMessage(Stream stream, object value)
    {
        byte[] data = Utf8.GetBytes(new JavaScriptSerializer().Serialize(value));
        if (data.Length > MaxFrame) throw new InvalidDataException();
        byte[] header = BitConverter.GetBytes(data.Length);
        stream.Write(header, 0, header.Length);
        stream.Write(data, 0, data.Length);
        stream.Flush();
    }

    private static bool SameExecutable(uint id)
    {
        using (var process = Process.GetProcessById(checked((int)id)))
            return string.Equals(process.MainModule.FileName, Executable, StringComparison.OrdinalIgnoreCase);
    }

    private static bool Expected(Exception error)
    {
        return error is IOException || error is InvalidDataException || error is ObjectDisposedException ||
            error is InvalidOperationException || error is ArgumentException || error is UnauthorizedAccessException ||
            error is TimeoutException || error is System.ComponentModel.Win32Exception;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint process);
    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint process);
}
