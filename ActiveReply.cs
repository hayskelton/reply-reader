using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Automation;
using System.Windows.Automation.Text;

internal sealed class ChatTarget
{
    internal readonly IntPtr Window;
    internal readonly string Title;
    internal readonly bool IsClaudeCode;
    internal readonly ClaudePane Pane;
    internal readonly CodexChatPane CodexPane;
    internal AutomationElement Document { get; private set; }
    private readonly int[] documentId;
    private readonly string documentTitle;
    private readonly int[] runtimeId;

    internal ChatTarget(IntPtr window, string title, int[] runtimeId, bool isClaudeCode = false,
        ClaudePane pane = ClaudePane.None, CodexChatPane codexPane = null, int[] documentId = null,
        string documentTitle = null)
    {
        Window = window;
        Title = title;
        this.runtimeId = runtimeId;
        IsClaudeCode = isClaudeCode;
        Pane = pane;
        CodexPane = codexPane;
        this.documentId = documentId;
        this.documentTitle = documentTitle;
    }

    internal static ChatTarget Capture(IntPtr window, ClaudePane pane = ClaudePane.None)
    {
        if (Native.IsClaudeDesktopWindow(window)) return ClaudeCodeReply.CaptureTarget(window, pane);
        var document = ActiveReply.OpenDocument(window);
        if (document == null) return null;
        string title = document.Current.Name;
        if (string.IsNullOrWhiteSpace(title)) return null;
        var conversations = CodexChatPane.Conversations(document);
        AutomationElement identity;
        var scope = CodexChatPane.Resolve(document, conversations, AutomationElement.FocusedElement, out identity);
        var id = identity.GetRuntimeId();
        if (id == null || id.Length == 0 || document.Current.Name != title || !Native.CanReadWindow(window)) return null;
        return new ChatTarget(window, scope != null && scope.IsSide ? "Side chat · " + title : title, id, codexPane: scope,
            documentId: document.GetRuntimeId(), documentTitle: title) { Document = document };
    }

    internal static bool Same(ChatTarget first, ChatTarget second)
    {
        return first == second || first != null && second != null &&
            first.Window == second.Window && first.Title == second.Title && first.IsClaudeCode == second.IsClaudeCode &&
            first.Pane == second.Pane &&
            (first.documentId == second.documentId || first.documentId != null && second.documentId != null &&
                first.documentId.SequenceEqual(second.documentId)) &&
            first.runtimeId.SequenceEqual(second.runtimeId);
    }

    internal static bool CanOfferSwitch(ChatTarget playing, ChatTarget current, IntPtr foreground)
    {
        return current != null && playing != null && current.Window == foreground &&
            current.Pane != ClaudePane.Choose && !Same(playing, current);
    }

    // A shortcut addresses the foreground chat, while a tile click addresses its label.
    internal static bool CanRefreshShortcut(string trigger, ChatTarget shown, ChatTarget current, IntPtr foreground)
    {
        return trigger == "shortcut" && current != null && current.Window == foreground &&
            !current.IsClaudeCode && (current.CodexPane == null || !current.CodexPane.IsSide) &&
            (shown == null || (shown.Window == foreground && !shown.IsClaudeCode &&
                (shown.CodexPane == null || !shown.CodexPane.IsSide) && shown.Title != current.Title));
    }

    internal static bool MatchesDisplay(ChatTarget displayed, ChatTarget current, bool tileVisible)
    {
        if (!tileVisible || Same(displayed, current)) return true;
        // A click in the other pane can beat the tile's next readiness poll.
        return current != null && current.CodexPane != null && current.CodexPane.Feed != null &&
            displayed != null && (displayed.CodexPane != null && displayed.CodexPane.IsSide) != current.CodexPane.IsSide &&
            displayed.Window == current.Window && displayed.documentTitle == current.documentTitle &&
            displayed.documentId != null && current.documentId != null && displayed.documentId.SequenceEqual(current.documentId);
    }
}

// The main transcript and the active side tab share a document title and TextPattern.
internal sealed class CodexChatPane
{
    internal readonly AutomationElement Document, Panel, Feed;
    internal bool IsSide { get { return Panel != null; } }

    private CodexChatPane(AutomationElement document, AutomationElement panel, AutomationElement feed)
    {
        Document = document;
        Panel = panel;
        Feed = feed;
    }

    internal static AutomationElement[] Conversations(AutomationElement document)
    {
        return document.FindAll(TreeScope.Descendants, new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Group),
            new PropertyCondition(AutomationElement.NameProperty, "Conversation"),
            new PropertyCondition(AutomationElement.IsOffscreenProperty, false)))
            .Cast<AutomationElement>().ToArray();
    }

    private static bool PanelFor(AutomationElement element, AutomationElement document, out AutomationElement panel)
    {
        panel = null;
        // Fetch both properties in the parent navigation call. Never keep a
        // cached ancestor across captures, even in a chat with the same title.
        var properties = new CacheRequest();
        properties.Add(AutomationElement.ControlTypeProperty);
        properties.Add(AutomationElement.AutomationIdProperty);
        for (var node = element; node != null; node = TreeWalker.RawViewWalker.GetParent(node, properties))
        {
            if (node.Equals(document)) return true;
            var info = ReferenceEquals(node, element) ? node.Current : node.Cached;
            if (info.ControlType == ControlType.Document) return false;
            if (panel == null && (info.AutomationId ?? "").StartsWith("app-shell-tab-panel-", StringComparison.Ordinal))
                panel = node;
        }
        return false;
    }

    internal static CodexChatPane Resolve(AutomationElement document, AutomationElement[] feeds, AutomationElement focused,
        out AutomationElement identity)
    {
        AutomationElement focusPanel;
        bool inDocument = PanelFor(focused, document, out focusPanel);
        var possible = new List<AutomationElement>();
        identity = document;
        int mounted = 0;
        bool split = false;
        foreach (var feed in feeds)
        {
            AutomationElement panel;
            // PanelFor also rejects nested documents. Use this same walk for
            // identity instead of visiting every ancestor twice per feed.
            if (!PanelFor(feed, document, out panel)) continue;
            identity = ++mounted == 1 ? feed : document;
            split |= panel != null;
            if (Equals(panel, focusPanel) && (panel == null ||
                (feed.Current.ClassName ?? "").Split(' ').Contains("thread-scroll-container"))) possible.Add(feed);
        }
        if (!split && (!inDocument || focusPanel == null)) return null;
        // A click in an empty or unrelated panel must never route to the parent.
        var selected = inDocument && possible.Count == 1 ? possible[0] : null;
        identity = selected ?? focusPanel ?? document;
        return new CodexChatPane(document, focusPanel, selected);
    }

    internal bool Mounted()
    {
        AutomationElement panel;
        return Feed != null && !Feed.Current.IsOffscreen && PanelFor(Feed, Document, out panel) && Equals(panel, Panel);
    }
}

