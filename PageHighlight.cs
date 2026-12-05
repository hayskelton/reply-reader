using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows.Automation;
using System.Windows.Automation.Text;
using System.Windows.Forms;

internal struct PageLocation
{
    internal Rectangle[] Sentence;
    internal Rectangle[] Word;
    internal string Problem;
    internal Rectangle SampleCrop;
    internal bool HasSentence { get { return Sentence != null && Sentence.Length != 0; } }
    internal bool HasWord { get { return Word != null && Word.Length != 0; } }
}

internal struct PageSection
{
    internal int Start;
    internal int End;
    internal bool HasWords { get { return End > Start; } }
}

// One verified automatic read. UI Automation calls run serially on a worker.
internal sealed class PageReply
{
    private const int TextLimit = 32000;
    internal readonly IntPtr Window;
    internal IList<string> Sections { get; set; }
    private readonly string title;
    private readonly string reply;
    private readonly bool selection;
    private readonly Func<bool> viewIsCurrent;
    private readonly bool excludeEmbeddedDocuments;
    private readonly Stopwatch retry = Stopwatch.StartNew();
    private long nextBind;
    private int failedBinds;
    private AutomationElement document;
    private TextPatternRange body;
    private string renderedText;
    private PageWords words;
    private ConversationViewport conversation;
    private PageSection[] sectionIndex;
    private int lastSection = -1;
    private PageSection[] sentences;
    private int lastSentence;
    private TextPatternRange sentenceRange;
    private long nextSentenceRangeAttempt;
    private int lastVisibleWord = -1;
    private readonly PageScrollRecovery scrollRecovery = new PageScrollRecovery();
    private string lastContext;
    private TextPatternRange wordRange;
    private int wordIndex;
    private TextPatternRange lastResolvedRange;
    private int lastResolvedOffset;

    internal PageReply(IntPtr window, string title, string reply, AutomationElement document,
        TextPatternRange body, string renderedText, bool selection = false, Func<bool> viewIsCurrent = null,
        bool excludeEmbeddedDocuments = false)
    {
        Window = window;
        this.title = title;
        this.reply = reply;
        this.selection = selection;
        this.viewIsCurrent = viewIsCurrent;
        this.excludeEmbeddedDocuments = excludeEmbeddedDocuments;
        this.document = document;
        this.body = body;
        this.renderedText = renderedText;
    }

