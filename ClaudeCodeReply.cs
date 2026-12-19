using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows.Automation;
using System.Windows.Automation.Text;

internal enum ClaudePane { None, ProjectChat, SideThread, Choose }

internal static class ClaudeCodeReply
{
    private const string Transcript = "Chat messages";
    private const string ThreadTranscript = "Thread messages";
    private static readonly TreeWalker Tree = TreeWalker.RawViewWalker;

    internal static ChatTarget CaptureTarget(IntPtr window, ClaudePane requested)
    {
        var document = OpenDocument(window);
        SelectionItemPattern codeTab;
        var panes = VisiblePanes(document, out codeTab);
        if (panes.Count == 0 || !Native.CanReadWindow(window)) return null;
        var pane = SelectPane(document, panes, requested,
            requested == ClaudePane.None && panes.Count > 1 ? AutomationElement.FocusedElement : null);
        if (pane == ClaudePane.Choose)
        {
            if (panes.Count != 2) return null;
            var mainId = panes[ClaudePane.ProjectChat].GetRuntimeId();
            var threadId = panes[ClaudePane.SideThread].GetRuntimeId();
            if (mainId == null || threadId == null) return null;
            return new ChatTarget(window, "Claude Code", mainId.Concat(threadId).ToArray(), isClaudeCode: true, pane: pane);
        }
        AutomationElement feed;
        if (!panes.TryGetValue(pane, out feed)) return null;
        var latest = LatestMessage(feed);
        int[] feedId = feed.GetRuntimeId();
        if (feedId == null || feedId.Length == 0) return null;
        int[] messageId = latest == null ? null : latest.GetRuntimeId();
        var identity = messageId == null ? feedId : feedId.Concat(messageId).ToArray();
        string title = pane == ClaudePane.SideThread ? "Side thread" :
            panes.Count == 2 ? "Project chat" : "Claude Code";
        return new ChatTarget(window, title, identity, isClaudeCode: true, pane: pane);
    }

    internal static ReplyLookupResult FindReply(IntPtr window, CancellationToken cancellation, ClaudePane pane)
    {
        return ReadPane(OpenDocument(window), cancellation, window, pane);
    }

    private static AutomationElement OpenDocument(IntPtr window)
    {
        return Native.CanReadWindow(window) ? FindCodeDocument(AutomationElement.FromHandle(window)) : null;
    }

    internal static AutomationElement FindCaptureScope(IntPtr window, ClaudePane pane, out AutomationElement document)
    {
        document = OpenDocument(window);
        SelectionItemPattern codeTab;
        AutomationElement feed;
        return VisiblePanes(document, out codeTab).TryGetValue(pane, out feed) ? feed : null;
    }