internal sealed class ActiveReply : IDisposable
{
    private static readonly Regex EditCard = new Regex(
        @"^(?:\S+ ){0,8}Edited [0-9]+ files? (?:\S+ ){0,8}View changes(?: |$)",
        RegexOptions.CultureInvariant);
    internal const char OptionalInlineSpace = '\uE000';
    internal static readonly Regex MarkdownLink = new Regex(
        @"(?:(?<![ \t])(?<before>[ \t]+))?\[([^\]\r\n]+)\]\((?<target><[^<>\r\n]+>|(?:\\[^\r\n]|[^()\\\r\n]|(?<open>\()|(?<-open>\)))+)(?(open)(?!))\)(?<after>[ \t]*)",
        RegexOptions.CultureInvariant);
    private static readonly Regex MarkdownBold = new Regex(
        @"(?:(?<![ \t])(?<before>[ \t]+))?(?<![\\*])\*\*(?=\S)(?<label>[^*\r\n]+?)(?<=\S)\*\*(?!\*)(?<after>[ \t]*)",
        RegexOptions.CultureInvariant);
    private static readonly Regex MarkdownInlineCode = new Regex(
        @"(?:(?<![ \t])(?<before>[ \t]+))?(?<![\\`])(?<ticks>`+)(?!`)(?<label>[^\r\n]+?)(?<!`)\k<ticks>(?!`)(?<after>[ \t]*)",
        RegexOptions.CultureInvariant);
    private static readonly Regex FileLinkLine = new Regex(
        @"^<?(?:[A-Z]:[\\/]|file:///)[^\r\n]*:(?<line>[0-9]+)>?$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private readonly object lifecycle = new object();
    private readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 };
    private Process server;
    private string serverPath;
    private bool disposed;
    private int nextId;

    // How the last reply was found: saved-exact, saved-recent, saved-similar, saved-title or screen.
    internal string Source { get; private set; }
    // The reply is the newest completed one, but a later turn is still running or was interrupted.
    internal bool NewerTurnUnfinished { get; private set; }