    internal PageLocation Locate(int section, string[] context, Func<bool> canScroll = null)
    {
        var result = new PageLocation();
        try
        {
            if (Native.GetForegroundWindow() != Window || (viewIsCurrent != null && !viewIsCurrent())) return result;
            if (reply.Length > TextLimit)
                return new PageLocation { Problem = "The reply is too long for on-page highlighting." };
            if (body == null && !Bind())
                return new PageLocation { Problem = "Windows did not expose the reply text range." };
            if (string.IsNullOrEmpty(renderedText) || renderedText.Length > TextLimit)
                return new PageLocation { Problem = "The rendered reply text is empty or exceeds the on-page limit." };
            var view = document.Current;
            if (view.IsOffscreen || view.Name != title || body.GetText(renderedText.Length + 1) != renderedText)
            {
                body = null;
                return new PageLocation { Problem = "The visible reply changed during highlighting." };
            }
            if (words == null) IndexBody();
            if (section < 0 || section >= sectionIndex.Length) return result;

            PageSection span = sectionIndex[section];
            if (!span.HasWords)
                return new PageLocation { Problem = "The spoken section could not be matched to the rendered reply." };
            if (section != lastSection)
            {
                lastSection = section;
                sentences = words.Sentences(span);
                lastSentence = -1;
                sentenceRange = null;
                lastContext = null;
                wordRange = null;
                scrollRecovery.Reset();
            }
            int wordIndex = ResolveWord(context, span);
            int sentence = wordIndex < 0 ? Math.Max(0, lastSentence) :
                Array.FindIndex(sentences, candidate => candidate.Start <= wordIndex && wordIndex < candidate.End);
            if (sentence != lastSentence)
            {
                lastSentence = sentence;
                sentenceRange = null;
                nextSentenceRangeAttempt = 0;
            }
            if (sentence >= 0 && sentenceRange == null && retry.ElapsedMilliseconds >= nextSentenceRangeAttempt)
            {
                ResolveSentence(sentences[sentence], wordIndex);
            }

            bool useWord = context != null && wordRange != null;
            TextPatternRange anchor = useWord ? wordRange : sentenceRange;
            if (conversation == null && anchor != null)
                conversation = ConversationViewport.Find(document, anchor.GetEnclosingElement());

            var viewport = conversation == null ? view.BoundingRectangle : conversation.Bounds(view.BoundingRectangle);
            var wordBoxes = context == null ? null : ReadBounds(wordRange);
            var sentenceBoxes = ReadBounds(sentenceRange);
            result = LocateBounds(sentenceBoxes, wordBoxes, viewport, sentenceRange != null);
            if (sentenceRange != null && !result.HasSentence && result.HasWord &&
                retry.ElapsedMilliseconds >= nextSentenceRangeAttempt)
            {
                // A visible word with no sentence bounds can indicate a stale
                // composite range. Resolve it again from the verified reply.
                ResolveSentence(sentences[sentence], wordIndex);
                sentenceBoxes = ReadBounds(sentenceRange);
                result = LocateBounds(sentenceBoxes, wordBoxes, viewport, sentenceRange != null);
            }
            if (!useWord) anchor = sentenceRange;

            var anchorBoxes = useWord ? wordBoxes : sentenceBoxes;
            var anchorBox = anchorBoxes == null ? System.Windows.Rect.Empty :
                anchorBoxes.FirstOrDefault(box => box.Width > 0 && box.Height >= 4);
            double scrollDelta = conversation == null ? 0 : ConversationViewport.ScrollDelta(anchorBox, viewport);
            bool anchorVisible = useWord ? result.HasWord : result.HasSentence;
            int targetWord = useWord ? wordIndex : sentence >= 0 ? sentences[sentence].Start : -1;
            if (anchorVisible) lastVisibleWord = targetWord;
            if (anchor != null && (!anchorVisible || scrollDelta != 0) &&
                Native.GetForegroundWindow() == Window &&
                canScroll != null && canScroll())
            {
                int anchorOffset = words.At(targetWord).Index;
                if (scrollRecovery.TryScroll(anchorOffset, anchorVisible, retry.ElapsedMilliseconds))
                {
                    try
                    {
                        bool moved = scrollDelta != 0 && conversation.ScrollBy(scrollDelta);
                        if (!moved && !anchorVisible)
                        {
                            double recoveryDelta = conversation == null ? 0 :
                                conversation.OffscreenDelta(document, anchor, viewport);
                            if (recoveryDelta == 0 && conversation != null && !result.HasSentence && !result.HasWord)
                                recoveryDelta = conversation.HiddenTextDelta(document, body, anchor, viewport);
                            if (recoveryDelta == 0 && conversation != null && lastVisibleWord >= 0 &&
                                !result.HasSentence && !result.HasWord)
                            {
                                recoveryDelta = ConversationViewport.RecoveryStep(viewport.Height,
                                    targetWord.CompareTo(lastVisibleWord));
                            }
                            if (Native.GetForegroundWindow() == Window && canScroll() &&
                                (recoveryDelta == 0 || !conversation.ScrollBy(recoveryDelta)))
                            {
                                anchor.ScrollIntoView(true);
                            }
                        }
                    }
                    catch (InvalidOperationException)
                    {
                        result.Problem = "Windows could not scroll the reply into view.";
                        return result;
                    }
                    viewport = conversation == null ? document.Current.BoundingRectangle :
                        conversation.Bounds(document.Current.BoundingRectangle);
                    result = LocateBounds(ReadBounds(sentenceRange), context == null ? null : ReadBounds(wordRange),
                        viewport, sentenceRange != null);
                }
            }
            return Native.GetForegroundWindow() == Window && (viewIsCurrent == null || viewIsCurrent()) ? result : new PageLocation();
        }
        catch (Exception error)
        {
            // The provider can invalidate a range when the conversation is remounted.
            body = null;
            return new PageLocation { Problem = "Windows accessibility failed (" + error.GetType().Name + ")." };
        }
    }

    internal Rectangle GetSampleCrop(PageLocation location)
    {
        try
        {
            if (document == null || body == null || Native.GetForegroundWindow() != Window ||
                (viewIsCurrent != null && !viewIsCurrent()))
                return Rectangle.Empty;
            var view = document.Current;
            if (view.IsOffscreen || view.Name != title) return Rectangle.Empty;

            var viewport = conversation == null ? view.BoundingRectangle : conversation.Bounds(view.BoundingRectangle);
            var replyBounds = VisibleBounds(ReadBounds(body), viewport);
            if (replyBounds.Length == 0) return Rectangle.Empty;
            var visibleReply = replyBounds.Aggregate(Rectangle.Union);
            var focus = location.HasWord ? location.Word.Aggregate(Rectangle.Union) :
                location.HasSentence ? location.Sentence.Aggregate(Rectangle.Union) : Rectangle.Empty;
            var screen = focus.IsEmpty ? Screen.FromHandle(Window) : Screen.FromPoint(focus.Location);
            return PageSamples.Crop(Rectangle.Intersect(visibleReply, screen.Bounds), focus);
        }
        catch (Exception)
        {
            // The verified range can disappear while the conversation is remounted.
            return Rectangle.Empty;
        }
    }

