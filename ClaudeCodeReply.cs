using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows.Automation;
using System.Windows.Automation.Text;

internal static class ClaudeCodeReply
{
    private const string Transcript = "Chat messages";
    private static readonly TreeWalker Tree = TreeWalker.RawViewWalker;

    internal static ChatTarget CaptureTarget(IntPtr window)
    {
        var document = OpenDocument(window);
        var feed = CurrentFeed(document);
        if (feed == null) return null;
        var latest = LatestMessage(feed);
        int[] feedId = feed.GetRuntimeId();
        if (feedId == null || feedId.Length == 0 || !Native.CanReadWindow(window)) return null;
        int[] messageId = latest == null ? null : latest.GetRuntimeId();
        var identity = messageId == null ? feedId : feedId.Concat(messageId).ToArray();
        return new ChatTarget(window, "Claude Code", identity, isClaudeCode: true);
    }

    internal static ReplyLookupResult FindReply(IntPtr window, CancellationToken cancellation)
    {
        return ReadDocument(OpenDocument(window), cancellation, window);
    }

    private static AutomationElement OpenDocument(IntPtr window)
    {
        return Native.CanReadWindow(window) ? FindCodeDocument(AutomationElement.FromHandle(window)) : null;
    }

    internal static AutomationElement FindCaptureScope(IntPtr window, out AutomationElement document)
    {
        document = OpenDocument(window);
        return CurrentFeed(document);
    }

    internal static AutomationElement FindCodeDocument(AutomationElement root)
    {
        var documents = root.FindAll(TreeScope.Descendants, new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document),
            new PropertyCondition(AutomationElement.IsOffscreenProperty, false)));
        AutomationElement code = null;
        foreach (AutomationElement document in documents)
        {
            if (CurrentFeed(document) == null) continue;
            if (code != null) return null;
            code = document;
        }
        return code;
    }

    internal static ReplyLookupResult ReadDocument(AutomationElement document, CancellationToken cancellation,
        IntPtr window)
    {
        cancellation.ThrowIfCancellationRequested();
        SelectionItemPattern codeTab;
        var feed = CurrentFeed(document, out codeTab);
        if (feed == null) return new ReplyLookupResult(null, failure: ReadReason.NoCompletedReply);
        var latest = LatestMessage(feed);
        if (latest == null)
            return new ReplyLookupResult(null, failure: ReadReason.NoCompletedReply);
        var row = Tree.GetFirstChild(latest);
        var projectReply = IsProjectMessageRow(row) ? ProjectAssistantRow(row) : null;
        var author = AssistantAuthor(projectReply ?? row);
        if (author == null || (projectReply != null && !IsNumberedMessage(latest)))
            return new ReplyLookupResult(null, failure: ReadReason.NoCompletedReply);

        object pattern;
        if (!document.TryGetCurrentPattern(TextPattern.Pattern, out pattern))
            return new ReplyLookupResult(null, failure: ReadReason.AccessibilityUnavailable);
        var text = (TextPattern)pattern;

        if (projectReply != null)
            return ReadCompletedRow(window, document, feed, codeTab, text, Tree.GetNextSibling(author),
                null, null, cancellation, projectWrapper: row);

        AutomationElement footer;
        var detachedRow = DetachedReplyRow(latest, out footer);
        if (detachedRow != null)
        {
            // Claude can put the latest turn's prose in the next sibling and its actions
            // in the final footer. The other toolbars belong to earlier messages.
            return ReadCompletedRow(window, document, feed, codeTab, text, Tree.GetFirstChild(detachedRow),
                footer, null, cancellation);
        }

        bool aboveBottom = HasOwnControl(document, ReplyButton("Scroll to bottom"));
        footer = FinalFooterAfter(latest);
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
            string paragraph = ActiveReply.ProjectNarrationControls(document, text, range, rendered, true, localLinks);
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

        if (lastParagraph == null) return new ReplyLookupResult(null, failure: ReadReason.NoCompletedReply);

        // Projects exposes Copy on its own message toolbar. Regular Code replies
        // retain the Copy and Read aloud checks, including the adjacent final footer.
        bool complete = projectWrapper != null
            ? HasCompletedActions(projectWrapper, text, lastParagraph, requireVisible: false, projectToolbar: true)
            : HasCompletedActions(footer, text, lastParagraph, requireVisible: false) ||
                HasCompletedActions(visibleActionScope, text, lastParagraph, requireVisible: true);
        if (!complete) return new ReplyLookupResult(null, failure: ReadReason.NoCompletedReply);
        cancellation.ThrowIfCancellationRequested();
        var body = firstParagraph.Clone();
        body.MoveEndpointByRange(TextPatternRangeEndpoint.End, lastParagraph, TextPatternRangeEndpoint.End);
        string reply = NarrationLinks.Mask(paragraphs.ToString(), links).Trim();
        var sections = ReadingSections.Split(reply, true);
        if (sections.Count == 0) return new ReplyLookupResult(null, failure: ReadReason.NoReadableText);
        var page = new PageReply(window, document.Current.Name, reply, document, body, body.GetText(-1),
            viewIsCurrent: () => codeTab.Current.IsSelected && !feed.Current.IsOffscreen, excludeEmbeddedDocuments: true);
        return new ReplyLookupResult(reply, page: page, sections: sections);
    }

    private static AutomationElement CurrentFeed(AutomationElement document)
    {
        SelectionItemPattern codeTab;
        return CurrentFeed(document, out codeTab);
    }

    private static AutomationElement CurrentFeed(AutomationElement document, out SelectionItemPattern codeTab)
    {
        codeTab = null;
        if (document == null) return null;
        var code = document.FindAll(TreeScope.Descendants, new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.RadioButton),
            new PropertyCondition(AutomationElement.NameProperty, "Code"),
            new PropertyCondition(AutomationElement.IsOffscreenProperty, false)));
        object selection;
        if (code.Count != 1 || ActiveReply.HasDocumentParent(code[0], document) ||
            !code[0].TryGetCurrentPattern(SelectionItemPattern.Pattern, out selection)) return null;
        codeTab = (SelectionItemPattern)selection;
        if (!codeTab.Current.IsSelected) return null;

        var feeds = document.FindAll(TreeScope.Descendants, new AndCondition(
            new PropertyCondition(AutomationElement.LocalizedControlTypeProperty, "feed"),
            new PropertyCondition(AutomationElement.NameProperty, Transcript),
            new PropertyCondition(AutomationElement.IsOffscreenProperty, false)));
        return feeds.Count == 1 && !ActiveReply.HasDocumentParent(feeds[0], document) ? feeds[0] : null;
    }

    private static AutomationElement LatestMessage(AutomationElement feed)
    {
        var messages = feed.FindAll(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.LocalizedControlTypeProperty, "article"));
        for (int index = messages.Count - 1; index >= 0; index--)
        {
            var message = messages[index];
            if (!ActiveReply.HasDocumentParent(message, feed) &&
                (IsNumberedMessage(message) || IsProjectMessageRow(Tree.GetFirstChild(message)))) return message;
        }
        return null;
    }

    private static bool IsNumberedMessage(AutomationElement article)
    {
        return article.Current.Name.StartsWith("Message ", StringComparison.Ordinal);
    }

    private static bool IsProjectMessageRow(AutomationElement row)
    {
        return row != null && row.Current.ControlType == ControlType.Group &&
            HasClass(row, "group/message-row") && HasClass(row, "group/msg");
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
