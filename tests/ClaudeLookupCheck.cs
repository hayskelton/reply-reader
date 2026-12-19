using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Windows.Automation;
using System.Windows.Automation.Text;

internal static class ClaudeLookupCheck
{
    private const BindingFlags Static = BindingFlags.Static | BindingFlags.NonPublic;
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;
    private const string OlderReply = "This answer belongs to the previous turn.";
    private const string SavedParagraph = "The afternoon breeze reached the harbor before sunset and the last ferry " +
        "carried our visitors to the island in time for dinner.";
    private const string InlineReply = "The forecast is ready for review.";
    private const string InlineDetail = "The cash schedule includes the open items.";
    private const string SeparateReply = "The pilot plan has three steps.";
    private const string ScrolledReply = "The latest reply is still available above its controls.";
    private const string StatusNotice = "Claude used a tool to prepare the answer.";
    private const string JiraProse = "The Jira issue is ready for review.";
    private const string WidgetText = "Synthetic widget details should stay out of narration.";
    private const string FirstCell = "Q1\t42";
    private const string LastCell = "Q2\t\U0001F4C8 63";
    private const string TradeIntro = "I tested your selection on the ";
    private const string TradeDetail = ". RR captured “How it works,” the introduction, and all four steps, stopping before “Challenge plans.” " +
        "In a separate 2.5× test, all 40 words highlighted on time.";