    private int ResolveWord(string[] context, PageSection span)
    {
        if (context == null) return -1;
        string key = string.Join("\u001f", context);
        if (key == lastContext) return wordIndex;
        lastContext = key;
        wordIndex = words.FindWord(context, span);
        wordRange = null;
        if (wordIndex >= 0)
        {
            Match word = words.At(wordIndex);
            wordRange = RangeAt(word);
            if (wordRange != null)
            {
                lastResolvedRange = wordRange;
                lastResolvedOffset = word.Index;
            }
        }
        return wordIndex;
    }

    private void ResolveSentence(PageSection span, int cueWord)
    {
        sentenceRange = RangeForSpan(span, cueWord);
        // A different word cue may resolve a sentence that the previous cue couldn't.
        nextSentenceRangeAttempt = retry.ElapsedMilliseconds + (sentenceRange == null ? 100 : 500);
    }

    private TextPatternRange RangeForSpan(PageSection span, int cueWord)
    {
        Match start = words.At(span.Start);
        Match end = words.At(span.End - 1);
        int endOffset = end.Index + end.Length;
        string sentence = renderedText.Substring(start.Index, endOffset - start.Index);
        var range = SentenceFromCue(start.Index, endOffset, sentence, span, cueWord);
        if (range == null)
        {
            // Searching a complete literal also works when one of its words
            // has too many occurrences to locate on its own.
            range = body.FindText(sentence, false, false);
            if (!IsExactRange(range, start.Index, sentence))
            {
                range = body.FindText(sentence, true, false);
                if (!IsExactRange(range, start.Index, sentence)) range = null;
            }
        }
        if (range == null)
        {
            TextPatternRange first = RangeAt(start);
            TextPatternRange last = RangeAt(end);
            if (first == null || last == null) return null;
            range = first.Clone();
            range.MoveEndpointByRange(TextPatternRangeEndpoint.End, last, TextPatternRangeEndpoint.End);
            if (!IsExactRange(range, start.Index, sentence)) return null;
        }
        int punctuationEnd = endOffset;
        while (punctuationEnd < renderedText.Length && char.IsPunctuation(renderedText[punctuationEnd]))
            punctuationEnd++;
        if (punctuationEnd == endOffset) return range;
        var expanded = range.Clone();
        expanded.MoveEndpointByUnit(TextPatternRangeEndpoint.End, TextUnit.Character, punctuationEnd - endOffset);
        string expected = renderedText.Substring(start.Index, punctuationEnd - start.Index);
        return expanded.GetText(expected.Length + 1) == expected ? expanded : range;
    }

    private TextPatternRange SentenceFromCue(int start, int end, string sentence, PageSection span, int cueWord)
    {
        if (wordRange == null || cueWord < span.Start || cueWord >= span.End) return null;
        Match cue = words.At(cueWord);
        var range = wordRange.Clone();
        range.MoveEndpointByUnit(TextPatternRangeEndpoint.Start, TextUnit.Character, start - cue.Index);
        range.MoveEndpointByUnit(TextPatternRangeEndpoint.End, TextUnit.Character, end - cue.Index - cue.Length);
        return IsExactRange(range, start, sentence) ? range : null;
    }

    private bool IsExactRange(TextPatternRange range, int offset, string expected)
    {
        return range != null && range.GetText(expected.Length + 1) == expected && Offset(range, offset + 1) == offset;
    }

    private static System.Windows.Rect[] ReadBounds(TextPatternRange range)
    {
        return range == null ? null : range.GetBoundingRectangles();
    }

    internal static PageLocation LocateBounds(System.Windows.Rect[] sentence, System.Windows.Rect[] word,
        System.Windows.Rect viewport, bool sentenceResolved)
    {
        var location = new PageLocation {
            Sentence = VisibleBounds(sentence, viewport),
            Word = VisibleBounds(word, viewport)
        };
        if (location.HasSentence) return location;

        location.Problem = !sentenceResolved ? "Could not resolve the sentence text range." :
            sentence == null || sentence.Length == 0 ? "Windows returned no rectangles for the sentence text range." :
            "The sentence rectangles were outside the usable conversation viewport.";
        return location;
    }

    private static Rectangle[] VisibleBounds(System.Windows.Rect[] boxes, System.Windows.Rect viewport)
    {
        if (boxes == null || boxes.Length == 0 || viewport.IsEmpty) return Array.Empty<Rectangle>();
        return boxes.Select(box => System.Windows.Rect.Intersect(box, viewport))
            .Where(box => box.Width > 0 && box.Height >= 4).Select(ToRectangle).ToArray();
    }