    internal static AutomationElement FindCodeDocument(AutomationElement root)
    {
        var documents = root.FindAll(TreeScope.Descendants, new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document),
            new PropertyCondition(AutomationElement.IsOffscreenProperty, false)));
        AutomationElement code = null;
        foreach (AutomationElement document in documents)
        {
            SelectionItemPattern codeTab;
            if (VisiblePanes(document, out codeTab).Count == 0) continue;
            if (code != null) return null;
            code = document;
        }
        return code;
    }

    internal static ReplyLookupResult ReadDocument(AutomationElement document, CancellationToken cancellation,
        IntPtr window)
    {
        return ReadPane(document, cancellation, window, ClaudePane.None);
    }

    internal static ReplyLookupResult ReadPane(AutomationElement document, CancellationToken cancellation,
        IntPtr window, ClaudePane requested)
    {
        cancellation.ThrowIfCancellationRequested();
        SelectionItemPattern codeTab;
        var panes = VisiblePanes(document, out codeTab);
        var pane = SelectPane(document, panes, requested, null);
        if (pane == ClaudePane.Choose)
            return new ReplyLookupResult(null, failure: ReadReason.ChooseClaudePane);
        AutomationElement feed;
        if (!panes.TryGetValue(pane, out feed))
            return new ReplyLookupResult(null, failure: ReadReason.NoCompletedReply);

        var messages = MessagesNewestFirst(feed).ToArray();
        if (messages.Length == 0) return new ReplyLookupResult(null, failure: ReadReason.NoCompletedReply);
        object pattern;
        if (!document.TryGetCurrentPattern(TextPattern.Pattern, out pattern))
            return new ReplyLookupResult(null, failure: ReadReason.AccessibilityUnavailable);
        var text = (TextPattern)pattern;
        var scrollScope = panes.Count == 2 ? PaneBoundary(document, feed,
            panes[pane == ClaudePane.ProjectChat ? ClaudePane.SideThread : ClaudePane.ProjectChat]) : document;

        var current = ReadMessage(window, document, feed, codeTab, text, messages[0], scrollScope, cancellation);
        if (current.Failure != ReadReason.NoCompletedReply) return current;
        // Older replies may only use actions attached to that exact Projects message.
        foreach (var message in messages.Skip(1))
        {
            cancellation.ThrowIfCancellationRequested();
            if (FindProjectMessageRow(message) == null) continue;
            var earlier = ReadMessage(window, document, feed, codeTab, text, message, scrollScope, cancellation);
            if (earlier.Failure == ReadReason.NoReadableText) return earlier;
            if (string.IsNullOrWhiteSpace(earlier.Text)) continue;
            earlier.EarlierReply = true;
            return earlier;
        }
        return current;
    }

    private static ReplyLookupResult ReadMessage(IntPtr window, AutomationElement document, AutomationElement feed,
        SelectionItemPattern codeTab, TextPattern text, AutomationElement message, AutomationElement scrollScope,
        CancellationToken cancellation)
    {
        var projectRow = FindProjectMessageRow(message);
        if (projectRow != null)
        {
            var projectAuthor = AssistantAuthor(ProjectAssistantRow(projectRow));
            if (projectAuthor == null || !IsNumberedMessage(message))
                return new ReplyLookupResult(null, failure: ReadReason.NoCompletedReply);
            return ReadCompletedRow(window, document, feed, codeTab, text, Tree.GetNextSibling(projectAuthor),
                null, null, cancellation, projectWrapper: projectRow);
        }
        var author = AssistantAuthor(Tree.GetFirstChild(message));
        if (author == null) return new ReplyLookupResult(null, failure: ReadReason.NoCompletedReply);

        AutomationElement footer;
        var detachedRow = DetachedReplyRow(message, out footer);
        if (detachedRow != null)
        {
            // Claude can put the latest turn's prose in the next sibling and its actions
            // in the final footer. The other toolbars belong to earlier messages.
            return ReadCompletedRow(window, document, feed, codeTab, text, Tree.GetFirstChild(detachedRow),
                footer, null, cancellation);
        }

        bool aboveBottom = HasOwnControl(scrollScope, ReplyButton("Scroll to bottom"));
        footer = FinalFooterAfter(message);
        if (aboveBottom && footer == null)
            return new ReplyLookupResult(null, failure: ReadReason.ReplyNotVerified);

        return ReadCompletedRow(window, document, feed, codeTab, text, Tree.GetNextSibling(author),
            footer, aboveBottom ? null : feed, cancellation);
    }

    private static AutomationElement DetachedReplyRow(AutomationElement latest, out AutomationElement footer)
    {
        footer = null;
        var wrapper = Tree.GetNextSibling(latest);
        if (wrapper == null || wrapper.Current.ControlType != ControlType.Group)
            return null;

        var row = Tree.GetFirstChild(wrapper);
        if (row == null || row.Current.ControlType != ControlType.Group || !HasClass(row, "group/message-row") ||
            Tree.GetNextSibling(row) != null) return null;

        footer = FinalFooterAfter(wrapper);
        return footer == null ? null : row;
    }

    private static AutomationElement FinalFooterAfter(AutomationElement row)
    {
        var next = Tree.GetNextSibling(row);
        return next != null && next.Current.ControlType == ControlType.Group && Tree.GetNextSibling(next) == null
            ? next : null;
    }

    private static ReplyLookupResult ReadCompletedRow(IntPtr window, AutomationElement document,
        AutomationElement feed, SelectionItemPattern codeTab, TextPattern text, AutomationElement firstChild,
        AutomationElement footer, AutomationElement visibleActionScope, CancellationToken cancellation,
        AutomationElement projectWrapper = null)
    {
        var paragraphs = new StringBuilder();
        var links = new List<Tuple<int, int>>();
        TextPatternRange firstParagraph = null;
        TextPatternRange lastParagraph = null;
        TextPatternRange lastTable = null;
        for (var child = firstChild; child != null; child = Tree.GetNextSibling(child))
        {
            cancellation.ThrowIfCancellationRequested();
            var type = child.Current.ControlType;
            if (type == ControlType.ToolBar || type == ControlType.StatusBar || type == ControlType.Button ||
                type == ControlType.Document ||
                HasClass(child, "sr-only") || HasClass(child, "group/status")) continue;
            var first = Tree.GetFirstChild(child);
            if (HasClass(child, "contents") && first != null && HasClass(first, "group/status")) continue;

            var range = text.RangeFromChild(child);
            if (range == null) continue;
            string rendered = range.GetText(-1);
            var localLinks = new List<Tuple<int, int>>();
            bool containsTable;
            string paragraph = ActiveReply.ProjectNarrationControls(document, text, range, rendered, true, localLinks, out containsTable);
            if (containsTable) lastTable = range;
            string trimmed = paragraph.Trim();
            if (trimmed.Length == 0) continue;
            if (paragraphs.Length != 0) paragraphs.Append("\n\n");
            int leading = paragraph.Length - paragraph.TrimStart().Length;
            foreach (var link in localLinks)
            {
                int start = Math.Max(link.Item1, leading);
                int end = Math.Min(link.Item1 + link.Item2, leading + trimmed.Length);
                if (end > start) links.Add(Tuple.Create(paragraphs.Length + start - leading, end - start));
            }
            paragraphs.Append(trimmed);
            if (firstParagraph == null) firstParagraph = range;
            lastParagraph = range;
        }

        // A completed table-only answer is silent and must still block older replies.
        var completionAnchor = lastParagraph ?? lastTable;
        if (completionAnchor == null) return new ReplyLookupResult(null, failure: ReadReason.NoCompletedReply);

        // Projects exposes Copy on its own message toolbar. Regular Code replies
        // retain the Copy and Read aloud checks, including the adjacent final footer.
        bool complete = projectWrapper != null
            ? HasCompletedActions(projectWrapper, text, completionAnchor, requireVisible: false, projectToolbar: true)
            : HasCompletedActions(footer, text, completionAnchor, requireVisible: false) ||
                HasCompletedActions(visibleActionScope, text, completionAnchor, requireVisible: true);
        if (!complete) return new ReplyLookupResult(null, failure: ReadReason.NoCompletedReply);
        cancellation.ThrowIfCancellationRequested();
        if (lastParagraph == null) return new ReplyLookupResult(null, failure: ReadReason.NoReadableText);
        var body = firstParagraph.Clone();
        body.MoveEndpointByRange(TextPatternRangeEndpoint.End, lastParagraph, TextPatternRangeEndpoint.End);
        string reply = NarrationLinks.Mask(paragraphs.ToString(), links).Trim();
        var sections = ReadingSections.Split(reply, true);
        if (sections.Count == 0) return new ReplyLookupResult(null, failure: ReadReason.NoReadableText);
        var page = new PageReply(window, document.Current.Name, reply, document, body, body.GetText(-1),
            viewIsCurrent: () => codeTab.Current.IsSelected && !feed.Current.IsOffscreen, excludeEmbeddedDocuments: true);
        return new ReplyLookupResult(reply, page: page, sections: sections);
    }

    private static Dictionary<ClaudePane, AutomationElement> VisiblePanes(AutomationElement document,
        out SelectionItemPattern codeTab)
    {
        var panes = new Dictionary<ClaudePane, AutomationElement>();
        codeTab = null;
        if (document == null) return panes;
        var code = document.FindAll(TreeScope.Descendants, new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.RadioButton),
            new PropertyCondition(AutomationElement.NameProperty, "Code"),
            new PropertyCondition(AutomationElement.IsOffscreenProperty, false)));
        object selection;
        if (code.Count != 1 || ActiveReply.HasDocumentParent(code[0], document) ||
            !code[0].TryGetCurrentPattern(SelectionItemPattern.Pattern, out selection)) return panes;
        codeTab = (SelectionItemPattern)selection;
        if (!codeTab.Current.IsSelected) return panes;

        var feeds = document.FindAll(TreeScope.Descendants, new AndCondition(
            new PropertyCondition(AutomationElement.LocalizedControlTypeProperty, "feed"),
            new OrCondition(new PropertyCondition(AutomationElement.NameProperty, Transcript),
                new PropertyCondition(AutomationElement.NameProperty, ThreadTranscript)),
            new PropertyCondition(AutomationElement.IsOffscreenProperty, false)));
        foreach (AutomationElement feed in feeds)
        {
            if (ActiveReply.HasDocumentParent(feed, document)) continue;
            var pane = feed.Current.Name == Transcript ? ClaudePane.ProjectChat : ClaudePane.SideThread;
            if (panes.ContainsKey(pane))
            {
                panes.Clear();
                break;
            }
            panes.Add(pane, feed);
        }
        return panes;
    }

    private static ClaudePane SelectPane(AutomationElement document, Dictionary<ClaudePane, AutomationElement> panes,
        ClaudePane requested, AutomationElement focused)
    {
        if (requested != ClaudePane.None) return requested;
        if (panes.Count == 0) return ClaudePane.None;
        if (panes.Count == 1) return panes.Keys.First();
        return PaneForFocus(document, panes, focused);
    }

    internal static ClaudePane PaneForFocus(AutomationElement document, AutomationElement focused)
    {
        SelectionItemPattern codeTab;
        return SelectPane(document, VisiblePanes(document, out codeTab), ClaudePane.None, focused);
    }

    private static ClaudePane PaneForFocus(AutomationElement document, Dictionary<ClaudePane, AutomationElement> panes,
        AutomationElement focused)
    {
        var main = panes[ClaudePane.ProjectChat];
        var thread = panes[ClaudePane.SideThread];
        var mainBoundary = PaneBoundary(document, main, thread);
        var threadBoundary = PaneBoundary(document, thread, main);
        for (var node = focused; node != null && !node.Equals(document); node = Tree.GetParent(node))
        {
            if (node.Equals(mainBoundary)) return ClaudePane.ProjectChat;
            if (node.Equals(threadBoundary)) return ClaudePane.SideThread;
        }
        return ClaudePane.Choose;
    }

    private static AutomationElement PaneBoundary(AutomationElement document, AutomationElement feed,
        AutomationElement otherFeed)
    {
        var shared = new HashSet<AutomationElement>();
        for (var node = otherFeed; node != null && !node.Equals(document); node = Tree.GetParent(node))
            shared.Add(node);
        var boundary = feed;
        for (var node = Tree.GetParent(feed); node != null && !node.Equals(document) && !shared.Contains(node);
            node = Tree.GetParent(node)) boundary = node;
        return boundary;
    }

    private static AutomationElement LatestMessage(AutomationElement feed)
    {
        return MessagesNewestFirst(feed).FirstOrDefault();
    }

    private static IEnumerable<AutomationElement> MessagesNewestFirst(AutomationElement feed)
    {
        var messages = feed.FindAll(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.LocalizedControlTypeProperty, "article"));
        for (int index = messages.Count - 1; index >= 0; index--)
        {
            var message = messages[index];
            if (!ActiveReply.HasDocumentParent(message, feed) &&
                (IsNumberedMessage(message) || FindProjectMessageRow(message) != null)) yield return message;
        }
    }

    private static bool IsNumberedMessage(AutomationElement article)
    {
        return article.Current.Name.StartsWith("Message ", StringComparison.Ordinal);
    }

    private static AutomationElement FindProjectMessageRow(AutomationElement message)
    {
        // Claude Projects can put a divider before the message wrapper.
        var row = Tree.GetFirstChild(message);
        while (row != null && row.Current.ControlType == ControlType.Separator)
            row = Tree.GetNextSibling(row);
        return row != null && row.Current.ControlType == ControlType.Group &&
            HasClass(row, "group/message-row") && HasClass(row, "group/msg") ? row : null;
    }

    private static AutomationElement AssistantAuthor(AutomationElement row)
    {
        if (row == null || !HasClass(row, "group/message-row")) return null;
        var author = Tree.GetFirstChild(row);
        return author != null && HasClass(author, "sr-only") &&
            author.Current.Name.StartsWith("Claude responded", StringComparison.Ordinal) ? author : null;
    }

    private static AutomationElement ProjectAssistantRow(AutomationElement wrapper)
    {
        AutomationElement result = null;
        for (var child = Tree.GetFirstChild(wrapper); child != null; child = Tree.GetNextSibling(child))
        {
            if (child.Current.ControlType != ControlType.Group || AssistantAuthor(child) == null) continue;
            if (result != null) return null;
            result = child;
        }
        return result;
    }

    private static bool HasCompletedActions(AutomationElement scope, TextPattern text, TextPatternRange lastParagraph,
        bool requireVisible, bool projectToolbar = false)
    {
        if (scope == null) return false;
        var bars = scope.FindAll(projectToolbar ? TreeScope.Children : TreeScope.Descendants, new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ToolBar),
            new PropertyCondition(AutomationElement.NameProperty, "Message actions"),
            new PropertyCondition(AutomationElement.IsEnabledProperty, true)));
        foreach (AutomationElement bar in bars)
        {
            if ((requireVisible && bar.Current.IsOffscreen) || ActiveReply.HasDocumentParent(bar, scope)) continue;
            var range = text.RangeFromChild(bar);
            if (range == null || range.CompareEndpoints(TextPatternRangeEndpoint.Start, lastParagraph, TextPatternRangeEndpoint.End) < 0)
                continue;
            if (HasOwnControl(bar, ReplyButton("Copy", requireVisible)) &&
                (projectToolbar || HasOwnControl(bar, new OrCondition(ReplyButton("Read aloud", requireVisible),
                    ReplyButton("Stop reading aloud", requireVisible)))))
                return true;
        }
        return false;
    }

    private static bool HasOwnControl(AutomationElement scope, Condition condition)
    {
        return scope.FindAll(TreeScope.Descendants, condition).Cast<AutomationElement>()
            .Any(control => !ActiveReply.HasDocumentParent(control, scope));
    }

    private static Condition ReplyButton(string name, bool requireVisible = true)
    {
        Condition button = new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
            new PropertyCondition(AutomationElement.NameProperty, name),
            new PropertyCondition(AutomationElement.IsEnabledProperty, true));
        return requireVisible ? new AndCondition(button,
            new PropertyCondition(AutomationElement.IsOffscreenProperty, false)) : button;
    }

    private static bool HasClass(AutomationElement node, string name)
    {
        return (" " + node.Current.ClassName + " ").Contains(" " + name + " ");
    }
}
