using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Automation;
using System.Windows.Automation.Text;
using System.Windows.Forms;
using Rect = System.Windows.Rect;

// A single physical-pixel crop tied to one open Codex conversation and scroll position.
// All UI Automation calls are made on the reader's page worker.
internal sealed class ScreenshotViewport
{
    private readonly ChatTarget target;
    private readonly AutomationElement document;
    private readonly AutomationElement region;
    private readonly AutomationElement conversation;
    private readonly AssistantTurn turn;
    private readonly AutomationElement footer;
    private readonly ScrollPattern scroll;
    private readonly Rectangle viewport;
    private readonly Rectangle message;
    private readonly double viewSize;
    private string capturedText;
    private Rect[] capturedLines;
    private IntPtr sentenceOverlay;
    private IntPtr wordOverlay;
    internal readonly double ScrollPosition;
    internal readonly Rectangle Bounds;

    private static readonly Condition Visible = new PropertyCondition(AutomationElement.IsOffscreenProperty, false);
    private static readonly Condition NamedConversation = new AndCondition(
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Group),
        new PropertyCondition(AutomationElement.NameProperty, "Conversation"));
    private static readonly Condition ConversationAndCovers = new AndCondition(Visible, new OrCondition(
        NamedConversation,
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document),
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit),
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Menu),
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Window),
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ToolTip)));

    private ScreenshotViewport(ChatTarget target, AutomationElement document, AutomationElement region,
        AutomationElement conversation, AssistantTurn turn, AutomationElement footer)
    {
        this.target = target;
        this.document = document;
        this.region = region;
        this.conversation = conversation;
        this.turn = turn;
        this.footer = footer;
        object provider;
        if (region.TryGetCurrentPattern(ScrollPattern.Pattern, out provider)) scroll = (ScrollPattern)provider;
        GetScrollState(out ScrollPosition, out viewSize);
        viewport = VisibleBounds();
        message = turn.VisibleBounds(viewport);
        Bounds = ClearBounds(message, IntPtr.Zero, IntPtr.Zero);
    }

    internal static ScreenshotViewport Find(IntPtr window, string title)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(title) || window != Native.GetForegroundWindow() || !Native.IsCodexWindow(window))
                return null;
            var target = ChatTarget.Capture(window);
            if (target == null || target.Title != title) return null;
            var document = ActiveReply.OpenDocument(window);
            if (document == null || document.Current.Name != title) return null;

            var conversations = InDocument(document, new AndCondition(Visible, NamedConversation)).ToList();
            var editors = InDocument(document, new AndCondition(Visible,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit)))
                .Where(element => HasClass(element, "ProseMirror")).ToList();
            if (conversations.Count > 1 || editors.Count > 1) return null;
            var conversation = conversations.FirstOrDefault();
            var editor = editors.FirstOrDefault();
            if (editor != null && editor.Current.IsPassword) return null;
            var turn = AssistantTurn.NewestCompleted(document);
            if (turn == null) return null;
            var region = TranscriptRegion(document, turn.Group) ?? conversation;
            if (region == null || region.Current.IsOffscreen) return null;
            var authorPath = Ancestors(turn.Group, document).ToList();
            if (!authorPath.Contains(region)) return null;
            if (conversation != null && !Ancestors(region, document).Contains(conversation) &&
                !Ancestors(conversation, document).Contains(region)) return null;

            AutomationElement footer = null;
            if (editor != null)
            {
                // The branch leading only to the editor includes its sticky toolbar and any
                // attachments. Clipping at the edit field itself would leave those in the crop.
                foreach (var element in Ancestors(editor, document))
                {
                    if (element.Equals(region) || authorPath.Contains(element)) break;
                    footer = element;
                }
                if (footer == null) return null;
            }
            var result = new ScreenshotViewport(target, document, region, conversation, turn, footer);
            return result.Bounds.Width >= 60 && result.Bounds.Height >= 24 && result.IsCurrent() ? result : null;
        }
        catch (Exception error) { if (!ProviderUnavailable(error)) throw; return null; }
    }

    private static IEnumerable<AutomationElement> InDocument(AutomationElement document, Condition condition)
    {
        foreach (AutomationElement item in document.FindAll(TreeScope.Descendants, condition))
            if (!ActiveReply.HasDocumentParent(item, document)) yield return item;
    }

    private static IEnumerable<AutomationElement> Ancestors(AutomationElement start, AutomationElement document)
    {
        for (var element = start; element != null && !element.Equals(document);
            element = TreeWalker.RawViewWalker.GetParent(element)) yield return element;
    }

    private static AutomationElement TranscriptRegion(AutomationElement document, AutomationElement anchor)
    {
        foreach (var element in Ancestors(anchor, document))
            if (element.Current.ControlType == ControlType.Group &&
                HasClass(element, "thread-scroll-container"))
                return element;
        return null;
    }

    private static bool HasClass(AutomationElement element, string name)
    {
        return (element.Current.ClassName ?? "").Split(' ').Contains(name);
    }

    private static bool ProviderUnavailable(Exception error)
    {
        return error is ElementNotAvailableException || error is InvalidOperationException ||
            error is ArgumentException || error is System.Runtime.InteropServices.COMException;
    }

    internal bool Matches(ChatTarget other) { return ChatTarget.Same(target, other); }

    internal void SetOverlays(IntPtr sentence, IntPtr word)
    {
        sentenceOverlay = sentence;
        wordOverlay = word;
    }

    internal bool SameReply(ScreenshotViewport other)
    {
        return other != null && Matches(other.target) && turn.Same(other.turn);
    }

    private void GetScrollState(out double position, out double size)
    {
        position = ScrollPattern.NoScroll;
        size = 100;
        if (scroll == null) return;
        var state = scroll.Current;
        if (!state.VerticallyScrollable) return;
        position = state.VerticalScrollPercent;
        size = state.VerticalViewSize;
    }

    private Rectangle VisibleBounds()
    {
        if (region.Current.IsOffscreen || document.Current.IsOffscreen) return Rectangle.Empty;
        var bounds = Rect.Intersect(region.Current.BoundingRectangle, document.Current.BoundingRectangle);
        if (conversation != null)
        {
            if (conversation.Current.IsOffscreen) return Rectangle.Empty;
            bounds.Intersect(conversation.Current.BoundingRectangle);
        }
        if (footer != null && !footer.Current.IsOffscreen)
        {
            var cover = footer.Current.BoundingRectangle;
            if (bounds.IntersectsWith(cover))
            {
                if (cover.Top <= bounds.Top) return Rectangle.Empty;
                bounds = ConversationViewport.ClipAboveComposer(bounds, cover.Top);
            }
        }
        if (bounds.IsEmpty || bounds.Width < 1 || bounds.Height < 1) return Rectangle.Empty;
        var pixels = Rectangle.FromLTRB((int)Math.Ceiling(bounds.Left), (int)Math.Ceiling(bounds.Top),
            (int)Math.Floor(bounds.Right), (int)Math.Floor(bounds.Bottom));
        return Rectangle.Intersect(pixels, Screen.FromRectangle(pixels).Bounds);
    }

    private Rectangle ClearBounds(Rectangle area, IntPtr sentence, IntPtr word)
    {
        if (area.IsEmpty) return Rectangle.Empty;
        // One cached query checks the mounted conversation identity along with embedded
        // documents and popups, including those opened after the frame was recognized.
        bool foundConversation = false;
        var cache = new CacheRequest();
        cache.Add(AutomationElement.ControlTypeProperty);
        cache.Add(AutomationElement.BoundingRectangleProperty);
        using (cache.Activate())
        foreach (AutomationElement element in document.FindAll(TreeScope.Descendants, ConversationAndCovers))
        {
            var info = element.Cached;
            if (info.ControlType == ControlType.Group)
            {
                if (element.Equals(conversation)) foundConversation = true;
                else if (!ActiveReply.HasDocumentParent(element, document)) return Rectangle.Empty;
                continue;
            }
            var box = info.BoundingRectangle;
            if (box.IsEmpty || box.Width <= 0 || box.Height <= 0) continue;
            var cover = Rectangle.FromLTRB((int)Math.Floor(box.Left), (int)Math.Floor(box.Top),
                (int)Math.Ceiling(box.Right), (int)Math.Ceiling(box.Bottom));
            area = Native.LargestUncovered(area, cover);
            if (area.IsEmpty) return Rectangle.Empty;
        }
        if (conversation != null && !foundConversation) return Rectangle.Empty;
        return Native.UncoveredAreaExcept(target.Window, area, sentence, word);
    }

    internal bool IsCurrent()
    {
        return Validate(sentenceOverlay, wordOverlay);
    }

    private bool Validate(IntPtr sentence, IntPtr word)
    {
        try
        {
            if (Native.GetForegroundWindow() != target.Window || ClearBounds(Bounds, sentence, word) != Bounds ||
                document.Current.Name != target.Title ||
                VisibleBounds() != viewport || turn.VisibleBounds(viewport) != message) return false;
            double position, size;
            GetScrollState(out position, out size);
            return ScrollPosition == position && viewSize == size &&
                Native.GetForegroundWindow() == target.Window;
        }
        catch (Exception error) { if (!ProviderUnavailable(error)) throw; return false; }
    }

    // Compare the completed answer itself, since line wrapping can change inside
    // an otherwise stationary conversation. Missing ranges require fresh OCR.
    internal bool CheckLayout(bool remember)
    {
        try
        {
            object provider;
            if (!document.TryGetCurrentPattern(TextPattern.Pattern, out provider)) return false;
            var range = turn.Body((TextPattern)provider);
            if (range == null) return false;
            string text = range.GetText(32001);
            if (string.IsNullOrEmpty(text) || text.Length > 32000) return false;
            var lines = range.GetBoundingRectangles();
            if (lines == null || lines.Length == 0) return false;
            if (remember)
            {
                capturedText = text;
                capturedLines = lines;
                return true;
            }
            return capturedText == text && capturedLines != null && capturedLines.SequenceEqual(lines);
        }
        catch (Exception error) { if (!ProviderUnavailable(error)) throw; return false; }
    }

    internal bool IsCaptureClear()
    {
        return Validate(IntPtr.Zero, IntPtr.Zero);
    }

    internal bool Scroll(int direction)
    {
        try
        {
            if (direction == 0 || scroll == null || !Matches(ChatTarget.Capture(target.Window)))
                return false;
            double position = ConversationViewport.ScrollPercent(ScrollPosition, viewSize,
                region.Current.BoundingRectangle.Height, Math.Sign(direction) * viewport.Height * 0.60);
            if (Math.Abs(position - ScrollPosition) < 0.000001 || !IsCurrent()) return false;
            scroll.SetScrollPercent(ScrollPattern.NoScroll, position);
            return true;
        }
        catch (Exception error) { if (!ProviderUnavailable(error)) throw; return false; }
    }

    // Chromium may flatten many user and assistant turns into the same accessibility
    // group. The ordered author marker and completed reply's own footer bound one turn.
    private sealed class AssistantTurn
    {
        internal readonly AutomationElement Group;
        private readonly AutomationElement author, copy, readAloud;
        private readonly int[] authorId, footerId;

        private AssistantTurn(AutomationElement group, AutomationElement author, AutomationElement copy,
            AutomationElement readAloud)
        {
            Group = group;
            this.author = author;
            this.copy = copy;
            this.readAloud = readAloud;
            authorId = author.GetRuntimeId();
            footerId = readAloud.GetRuntimeId();
        }

        internal TextPatternRange Body(TextPattern text)
        {
            var start = text.RangeFromChild(author);
            var end = text.RangeFromChild(copy);
            if (start == null || end == null) return null;
            start.MoveEndpointByRange(TextPatternRangeEndpoint.Start, start, TextPatternRangeEndpoint.End);
            start.MoveEndpointByRange(TextPatternRangeEndpoint.End, end, TextPatternRangeEndpoint.Start);
            return start;
        }

        internal bool Same(AssistantTurn other)
        {
            return authorId.Length != 0 && footerId.Length != 0 && authorId.SequenceEqual(other.authorId) &&
                footerId.SequenceEqual(other.footerId);
        }

        internal static AssistantTurn NewestCompleted(AutomationElement document)
        {
            var roles = new AndCondition(new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text),
                new OrCondition(Name("ChatGPT said:"), Name("You said:")));
            var buttons = new AndCondition(new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
                new OrCondition(Name("Copy"), Name("Read aloud"), Name("Stop reading aloud")));
            var cache = new CacheRequest();
            cache.Add(AutomationElement.NameProperty);
            using (cache.Activate())
            {
                var markers = document.FindAll(TreeScope.Descendants, new OrCondition(roles, buttons));
                AutomationElement readAloud = null, copy = null;
                for (int i = markers.Count - 1; i >= 0; i--)
                {
                    var element = markers[i];
                    string name = element.Cached.Name;
                    if (name == "Read aloud" || name == "Stop reading aloud")
                    {
                        readAloud = element;
                        copy = null;
                    }
                    else if (name == "Copy")
                    {
                        if (readAloud != null && copy == null) copy = element;
                    }
                    else
                    {
                        if (name == "ChatGPT said:" && copy != null)
                        {
                            var walker = TreeWalker.RawViewWalker;
                            var group = walker.GetParent(element);
                            if (group != null && !ActiveReply.HasDocumentParent(group, document))
                            {
                                if (!group.Equals(walker.GetParent(copy)) || !group.Equals(walker.GetParent(readAloud)))
                                    return null;
                                return new AssistantTurn(group, element, copy, readAloud);
                            }
                        }
                        readAloud = null;
                        copy = null;
                    }
                }
            }
            return null;
        }

        private static Condition Name(string name)
        {
            return new PropertyCondition(AutomationElement.NameProperty, name);
        }

        internal Rectangle VisibleBounds(Rectangle viewport)
        {
            return ClipToReply(viewport, Group.Current.BoundingRectangle, author.Current.BoundingRectangle,
                copy.Current.BoundingRectangle, readAloud.Current.BoundingRectangle);
        }
    }

    internal static Rectangle ClipToReply(Rectangle viewport, Rect group, Rect author, Rect copy, Rect readAloud)
    {
        if (viewport.IsEmpty || group.IsEmpty || author.IsEmpty || copy.IsEmpty || readAloud.IsEmpty ||
            author.Width <= 0 || author.Height <= 0 || copy.Width <= 0 || copy.Height <= 0 ||
            readAloud.Width <= 0 || readAloud.Height <= 0 || !copy.IntersectsWith(group) ||
            !readAloud.IntersectsWith(group) || !author.IntersectsWith(group)) return Rectangle.Empty;
        double top = Math.Max(group.Top, author.Top);
        double bottom = Math.Min(group.Bottom, Math.Min(copy.Top, readAloud.Top));
        if (bottom <= top || group.Width <= 0 ||
            Math.Abs(copy.Top - readAloud.Top) >= Math.Max(copy.Height, readAloud.Height)) return Rectangle.Empty;
        var turn = Rectangle.FromLTRB((int)Math.Ceiling(group.Left), (int)Math.Ceiling(top),
            (int)Math.Floor(group.Right), (int)Math.Floor(bottom));
        return Rectangle.Intersect(viewport, turn);
    }
}