    private static Rectangle ToRectangle(System.Windows.Rect box)
    {
        return Rectangle.FromLTRB((int)Math.Floor(box.Left), (int)Math.Floor(box.Top),
            (int)Math.Ceiling(box.Right), (int)Math.Ceiling(box.Bottom));
    }

    private bool Bind()
    {
        if (retry.ElapsedMilliseconds < nextBind) return false;
        // A saved reply the page renders differently may never bind, so each miss in a row
        // waits longer before asking the chat app again.
        nextBind = retry.ElapsedMilliseconds + (600 << Math.Min(failedBinds, 2));
        failedBinds++;
        words = null;
        scrollRecovery.Reset();
        if (selection || viewIsCurrent != null)
        {
            object pattern;
            if (document.Current.Name != title || !document.TryGetCurrentPattern(TextPattern.Pattern, out pattern))
                return false;
            var documentRange = ((TextPattern)pattern).DocumentRange;
            var first = documentRange.FindText(renderedText, false, false);
            var last = documentRange.FindText(renderedText, true, false);
            if (first != null && last != null && first.Compare(last) && first.GetText(renderedText.Length + 1) == renderedText)
                body = first;
        }
        else body = ActiveReply.FindOpenReply(Window, title, reply, out document, out renderedText);
        if (body != null) failedBinds = 0;
        return body != null;
    }

    private void IndexBody()
    {
        conversation = null;
        var speechText = renderedText;
        var alignmentText = renderedText;
        string saved = selection || viewIsCurrent != null ? null : reply;
        object pattern;
        if (document.TryGetCurrentPattern(TextPattern.Pattern, out pattern))
        {
            speechText = ActiveReply.MaskNarrationControls(document, (TextPattern)pattern, body, renderedText,
                excludeEmbeddedDocuments, selected: selection, savedReply: saved);
            if (saved != null)
                alignmentText = ActiveReply.ReadWithoutReplyButtons(document, (TextPattern)pattern, body, -1, renderedText);
        }
        else speechText = ActiveReply.MaskFileLinkLineLabels(saved, renderedText);
        string indexedText = ReadingSections.MaskRenderedMarkers(speechText, selected: selection);
        words = new PageWords(indexedText, saved, alignmentText);
        sectionIndex = words.IndexSections(Sections);
        lastSection = -1;
        sentenceRange = null;
        lastContext = null;
        wordRange = null;
        lastResolvedRange = null;
        lastVisibleWord = -1;
    }

    private TextPatternRange RangeAt(Match word)
    {
        if (lastResolvedRange != null && Math.Abs(lastResolvedOffset - word.Index) < 120)
        {
            if (lastResolvedOffset == word.Index) return lastResolvedRange;
            var nearby = SearchFrom(word, lastResolvedRange, lastResolvedOffset > word.Index);
            if (nearby != null) return nearby;
        }

        // Use the provider's character position when it agrees with the rendered string.
        var indexed = body.Clone();
        indexed.MoveEndpointByRange(TextPatternRangeEndpoint.End, indexed, TextPatternRangeEndpoint.Start);
        indexed.MoveEndpointByUnit(TextPatternRangeEndpoint.Start, TextUnit.Character, word.Index);
        indexed.MoveEndpointByUnit(TextPatternRangeEndpoint.End, TextUnit.Character, word.Length);
        if (AtOffset(indexed, word)) return indexed;

        // Some providers count embedded controls differently. Verify a literal's offset.
        var first = body.FindText(word.Value, false, false);
        if (first == null || AtOffset(first, word)) return first;
        var last = body.FindText(word.Value, true, false);
        if (last != null && AtOffset(last, word)) return last;

        // After a jump, use a nearby unique literal to narrow the range.
        for (Match anchor = words.After(word); anchor.Success && anchor.Index - word.Index < 100; anchor = anchor.NextMatch())
        {
            if (anchor.Length < 4 || renderedText.IndexOf(anchor.Value, StringComparison.Ordinal) != anchor.Index ||
                renderedText.LastIndexOf(anchor.Value, StringComparison.Ordinal) != anchor.Index) continue;
            var range = body.FindText(anchor.Value, false, false);
            if (range != null && AtOffset(range, anchor)) return SearchFrom(word, range, true);
        }
        return SearchFrom(word, first, false);
    }