    [MTAThread]
    private static int Main(string[] args)
    {
        try
        {
            var reader = Assembly.LoadFrom(args[0]);
            var lookup = Require(reader.GetType("ClaudeCodeReply"), "Claude Code lookup type");
            var read = Require(lookup.GetMethod("ReadDocument", Static), "Claude Code lookup entry point");
            var cases = Fixtures();
            var root = Node(ControlType.Window).Add(cases.Values.ToArray());
            foreach (var document in cases.Values) document.IndexText();

            using (var host = new ClaudeFixtureWindow(root))
            {
                var window = AutomationElement.FromHandle(host.Handle);
                var documents = window.FindAll(TreeScope.Children,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document))
                    .Cast<AutomationElement>().ToDictionary(document => document.Current.Name);
                if (documents.Count != cases.Count)
                    throw new InvalidOperationException("The provider did not expose all fixture documents.");
                int failures = 0;
                failures += Check("Desktop selection stays inside the chosen text and rejects hidden, empty and password fields", () => {
                    var pick = reader.GetType("SelectedText").GetMethod("DesktopRange", Static);
                    Func<string,object> selected = name => pick.Invoke(null, new object[] { host.Handle, documents[name] });
                    var result = selected("Desktop selection");
                    if (result == null || (string)Field(result, "Text") != InlineReply ||
                        !(bool)Field(result, "Selected") || Field(result, "Page") == null ||
                        selected("Password selection") != null || selected("Hidden selection") != null ||
                        selected("Inline") != null) throw new Exception("Selection boundary failed");
                    CheckPreparedLine(Field(result, "Page"), new[] { InlineReply });
                });
                failures += Check("Codex reads the clicked pane, including its composer, without crossing between replies", () =>
                    CheckCodexSplit(reader, documents["Codex split"]));
                failures += Check("Codex recovers a highlight range for a rendered change without treating it as exact", () =>
                    CheckChangedReply(reader, documents["Codex rendered change"]));
                failures += Check("Completed inline reply", () =>
                    ExpectReply(Read(read, documents["Inline"], host.Handle), InlineReply, InlineDetail));
                failures += Check("Completed Claude Code Projects reply after a divider", () =>
                    ExpectReplyAndHighlights(Read(read, documents["Projects complete"], host.Handle), InlineReply, InlineDetail));
                failures += Check("Claude Code Projects reply kept above its offscreen Copy toolbar", () =>
                    ExpectReplyAndHighlights(Read(read, documents["Projects scrolled"], host.Handle), ScrolledReply));
                failures += Check("Claude Code Projects reply requires its own completed toolbar", () =>
                    ExpectRejected(Read(read, documents["Projects no own toolbar"], host.Handle)));
                failures += Check("A completed table-only Project reply prevents fallback to older prose", () => {
                    var silent = Read(read, documents["Projects table only"], host.Handle);
                    if (Field(silent, "Failure").ToString() != "NoReadableText" || Field(silent, "Text") != null)
                        throw new InvalidOperationException("A table-only message must stay silent.");
                });
                failures += Check("Claude Code Projects reads an earlier answer after a divider while Claude works", () =>
                    ExpectEarlierReply(Read(read, documents["Projects still working"], host.Handle), InlineReply));
                failures += Check("Claude Code Projects finds the earlier answer before a new user turn", () =>
                    ExpectEarlierReply(Read(read, documents["Projects new user turn"], host.Handle), InlineReply));
                failures += Check("Project and side-thread focus stay within their own panes", () =>
                    CheckPaneFocus(lookup, documents["Split Project"]));
                failures += Check("Split Project offers a choice and reads only the requested pane", () =>
                    CheckPaneReads(reader, lookup, documents["Split Project"], host.Handle));
                failures += Check("A closed side thread does not fall through to the project chat", () =>
                    ExpectRejected(ReadPane(reader, lookup, documents["Projects complete"], host.Handle, "SideThread")));
                failures += Check("Completed reply separated from its status row", () =>
                    ExpectReply(Read(read, documents["Separate"], host.Handle), SeparateReply));
                failures += Check("Scrolled reply with offscreen completion controls", () =>
                    ExpectReply(Read(read, documents["Scrolled"], host.Handle), ScrolledReply));
                failures += Check("Scrolled reply separated from its status row", () =>
                    ExpectReply(Read(read, documents["Scrolled separate"], host.Handle), SeparateReply));
                failures += Check("Scrolled reply without its completion footer", () =>
                    ExpectRejected(Read(read, documents["Missing footer"], host.Handle)));
                failures += Check("Offscreen footer without Read aloud", () =>
                    ExpectRejected(Read(read, documents["Incomplete footer"], host.Handle)));
                failures += Check("Detached status with no completed reply", () =>
                    ExpectRejected(Read(read, documents["Status only"], host.Handle)));
                failures += Check("New user message blocks an older answer", () =>
                    ExpectRejected(Read(read, documents["New user message"], host.Handle)));
                failures += Check("Claude is still responding", () =>
                    ExpectRejected(Read(read, documents["In progress"], host.Handle)));
                failures += Check("Embedded widget is excluded from speech and highlight indexing", () =>
                    ExpectReplyAndHighlights(Read(read, documents["Embedded widget"], host.Handle), JiraProse, InlineDetail));
                failures += Check("Inline links are read while trailing references are skipped", () =>
                    CheckLinkedReply(Read(read, documents["Linked prose"], host.Handle)));
                failures += Check("A selected link is read in Codex and Claude still reads its completed reply", () =>
                    CheckSelectedLink(reader, Read(read, documents["Selected link"], host.Handle), documents["Selected link"]));
                failures += Check("Codex file-chip citations and line badges preserve later offsets", () =>
                    CheckLinkedFile(reader, documents["Linked file"]));
                failures += Check("Table headers, links and offscreen cells stay silent between paragraphs", () =>
                    CheckSemanticTables(Read(read, documents["Semantic tables"], host.Handle)));
                failures += Check("Table ranges preserve neighboring prose, clipped selections and UTF-16 offsets", () =>
                    CheckTableRanges(reader, documents["Table boundaries"]));
                failures += Check("Embedded widget article cannot replace the Claude reply", () =>
                    ExpectReplyAndHighlights(Read(read, documents["Widget article"], host.Handle), JiraProse, InlineDetail));
                failures += Check("Embedded widget controls cannot verify a Claude reply", () =>
                    ExpectRejected(Read(read, documents["Widget actions"], host.Handle)));
                failures += Check("Code tab is no longer selected", () =>
                    ExpectRejected(Read(read, documents["Other tab"], host.Handle)));
                failures += Check("Ambiguous Code documents", () =>
                {
                    if (lookup.GetMethod("FindCodeDocument", Static).Invoke(null, new object[] { window }) != null)
                        throw new InvalidOperationException("A single Code document was chosen from multiple candidates.");
                });
                failures += Check("Conversation identity changes inside the same window", () =>
                    CheckTargetIdentity(reader, host.Handle, documents["Inline"], documents["Scrolled"]));
                failures += Check("Only a trailing Codex change card is excluded from the verified reply range", () =>
                    CheckEditCard(reader, documents["Codex changes"]));
                failures += Check("Only trailing Codex resource cards before Copy are excluded from the reply range", () =>
                    CheckResourceCards(reader, documents["Codex resources"]));
                failures += Check("An edit card after a link preview leaves only the original reply", () =>
                    CheckReplyBody(reader, documents["Codex stacked cards"]));
                return failures == 0 ? 0 : 1;
            }
        }
        catch (Exception problem)
        {
            Console.Error.WriteLine("Claude lookup fixture error: " + problem.GetBaseException().Message);
            return 2;
        }
    }

    private static Dictionary<string, ClaudeFixtureNode> Fixtures()
    {
        return new Dictionary<string, ClaudeFixtureNode>
        {
            { "Codex rendered change", Node(ControlType.Document, "Codex rendered change").Add(
                CodexFeed(SavedParagraph.Replace("harbor before", "harbor toolbar before"))) },
            { "Codex split", Node(ControlType.Document, "Codex split").Add(
                CodexFeed("Parent answer."),
                Node(ControlType.Document, "Embedded document").Add(Node(ControlType.Group, "Embedded content")),
                new ClaudeFixtureNode(ControlType.Pane, "Custom tab title") { AutomationId = "app-shell-tab-panel-app-shell-tab:8" }
                    .Add(CodexFeed("Side answer."), Node(ControlType.Edit, "Side composer")),
                new ClaudeFixtureNode(ControlType.Pane, "Empty side tab") { AutomationId = "app-shell-tab-panel-app-shell-tab:9" }
                    .Add(Node(ControlType.Edit, "Empty composer"))) },
            { "Desktop selection", Node(ControlType.Document, "Desktop selection").Add(
                Paragraph("Before."), new ClaudeFixtureNode(ControlType.Text, "Chosen") { Content = InlineReply, SelectedText = true }, Paragraph("After.")) },
            { "Password selection", new ClaudeFixtureNode(ControlType.Document, "Password selection") { Password = true }
                .Add(new ClaudeFixtureNode(ControlType.Text, "Masked") { Content = InlineReply, SelectedText = true }) },
            { "Hidden selection", Node(ControlType.Document, "Hidden selection").Add(
                new ClaudeFixtureNode(ControlType.Text, "Hidden") { Content = InlineReply, SelectedText = true, HiddenText = true }) },
            { "Codex stacked cards", Node(ControlType.Document, "Codex stacked cards").Add(
                Paragraph(InlineReply), Group(
                    new ClaudeFixtureNode(ControlType.Button, "Open example.txt") { Content = "Open example.txt" },
                    new ClaudeFixtureNode(ControlType.Button, "Open") { Content = "Open" },
                    new ClaudeFixtureNode(ControlType.Button, "Choose where to open") { Content = "Choose where to open" }),
                EditCard().Add(Node(ControlType.Button, "Copy"), Paragraph("\uFFFC"))) },
            { "Codex resources", Node(ControlType.Document, "Codex resources").Add(
                ResourceMessage("Three cards", ResourceCard("Morning"), ResourceCard("Noon"), ResourceCard("Evening")),
                ResourceMessage("Similar class", ResourceCard("Morning", "peer/resource-card-preview")),
                Node(ControlType.Group, "Embedded controls").Add(Paragraph(InlineReply),
                    Widget(ResourceCard("Morning"), Node(ControlType.Button, "Copy"))),
                ResourceMessage("Prose after", ResourceCard("Morning"), Paragraph(InlineDetail)),
                ResourceMessage("Prose between", ResourceCard("Morning"), Paragraph(InlineDetail), ResourceCard("Noon"))) },
            { "Codex changes", Node(ControlType.Document, "Codex changes").Add(
                Node(ControlType.Group, "Trailing card").Add(Paragraph(InlineReply), EditCard()),
                Node(ControlType.Group, "Same words in prose").Add(Paragraph(InlineReply),
                    Paragraph("View changed files\n\uFFFC\nEdited example.txt\n+15\n-0\nUndo\n\uFFFC\nView changes")),
                Node(ControlType.Group, "Embedded card").Add(Paragraph(InlineReply), Widget(EditCard())),
                Node(ControlType.Group, "More prose").Add(Paragraph(InlineReply), EditCard(), Paragraph(InlineDetail))) },
            { "Inline", Document("Inline", Archive(), User(),
                Assistant(3, Paragraph(InlineReply), Paragraph(InlineDetail), Actions())) },
            { "Projects complete", Document("Projects complete", Archive(), User(),
                ProjectAssistant("Message 3", Actions(canReadAloud: false), true,
                    Paragraph(InlineReply), Paragraph(InlineDetail))) },
            { "Projects scrolled", Document("Projects scrolled", true, true, Archive(), User(),
                ProjectAssistant("Message 3", Actions(offscreen: true, canReadAloud: false), Paragraph(ScrolledReply))) },
            { "Projects no own toolbar", Document("Projects no own toolbar", Archive(), User(),
                ProjectAssistant("Message 3", null, true, Paragraph("A partial reply."),
                    Widget(Actions(canReadAloud: false)))) },
            { "Projects table only", Document("Projects table only", Archive(), User(),
                ProjectAssistant("Message 3", Actions(canReadAloud: false), Paragraph(InlineReply)),
                ProjectAssistant("Message 4", Actions(canReadAloud: false),
                    Group(Node(ControlType.Table).Add(Paragraph("Only cell"))))) },
            { "Projects still working", Document("Projects still working", Archive(), User(),
                ProjectAssistant("Message 3", Actions(canReadAloud: false), true, Paragraph(InlineReply)),
                ProjectAssistant("Claude is still working", null, Paragraph("An unfinished reply."), Status())) },
            { "Projects new user turn", Document("Projects new user turn", Archive(),
                ProjectAssistant("Message 3", Actions(canReadAloud: false), Paragraph(InlineReply)), User()) },
            { "Split Project", Node(ControlType.Document, "Split Project").Add(
                new ClaudeFixtureNode(ControlType.RadioButton, "Code") { Selected = true },
                Group(
                    Group(Feed("Chat messages", User(),
                        ProjectAssistant("Message 3", Actions(canReadAloud: false), Paragraph(InlineReply)),
                        ProjectAssistant("Claude is still working", null, Paragraph("An unfinished project reply."))),
                        Node(ControlType.Edit, "Project composer")),
                    Group(Feed("Thread messages", User(),
                        ProjectAssistant("Message 3", Actions(canReadAloud: false), Paragraph(SeparateReply))),
                        Node(ControlType.Edit, "Thread composer")))) },
            { "Separate", Document("Separate", Archive(), User(), Assistant(3, Status()),
                Group(Row(Paragraph(SeparateReply))), Footer()) },
            { "Scrolled", Document("Scrolled", true, true, Archive(), User(),
                Assistant(3, Paragraph(ScrolledReply)), Footer(offscreen: true)) },
            { "Scrolled separate", Document("Scrolled separate", true, true, Archive(), User(), Assistant(3, Status()),
                Group(Row(Paragraph(SeparateReply))), Footer(offscreen: true)) },
            { "Missing footer", Document("Missing footer", true, true, Archive(), User(),
                Assistant(3, Paragraph(ScrolledReply))) },
            { "Incomplete footer", Document("Incomplete footer", true, true, Archive(), User(),
                Assistant(3, Paragraph(ScrolledReply)), Footer(offscreen: true, canReadAloud: false)) },
            { "Status only", Document("Status only", Archive(), User(), Assistant(3, Status()), Footer()) },
            { "New user message", Document("New user message", Archive(), User()) },
            { "In progress", Document("In progress", Archive(), User(), Assistant(3, Paragraph("A partial answer."))) },
            { "Embedded widget", Document("Embedded widget", Archive(), User(),
                Assistant(3, Paragraph(JiraProse), Widget(Paragraph(WidgetText)),
                    new ClaudeFixtureNode(ControlType.Group) { Content = "\uFFFC" }.Add(Widget(Paragraph(WidgetText))),
                    Group(Widget(Paragraph(WidgetText)), Paragraph(InlineDetail)), Actions())) },
            { "Linked file", Node(ControlType.Document, "Linked file").Add(
                Group(Inline("The reader is ready. \uFFFC"), Link("Windows tests"), Inline(" (line 451)\n\n")),
                Paragraph("Continue with the next check.")) },
            { "Selected link", Document("Selected link", Archive(), User(),
                Assistant(3, Group(Inline("The report is ready. "), Link("Supporting file", selected: true), Inline("\n")), Actions())) },
            { "Linked prose", Document("Linked prose", Archive(), User(),
                Assistant(3, Group(Inline(TradeIntro), Link("Sample Project page"), Inline(TradeDetail + " "),
                    Link("Windows and Chrome test results"), Inline("\n")),
                    Group(Inline("Use the "), Link("budget schedule"), Inline(" and "), Link("variance report"),
                    Inline(" to verify the totals.\n")),
                    Group(Inline("I approved the update. "), Link("Budget report"), Inline("\n")),
                    Group(Inline("Budget report totals agree.\n")),
                    Group(Inline("Compare the "), Link("open\nitems"), Inline(" before Friday. "), Link("Later\nnotes"), Inline("\n")),
                    Paragraph("References:"),
                    Group(Link("Supporting file"), Inline(" · "), Link("Audit notes"), Inline("\n")),
                    Actions())) },
            { "Semantic tables", Document("Semantic tables", Archive(), User(),
                Assistant(3, Paragraph(JiraProse), Node(ControlType.Table, "Private accessible table label").Add(
                    new ClaudeFixtureNode(ControlType.HeaderItem) { Content = "Quarter\tTotal" },
                    new ClaudeFixtureNode(ControlType.Hyperlink, "Private URL label") { Content = "Budget detail" },
                    new ClaudeFixtureNode(ControlType.Button) { Content = "Copy table" },
                    new ClaudeFixtureNode(ControlType.Text) { Content = "Hidden screen reader label", ClassName = "label sr-only auxiliary" },
                    new ClaudeFixtureNode(ControlType.Text) { Content = "Invisible period", HiddenText = true },
                    new ClaudeFixtureNode(ControlType.DataItem) { Offscreen = true, Content = FirstCell }),
                    Group(Node(ControlType.DataGrid).Add(Paragraph(LastCell)), Paragraph(InlineDetail)), Actions())) },
            { "Table boundaries", Node(ControlType.Document, "Table boundaries").Add(
                Paragraph(FirstCell), Node(ControlType.Table, "Table").Add(
                    new ClaudeFixtureNode(ControlType.Text, "First cell") { Content = FirstCell },
                    new ClaudeFixtureNode(ControlType.Text, "Last cell") { Content = LastCell, SelectedText = true }),
                Paragraph(LastCell), Node(ControlType.Group, "Unreliable range").Add(
                    Paragraph(InlineReply),
                    new ClaudeFixtureNode(ControlType.DataGrid) { ReturnsParentRange = true }.Add(Paragraph(FirstCell)),
                    Paragraph(InlineDetail))) },
            { "Widget article", Document("Widget article", true, true, Archive(), User(),
                Assistant(3, Paragraph(JiraProse), Widget(Assistant(4, Paragraph(WidgetText), Actions())),
                    Paragraph(InlineDetail)), Footer(offscreen: true)) },
            { "Widget actions", Document("Widget actions", Archive(), User(),
                Assistant(3, Paragraph("A partial answer.")), Group(Widget(Actions()))) },
            { "Other tab", Document("Other tab", false, false, Archive(), User(), Assistant(3, Paragraph(InlineReply), Actions())) }
        };
    }

    private static ClaudeFixtureNode Document(string title, params ClaudeFixtureNode[] items)
    {
        return Document(title, false, true, items);
    }

    private static ClaudeFixtureNode Document(string title, bool scrolled, bool codeSelected, params ClaudeFixtureNode[] items)
    {
        var document = Node(ControlType.Document, title).Add(
            new ClaudeFixtureNode(ControlType.RadioButton, "Code") { Selected = codeSelected },
            Feed("Chat messages", items));
        if (scrolled) document.Add(Node(ControlType.Button, "Scroll to bottom"));
        return document;
    }

    private static ClaudeFixtureNode Node(ControlType type, string name = "") { return new ClaudeFixtureNode(type, name); }

    private static ClaudeFixtureNode CodexFeed(string answer)
    {
        return new ClaudeFixtureNode(ControlType.Group, "Conversation") { ClassName = "thread-scroll-container" }
            .Add(Group(new ClaudeFixtureNode(ControlType.Text, "ChatGPT said:") { Content = "ChatGPT said:" }, new ClaudeFixtureNode(ControlType.Text, answer) { Content = answer }, Node(ControlType.Button, "Copy"), Node(ControlType.Button, "Read aloud")));
    }

    private static void CheckChangedReply(Assembly reader, AutomationElement document)
    {
        var lookup = reader.GetType("ActiveReply").GetMethod("FindRenderedReply", Static);
        Func<string, bool, bool> found = (text, anchors) => {
            object[] args = { document, null, text, (Func<bool>)(() => true), null, anchors };
            var range = (TextPatternRange)lookup.Invoke(null, args);
            if (range != null && range.GetText(-1).Trim() != SavedParagraph.Replace("harbor before", "harbor toolbar before"))
                throw new Exception("Highlight range included the wrong text");
            return range != null;
        };
        if (found(SavedParagraph, false) || !found(SavedParagraph, true) || found(OlderReply, true))
            throw new Exception("Rendered changes need an independent highlight-only range");
        var latest = reader.GetType("ActiveReply").GetMethod("FindLatestForHighlight", Static);
        foreach (var script in new[] { SavedParagraph, OlderReply, SavedParagraph.Replace("harbor before", "harbor toolbar before") })
        {
            object[] args = { document, script, (Func<bool>)(() => true), null, false };
            var range = (TextPatternRange)latest.Invoke(null, args);
            if ((range != null) != (script != OlderReply) || (bool)args[4] != (script == SavedParagraph))
                throw new Exception("Latest range must retain exact, similar and unrelated classifications");
        }
    }

    private static void CheckCodexSplit(Assembly reader, AutomationElement document)
    {
        var type = reader.GetType("CodexChatPane", true);
        var feeds = (AutomationElement[])type.GetMethod("Conversations", Static).Invoke(null, new object[] { document });
        if (feeds.Length != 2) throw new Exception("Expected two mounted transcripts");
        Func<string, object> scopeFor = name => {
            object[] capture = { document, feeds, document.FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.NameProperty, name)), null };
            var scope = type.GetMethod("Resolve", Static).Invoke(null, capture);
            if (scope == null || !Equals(capture[3], Field(scope, "Feed") ?? Field(scope, "Panel")))
                throw new Exception("Captured identity does not belong to the focused pane.");
            return scope;
        };
        var nested = document.FindFirst(TreeScope.Descendants, new PropertyCondition(
            AutomationElement.NameProperty, "Embedded content"));
        object[] main = { document, new[] { feeds[0], nested }, feeds[0], null };
        if (nested == null || type.GetMethod("Resolve", Static).Invoke(null, main) != null ||
            !Equals(main[3], feeds[0])) throw new Exception("Nested document confused the main conversation identity.");
        foreach (var example in new[] { new[] { "Parent answer.", "Parent answer." }, new[] { "Side composer", "Side answer." },
            new[] { "Side answer.", "Side answer." } })
        {
            var scope = scopeFor(example[0]);
            object[] args = { document, scope, null, (Func<bool>)(() => true), null, false };
            var range = (TextPatternRange)reader.GetType("ActiveReply").GetMethod("FindRenderedReply", Static).Invoke(null, args);
            if (range == null || range.GetText(-1).Trim() != example[1])
                throw new Exception("Wrong completed answer for " + example[0]);
            var page = Activator.CreateInstance(reader.GetType("PageReply"), Instance, null,
                new object[] { IntPtr.Zero, document.Current.Name, example[1], document, range, range.GetText(-1),
                    false, null, false, scope, false }, null);
            CheckPreparedLine(page, new[] { example[1] });
        }
        var empty = scopeFor("Empty composer");
        if (empty == null || (bool)type.GetMethod("Mounted", Instance).Invoke(empty, null))
            throw new Exception("Empty side tab could fall through to the parent");
    }

    private static ClaudeFixtureNode Feed(string name, params ClaudeFixtureNode[] items)
    {
        return new ClaudeFixtureNode(ControlType.Group, name) { LocalRole = "feed" }.Add(Group(items));
    }

    private static void CheckPaneFocus(Type lookup, AutomationElement document)
    {
        var resolve = Require(lookup.GetMethod("PaneForFocus", Static, null,
            new[] { typeof(AutomationElement), typeof(AutomationElement) }, null), "pane focus resolver");
        var main = document.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, "Project composer"));
        var side = document.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, "Thread composer"));
        if (resolve.Invoke(null, new object[] { document, main }).ToString() != "ProjectChat" ||
            resolve.Invoke(null, new object[] { document, side }).ToString() != "SideThread" ||
            resolve.Invoke(null, new object[] { document, document }).ToString() != "Choose")
            throw new InvalidOperationException("Pane focus did not select the corresponding transcript.");
    }

    private static object ReadPane(Assembly reader, Type lookup, AutomationElement document, IntPtr window, string pane)
    {
        return Require(lookup.GetMethod("ReadPane", Static), "pane reader").Invoke(null,
            new[] { (object)document, CancellationToken.None, window, Enum.Parse(reader.GetType("ClaudePane"), pane) });
    }

    private static void CheckPaneReads(Assembly reader, Type lookup, AutomationElement document, IntPtr window)
    {
        var ambiguous = ReadPane(reader, lookup, document, window, "None");
        if (Field(ambiguous, "Failure").ToString() != "ChooseClaudePane")
            throw new InvalidOperationException("A split view without focus must ask for a pane.");
        ExpectEarlierReply(ReadPane(reader, lookup, document, window, "ProjectChat"), InlineReply);
        ExpectReplyAndHighlights(ReadPane(reader, lookup, document, window, "SideThread"), SeparateReply);
    }

    private static void ExpectEarlierReply(object reply, string expected)
    {
        ExpectReplyAndHighlights(reply, expected);
        if (!(bool)Field(reply, "EarlierReply"))
            throw new InvalidOperationException("The previous answer must display the Earlier reply label.");
    }
    private static ClaudeFixtureNode Group(params ClaudeFixtureNode[] children) { return Node(ControlType.Group).Add(children); }
    private static ClaudeFixtureNode Inline(string value)
    {
        return new ClaudeFixtureNode(ControlType.Text) { Inline = true, Content = value };
    }
    private static ClaudeFixtureNode Link(string value, bool selected = false)
    {
        return new ClaudeFixtureNode(ControlType.Hyperlink, "Opaque accessibility label") {
            Inline = true, SelectedText = selected, Content = value
        };
    }
    private static ClaudeFixtureNode Widget(params ClaudeFixtureNode[] children)
    {
        return Node(ControlType.Document, "Jira widget").Add(children);
    }
    private static ClaudeFixtureNode Paragraph(string value)
    {
        return Group(new ClaudeFixtureNode(ControlType.Text) { Content = value });
    }

    private static ClaudeFixtureNode EditCard()
    {
        return Group(
            new ClaudeFixtureNode(ControlType.Button, "View changed files") { Content = "View changed files" },
            Paragraph("\uFFFC\nEdited example.txt\n+15\n-0"),
            new ClaudeFixtureNode(ControlType.Button, "Undo") { Content = "Undo" }, Paragraph("\uFFFC"),
            new ClaudeFixtureNode(ControlType.Button, "View changes") { Content = "View changes" });
    }

    private static ClaudeFixtureNode ResourceCard(string title, string cssClass = "flex peer/resource-card active")
    {
        return new ClaudeFixtureNode(ControlType.Button, title) { ClassName = cssClass }.Add(
            Paragraph(title), Paragraph("Every Monday"), Paragraph("Open"));
    }

    private static ClaudeFixtureNode ResourceMessage(string title, params ClaudeFixtureNode[] items)
    {
        return Node(ControlType.Group, title).Add(Paragraph(InlineReply)).Add(items).Add(Node(ControlType.Button, "Copy"));
    }

    private static void CheckReplyBody(Assembly reader, AutomationElement document)
    {
        var lookup = Require(reader.GetType("ActiveReply"), "Codex lookup type");
        var readBody = Require(lookup.GetMethod("ReadReplyBody", Static), "Codex reply body lookup");
        var text = (TextPattern)document.GetCurrentPattern(TextPattern.Pattern);
        var expected = text.RangeFromChild(TreeWalker.RawViewWalker.GetFirstChild(document));
        var copy = document.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, "Copy"));
        // The card's range extends past the reply boundary by a layout marker.
        var body = text.DocumentRange;
        body.MoveEndpointByRange(TextPatternRangeEndpoint.End, text.RangeFromChild(copy), TextPatternRangeEndpoint.Start);
        var rendered = (string)readBody.Invoke(null, new object[] { document, text, copy, body });
        if (rendered != expected.GetText(-1) || !body.Compare(expected))
            throw new InvalidOperationException("The cards changed the reply text or its range endpoints.");
    }

    private static void CheckResourceCards(Assembly reader, AutomationElement document)
    {
        var lookup = Require(reader.GetType("ActiveReply"), "Codex lookup type");
        var trim = Require(lookup.GetMethod("TrimTrailingResourceCards", Static), "Codex resource-card lookup");
        var text = (TextPattern)document.GetCurrentPattern(TextPattern.Pattern);
        foreach (var example in new Dictionary<string, string> {
            { "Three cards", "Morning" }, { "Similar class", null }, { "Embedded controls", null },
            { "Prose after", null }, { "Prose between", "Noon" } })
        {
            var group = document.FindFirst(TreeScope.Children, new PropertyCondition(AutomationElement.NameProperty, example.Key));
            var copy = group.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, "Copy"));
            var body = text.RangeFromChild(group);
            body.MoveEndpointByRange(TextPatternRangeEndpoint.End, text.RangeFromChild(copy), TextPatternRangeEndpoint.Start);
            var expected = body.Clone();
            if (example.Value != null)
            {
                var firstCard = group.FindFirst(TreeScope.Children, new PropertyCondition(AutomationElement.NameProperty, example.Value));
                expected.MoveEndpointByRange(TextPatternRangeEndpoint.End, text.RangeFromChild(firstCard), TextPatternRangeEndpoint.Start);
            }
            bool trimmed = (bool)trim.Invoke(null, new object[] { document, text, copy, body });
            if (trimmed != (example.Value != null) || !body.Compare(expected))
                throw new InvalidOperationException(example.Key + " did not preserve the expected range endpoints.");
        }
    }

    private static void CheckEditCard(Assembly reader, AutomationElement document)
    {
        var lookup = Require(reader.GetType("ActiveReply"), "Codex lookup type");
        var trim = Require(lookup.GetMethod("TrimTrailingEditCard", Static), "Codex change-card lookup");
        var matches = Require(lookup.GetMethod("MatchesRenderedReply", Static), "Codex reply verification");
        var text = (TextPattern)document.GetCurrentPattern(TextPattern.Pattern);
        foreach (string name in new[] { "Trailing card", "Same words in prose", "Embedded card", "More prose" })
        {
            var group = document.FindFirst(TreeScope.Children, new PropertyCondition(AutomationElement.NameProperty, name));
            var body = text.RangeFromChild(group);
            bool trailing = name == "Trailing card";
            var expected = trailing ? text.RangeFromChild(TreeWalker.RawViewWalker.GetFirstChild(group)) : body.Clone();
            bool trimmed = (bool)trim.Invoke(null, new object[] { document, text, body });
            if (trimmed != trailing || !body.Compare(expected))
                throw new InvalidOperationException(name + " did not preserve the expected range endpoints.");
            string rendered = body.GetText(-1);
            if ((bool)matches.Invoke(null, new object[] { InlineReply, rendered }) != trailing ||
                (bool)matches.Invoke(null, new object[] { SeparateReply, rendered }))
                throw new InvalidOperationException(name + " accepted the wrong reply or lost the saved reply.");
        }
    }

    private static void CheckLinkedReply(object result)
    {
        var sections = ((IEnumerable<string>)Field(result, "Sections")).ToArray();
        string spoken = System.Text.RegularExpressions.Regex.Replace(string.Join(" ", sections), @"\s+", " ").Trim();
        const string expected = TradeIntro + "Sample Project page" + TradeDetail + " " +
            "Use the budget schedule and variance report to verify the totals. " +
            "I approved the update. Budget report totals agree. Compare the open items before Friday.";
        if (spoken != expected) throw new InvalidOperationException("Unexpected synthetic link narration: " + spoken);

        var page = Require(Field(result, "Page"), "linked reply range");
        page.GetType().GetProperty("Sections", Instance).SetValue(page, sections, null);
        page.GetType().GetMethod("IndexBody", Instance).Invoke(page, null);
        string rendered = (string)Field(page, "renderedText");
        string indexed = (string)Field(Field(page, "words"), "text");
        if (indexed.Length != rendered.Length || indexed.Contains("Windows and Chrome test results") || indexed.Contains("Later") || indexed.Contains("notes") ||
            indexed.IndexOf("Sample Project page", StringComparison.Ordinal) != rendered.IndexOf("Sample Project page", StringComparison.Ordinal) ||
            indexed.Contains("Supporting file") || indexed.Contains("Audit notes") ||
            indexed.Contains("References:") || indexed.IndexOf("budget schedule", StringComparison.Ordinal) != rendered.IndexOf("budget schedule", StringComparison.Ordinal) ||
            indexed.IndexOf("Budget report", StringComparison.Ordinal) != rendered.LastIndexOf("Budget report", StringComparison.Ordinal))
            throw new InvalidOperationException("Link filtering lost an inline label or pointed to the duplicate reference.");
    }

    private static void CheckSelectedLink(Assembly reader, object result, AutomationElement document)
    {
        ExpectReplyAndHighlights(result, "The report is ready.");
        if ((bool)Field(result, "Selected")) throw new InvalidOperationException("Claude changed the completed reply to a selection.");
        var readSelection = Require(reader.GetType("SelectedText").GetMethod("ReadRanges", Static), "Codex selection lookup");
        var selectedLink = document.FindAll(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Hyperlink)).Cast<AutomationElement>()
            .Single(link => { object supported; return link.TryGetCurrentPattern(TextPattern.Pattern, out supported); });
        foreach (var provider in new[] {document, selectedLink})
            if ((string)readSelection.Invoke(null, new object[] {provider, null, false, null}) != "Supporting file")
                throw new InvalidOperationException("Reading a deliberately selected link lost its visible label.");
    }

    private static void CheckLinkedFile(Assembly reader, AutomationElement document)
    {
        var text = (TextPattern)document.GetCurrentPattern(TextPattern.Pattern);
        var body = text.DocumentRange;
        string rendered = body.GetText(-1);
        const string saved = "The reader is ready. [Windows tests](<C:/fixtures/results.cs:451>)\n\nContinue with the next check.";
        var read = reader.GetType("ActiveReply").GetMethod("MaskNarrationControls", Static);
        string projected = (string)read.Invoke(null, new object[] {document, text, body, rendered, false, false, saved});
        if (projected.Length != rendered.Length || projected.Contains("Windows tests") || projected.Contains("451") ||
            !projected.StartsWith("The reader is ready.", StringComparison.Ordinal) ||
            projected.IndexOf("Continue", StringComparison.Ordinal) != rendered.IndexOf("Continue", StringComparison.Ordinal))
            throw new InvalidOperationException("The masked file citation exposed its label/badge or shifted later prose.");
    }

    private static void CheckTableRanges(Assembly reader, AutomationElement document)
    {
        var method = Require(reader.GetType("ActiveReply").GetMethod("MaskNarrationControls", Static), "table masking");
        var text = (TextPattern)document.GetCurrentPattern(TextPattern.Pattern);
        Func<string, AutomationElement> named = name => document.FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.NameProperty, name));
        Func<AutomationElement, TextPatternRange, string> mask = (provider, range) =>
            (string)method.Invoke(null, new object[] { provider, text, range, range.GetText(-1), false, false, null });

        var group = text.RangeFromChild(named("Unreliable range"));
        if (mask(document, group) != group.GetText(-1))
            throw new InvalidOperationException("A provider's surrounding range erased unrelated prose.");
        var body = text.DocumentRange;
        body.MoveEndpointByRange(TextPatternRangeEndpoint.End, group, TextPatternRangeEndpoint.Start);
        string maskedFirst = "  \t  ";
        string maskedLast = "  \t     ";
        string expected = FirstCell + "\n" + maskedFirst + "\n" + maskedLast + "\n" + LastCell + "\n";
        if (mask(document, body) != expected)
            throw new InvalidOperationException("Repeated cell text, a tab or a surrogate pair shifted the page offsets.");

        var lastCell = named("Last cell");
        var cell = text.RangeFromChild(lastCell);
        body.MoveEndpointByRange(TextPatternRangeEndpoint.Start, cell, TextPatternRangeEndpoint.Start);
        if (mask(document, body) != maskedLast + "\n" + LastCell + "\n" || mask(lastCell, cell) != maskedLast + "\n")
            throw new InvalidOperationException("A selection overlapping or starting inside the table failed to mask cell text.");
        var selected = Require(reader.GetType("SelectedText").GetMethod("ReadRanges", Static), "Codex text selection lookup");
        foreach (var provider in new[] { document, lastCell })
        {
            object[] args = { provider, null, false, null };
            if ((string)selected.Invoke(null, args) != "\uFFFC" || args[1] == null)
                throw new InvalidOperationException("The Codex selection entry point did not suppress a cell-only selection.");
        }
    }

    private static void CheckSemanticTables(object result)
    {
        if (Field(result, "Failure").ToString() != "None") throw new InvalidOperationException("The table reply did not resolve.");
        var sections = ((IEnumerable<string>)Field(result, "Sections")).ToArray();
        string expected = JiraProse + " " + InlineDetail;
        string spoken = System.Text.RegularExpressions.Regex.Replace(string.Join(" ", sections), @"\s+", " ").Trim();
        if (spoken != expected) throw new InvalidOperationException("Unexpected synthetic narration: " + spoken);
        var page = Require(Field(result, "Page"), "table reply page");
        page.GetType().GetProperty("Sections", Instance).SetValue(page, sections, null);
        page.GetType().GetMethod("IndexBody", Instance).Invoke(page, null);
        string rendered = (string)Field(page, "renderedText");
        string indexed = (string)Field(Field(page, "words"), "text");
        if (indexed.Length != rendered.Length || indexed.Contains("Copy table") || indexed.Contains("Hidden screen reader") ||
            indexed.Contains("Invisible period")) throw new InvalidOperationException("Hidden/control ranges leaked into highlights.");
        foreach (string word in new[] { "Quarter", "Total", "Budget", "Q1", "42", "Q2", "63" })
            if (indexed.Contains(word)) throw new InvalidOperationException("Indexed a silent table cell " + word);
        foreach (string word in new[] { JiraProse, InlineDetail })
            if (indexed.IndexOf(word, StringComparison.Ordinal) < 0 ||
                indexed.IndexOf(word, StringComparison.Ordinal) != rendered.IndexOf(word, StringComparison.Ordinal))
                throw new InvalidOperationException("A visible prose offset changed for " + word);
    }

    private static ClaudeFixtureNode Author(string label)
    {
        return new ClaudeFixtureNode(ControlType.Text, label) { LocalRole = "heading", ClassName = "sr-only", Content = label };
    }
    private static ClaudeFixtureNode Row(params ClaudeFixtureNode[] children)
    {
        return new ClaudeFixtureNode(ControlType.Group) { ClassName = "group/message-row" }.Add(children);
    }

    private static ClaudeFixtureNode Assistant(int number, params ClaudeFixtureNode[] children)
    {
        return new ClaudeFixtureNode(ControlType.Group, "Message " + number) { LocalRole = "article" }.Add(
            Row(Author("Claude responded at 10:00")).Add(children));
    }

    private static ClaudeFixtureNode ProjectAssistant(string label, ClaudeFixtureNode toolbar, params ClaudeFixtureNode[] body)
    {
        return ProjectAssistant(label, toolbar, false, body);
    }

    private static ClaudeFixtureNode ProjectAssistant(string label, ClaudeFixtureNode toolbar, bool afterDivider,
        params ClaudeFixtureNode[] body)
    {
        var wrapper = new ClaudeFixtureNode(ControlType.Group) { ClassName = "group/msg group/message-row" };
        wrapper.Add(Node(ControlType.Button, "Show details"), Status(),
            Row(Author("Claude responded at 10:00")).Add(body));
        if (toolbar != null) wrapper.Add(toolbar);
        wrapper.Add(Paragraph("10:00 AM"));
        var article = new ClaudeFixtureNode(ControlType.Group, label) { LocalRole = "article" };
        if (afterDivider) article.Add(Node(ControlType.Separator));
        return article.Add(wrapper);
    }

    private static ClaudeFixtureNode User()
    {
        return new ClaudeFixtureNode(ControlType.Group, "Message 2") { LocalRole = "article" }.Add(
            Author("You at 10:00"), Paragraph("What changed?"));
    }

    private static ClaudeFixtureNode Status()
    {
        return new ClaudeFixtureNode(ControlType.Group) { ClassName = "group/status" }.Add(
            new ClaudeFixtureNode(ControlType.StatusBar) { Content = StatusNotice });
    }

    private static ClaudeFixtureNode Archive() { return Assistant(1, Paragraph(OlderReply), Actions()); }
    private static ClaudeFixtureNode Footer(bool offscreen = false, bool canReadAloud = true)
    {
        return Group(Group(Row(Actions(offscreen, canReadAloud))));
    }

    private static ClaudeFixtureNode Actions(bool offscreen = false, bool canReadAloud = true)
    {
        var actions = new ClaudeFixtureNode(ControlType.ToolBar, "Message actions") { Offscreen = offscreen }.Add(
            new ClaudeFixtureNode(ControlType.Button, "Copy") { Offscreen = offscreen, Content = "Copy" });
        if (canReadAloud)
            actions.Add(new ClaudeFixtureNode(ControlType.Button, "Read aloud") { Offscreen = offscreen, Content = "Read aloud" });
        return actions;
    }

    private static object Read(MethodInfo read, AutomationElement document, IntPtr window)
    {
        return read.Invoke(null, new object[] { document, CancellationToken.None, window });
    }

    private static void ExpectReply(object result, params string[] paragraphs)
    {
        var page = VerifySpokenReply(result, paragraphs);
        string rendered = (string)Field(page, "renderedText");
        if (rendered.Trim() != string.Join("\n", paragraphs))
            throw new InvalidOperationException("The highlight range does not cover the expected reply.");
    }

    private static void CheckPreparedLine(object page, string[] sections)
    {
        var type = page.GetType();
        type.GetProperty("Sections", Instance).SetValue(page, sections, null);
        type.GetMethod("IndexBody", Instance).Invoke(page, null);
        var words = sections[0].TrimEnd('.').Split(' ');
        string[] initial = { null, words[0], words[1] };
        type.GetMethod("SelectRange", Instance).Invoke(page, new object[] { 0, initial });
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Func<bool> current = () => true;
        var layout = type.GetMethod("WarmLayout", Instance).Invoke(page, new object[] { current, 900, null });
        if (layout == null) throw new Exception("No verified layout prepared before audio");
        var check = type.GetMethod("ValidateLayout", Instance);
        if (!(bool)check.Invoke(page, new object[] { layout, current }) ||
            (bool)check.Invoke(page, new object[] { layout, (Func<bool>)(() => false) }))
            throw new Exception("Warm layout validation did not follow foreground ownership");
        var at = layout.GetType().GetMethod("Lookup", Instance);
        var missed = new object[] { 0, new[] { "neverinthefixture" }, false };
        if (Field(at.Invoke(layout, missed), "Word") != null || !(bool)missed[2])
            throw new Exception("Unrecognized speech must not trigger a scroll");
        var warmWord = at.Invoke(layout, new object[] { 0, initial, false });
        if (Field(warmWord, "Word") == null) throw new Exception("Warm layout missed the opening word");
        if (sections.Length > 1)
        {
            var next = sections[1].Split(' ');
            var later = at.Invoke(layout, new object[] { 1, new string[] { null, next[0], next[1] }, false });
            if (Field(later, "Word") == null) throw new Exception("Warm layout missed the next section");
            var seed = type.GetMethod("WarmLayout", Instance).Invoke(page, new object[] { current, 0, null });
            if (seed == null) throw new Exception("Startup cutoff discarded the pending word map");
            var renew = type.GetMethod("RenewLayout", Instance);
            var refresh = seed.GetType().GetProperty("RefreshAfterMs", Instance);
            if ((int)refresh.GetValue(seed, null) != 30 || (int)refresh.GetValue(layout, null) != 60)
                throw new Exception("Pending lookups need extra time before layout expiry");
            Func<object, int> size = map => ((System.Collections.IDictionary)Field(map, "Positions")).Count;
            // Simulate the time budget expiring inside the first sentence query.
            var worker = seed.GetType().GetMethod("Fork", Instance).Invoke(seed, null);
            type.GetMethod("FillLayout", Instance).Invoke(page, new object[] {
                worker, current, (Func<bool>)(() => false) });
            if (size(worker) != 0 || Field(worker, "Rows") == null ||
                size(renew.Invoke(page, new object[] { worker, current, 1 })) != 1)
                throw new Exception("A slow sentence lookup lost its place or blocked on the word");
            var partial = renew.Invoke(page, new object[] { seed, current, 1 });
            if (partial != null && size(partial) == 0)
                partial = renew.Invoke(page, new object[] { partial, current, 1 });
            if (partial == null || size(partial) != 1 || size(seed) != 0)
                throw new Exception("Incremental lookup mutated the displayed map or exceeded its slice");
            if (renew.Invoke(page, new object[] { partial, (Func<bool>)(() => false), 1 }) != null)
                throw new Exception("Continued preparing after focus loss");
            var cursor = partial;
            for (int i = 0; i < 40 && size(cursor) < size(layout); i++)
                cursor = renew.Invoke(page, new object[] { cursor, current, 2 });
            if (size(partial) != 1 || size(cursor) != size(layout) ||
                Field(at.Invoke(cursor, new object[] { 1, new string[] { null, next[0], next[1] }, false }), "Word") == null)
                throw new Exception("Playback did not finish preparing the second section");
            var lines = (Array)Field(cursor, "Lines");
            var old = lines.GetValue(0);
            lines.SetValue(Activator.CreateInstance(old.GetType()), 0);
            if (renew.Invoke(page, new object[] { cursor, current, 1 }) != null)
                throw new Exception("An expired layout survived a viewport change");
            var rebuild = type.GetMethod("RebuildLayout", Instance);
            var anchor = new string[] { null, next[0], next[1] };
            var fresh = rebuild.Invoke(page, new object[] { 1, anchor, current });
            if (fresh == null || Field(at.Invoke(fresh, new object[] { 1, anchor, false }), "Word") == null ||
                Field(at.Invoke(fresh, new object[] { 0, initial, false }), "Word") != null ||
                rebuild.Invoke(page, new object[] { 1, anchor, (Func<bool>)(() => false) }) != null)
                throw new Exception("Rebuilt map did not restart at the current paragraph");
        }
        var frame = type.GetMethod("PrepareLine", Instance).Invoke(page, new object[] { 0, initial, current, clock });
        if (frame == null) throw new Exception("No native positions prepared");
        var locate = frame.GetType().GetMethod("Locate", Instance);
        var start = (long)Field(frame, "checkedAt");
        int previous = -1;
        for (int i = 0; i < 2; i++)
        {
            var cue = new[] { i == 0 ? null : words[i-1], words[i], i+1 < words.Length ? words[i+1] : null };
            // 200 ms source onsets at 2x while the accessibility worker is busy.
            var point = locate.Invoke(frame, new object[] { 0, cue, start + i * 100L });
            var boxes = (Array)Field(point, "Word");
            if (boxes == null || boxes.Length != 1) throw new Exception("Missing word at 2x");
            var box = boxes.GetValue(0);
            int left = (int)box.GetType().GetProperty("Left").GetValue(box, null);
            if (left <= previous) throw new Exception("Native position did not advance");
            previous = left;
        }
    }

    private static void ExpectReplyAndHighlights(object result, params string[] paragraphs)
    {
        var page = VerifySpokenReply(result, paragraphs);
        if (paragraphs[0] == InlineReply) CheckPreparedLine(page, paragraphs);
        page.GetType().GetProperty("Sections", Instance).SetValue(page, paragraphs, null);
        page.GetType().GetMethod("IndexBody", Instance).Invoke(page, null);
        var words = Field(page, "words");
        string indexed = (string)Field(words, "text");
        string[] lines = indexed.Split('\n').Select(line => line.Trim()).Where(line => line.Length != 0).ToArray();
        if (!lines.SequenceEqual(paragraphs) || indexed.Length != ((string)Field(page, "renderedText")).Length)
            throw new InvalidOperationException("Highlight indexing did not isolate the reply while preserving text offsets.");
    }

    private static object VerifySpokenReply(object result, string[] paragraphs)
    {
        string reason = Field(result, "Failure").ToString();
        if (reason != "None") throw new InvalidOperationException("Expected a completed reply. Actual: " + reason + ".");
        if ((string)Field(result, "Text") != string.Join("\n\n", paragraphs) ||
            !((IEnumerable<string>)Field(result, "Sections")).SequenceEqual(paragraphs))
            throw new InvalidOperationException("The reader chose the wrong text or included status or control text.");
        return Require(Field(result, "Page"), "highlight range");
    }

    private static void ExpectRejected(object result)
    {
        string reason = Field(result, "Failure").ToString();
        if (!string.IsNullOrEmpty((string)Field(result, "Text")) || Field(result, "Page") != null ||
            (reason != "NoCompletedReply" && reason != "ReplyNotVerified"))
            throw new InvalidOperationException("Expected the reader to reject unverified text. Actual: " + reason + ".");
    }

    private static void CheckTargetIdentity(Assembly reader, IntPtr window, AutomationElement first, AutomationElement second)
    {
        var condition = new PropertyCondition(AutomationElement.NameProperty, "Chat messages");
        int[] beforeId = first.FindFirst(TreeScope.Descendants, condition).GetRuntimeId();
        int[] afterId = second.FindFirst(TreeScope.Descendants, condition).GetRuntimeId();
        var target = Require(reader.GetType("ChatTarget"), "conversation identity type");
        var constructor = target.GetConstructors(Instance).Single();
        var pane = Enum.Parse(reader.GetType("ClaudePane"), "ProjectChat");
        var before = constructor.Invoke(new object[] { window, "Claude Code", beforeId, true, pane, null, null, null });
        var same = constructor.Invoke(new object[] { window, "Claude Code", (int[])beforeId.Clone(), true, pane, null, null, null });
        var after = constructor.Invoke(new object[] { window, "Claude Code", afterId, true, pane, null, null, null });
        var compare = target.GetMethod("Same", Static);
        var display = target.GetMethod("MatchesDisplay", Static);
        if (!(bool)compare.Invoke(null, new[] { before, same }) ||
            (bool)compare.Invoke(null, new[] { before, after }) ||
            (bool)display.Invoke(null, new[] { before, after, (object)true }))
            throw new InvalidOperationException("The reader accepted a different conversation in the same window.");
    }

    private static object Field(object value, string field)
    {
        return Require(value.GetType().GetField(field, Instance), field).GetValue(value);
    }

    private static T Require<T>(T value, string name) where T : class
    {
        if (value == null) throw new InvalidOperationException("Missing " + name + ".");
        return value;
    }

    private static int Check(string name, Action test)
    {
        try
        {
            test();
            Console.WriteLine("PASS " + name);
            return 0;
        }
        catch (Exception problem)
        {
            Console.WriteLine("FAIL " + name + " | " + problem.GetBaseException().Message);
            return 1;
        }
    }
}