    internal string Read(IntPtr window, CancellationToken cancellation, out PageReply page, out ReadReason failure,
        out string narrationText, CodexChatPane scope = null, PageReply prepared = null, AutomationElement current = null)
    {
        page = null;
        narrationText = null;
        Source = null;
        NewerTurnUnfinished = false;
        if (scope != null && (scope.Feed == null || !scope.Mounted()))
        {
            failure = ReadReason.NoCompletedReply;
            return null;
        }
        failure = ReadReason.AppServerMissing;
        bool side = scope != null && scope.IsSide;
        string executable = side ? null : Native.FindBundledCodex(window);
        if (!side && executable == null) return null;
        failure = ReadReason.ChatTitleUnavailable;
        bool titleConfirmedByToolbar = false;
        var primary = side ? scope.Document : current ?? OpenDocument(window);
        string title = side ? scope.Document.Current.Name : ReadTitle(window, primary, out titleConfirmedByToolbar);
        if (title != null && !side)
        {
            string saved = ReadIndexed(window, executable, title, titleConfirmedByToolbar,
                cancellation, out page, out failure, scope, prepared, primary);
            if (saved != null) return saved;
        }
        else if (title == null)
        {
            var document = OpenDocument(window);
            if (document == null) return null;
            title = document.Current.Name;
        }

        // The open chat can expose a completed message even when its saved copy is
        // missing or renders differently. Read only the message proved by its own controls.
        cancellation.ThrowIfCancellationRequested();
        AutomationElement openDocument;
        string openText;
        var openBody = FindOpenReply(window, title, null, out openDocument, out openText, scope);
        if (openBody == null) return null;
        var openPattern = (TextPattern)openDocument.GetCurrentPattern(TextPattern.Pattern);
        string visible = SpokenText(ReadWithoutReplyButtons(openDocument, openPattern, openBody, -1, openText));
        narrationText = MaskNarrationControls(openDocument, openPattern, openBody, openText);
        cancellation.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(visible) || openDocument.Current.Name != title ||
            !Native.CanReadWindow(window) || openBody.GetText(-1) != openText) return null;
        failure = ReadReason.None;
        Source = side ? "codex-side-chat" : "screen";
        NewerTurnUnfinished = false;
        page = new PageReply(window, title, visible, openDocument, openBody, openText, codexScope: scope);
        return openText;
    }

    private string ReadIndexed(IntPtr window, string executable, string title, bool titleConfirmedByToolbar,
        CancellationToken cancellation, out PageReply page, out ReadReason failure, CodexChatPane scope, PageReply prepared,
        AutomationElement primary)
    {
        page = null;
        bool initialize;
        Process child = GetServer(executable, cancellation, out initialize);
        bool reusable = false;
        try
        {
            using (cancellation.Register(() => StopServer(child)))
            {
                cancellation.ThrowIfCancellationRequested();
                if (initialize)
                {
                    Call(child, "initialize", new { clientInfo = new { name = "codex-reply-reader", version = "1.0.0" } });
                    child.StandardInput.WriteLine("{\"method\":\"initialized\"}");
                    child.StandardInput.Flush();
                }

                var matches = Call(child, "thread/list", new {
                    searchTerm = title, useStateDbOnly = true, limit = 50,
                    modelProviders = new string[0], sourceKinds = new[] { "cli", "vscode", "appServer" }
                });
                string id = UniqueThread(matches, title);
                if (id == null)
                {
                    failure = ReadReason.ChatNotUnique;
                    reusable = true;
                    return null;
                }
                bool unfinished;
                string reply = LatestAnswer(child, id, cancellation, out unfinished);
                if (reply == null)
                {
                    failure = ReadReason.NoCompletedReply;
                    reusable = true;
                    return null;
                }

                if (scope == null && prepared != null && prepared.Reusable(window, title, reply))
                {
                    reusable = true;
                    failure = ReadReason.None;
                    Source = prepared.SimilarRendering ? "saved-similar" : "saved-exact";
                    NewerTurnUnfinished = unfinished;
                    page = prepared;
                    page.CodexThreadId = id;
                    return reply;
                }
                AutomationElement document = null;
                string rendered = null;
                TextPatternRange body = null;
                bool similar = false;
                bool searchedCurrent = false;
                // The saved answer is already authoritative. Check the latest
                // bounded turn before walking old answers, using the same marker
                // snapshot for both passes instead of reading the latest body twice.
                if (!unfinished && scope == null && Native.CanReadWindow(window))
                {
                    document = primary;
                    if (document != null && !document.Current.IsOffscreen && document.Current.Name == title)
                    {
                        searchedCurrent = true;
                        body = FindSavedForHighlight(document, reply,
                            () => !cancellation.IsCancellationRequested && Native.CanReadWindow(window),
                            out rendered, out similar);
                        if (body != null && document.Current.Name != title)
                        {
                            body = null;
                            rendered = null;
                        }
                    }
                }
                cancellation.ThrowIfCancellationRequested();
                if (body == null)
                {
                    similar = false;
                    if (!searchedCurrent)
                        body = FindOpenReply(window, title, reply, out document, out rendered, scope);
                    else
                    {
                        var fresh = OpenDocument(window);
                        // A remounted document may expose different ranges. Retry only on
                        // a new document with the same title, as in the unbounded lookup.
                        if (fresh != null && fresh.Current.Name == title && !fresh.Equals(document))
                            body = FindRenderedReply(fresh, null, reply,
                                () => !cancellation.IsCancellationRequested && Native.CanReadWindow(window),
                                out rendered, false);
                        document = fresh;
                    }
                }
                string source = body == null ? null : similar ? "saved-similar" : "saved-exact";
                if (source == null && Native.CanReadWindow(window))
                {
                    bool assistantReplyShown;
                    string visible = ReadOpenChat(window, title, out assistantReplyShown, scope);
                    if (visible != null && titleConfirmedByToolbar)
                    {
                        var recent = Call(child, "thread/turns/list", new {
                            threadId = id, limit = 12, sortDirection = "desc", itemsView = "summary"
                        });
                        if (ContainsRecentAnswers(visible, Answers(recent))) source = "saved-recent";
                    }
                    // The saved reply is the authority for what to read. A rendering difference, or a
                    // reply outside the mounted view, costs the page highlight and never the read.
                    if (source == null && visible != null)
                        source = SavedReplySource(Similarity(NormalizeReply(reply), visible),
                            titleConfirmedByToolbar, assistantReplyShown);
                }
                cancellation.ThrowIfCancellationRequested();
                reusable = true;
                if (source == null)
                {
                    failure = ReadReason.ReplyNotVerified;
                    return null;
                }
                failure = ReadReason.None;
                Source = source;
                NewerTurnUnfinished = unfinished;
                page = new PageReply(window, title, reply, document, body, rendered, codexScope: scope,
                    anchorsOnly: source == "saved-similar");
                page.CodexThreadId = id;
                return reply;
            }
        }
        finally
        {
            if (!reusable || cancellation.IsCancellationRequested)
            {
                lock (lifecycle)
                    if (server == child) CloseServer();
            }
        }
    }

    internal static string UniqueThread(Dictionary<string, object> result, string title)
    {
        // A partial search page cannot establish uniqueness.
        if (!string.IsNullOrEmpty(Value(result, "nextCursor") as string)) return null;
        string id = null;
        foreach (var thread in Rows(result, "data"))
        {
            if (!string.Equals(Value(thread, "name") as string, title, StringComparison.Ordinal)) continue;
            string match = Value(thread, "id") as string;
            if (id != null || string.IsNullOrEmpty(match)) return null;
            id = match;
        }
        return id;
    }

    private string LatestAnswer(Process child, string id, CancellationToken cancellation, out bool newerTurnUnfinished)
    {
        newerTurnUnfinished = false;
        string cursor = null;
        do
        {
            cancellation.ThrowIfCancellationRequested();
            // Summary retains the final message and turn status without tool output
            // and images, which can exceed the JSON limit even for a short reply.
            var history = Call(child, "thread/turns/list", new {
                threadId = id, cursor = cursor, limit = 4, sortDirection = "desc", itemsView = "summary"
            });
            string answer = NewestAnswer(history, ref newerTurnUnfinished);
            if (answer != null) return answer;
            cursor = Value(history, "nextCursor") as string;
        } while (!string.IsNullOrEmpty(cursor));
        return null;
    }

    // Turns arrive newest first. A turn that is still running or was interrupted has no
    // completed answer, so the caller can say the reply it found is not the newest activity.
    internal static string NewestAnswer(Dictionary<string, object> history, ref bool newerTurnUnfinished)
    {
        foreach (var turn in Rows(history, "data"))
        {
            if (!Equals(Value(turn, "status"), "completed"))
            {
                newerTurnUnfinished = true;
                continue;
            }
            string answer = FinalAnswer(turn);
            if (answer != null) return answer;
        }
        return null;
    }

    private static IEnumerable<string> Answers(Dictionary<string, object> history)
    {
        foreach (var turn in Rows(history, "data"))
        {
            if (!Equals(Value(turn, "status"), "completed")) continue;
            string answer = FinalAnswer(turn);
            if (answer != null) yield return answer;
        }
    }

    private static string FinalAnswer(Dictionary<string, object> turn)
    {
        var items = Rows(turn, "items");
        for (int index = items.Count - 1; index >= 0; index--)
        {
            var item = items[index];
            string phase = Value(item, "phase") as string;
            if (!Equals(Value(item, "type"), "agentMessage") ||
                (phase != null && phase != "final_answer")) continue;
            string reply = Value(item, "text") as string;
            if (!string.IsNullOrWhiteSpace(reply)) return reply;
        }
        return null;
    }

    private Process GetServer(string executable, CancellationToken cancellation, out bool initialize)
    {
        lock (lifecycle)
        {
            cancellation.ThrowIfCancellationRequested();
            if (disposed) throw new ObjectDisposedException("ActiveReply");
            initialize = server == null || server.HasExited || serverPath != executable;
            if (!initialize) return server;

            CloseServer();
            server = Process.Start(new ProcessStartInfo(executable, "app-server --listen stdio://") {
                CreateNoWindow = true, UseShellExecute = false,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            });
            serverPath = executable;
            // Drain diagnostics without collecting them or including chat content in logs.
            server.ErrorDataReceived += (sender, args) => { };
            server.BeginErrorReadLine();
            return server;
        }
    }

    private Dictionary<string, object> Call(Process child, string method, object parameters)
    {
        int id = ++nextId;
        // Serialize the request to ASCII escapes so stdin encoding cannot change a chat title.
        string message = json.Serialize(new { id = id, method = method, @params = parameters });
        child.StandardInput.WriteLine(Regex.Replace(message, @"[^\x00-\x7f]", m => "\\u" + ((int)m.Value[0]).ToString("x4")));
        child.StandardInput.Flush();
        string line;
        while ((line = child.StandardOutput.ReadLine()) != null)
        {
            var response = json.Deserialize<Dictionary<string, object>>(line);
            if (!Equals(Value(response, "id"), id)) continue;
            var result = Value(response, "result") as Dictionary<string, object>;
            if (result != null) return result;
            break;
        }
        throw new IOException("Codex could not return the requested chat history.");
    }

    private static object Value(Dictionary<string, object> row, string key)
    {
        object value;
        return row != null && row.TryGetValue(key, out value) ? value : null;
    }

    private static List<Dictionary<string, object>> Rows(Dictionary<string, object> row, string key)
    {
        var result = new List<Dictionary<string, object>>();
        var rows = Value(row, key) as System.Collections.IEnumerable;
        if (rows != null)
            foreach (object entry in rows)
            {
                var item = entry as Dictionary<string, object>;
                if (item != null) result.Add(item);
            }
        return result;
    }

    internal static AutomationElement OpenDocument(IntPtr window)
    {
        if (!Native.CanReadWindow(window)) return null;
        var root = AutomationElement.FromHandle(window);
        var documents = root.FindAll(TreeScope.Descendants, new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document),
            new PropertyCondition(AutomationElement.IsOffscreenProperty, false)));
        AutomationElement main = null;
        foreach (AutomationElement document in documents)
        {
            if (HasDocumentParent(document, root)) continue;
            if (main != null) return null;
            main = document;
        }
        return main;
    }

    internal static bool HasDocumentParent(AutomationElement document, AutomationElement root)
    {
        var walker = TreeWalker.RawViewWalker;
        for (var parent = walker.GetParent(document); parent != null && !parent.Equals(root); parent = walker.GetParent(parent))
            if (parent.Current.ControlType == ControlType.Document) return true;
        return false;
    }

    private static string ReadTitle(IntPtr window, AutomationElement document, out bool confirmedByToolbar)
    {
        confirmedByToolbar = false;
        if (document == null || document.Current.IsOffscreen || !Native.CanReadWindow(window)) return null;
        string title = document.Current.Name;
        if (string.IsNullOrWhiteSpace(title)) return null;
        var labels = document.FindAll(TreeScope.Descendants, new AndCondition(
            new OrCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text),
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button)),
            new PropertyCondition(AutomationElement.NameProperty, title),
            new PropertyCondition(AutomationElement.IsOffscreenProperty, false)));
        int count = 0;
        foreach (AutomationElement label in labels)
        {
            var parent = TreeWalker.RawViewWalker.GetParent(label);
            if (parent == null) continue;
            // The title is now a direct toolbar button; older builds used a nested text label.
            var toolbar = label.Current.ControlType == ControlType.Button
                ? parent
                : TreeWalker.RawViewWalker.GetParent(parent);
            if (toolbar != null && toolbar.Current.ControlType == ControlType.ToolBar) count++;
        }
        if (count > 1 || document.Current.Name != title || !Native.CanReadWindow(window)) return null;
        // Some layouts omit the toolbar; use the document name to search, not to verify the reply.
        confirmedByToolbar = count == 1;
        return title;
    }

    internal static TextPatternRange FindOpenReply(IntPtr window, string title, string reply,
        out AutomationElement document, out string rendered, CodexChatPane scope = null, bool anchorsOnly = false)
    {
        rendered = null;
        document = OpenDocument(window);
        if (document == null || document.Current.Name != title) return null;
        if (scope != null && (!scope.Document.Equals(document) || !scope.Mounted())) return null;
        return FindRenderedReply(document, scope, reply, () => Native.CanReadWindow(window), out rendered, anchorsOnly);
    }

    internal static TextPatternRange FindRenderedReply(AutomationElement document, CodexChatPane scope,
        string reply, Func<bool> current, out string rendered, bool anchorsOnly)
    {
        bool ignored;
        return FindRenderedCore(document, scope, reply, current, out rendered, anchorsOnly, out ignored);
    }

    internal static TextPatternRange FindLatestForHighlight(AutomationElement document, string reply,
        Func<bool> current, out string rendered, out bool similar)
    {
        return FindRenderedCore(document, null, reply, current, out rendered, true, out similar);
    }

    internal static TextPatternRange FindSavedForHighlight(AutomationElement document, string reply,
        Func<bool> current, out string rendered, out bool similar)
    {
        return FindRenderedCore(document, null, reply, current, out rendered, true, out similar, fallbackExact: true);
    }

    private static TextPatternRange FindRenderedCore(AutomationElement document, CodexChatPane scope,
        string reply, Func<bool> current, out string rendered, bool anchorsOnly, out bool similar,
        bool fallbackExact = false)
    {
        similar = false;
        rendered = null;
        string title = document.Current.Name;
        object pattern;
        if (!document.TryGetCurrentPattern(TextPattern.Pattern, out pattern)) return null;
        var text = (TextPattern)pattern;
        var markerNames = new OrCondition(
            new PropertyCondition(AutomationElement.NameProperty, "ChatGPT said:"),
            new PropertyCondition(AutomationElement.NameProperty, "You said:"),
            new PropertyCondition(AutomationElement.NameProperty, "Copy"),
            new PropertyCondition(AutomationElement.NameProperty, "Read aloud"),
            new PropertyCondition(AutomationElement.NameProperty, "Stop reading aloud"));
        var cache = new CacheRequest();
        cache.Add(AutomationElement.NameProperty);
        cache.Add(AutomationElement.ControlTypeProperty);
        AutomationElementCollection markers;
        using (cache.Activate())
            markers = (scope == null ? document : scope.Feed).FindAll(TreeScope.Descendants, markerNames);
        AutomationElement author = null;
        AutomationElement copy = null;
        var candidates = new List<Tuple<AutomationElement, AutomationElement, AutomationElement>>();
        bool latestOnly = reply == null || anchorsOnly;
        bool requireVisibleFooter = reply == null && scope == null;
        foreach (AutomationElement marker in markers)
        {
            if ((reply == null || scope != null) && HasDocumentParent(marker, document)) continue;
            var info = marker.Cached;
            if (info.ControlType == ControlType.Text && (info.Name == "ChatGPT said:" || info.Name == "You said:"))
            {
                author = info.Name == "ChatGPT said:" ? marker : null;
                copy = null;
            }
            if (info.ControlType != ControlType.Button || author == null) continue;
            if (info.Name == "Copy") copy = marker;
            else if (copy != null && (info.Name == "Read aloud" || info.Name == "Stop reading aloud"))
            {
                candidates.Add(Tuple.Create(author, copy, marker));
                author = null;
                copy = null;
            }
        }

        // With no unique saved chat, use only the newest completed reply exposed in the open chat.
        // A later assistant block without controls may still be generating.
        if (author != null && (anchorsOnly || requireVisibleFooter) && !fallbackExact) return null;
        string expected = reply == null ? null : NormalizeReply(reply);
        int earliest = latestOnly && !fallbackExact ? candidates.Count - 1 : 0;
        for (int index = candidates.Count - 1; index >= earliest && index >= 0; index--)
        {
            if (!current()) return null;
            var candidate = candidates[index];
            bool latest = latestOnly && index == candidates.Count - 1 && (!fallbackExact || author == null);
            bool allowSimilar = anchorsOnly && latest;
            if (latest)
            {
                var action = candidate.Item3.Current;
                var walker = TreeWalker.RawViewWalker;
                var group = walker.GetParent(candidate.Item1);
                if (!action.IsEnabled || (requireVisibleFooter && action.IsOffscreen) || group == null ||
                    (anchorsOnly && HasDocumentParent(candidate.Item1, document)) ||
                    !group.Equals(walker.GetParent(candidate.Item2)) ||
                    !group.Equals(walker.GetParent(candidate.Item3)))
                {
                    if (!fallbackExact) return null;
                    allowSimilar = false;
                }
                if (requireVisibleFooter)
                {
                    var viewport = ConversationViewport.Find(document, candidate.Item3);
                    if (viewport != null && !viewport.IsNearBottom()) return null;
                }
            }
            var body = text.RangeFromChild(candidate.Item1);
            var end = text.RangeFromChild(candidate.Item2);
            if (body == null || end == null ||
                body.CompareEndpoints(TextPatternRangeEndpoint.End, end, TextPatternRangeEndpoint.Start) > 0) continue;
            body.MoveEndpointByRange(TextPatternRangeEndpoint.Start, body, TextPatternRangeEndpoint.End);
            body.MoveEndpointByRange(TextPatternRangeEndpoint.End, end, TextPatternRangeEndpoint.Start);
            string visible = ReadReplyBody(document, text, candidate.Item2, body);
            string normalizedVisible = expected == null ? null : NormalizeReply(visible);
            if (expected != null && !MatchesVisibleReply(expected, normalizedVisible))
            {
                string cleaned = ReadWithoutReplyButtons(document, text, body, -1, visible);
                string turn = ReferenceEquals(cleaned, visible) ? normalizedVisible : NormalizeReply(cleaned);
                if (!MatchesRenderedNormalized(reply, cleaned, expected, turn))
                {
                    if (!allowSimilar) continue;
                    // A whole-chat match alone cannot identify the rendered turn.
                    if (Similarity(expected, turn) < 0.8 || Similarity(turn, expected) < 0.8) continue;
                    similar = true;
                }
            }
            if (document.Current.Name != title || !current() || (scope != null && !scope.Mounted())) return null;
            rendered = visible;
            return body;
        }
        return null;
    }


    internal static bool MatchesVisibleReply(string expected, string rendered)
    {
        if (expected.Length == 0) return false;
        if (rendered == expected) return true;
        // Codex can put its file-edit card between the complete reply and the action buttons.
        // Accept that suffix only when the entire saved reply comes first, at a word boundary.
        return rendered.StartsWith(expected, StringComparison.Ordinal) && HasEditCardSuffix(rendered, expected.Length);
    }

    private static bool HasEditCardSuffix(string rendered, int offset)
    {
        return offset < rendered.Length && rendered[offset] == ' ' &&
            EditCard.IsMatch(rendered.Substring(offset + 1));
    }

    internal static bool MatchesRenderedReply(string reply, string renderedText)
    {
        return MatchesRenderedNormalized(reply, renderedText, NormalizeReply(reply), NormalizeReply(renderedText));
    }

    private static bool MatchesRenderedNormalized(string reply, string renderedText, string expected, string rendered)
    {
        if (MatchesVisibleReply(expected, rendered)) return true;

        string masked = MaskFileLinkLineLabels(reply, renderedText);
        if (!ReferenceEquals(masked, renderedText))
        {
            rendered = NormalizeReply(masked);
            if (MatchesVisibleReply(expected, rendered)) return true;
        }

        // Windows accessibility can drop an authored space beside an inline element.
        string expectedWithInlineSpaces = NormalizeText(
            SpokenText(reply.Replace(OptionalInlineSpace, ' '), markOptionalSpaces: true), preserveOptionalSpaces: true);
        if (expectedWithInlineSpaces.IndexOf(OptionalInlineSpace) < 0) return false;

        int offset = 0;
        foreach (char character in expectedWithInlineSpaces)
        {
            if (character == OptionalInlineSpace)
            {
                if (offset < rendered.Length && rendered[offset] == ' ') offset++;
            }
            else if (offset == rendered.Length || rendered[offset++] != character) return false;
        }
        return offset == rendered.Length || HasEditCardSuffix(rendered, offset);
    }

    internal static string MaskFileLinkLineLabels(string reply, string rendered, string projected = null)
    {
        string result = projected ?? rendered;
        if (reply == null || rendered.IndexOf('\uFFFC') < 0 || rendered.IndexOf(" (line ", StringComparison.Ordinal) < 0)
            return result;

        // Windows includes the file chip's line number after its label. Match the
        // exact destination line and chip marker, and keep the original range offsets.
        char[] masked = null;
        foreach (Match link in MarkdownLink.Matches(reply))
        {
            var destination = FileLinkLine.Match(link.Groups["target"].Value);
            if (!destination.Success) continue;
            string badge = " (line " + destination.Groups["line"].Value + ")";
            string chip = @"(\uFFFC\s*" + Regex.Escape(link.Groups[1].Value) + ")" + Regex.Escape(badge);
            foreach (Match match in Regex.Matches(rendered, chip))
            {
                if (masked == null) masked = result.ToCharArray();
                MaskSpan(masked, match.Index + match.Groups[1].Length, badge.Length);
            }
        }
        return masked == null ? result : new string(masked);
    }

    private static string ReadReplyBody(AutomationElement document, TextPattern text,
        AutomationElement copy, TextPatternRange body)
    {
        string visible = body.GetText(-1);
        // Several UI cards can follow one answer. Each successful trim shortens the range.
        while (TrimTrailingResourceCards(document, text, copy, body) ||
            (visible.Contains("View changed files") && TrimTrailingEditCard(document, text, body)) ||
            (visible.TrimEnd().EndsWith("\nChoose where to open", StringComparison.Ordinal) &&
                TrimTrailingLinkPreview(document, text, body)))
            visible = body.GetText(-1);
        return visible;
    }

    private static bool TrimTrailingResourceCards(AutomationElement document, TextPattern text,
        AutomationElement copy, TextPatternRange body)
    {
        bool trimmed = false;
        var walker = TreeWalker.RawViewWalker;
        for (var card = walker.GetPreviousSibling(copy); card != null; card = walker.GetPreviousSibling(card))
        {
            var span = ElementRange(text, card);
            if (span == null) break;
            if (span.CompareEndpoints(TextPatternRangeEndpoint.Start, body, TextPatternRangeEndpoint.End) >= 0) continue;
            var info = card.Current;
            if (info.ControlType != ControlType.Button || !info.ClassName.Split(' ').Contains("peer/resource-card") ||
                HasDocumentParent(card, document) || !TrimTrailingRange(body, span)) break;
            trimmed = true;
        }
        return trimmed;
    }

    private static TextPatternRange ElementRange(TextPattern text, AutomationElement element)
    {
        try { return text.RangeFromChild(element); }
        catch (ArgumentException) { return null; }
    }

    private static bool TrimTrailingRange(TextPatternRange body, TextPatternRange card)
    {
        if (card.CompareEndpoints(TextPatternRangeEndpoint.Start, body, TextPatternRangeEndpoint.Start) <= 0 ||
            card.CompareEndpoints(TextPatternRangeEndpoint.Start, body, TextPatternRangeEndpoint.End) >= 0) return false;
        // Chromium can order a group's closing endpoint just past the next button's starting
        // endpoint even when both delimit exactly the same text. Check the actual overlap.
        if (card.CompareEndpoints(TextPatternRangeEndpoint.End, body, TextPatternRangeEndpoint.End) > 0)
        {
            var overlap = card.Clone();
            overlap.MoveEndpointByRange(TextPatternRangeEndpoint.End, body, TextPatternRangeEndpoint.End);
            if (overlap.GetText(-1).Replace("\uFFFC", "").TrimEnd() !=
                card.GetText(-1).Replace("\uFFFC", "").TrimEnd()) return false;
            card = overlap;
        }
        var tail = body.Clone();
        tail.MoveEndpointByRange(TextPatternRangeEndpoint.Start, card, TextPatternRangeEndpoint.End);
        if (!string.IsNullOrWhiteSpace(tail.GetText(-1).Replace("\uFFFC", ""))) return false;
        body.MoveEndpointByRange(TextPatternRangeEndpoint.End, card, TextPatternRangeEndpoint.Start);
        return true;
    }

    private static bool TrimTrailingEditCard(AutomationElement document, TextPattern text, TextPatternRange body)
    {
        // Codex includes its file-change controls in the range ending at the reply's Copy button.
        // Trim the actual card only when nothing but layout characters follows it inside this reply.
        var header = new AndCondition(new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
            new PropertyCondition(AutomationElement.NameProperty, "View changed files"));
        var footer = new AndCondition(new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
            new PropertyCondition(AutomationElement.NameProperty, "View changes"));
        foreach (AutomationElement button in document.FindAll(TreeScope.Descendants, header))
        {
            if (HasDocumentParent(button, document)) continue;
            var group = TreeWalker.RawViewWalker.GetParent(button);
            if (group == null || group.Current.ControlType != ControlType.Group ||
                group.FindFirst(TreeScope.Children, footer) == null) continue;
            var card = ElementRange(text, group);
            if (card == null) continue;
            string cardText = card.GetText(-1).Replace("\uFFFC", "").Trim();
            if (!cardText.StartsWith("View changed files", StringComparison.Ordinal) ||
                !cardText.EndsWith("View changes", StringComparison.Ordinal)) continue;
            if (TrimTrailingRange(body, card)) return true;
        }
        return false;
    }

    private static bool TrimTrailingLinkPreview(AutomationElement document, TextPattern text, TextPatternRange body)
    {
        // The link preview is mounted outside the conversation, but its range
        // can extend into the reply range immediately before the Copy action.
        var choose = new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
            new PropertyCondition(AutomationElement.NameProperty, "Choose where to open"));
        var open = new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
            new PropertyCondition(AutomationElement.NameProperty, "Open"));
        var walker = TreeWalker.RawViewWalker;
        foreach (AutomationElement action in document.FindAll(TreeScope.Descendants, choose))
        {
            var group = walker.GetParent(action);
            if (group == null || group.Current.ControlType != ControlType.Group ||
                group.FindFirst(TreeScope.Children, open) == null) continue;
            var header = walker.GetFirstChild(group);
            if (header == null || header.Current.ControlType != ControlType.Button ||
                !header.Current.Name.StartsWith("Open ", StringComparison.Ordinal)) continue;
            TextPatternRange preview;
            try { preview = text.RangeFromChild(group); }
            catch (ArgumentException) { continue; }
            if (preview == null ||
                preview.CompareEndpoints(TextPatternRangeEndpoint.Start, body, TextPatternRangeEndpoint.Start) <= 0 ||
                preview.CompareEndpoints(TextPatternRangeEndpoint.Start, body, TextPatternRangeEndpoint.End) >= 0 ||
                preview.CompareEndpoints(TextPatternRangeEndpoint.End, body, TextPatternRangeEndpoint.End) < 0) continue;
            body.MoveEndpointByRange(TextPatternRangeEndpoint.End, preview, TextPatternRangeEndpoint.Start);
            return true;
        }
        return false;
    }

    internal static string ReadWithoutReplyButtons(AutomationElement document, TextPattern text, TextPatternRange body,
        int limit, string visible = null)
    {
        // Chromium includes some reply toolbar labels in the document text range.
        if (visible == null) visible = body.GetText(limit);
        if (!visible.Contains("Copy table") && !visible.Contains("Expand table") && !visible.Contains("Copy code"))
            return visible;
        var controls = document.FindAll(TreeScope.Descendants, new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
            new OrCondition(new PropertyCondition(AutomationElement.NameProperty, "Copy table"),
                            new PropertyCondition(AutomationElement.NameProperty, "Expand table"),
                            new PropertyCondition(AutomationElement.NameProperty, "Copy code"))));
        if (controls.Count == 0) return visible;

        var removals = new SortedList<int, int>();
        foreach (AutomationElement control in controls)
        {
            string label = control.Current.Name;
            TextPatternRange button;
            try { button = text.RangeFromChild(control); }
            catch (ArgumentException) { continue; }
            if (button == null ||
                body.CompareEndpoints(TextPatternRangeEndpoint.Start, button, TextPatternRangeEndpoint.Start) > 0 ||
                body.CompareEndpoints(TextPatternRangeEndpoint.End, button, TextPatternRangeEndpoint.End) < 0 ||
                !string.Equals(button.GetText(32).Trim(), label, StringComparison.Ordinal)) continue;

            // The provider can expose the label as expanded text for one range position.
            // Use the validated prefix and literal label to locate it in the rendered text.
            var prefix = body.Clone();
            prefix.MoveEndpointByRange(TextPatternRangeEndpoint.End, button, TextPatternRangeEndpoint.Start);
            string preceding = prefix.GetText(visible.Length);
            int start = preceding.Length;
            if (visible.Length - start >= label.Length &&
                string.CompareOrdinal(visible, start, label, 0, label.Length) == 0 &&
                visible.StartsWith(preceding, StringComparison.Ordinal))
                removals[start] = label.Length;
        }

        if (removals.Count == 0) return visible;
        var cleaned = visible.ToCharArray();
        foreach (var removal in removals) MaskSpan(cleaned, removal.Key, removal.Value);
        return new string(cleaned);
    }

    internal static string MaskNarrationControls(AutomationElement document, TextPattern text,
        TextPatternRange body, string rendered, bool excludeEmbeddedDocuments = false, bool selected = false,
        string savedReply = null)
    {
        var links = selected ? null : new List<Tuple<int, int>>();
        bool table;
        string prose = ProjectNarrationControls(document, text, body, rendered, excludeEmbeddedDocuments, links, out table);
        prose = MaskFileLinkLineLabels(savedReply, rendered, prose);
        return selected ? prose : NarrationLinks.Mask(prose, links);
    }

    // The full Claude reply can span several sibling ranges. Collect the rendered
    // link ranges here so their role can be decided in the context of the full reply.
    internal static string ProjectNarrationControls(AutomationElement document, TextPattern text,
        TextPatternRange body, string rendered, bool excludeEmbeddedDocuments, List<Tuple<int, int>> links,
        out bool containsTable)
    {
        containsTable = false;
        var scope = body.GetEnclosingElement() ?? document;
        var walker = TreeWalker.RawViewWalker;
        for (var node = scope; node != null; node = walker.GetParent(node))
        {
            var type = node.Current.ControlType;
            if (node.Equals(document) && type == ControlType.Document) break;
            if (IsTable(type))
            {
                containsTable = true;
                return MaskSpan(rendered);
            }
            if (IsNarrationControl(type, node.Current.ClassName) || (excludeEmbeddedDocuments && type == ControlType.Document))
                return MaskSpan(rendered);
            if (links != null && type == ControlType.Hyperlink && !LinkInTable(node))
                links.Add(Tuple.Create(0, rendered.Length));
            if (type == ControlType.Document) break;
        }

        Condition query = new OrCondition(new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Hyperlink),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.MenuItem),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Table),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.DataGrid),
            new NotCondition(new PropertyCondition(AutomationElement.ClassNameProperty, "")),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ToolTip));
        if (excludeEmbeddedDocuments)
            query = new OrCondition(query, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document));
        char[] masked = null;
        // Offscreen rows are still rendered content. Only an explicit hidden text
        // attribute denotes an invisible span, regardless of the current viewport.
        object hidden;
        try { hidden = body.GetAttributeValue(TextPattern.IsHiddenAttribute); }
        catch (NotSupportedException) { hidden = AutomationElement.NotSupported; }
        if (Equals(hidden, true)) return MaskSpan(rendered);
        if (Equals(hidden, TextPattern.MixedAttributeValue))
        {
            var remainder = body.Clone();
            for (;;)
            {
                TextPatternRange part;
                try { part = remainder.FindAttribute(TextPattern.IsHiddenAttribute, true, false); }
                catch (NotSupportedException) { break; }
                if (part == null || part.CompareEndpoints(TextPatternRangeEndpoint.End, remainder,
                    TextPatternRangeEndpoint.Start) <= 0 || part.CompareEndpoints(TextPatternRangeEndpoint.Start,
                    remainder, TextPatternRangeEndpoint.Start) < 0 || part.CompareEndpoints(TextPatternRangeEndpoint.End,
                    remainder, TextPatternRangeEndpoint.End) > 0) break;
                int length;
                int start = VerifiedRangeStart(body, part, rendered, out length);
                if (start >= 0)
                {
                    if (masked == null) masked = rendered.ToCharArray();
                    MaskSpan(masked, start, length);
                }
                remainder.MoveEndpointByRange(TextPatternRangeEndpoint.Start, part, TextPatternRangeEndpoint.End);
                if (remainder.CompareEndpoints(TextPatternRangeEndpoint.Start, remainder, TextPatternRangeEndpoint.End) == 0) break;
            }
        }
        // Chromium exposes visually hidden accessibility labels with CSS classes,
        // sometimes alongside utility classes. Fetch these two properties in one
        // UIA call before looking up ranges for the few controls we actually mask.
        var properties = new CacheRequest();
        properties.Add(AutomationElement.ControlTypeProperty);
        properties.Add(AutomationElement.ClassNameProperty);
        AutomationElementCollection controls;
        using (properties.Activate()) controls = scope.FindAll(TreeScope.Descendants, query);
        foreach (AutomationElement control in controls)
        {
            var type = control.Cached.ControlType;
            bool embeddedDocument = excludeEmbeddedDocuments && type == ControlType.Document;
            bool hide = embeddedDocument || IsTable(type) || IsNarrationControl(type, control.Cached.ClassName);
            if (!hide && (links == null || type != ControlType.Hyperlink || LinkInTable(control))) continue;
            if (excludeEmbeddedDocuments && HasDocumentParent(control, scope)) continue;
            try
            {
                var span = text.RangeFromChild(control);
                if (span == null)
                {
                    if (embeddedDocument) return MaskSpan(rendered);
                    continue;
                }
                // Some providers return the entire parent for a table or link.
                // Only suppress the range if it belongs to the requested element.
                if (!hide || IsTable(type))
                {
                    var owner = span.GetEnclosingElement();
                    while (owner != null && !owner.Equals(control) && !owner.Equals(scope)) owner = walker.GetParent(owner);
                    if (owner == null || !owner.Equals(control)) continue;
                }
                if (type == ControlType.Button && control.Current.Name == "View changes")
                {
                    var parent = walker.GetParent(control);
                    for (int depth = 0; parent != null && depth < 3; depth++, parent = walker.GetParent(parent))
                    {
                        var card = text.RangeFromChild(parent);
                        if (card == null) continue;
                        string label = NormalizeReply(card.GetText(300));
                        if (!label.StartsWith("Edited ", StringComparison.Ordinal) || !EditCard.IsMatch(label)) continue;
                        span = card;
                        break;
                    }
                }
                if (span.CompareEndpoints(TextPatternRangeEndpoint.End, body, TextPatternRangeEndpoint.Start) <= 0 ||
                    span.CompareEndpoints(TextPatternRangeEndpoint.Start, body, TextPatternRangeEndpoint.End) >= 0) continue;
                if (span.CompareEndpoints(TextPatternRangeEndpoint.Start, body, TextPatternRangeEndpoint.Start) < 0)
                    span.MoveEndpointByRange(TextPatternRangeEndpoint.Start, body, TextPatternRangeEndpoint.Start);
                if (span.CompareEndpoints(TextPatternRangeEndpoint.End, body, TextPatternRangeEndpoint.End) > 0)
                    span.MoveEndpointByRange(TextPatternRangeEndpoint.End, body, TextPatternRangeEndpoint.End);

                int length;
                int start = VerifiedRangeStart(body, span, rendered, out length);
                if (start < 0)
                {
                    if (embeddedDocument) return MaskSpan(rendered);
                    continue;
                }
                if (hide)
                {
                    if (IsTable(type)) containsTable = true;
                    if (masked == null) masked = rendered.ToCharArray();
                    MaskSpan(masked, start, length);
                }
                else links.Add(Tuple.Create(start, length));
            }
            catch (ArgumentException)
            {
                if (embeddedDocument) return MaskSpan(rendered);
            }
        }
        string narration = masked == null ? rendered : new string(masked);
        // File chips and embedded controls can leave an object marker outside
        // their range. It has no spoken content and occupies one source position.
        return narration.Replace('\uFFFC', ' ');
    }

    private static int VerifiedRangeStart(TextPatternRange body, TextPatternRange span, string rendered, out int length)
    {
        var prefix = body.Clone();
        prefix.MoveEndpointByRange(TextPatternRangeEndpoint.End, span, TextPatternRangeEndpoint.Start);
        string preceding = prefix.GetText(rendered.Length);
        string extra = span.GetText(rendered.Length);
        length = extra.Length;
        int start = preceding.Length;
        if (extra.Length == 0 || rendered.Length - start < extra.Length ||
            !rendered.StartsWith(preceding, StringComparison.Ordinal) ||
            string.CompareOrdinal(rendered, start, extra, 0, extra.Length) != 0) return -1;
        return start;
    }

    private static readonly Regex NonvisualLabel = new Regex(@"(?:^|\s)(?:sr-only|visually-hidden|screen-reader-only)(?:\s|$)");

    private static bool IsTable(ControlType type)
    {
        return type == ControlType.Table || type == ControlType.DataGrid;
    }

    private static bool IsNarrationControl(ControlType type, string className)
    {
        return NonvisualLabel.IsMatch(className ?? "") || type == ControlType.Button ||
            type == ControlType.MenuItem || type == ControlType.ToolTip;
    }

    private static bool LinkInTable(AutomationElement node)
    {
        var walker = TreeWalker.RawViewWalker;
        for (var parent = walker.GetParent(node); parent != null; parent = walker.GetParent(parent))
        {
            var type = parent.Current.ControlType;
            if (IsTable(type)) return true;
            if (type == ControlType.Document) break;
        }
        return false;
    }

    private static string MaskSpan(string text)
    {
        var characters = text.ToCharArray();
        MaskSpan(characters, 0, characters.Length);
        return new string(characters);
    }

    private static void MaskSpan(char[] characters, int start, int length)
    {
        for (int index = start; index < start + length; index++)
            if (characters[index] != '\r' && characters[index] != '\n' && characters[index] != '\t')
                characters[index] = ' ';
    }

    internal static string NormalizeReply(string text)
    {
        return NormalizeText(SpokenText(text));
    }

    private static string NormalizeText(string text, bool preserveOptionalSpaces = false)
    {
        text = Regex.Replace(text, @"(?m)^\s*```[^\r\n]*", "");
        text = Regex.Replace(text, @"[−-](?=\d)", " minus ");
        text = Regex.Replace(text, @"\+(?=\d)", " plus ");
        if (!preserveOptionalSpaces)
            return Regex.Replace(text, @"[^\p{L}\p{M}\p{N}]+", " ").Trim();

        text = Regex.Replace(text, @"[^\p{L}\p{M}\p{N}\uE000]+", " ");
        // Punctuation can independently require a separator beside an optional space.
        return Regex.Replace(text, @"[ \uE000]*\uE000[ \uE000]*",
            match => match.Value.IndexOf(' ') >= 0 ? " " : OptionalInlineSpace.ToString()).Trim(' ', OptionalInlineSpace);
    }

    internal static string SpokenText(string text, bool markOptionalSpaces = false)
    {
        text = Regex.Replace(text, @"<oai-mem-citation>[\s\S]*?</oai-mem-citation>", "");
        if (!markOptionalSpaces)
            return MarkdownLink.Replace(text, "${before}$1${after}").Trim();
        string optionalSpace = OptionalInlineSpace.ToString();
        text = MarkdownLink.Replace(text, match =>
            (match.Groups["before"].Length > 0 ? optionalSpace : "") +
            match.Groups[1].Value +
            (match.Groups["after"].Length > 0 ? optionalSpace : ""));
        text = MarkdownBold.Replace(text, match =>
            (match.Groups["before"].Length > 0 ? optionalSpace : "**") +
            match.Groups["label"].Value +
            (match.Groups["after"].Length > 0 ? optionalSpace : "**"));
        if (text.IndexOf('`') < 0) return text;
        string[] lines = text.Split('\n');
        string fence = null;
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i].TrimStart(' ', '\t');
            if (fence != null)
            {
                string closing = line.TrimEnd();
                if (closing.Length >= fence.Length && closing.All(c => c == fence[0])) fence = null;
                continue;
            }
            if (line.StartsWith("```", StringComparison.Ordinal) || line.StartsWith("~~~", StringComparison.Ordinal))
            {
                fence = new string(line[0], line.TakeWhile(c => c == line[0]).Count());
                continue;
            }
            lines[i] = MarkdownInlineCode.Replace(lines[i], match =>
                (match.Groups["before"].Length > 0 ? optionalSpace : match.Groups["ticks"].Value) +
                match.Groups["label"].Value +
                (match.Groups["after"].Length > 0 ? optionalSpace : match.Groups["ticks"].Value));
        }
        return string.Join("\n", lines);
    }

    // Normalized text of the open chat, or null when the chat changed while it was being read.
    private static string ReadOpenChat(IntPtr window, string title, out bool assistantReplyShown, CodexChatPane scope)
    {
        assistantReplyShown = false;
        var document = OpenDocument(window);
        if (document == null || document.Current.Name != title) return null;
        object pattern;
        if (!document.TryGetCurrentPattern(TextPattern.Pattern, out pattern)) return null;
        var text = (TextPattern)pattern;
        if (scope != null && (!document.Equals(scope.Document) || !scope.Mounted())) return null;
        var range = scope == null ? text.DocumentRange : text.RangeFromChild(scope.Feed);
        if (range == null) return null;
        string visible = NormalizeReply(ReadWithoutReplyButtons(document, text, range, 250000));
        assistantReplyShown = (scope == null ? document : scope.Feed).FindFirst(TreeScope.Descendants, new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text),
            new PropertyCondition(AutomationElement.NameProperty, "ChatGPT said:"))) != null;
        return document.Current.Name == title && Native.CanReadWindow(window) ? visible : null;
    }

    // Share of the saved reply's three-word runs that the open chat shows. It tolerates the
    // small rendering differences (dropped spaces, control labels) that defeat an exact match.
    internal static double Similarity(string expected, string visible)
    {
        var separator = new[] { ' ' };
        string[] words = expected.Split(separator, StringSplitOptions.RemoveEmptyEntries);
        // A one or two word reply could appear anywhere, so it is never treated as shown.
        if (words.Length < 3 || visible.Length == 0) return 0;
        string[] page = visible.Split(separator, StringSplitOptions.RemoveEmptyEntries);
        var shown = new HashSet<string>(StringComparer.Ordinal);
        for (int index = 0; index + 2 < page.Length; index++)
            shown.Add(page[index] + " " + page[index + 1] + " " + page[index + 2]);
        int found = 0;
        for (int index = 0; index + 2 < words.Length; index++)
            if (shown.Contains(words[index] + " " + words[index + 1] + " " + words[index + 2])) found++;
        return found / (double)(words.Length - 2);
    }

    // Decides whether a saved reply the page could not confirm exactly is still read.
    internal static string SavedReplySource(double similarity, bool titleConfirmedByToolbar, bool assistantReplyShown)
    {
        if (similarity >= 0.8) return "saved-similar";
        // Not on screen: scrolled away or outside the mounted view. The toolbar names this one
        // saved chat, and a chat that shows no reply at all is never treated as it.
        return titleConfirmedByToolbar && assistantReplyShown ? "saved-title" : null;
    }

    internal static bool ContainsRecentAnswers(string visible, IEnumerable<string> recent)
    {
        // When the latest reply is outside the mounted view, two distinct substantial
        // replies in order can still verify the chat independently of its title.
        var newer = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (string reply in recent)
        {
            string expected = NormalizeReply(reply);
            if (expected.Length < 120 || newer.ContainsKey(expected)) continue;
            int position = visible.LastIndexOf(expected, StringComparison.Ordinal);
            if (position < 0) continue;
            foreach (var match in newer)
                if (position + expected.Length <= match.Value) return true;
            newer.Add(expected, position);
        }
        return false;
    }

    private static void StopServer(Process child)
    {
        try { if (!child.HasExited) child.Kill(); }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }

    private void CloseServer()
    {
        if (server == null) return;
        StopServer(server);
        server.Dispose();
        server = null;
    }

    public void Dispose()
    {
        lock (lifecycle)
        {
            disposed = true;
            CloseServer();
        }
    }
}