    private TextPatternRange SearchFrom(Match word, TextPatternRange anchor, bool backward)
    {
        var search = body.Clone();
        var edge = backward ? TextPatternRangeEndpoint.End : TextPatternRangeEndpoint.Start;
        var inward = backward ? TextPatternRangeEndpoint.Start : TextPatternRangeEndpoint.End;
        search.MoveEndpointByRange(edge, anchor, inward);
        for (int attempt = 0; attempt < 8; attempt++)
        {
            var range = search.FindText(word.Value, backward, false);
            if (range == null) break;
            int offset = Offset(range, word.Index + 1);
            if (offset == word.Index && range.GetText(word.Length + 1) == word.Value) return range;
            if ((backward ? offset <= word.Index : offset >= word.Index) ||
                search.CompareEndpoints(edge, range, inward) == 0) break;
            search.MoveEndpointByRange(edge, range, inward);
        }
        return null;
    }

    private bool AtOffset(TextPatternRange range, Match word)
    {
        return range.GetText(word.Length + 1) == word.Value && Offset(range, word.Index + 1) == word.Index;
    }

    private int Offset(TextPatternRange range, int limit)
    {
        var prefix = body.Clone();
        prefix.MoveEndpointByRange(TextPatternRangeEndpoint.End, range, TextPatternRangeEndpoint.Start);
        return prefix.GetText(limit).Length;
    }
}

internal sealed class PageScrollRecovery
{
    private int lastOffset = -1;
    private long nextScroll;

    internal void Reset() { lastOffset = -1; }

    internal bool TryScroll(int offset, bool visible, long now)
    {
        // UI Automation can return before scrolling has settled, or the first
        // request can leave the target hidden. Only deduplicate visible anchors.
        if (now < nextScroll || (visible && offset == lastOffset)) return false;
        lastOffset = offset;
        nextScroll = now + 750;
        return true;
    }
}

internal sealed class ConversationViewport
{
    private readonly AutomationElement region;
    internal AutomationElement Element { get { return region; } }
    private readonly ScrollPattern scroll;
    private readonly AutomationElement composer;

    private ConversationViewport(AutomationElement region, ScrollPattern scroll, AutomationElement composer)
    {
        this.region = region;
        this.scroll = scroll;
        this.composer = composer;
    }

    internal static ConversationViewport Find(AutomationElement document, AutomationElement anchor)
    {
        var walker = TreeWalker.RawViewWalker;
        for (var element = anchor; element != null && !element.Equals(document); element = walker.GetParent(element))
        {
            // The accessibility tree includes tiny scrollable text nodes. Use the surrounding conversation region.
            var bounds = element.Current.BoundingRectangle;
            object pattern;
            if (element.Current.ControlType == ControlType.Group && bounds.Width >= 100 && bounds.Height >= 100 &&
                element.TryGetCurrentPattern(ScrollPattern.Pattern, out pattern) && ((ScrollPattern)pattern).Current.VerticallyScrollable)
            {
                return new ConversationViewport(element, (ScrollPattern)pattern, FindComposer(element, bounds));
            }
        }
        return null;
    }

    private static AutomationElement FindComposer(AutomationElement region, System.Windows.Rect viewport)
    {
        var edits = region.FindAll(TreeScope.Descendants, new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit),
            new PropertyCondition(AutomationElement.IsOffscreenProperty, false)));
        var walker = TreeWalker.RawViewWalker;
        foreach (AutomationElement edit in edits)
        {
            var child = edit;
            for (var parent = walker.GetParent(child); parent != null; parent = walker.GetParent(child))
            {
                if (parent.Equals(region))
                {
                    var bounds = child.Current.BoundingRectangle;
                    if (bounds.Top > viewport.Top && bounds.Left <= viewport.Left + 2 &&
                        bounds.Right >= viewport.Right - 2 && Math.Abs(bounds.Bottom - viewport.Bottom) <= 2)
                        return child;
                    break;
                }
                child = parent;
            }
        }
        return null;
    }

    internal bool IsNearBottom()
    {
        var info = scroll.Current;
        if (!info.VerticallyScrollable) return true;
        if (info.VerticalViewSize <= 0 || info.VerticalScrollPercent < 0) return false;
        double height = region.Current.BoundingRectangle.Height;
        double remaining = height * (100 / info.VerticalViewSize - 1) * (100 - info.VerticalScrollPercent) / 100;
        return height > 0 && remaining <= Math.Min(96, height * 0.1);
    }

    internal System.Windows.Rect Bounds(System.Windows.Rect document)
    {
        var viewport = System.Windows.Rect.Intersect(document, region.Current.BoundingRectangle);
        if (composer == null || composer.Current.IsOffscreen) return viewport;
        return ClipAboveComposer(viewport, composer.Current.BoundingRectangle.Top);
    }

    internal static System.Windows.Rect ClipAboveComposer(System.Windows.Rect viewport, double composerTop)
    {
        if (viewport.IsEmpty || composerTop <= viewport.Top || composerTop >= viewport.Bottom) return viewport;
        return new System.Windows.Rect(viewport.Left, viewport.Top, viewport.Width, composerTop - viewport.Top);
    }

    internal static double ScrollDelta(System.Windows.Rect anchor, System.Windows.Rect viewport)
    {
        if (viewport.IsEmpty || anchor.Width <= 0 || anchor.Height <= 0) return 0;
        if (anchor.Top < viewport.Top)
            return anchor.Top - (viewport.Top + viewport.Height * 0.25);
        double bottomMargin = Math.Min(96, viewport.Height * 0.15);
        if (anchor.Bottom >= viewport.Bottom - bottomMargin)
            return anchor.Top - (viewport.Top + viewport.Height * 0.60);
        return 0;
    }

    internal double OffscreenDelta(AutomationElement document, TextPatternRange target, System.Windows.Rect viewport)
    {
        object pattern;
        if (viewport.IsEmpty || viewport.Height < 40 ||
            !document.TryGetCurrentPattern(TextPattern.Pattern, out pattern)) return 0;

        // A text range can have valid endpoints even when it has no rectangles.
        var text = (TextPattern)pattern;
        double x = viewport.Left + viewport.Width / 2;
        TextPatternRange top = null, bottom = null;
        for (int sample = 1; sample <= 5; sample++)
        {
            double y = viewport.Top + viewport.Height * sample / 6;
            var point = text.RangeFromPoint(new System.Windows.Point(x, y));
            if (point == null) continue;
            if (top == null || point.CompareEndpoints(TextPatternRangeEndpoint.Start, top, TextPatternRangeEndpoint.Start) < 0)
                top = point;
            if (bottom == null || point.CompareEndpoints(TextPatternRangeEndpoint.Start, bottom, TextPatternRangeEndpoint.Start) > 0)
                bottom = point;
        }
        if (top == null || bottom == null ||
            top.CompareEndpoints(TextPatternRangeEndpoint.Start, bottom, TextPatternRangeEndpoint.Start) >= 0)
        {
            // Hit testing whitespace can return the same offset at every point.
            top = null;
            bottom = null;
            foreach (var range in text.GetVisibleRanges())
            {
                if (!range.GetBoundingRectangles().Any(box => System.Windows.Rect.Intersect(box, viewport).Height >= 4))
                    continue;
                if (top == null || range.CompareEndpoints(TextPatternRangeEndpoint.Start, top, TextPatternRangeEndpoint.Start) < 0)
                    top = range;
                if (bottom == null || range.CompareEndpoints(TextPatternRangeEndpoint.End, bottom, TextPatternRangeEndpoint.End) > 0)
                    bottom = range;
            }
            if (top == null || bottom == null) return 0;
        }
        return OffscreenDelta(viewport.Height,
            top.CompareEndpoints(TextPatternRangeEndpoint.Start, bottom, TextPatternRangeEndpoint.End),
            target.CompareEndpoints(TextPatternRangeEndpoint.End, top, TextPatternRangeEndpoint.Start),
            target.CompareEndpoints(TextPatternRangeEndpoint.Start, bottom, TextPatternRangeEndpoint.End));
    }

    internal static double OffscreenDelta(double height, int viewportOrder, int targetEndToTop, int targetStartToBottom)
    {
        if (viewportOrder >= 0) return 0;
        if (targetEndToTop <= 0) return RecoveryStep(height, -1);
        if (targetStartToBottom >= 0) return RecoveryStep(height, 1);
        return 0;
    }

    // Chromium sometimes reports no rectangles for an offscreen range and places every hit test
    // inside it. Its containing text element can still report an accurate offscreen position.
    private static readonly Condition TextElements = new OrCondition(
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text),
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.DataItem),
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.HeaderItem));

    internal double HiddenTextDelta(AutomationElement document, TextPatternRange body, TextPatternRange target,
        System.Windows.Rect viewport)
    {
        if (viewport.IsEmpty) return 0;
        var needle = target.GetText(64);
        object pattern;
        if (string.IsNullOrWhiteSpace(needle) || !document.TryGetCurrentPattern(TextPattern.Pattern, out pattern)) return 0;
        var text = (TextPattern)pattern;
        var cache = new CacheRequest();
        cache.Add(AutomationElement.NameProperty);
        cache.Add(AutomationElement.BoundingRectangleProperty);
        using (cache.Activate())
        {
            foreach (AutomationElement element in region.FindAll(TreeScope.Descendants, TextElements))
            {
                var info = element.Cached;
                var bounds = info.BoundingRectangle;
                if (bounds.IsEmpty || bounds.Height < 4 || bounds.Width <= 0 ||
                    (bounds.Bottom > viewport.Top && bounds.Top < viewport.Bottom) ||
                    string.IsNullOrEmpty(info.Name) || !info.Name.Contains(needle)) continue;
                TextPatternRange span;
                try { span = text.RangeFromChild(element); }
                catch (ArgumentException) { continue; }
                var start = TextPatternRangeEndpoint.Start;
                var end = TextPatternRangeEndpoint.End;
                if (span != null && span.CompareEndpoints(start, body, start) >= 0 &&
                    span.CompareEndpoints(end, body, end) <= 0 &&
                    span.CompareEndpoints(start, target, start) <= 0 && span.CompareEndpoints(end, target, end) >= 0)
                    return ScrollDelta(bounds, viewport);
            }
        }
        return 0;
    }

    internal static double RecoveryStep(double height, int direction)
    {
        return height > 0 ? height * 0.65 * Math.Sign(direction) : 0;
    }

    internal bool ScrollBy(double pixels)
    {
        var info = scroll.Current;
        double target = ScrollPercent(info.VerticalScrollPercent, info.VerticalViewSize,
            region.Current.BoundingRectangle.Height, pixels);
        if (!info.VerticallyScrollable || Math.Abs(target - info.VerticalScrollPercent) < 0.01) return false;
        scroll.SetScrollPercent(ScrollPattern.NoScroll, target);
        return true;
    }

    internal static double ScrollPercent(double position, double viewSize, double regionHeight, double pixels)
    {
        if (position < 0 || viewSize <= 0 || viewSize >= 100 || regionHeight <= 0) return position;
        double scrollableHeight = regionHeight * (100 / viewSize - 1);
        return Math.Max(0, Math.Min(100, position + pixels * 100 / scrollableHeight));
    }
}

internal sealed class PageWords
{
    private static readonly Regex Token = new Regex(@"[\p{L}\p{M}\p{N}][\p{L}\p{M}\p{N}\u2063]*(?:['’][\p{L}\p{M}\p{N}][\p{L}\p{M}\p{N}\u2063]*)*");
    private static readonly Regex FenceLine = new Regex(@"(?m)^\s*(?:`{3,}|~{3,})[^\r\n]*");
    private static readonly Regex SentenceEnd = new Regex(@"[.!?]+[""')\]\u2019\u201D]*(?=\s)");
    private static readonly HashSet<string> Abbreviations = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "mr", "mrs", "ms", "dr", "prof", "sr", "jr", "st", "vs", "etc", "fig", "no"
    };
    private readonly string text;
    private readonly List<Match> tokens = new List<Match>();
    private readonly List<string> keys = new List<string>();
    private readonly Dictionary<string, List<int>> positions = new Dictionary<string, List<int>>();

    internal PageWords(string text, string savedReply = null, string rendered = null)
    {
        this.text = text;
        int start = 0;
        foreach (int end in InlineWordBreaks(savedReply, rendered ?? text).Concat(new[] { text.Length }))
        {
            for (Match token = Token.Match(text, start, end - start); token.Success; token = token.NextMatch())
                tokens.Add(token);
            start = end;
        }
        foreach (Match token in tokens)
        {
            string key = Key(token.Value);
            List<int> occurrences;
            if (!positions.TryGetValue(key, out occurrences))
                positions.Add(key, occurrences = new List<int>());
            occurrences.Add(keys.Count);
            keys.Add(key);
        }
    }

    // Keep UI Automation offsets intact. Accept a missing separator only when the
    // entire rendered word stream agrees with the saved reply and its markup places it here.
    private static IList<int> InlineWordBreaks(string saved, string rendered)
    {
        if (saved == null) return Array.Empty<int>();
        char marker = ActiveReply.OptionalInlineSpace;
        string marked = ActiveReply.SpokenText(saved.Replace(marker, ' '), markOptionalSpaces: true);
        if (marked.IndexOf(marker) < 0) return Array.Empty<int>();
        rendered = ActiveReply.MaskFileLinkLineLabels(saved, rendered);
        var breaks = MatchInlineWordBreaks(marked, rendered);
        if (breaks != null) return breaks;
        // Some pages expose a code block's language in their text, others expose only its contents.
        string withoutFences = FenceLine.Replace(marked, "");
        return withoutFences == marked ? Array.Empty<int>() :
            MatchInlineWordBreaks(withoutFences, rendered) ?? Array.Empty<int>();
    }

    private static IList<int> MatchInlineWordBreaks(string marked, string rendered)
    {
        var breaks = new List<int>();
        Match authored = Token.Match(marked);
        foreach (Match visible in Token.Matches(rendered))
        {
            int end = visible.Index + visible.Length;
            int offset = visible.Index;
            while (offset < end)
            {
                if (!authored.Success || authored.Length > end - offset ||
                    string.CompareOrdinal(rendered, offset, marked, authored.Index, authored.Length) != 0)
                    return null;
                offset += authored.Length;
                int gap = authored.Index + authored.Length;
                authored = authored.NextMatch();
                if (offset == end) break;
                if (!authored.Success || authored.Index != gap + 1 || marked[gap] != ActiveReply.OptionalInlineSpace)
                    return null;
                breaks.Add(offset);
            }
        }
        return authored.Success ? null : breaks;
    }

    internal int Count { get { return tokens.Count; } }
    internal Match At(int index) { return tokens[index]; }
    internal Match After(Match word) { return Token.Match(text, word.Index + word.Length); }

    internal PageSection[] IndexSections(IList<string> sections)
    {
        if (sections == null) return new PageSection[0];
        var result = new PageSection[sections.Count];
        int cursor = 0;
        for (int section = 0; section < sections.Count; section++)
        {
            var expected = Token.Matches(FenceLine.Replace(sections[section], "")).Cast<Match>()
                .Select(word => Key(word.Value)).ToArray();
            List<int> starts;
            if (expected.Length == 0 || !positions.TryGetValue(expected[0], out starts)) continue;
            foreach (int start in starts)
            {
                if (start < cursor) continue;
                if (expected.Length <= 2 && start > cursor + 8) break;
                int end = start + expected.Length;
                if (end > keys.Count) break;
                int match = 1;
                while (match < expected.Length && keys[start + match] == expected[match]) match++;
                if (match != expected.Length) continue;
                result[section] = new PageSection { Start = start, End = end };
                cursor = end;
                break;
            }
        }
        return result;
    }

    internal PageSection[] Sentences(PageSection section)
    {
        var spans = new List<PageSection>();
        int start = section.Start;
        for (int next = start + 1; next < section.End; next++)
        {
            Match previous = tokens[next - 1];
            int end = previous.Index + previous.Length;
            string gap = text.Substring(end, tokens[next].Index - end);
            if (!SentenceEnd.IsMatch(gap)) continue;
            if (gap[0] == '.' && ((previous.Length == 1 && char.IsLetter(previous.Value[0])) || Abbreviations.Contains(previous.Value))) continue;
            spans.Add(new PageSection { Start = start, End = next });
            start = next;
        }
        if (start < section.End) spans.Add(new PageSection { Start = start, End = section.End });
        return spans.ToArray();
    }

    internal int FindWord(string[] context, PageSection section)
    {
        int center = context.Length / 2;
        List<int> candidates;
        if (!positions.TryGetValue(Key(context[center]), out candidates)) return -1;

        int best = -1, bestScore = section.HasWords ? -1 : 1;
        bool tied = false;
        foreach (int candidate in candidates)
        {
            if (section.HasWords && (candidate < section.Start || candidate >= section.End)) continue;
            int score = Neighbors(candidate, context, center, -1) + Neighbors(candidate, context, center, 1);
            if (score > bestScore)
            {
                best = candidate;
                bestScore = score;
                tied = false;
            }
            else if (score == bestScore) tied = true;
        }
        return tied ? -1 : best;
    }

    private int Neighbors(int index, string[] context, int center, int direction)
    {
        int count = 0;
        for (int position = center + direction; position >= 0 && position < context.Length; position += direction)
        {
            index += direction;
            if (index < 0 || index >= keys.Count || context[position] == null || keys[index] != Key(context[position])) break;
            count++;
        }
        return count;
    }

    private static string Key(string word) { return NarrationText.WithoutPadding(word).Replace('’', '\'').ToLowerInvariant(); }
}

internal sealed class PageHighlight : Form
{
    internal static readonly Color Tint = Color.FromArgb(129, 104, 240);
    internal const double SentenceOpacity = 0.22;
    internal const double WordOpacity = 0.46;
    private Rectangle[] visibleAreas;

    internal PageHighlight(bool word = false)
    {
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        BackColor = Tint;
        Opacity = word ? WordOpacity : SentenceOpacity;
    }

    protected override bool ShowWithoutActivation { get { return true; } }

    protected override CreateParams CreateParams
    {
        get
        {
            var parameters = base.CreateParams;
            const int layeredTransparentNoActivate = 0x08080020;
            parameters.ExStyle |= layeredTransparentNoActivate;
            return parameters;
        }
    }

    internal void Present(Rectangle[] areas)
    {
        if (visibleAreas == null || !visibleAreas.SequenceEqual(areas))
        {
            Rectangle bounds = areas.Aggregate(Rectangle.Union);
            var mask = new Region();
            mask.MakeEmpty();
            foreach (Rectangle area in areas)
            {
                var relative = area;
                relative.Offset(-bounds.X, -bounds.Y);
                mask.Union(relative);
            }
            Bounds = bounds;
            Region = mask;
            visibleAreas = areas;
        }
        if (!Visible) Show();
    }
}
