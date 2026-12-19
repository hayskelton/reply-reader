using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using Pixel = System.Drawing.Point;
using Box = System.Drawing.Rectangle;

internal static class PageHighlightCheck
{
    private sealed class DelayedUi : System.Threading.SynchronizationContext
    {
        internal readonly Queue<Action> Frames = new Queue<Action>();
        public override void Post(System.Threading.SendOrPostCallback callback, object state)
        {
            Frames.Enqueue(() => callback(state));
        }
    }

    internal static int Verify(string reportPath)
    {
        var results = new List<string>();
        Check(results, "Paragraph play stays beside the hovered text and reachable across the gap.", ParagraphGeometry);
        Check(results, "Paragraph play starts at the verified occurrence, preserving filtered narration and thread identity.", ParagraphRead);
        Check(results, "A busy renderer uses the latest playhead and drops pending frames after stop.", () => {
            var ui = new DelayedUi();
            int clock = 0, painted = -1;
            using (var frames = new HighlightFrames(ui, () => painted = clock, false))
            {
                for (; clock < 50; clock++) frames.Request();
                if (ui.Frames.Count != 1) return false;
                ui.Frames.Dequeue()();
                if (painted != 50) return false;
                clock++;
                frames.Request();
            }
            ui.Frames.Dequeue()();
            return painted == 50 && ui.Frames.Count == 0;
        });
        Check(results, "Local lookahead prepares two seconds at 2x across short sections without playing ahead.", () => {
            var audio = new SpeechBuffer(5) { LocalTiming = new FollowAlong.LocalTimeline() };
            for (int i = 0; i < 20; i++)
            {
                if (i % 4 == 0) audio.BeginSection(i / 4);
                audio.LocalTiming.Marks.Add(new FollowAlong.TimedWord { Text = "word" + i, Start = i * .30, End = i * .30 + .29 });
                audio.Append(new byte[14400]);
            }
            using (var follow = new FollowAlong(audio))
            {
                int section;
                for (int i = 1; i <= 12; i++)
                {
                    var cue = follow.UpcomingWord(.01, 2, 0, i, out section);
                    if (cue.Context == null || cue.Context[4] != "word" + i || section != i / 4) return false;
                }
                return follow.UpcomingWord(.01, 2, 0, 19, out section).Context == null &&
                    follow.GetPageWordCue(.01, 2, 0).Context[4] == "word0" &&
                    follow.GetPageWordCue(3.61, 2, 3).Context[4] == "word12";
            }
        });
        Check(results, "Audio energy refines only anchored estimates and ignores flat audio.", () => {
            var envelope = new VoiceEnvelope();
            var samples = Enumerable.Repeat((short)2000, 16000).ToArray();
            Array.Clear(samples, 160 * 54, 160 * 2);
            envelope.Append(samples, samples.Length);
            var gap = new ScriptGap("We saw blue gold near home.");
            var before = gap.At("we", "saw", "near", "home", 0, 1, .53, 8, envelope);
            var after = gap.At("we", "saw", "near", "home", 0, 1, .56, 8, envelope);
            return before.Estimated && before.Context[4] == "blue" && after.Context[4] == "gold" &&
                Math.Abs(after.StartSeconds - .55) < .001 && envelope.Boundary(0, .2, .4) == .2 &&
                new VoiceEnvelope().Boundary(0, .5, 1) == .5 &&
                !gap.At("we", "saw", "near", "town", 0, 1, .56, 8, envelope).Estimated;
        });
        Check(results, "Extra position mapping uses only spare time before audio arrives.", () =>
            PageReply.CanPrepare(1199, 1200, () => false) && PageReply.CanPrepare(1700, 1200, () => true) &&
            !PageReply.CanPrepare(1700, 1200, () => false) && !PageReply.CanPrepare(3000, 1200, () => true) &&
            !PageReply.CanPrepare(1200, 1200, null));
        Check(results, "Emoji stay silent while numbers and original word offsets survive.", SilentEmoji);
        Check(results, "Native narration skips tables and keeps prose and highlight offsets.", CleanNarration);
        Check(results, "Draft headers stay silent and body highlights retain their original positions.", DraftHeaders);
        Check(results, "Narration keeps integrated link labels and action items, and skips only supporting citations.", LinkNarration);
        Check(results, "Only a unique short gap between two exact word pairs gets estimated timing.", () => {
            var gap = new ScriptGap("Please check red green blue before lunch.");
            var first = gap.At("please", "check", "before", "lunch", 1, 1.9, 1.01, 4);
            var last = gap.At("please", "check", "before", "lunch", 1, 1.9, 1.85, 4);
            if (!first.Estimated || first.Context[4] != "red" || last.Context[4] != "blue" || first.IsSameWord(last)) return false;
            if (gap.At("please", "check", "before", "lunch", 1, 1.2, 1.15, 4).Estimated ||
                gap.At("please", "check", "before", "lunch", 1, 3.6, 2, 4).Estimated ||
                gap.At("please", "check", "before", "lunch", 1, 1.9, 1.9, 4).Estimated) return false;
            foreach (var text in new[] { "Please check red green before lunch. Please check blue gray before lunch.",
                "Please check red. Green before lunch.", "Please check $42 today before lunch.",
                "Please check red green before dinner.", "Please check red green gray blue black before lunch." })
                if (new ScriptGap(text).At("please", "check", "before", "lunch", 1, 1.9, 1.3, 4).Context != null) return false;
            return true;
        });
        Check(results, "Split speech cues stay on one unique printed compound and never guess amounts.", () => {
            const string text = "Use the hotkey to open settings.";
            var words = new PageWords(text);
            var span = words.IndexSections(new[] { text })[0];
            const string amount = "Use the 270 to open settings.";
            var number = new PageWords(amount);
            return words.FindPageWord(new[] { null, "use", "the", "hot", "key", "to", "open" }, span) == 2 &&
                words.FindPageWord(new[] { "use", "the", "hot", "key", "to", "open", null }, span) == 2 &&
                words.FindPageWord(new[] { "use", "the", "[unk]", "key", "to", "open", null }, span) == 2 &&
                words.FindPageWord(new[] { "use", "the", "wrong", "key", "to", "open", null }, span) == -1 &&
                words.FindPageWord(new[] { "use", "the", "hot", "key", "to", "close", null }, span) == -1 &&
                number.FindPageWord(new[] { "use", "the", "[unk]", "seven", "to", "open", null },
                    number.IndexSections(new[] { amount })[0]) == -1;
        });
        Check(results, "Native lookahead handles revised cues and rejects stale or ambiguous positions.", () => {
            const string line = "The red kite passes the blue kite.";
            var words = new PageWords(line);
            var span = words.IndexSections(new[] { line })[0];
            var sentence = new[] { new System.Drawing.Rectangle(20, 20, 300, 18) };
            var boxes = Enumerable.Range(0, 7).Select(i => new[] {
                new System.Drawing.Rectangle(20 + i * 40, 20, 36, 18) }).ToArray();
            var map = new NativeWordFrame(words, 0, span, 0, boxes, sentence, 500);
            var cue = new[] { "the", "blue", "kite" };
            const string repeated = "The first kite was red. The first boat was red.";
            var duplicate = new PageWords(repeated);
            var repeatedSpan = duplicate.IndexSections(new[] { repeated })[0];
            if (duplicate.FindPageWord(new[] { "the", "first", "[unk]", "was", "red" }, repeatedSpan) != -1)
                return false;
            return map.Locate(0, cue, 540).Word[0] == boxes[5][0] &&
                map.Locate(0, new[] { "passes", "the", "blue" }, 555).Word[0] == boxes[4][0] &&
                !map.Locate(0, new[] { null, "kite", null }, 560).HasWord &&
                !map.Locate(0, new[] { "one", "blue", "two" }, 570).HasWord &&
                map.Locate(0, new[] { "kite", "passes", "[unk]", "blue", "kite" }, 570).Word[0] == boxes[4][0] &&
                !map.Locate(0, new[] { "passes", "[unk]", "blue" }, 570).HasWord &&
                !map.Locate(1, cue, 550).HasWord && !map.Locate(0, cue, 681).HasWord &&
                !map.Locate(0, null, 530).HasWord;
        });
        Check(results, "Chrome cues map to the original browser passage across sections.", ChromeWordMapCheck.Verify);
        Check(results, "Only complete unique phrases can prepare a differently rendered turn.", () => {
            const string line = "The harbor lights faded";
            var page = new PageWords("Toolbar " + line + " Footer");
            return page.UniqueSections(new[] { line, "different closing words" })[0].HasWords &&
                !page.UniqueSections(new[] { line, line })[0].HasWords &&
                !new PageWords(line + " " + line).UniqueSections(new[] { line })[0].HasWords &&
                !page.UniqueSections(new[] { "harbor lights" })[0].HasWords &&
                !new PageWords("Balance was -500 points").UniqueSections(new[] { "Balance was +500 points" })[0].HasWords;
        });
        Check(results, "A unique spoken phrase can recover a native word in a differently rendered paragraph.", () => {
            const string script = "The amber sails crossed the harbor as the afternoon breeze reached shore.";
            var speech = new PageWords(script);
            var span = speech.IndexSections(new[] { script })[0];
            var page = new PageWords(script.Replace("harbor as", "harbor toolbar as"));
            var cue = new[] { "the", "afternoon", "breeze", "reached", "shore" };
            int index = page.FindAnchoredWord(cue, speech, span);
            var layout = new PageReply.Layout { Words = page, Spoken = speech, SpokenSections = new[] { span },
                Sections = page.UniqueSections(new[] { script }) };
            if (!page.LayoutSpans(layout.Sections, true).Any(s => s.Start <= index && index < s.End)) return false;
            var box = new[] { new System.Drawing.Rectangle(10, 20, 30, 12) };
            layout.Positions[index] = new PageLocation { Word = box, Sentence = box };
            bool unresolved;
            var hit = layout.Lookup(0, cue, out unresolved);
            if (unresolved || !hit.HasWord || hit.HasSentence ||
                layout.Lookup(0, new[] { "only", "breeze", "matches" }, out unresolved).HasWord) return false;
            var repeated = new PageWords(script + " " + script);
            const string signed = "The variance was -500 points today";
            var numeric = new PageWords(signed);
            return index >= 0 && page.At(index).Value == "breeze" &&
                !page.IndexSections(new[] { script })[0].HasWords &&
                repeated.FindAnchoredWord(cue, speech, span) < 0 &&
                page.FindAnchoredWord(cue, repeated, span) < 0 &&
                new PageWords(signed.Replace("-500", "+500")).FindAnchoredWord(
                    new[] { "was", "500", "points" }, numeric, numeric.IndexSections(new[] { signed })[0]) < 0 &&
                page.FindAnchoredWord(new[] { "only", "breeze", "matches" }, speech, span) < 0;
        });
        Check(results, "A visual proof bridges delayed validation at 2x but rejects reflow, blank and stale frames.", TrackingChecks.Visual);
        Check(results, "Replay clips retain only verified lines, encrypt, reopen offline and expire after 30 days.", TrackingChecks.Replay);
        Check(results, "Ordered local cues cross added display labels only for a complete, unambiguous reply.", TrackingChecks.DisplayLabels);
        Check(results, "Hazel sample timings reject corrupt maps and track repeated words through chunk and section boundaries.", TrackingChecks.Hazel);
        Check(results, "A tinted letter interior counts with its marker while a separate neighboring marker stays ambiguous.", TrackingChecks.MarkerInterior);
        Check(results, "Replay timing accounts for delays and excludes pauses and seeks.", TrackingChecks.ReplayScoreCheck);
        Check(results, "Offline OCR on encrypted frames detects correct, adjacent and missing markers independently of the reported box.", TrackingChecks.ReplayPixels);
        Check(results, "Predictive scheduling prioritizes live and future positions without guessing or reverse scroll.", TrackingChecks.Predict);
        Check(results, "Sentence tint joins spaces in predictive and OCR boxes without crossing rows, columns or changing the current word.", TrackingChecks.SentenceWash);
        Check(results, "At 2x the next timed phrase recovers its exact occurrence after recognition fallback and a geometry miss.", TrackingChecks.Recovery);
        Check(results, "OCR maps visible words across viewports without guessing.", ScreenshotWordMapCheck.Verify);
        Check(results, "Screenshot tracking preserves word-only native hits and short speech gaps.", ScreenshotWordMapCheck.Playback);
        Check(results, "Page markers use physical pixels and restore the calling thread's DPI context.", PhysicalPageMarker);
        Check(results, "A quoted user message outside the assistant reply is excluded from its screenshot.", () => {
            var view = new System.Drawing.Rectangle(50, 100, 600, 500);
            var group = new Rect(50, -400, 600, 1800); // Chromium can flatten several turns into this group.
            var author = new Rect(60, 230, 1, 1);
            var copy = new Rect(75, 450, 20, 20);
            var read = new Rect(105, 450, 20, 20);
            return ScreenshotViewport.ClipToReply(view, group, author, copy, read) ==
                new System.Drawing.Rectangle(50, 230, 600, 220) &&
                ScreenshotViewport.ClipToReply(new System.Drawing.Rectangle(50, 100, 600, 80),
                    group, author, copy, read).IsEmpty;
        });
        Check(results, "A file link's rendered line badge preserves reply verification.", () => {
            const string reply = "Read [the guide](<C:/Docs/Guide.md:451>) before marking it done.";
            const string badge = "Read \uFFFC\nthe guide (line 451) before marking it done.";
            var words = new PageWords(ActiveReply.MaskFileLinkLineLabels(reply, badge));
            var span = words.IndexSections(new[] { "Read the guide before marking it done." })[0];
            return ActiveReply.MatchesRenderedReply(reply, badge) &&
                ActiveReply.MatchesRenderedReply(reply, "Read the guide before marking it done.") &&
                !ActiveReply.MatchesRenderedReply(reply, badge.Replace("451", "452")) &&
                !ActiveReply.MatchesRenderedReply(reply, badge.Replace("\uFFFC\n", "")) &&
                !ActiveReply.MatchesRenderedReply(reply, badge.Replace("marking", "calling")) &&
                span.HasWords && words.At(span.End - 1).Index == badge.IndexOf("done", StringComparison.Ordinal);
        });
        Check(results, "Windows can omit spaces beside bold text in the verified reply.", () => {
            const string reply = "Keep **Friday noon** for review. Ask **the lead** about it.";
            const string rendered = "Keep Friday noonfor review. Ask the leadabout it.";
            return ActiveReply.MatchesRenderedReply(reply, rendered) &&
                ActiveReply.MatchesRenderedReply(reply, "KeepFriday noonfor review. Ask the leadabout it.") &&
                !ActiveReply.MatchesRenderedReply(reply, rendered.Replace("for review", "forreview")) &&
                !ActiveReply.MatchesRenderedReply(reply, rendered.Replace("Friday", "Monday")) &&
                !ActiveReply.MatchesRenderedReply(reply, rendered + " A different ending.");
        });
        Check(results, "Spoken words joined at inline code and bold boundaries use their original page positions.", () => {
            const string reply = "A short `AGENTS.md` that points here. The **farm letter** sounds right.";
            const string rendered = "A short AGENTS.mdthat points here. The farm lettersounds right.";
            var words = new PageWords(rendered, reply);
            var sections = words.IndexSections(ReadingSections.Split(reply, true));
            if (sections.Length != 1 || !sections[0].HasWords) return false;
            foreach (var value in new[] { "md", "that", "letter", "sounds", "right" })
            {
                int index = words.FindWord(new[] { value }, sections[0]);
                if (index < 0 || words.At(index).Index != rendered.IndexOf(value, StringComparison.Ordinal) ||
                    words.At(index).Value != value) return false;
            }
            return true;
        });
        Check(results, "Unmarked joins and different replies cannot supply word breaks.", () => {
            const string reply = "The **farm letter** sounds right. Another line.";
            const string rendered = "The farm lettersounds right. Another line.";
            var sections = new[] { "The farm letter sounds right." };
            return !new PageWords(rendered).IndexSections(sections)[0].HasWords &&
                !new PageWords(rendered, "The farm letter sounds right. Another line.").IndexSections(sections)[0].HasWords &&
                !new PageWords(rendered.Replace("Another line", "Anotherline"), reply).IndexSections(sections)[0].HasWords &&
                !new PageWords(rendered.Replace("Another", "Different"), reply).IndexSections(sections)[0].HasWords;
        });
        Check(results, "A fenced code sample keeps inline word positions when the page omits its language label.", () => {
            const string reply = "Try `cash` flow.\n```text\nDone\n```";
            const string rendered = "Try cashflow.\nDone";
            var words = new PageWords(rendered, reply);
            var sections = words.IndexSections(ReadingSections.Split(reply, true));
            if (!ActiveReply.MatchesRenderedReply(reply, rendered) || sections.Length != 2 ||
                !sections[0].HasWords || !sections[1].HasWords) return false;
            int flow = words.FindWord(new[] { "flow" }, sections[0]);
            return flow >= 0 && words.At(flow).Index == rendered.IndexOf("flow", StringComparison.Ordinal) &&
                words.At(sections[1].Start).Index == rendered.IndexOf("Done", StringComparison.Ordinal) &&
                !new PageWords(rendered.Replace("Done", "Other"), reply)
                    .IndexSections(new[] { "Try cash flow." })[0].HasWords;
        });
        Check(results, "Literal backticks cannot authorize missing spaces in fenced code or plain text.", () =>
            !ActiveReply.MatchesRenderedReply("```sh\nprintf `get` more\n```", "printf getmore") &&
            !ActiveReply.MatchesRenderedReply(@"Use \`code` next.", "Use codenext."));
        Check(results, "Attempt crops exclude an overlapping window and skip a fully covered area.", () => {
            var area = new System.Drawing.Rectangle(0, 0, 800, 300);
            var overlap = new System.Drawing.Rectangle(550, 10, 100, 50);
            var cut = Native.LargestUncovered(area, overlap);
            return cut == new System.Drawing.Rectangle(0, 60, 800, 240) &&
                Native.LargestUncovered(area, area).IsEmpty &&
                Native.LargestUncovered(area, new System.Drawing.Rectangle(800, 0, 10, 20)) == area;
        });
        Check(results, "A blank area cannot verify that a page highlight is missing.", () => {
            using (var image = new System.Drawing.Bitmap(100, 28))
            using (var graphics = System.Drawing.Graphics.FromImage(image))
            {
                var box = new System.Drawing.Rectangle(68, 4, 22, 20);
                var expected = new[] { box };
                graphics.Clear(System.Drawing.Color.White);
                if (PageSampleCheck.Compare(image, expected, true) != PageSampleResult.Unverified) return false;
                graphics.FillRectangle(System.Drawing.Brushes.Black, box);
                if (PageSampleCheck.Compare(image, expected, true) != PageSampleResult.Unverified ||
                    PageSampleCheck.SentenceCheck(image, expected) != "unknown") return false;
                graphics.FillRectangle(System.Drawing.Brushes.White, 74, 11, 10, 6);
                return PageSampleCheck.Compare(image, expected, true) == PageSampleResult.Missing &&
                    PageSampleCheck.SentenceCheck(image, expected) == "missing";
            }
        });
        Check(results, "Claude Code strip checks distinguish a matching, missing, or misplaced highlight.", () => {
            using (var image = new System.Drawing.Bitmap(100, 28))
            using (var graphics = System.Drawing.Graphics.FromImage(image))
            using (var highlight = new System.Drawing.SolidBrush(ReaderTile.WordFill))
            {
                var word = new System.Drawing.Rectangle(8, 4, 22, 20);
                var expected = new[] { word };
                graphics.Clear(System.Drawing.Color.White);
                if (PageSampleCheck.CompareStrip(image, expected, true) != PageSampleResult.Missing ||
                    PageSampleCheck.CompareStrip(image, null, false) != PageSampleResult.NoWordCue) return false;
                graphics.FillRectangle(highlight, new System.Drawing.Rectangle(52, 4, 22, 20));
                if (PageSampleCheck.CompareStrip(image, expected, true) != PageSampleResult.WrongWord) return false;
                graphics.Clear(System.Drawing.Color.White);
                graphics.FillRectangle(highlight, word);
                return PageSampleCheck.CompareStrip(image, expected, true) == PageSampleResult.Matched;
            }
        });
        Check(results, "The same hidden sentence can be scrolled again after an ineffective first scroll.", () => {
            var recovery = new PageScrollRecovery();
            var viewport = new Rect(0, 0, 100, 80);
            var hidden = PageReply.LocateBounds(new Rect[0], null, viewport, true);
            int scrollAttempts = 0;
            foreach (long time in new long[] { 0, 749, 750 })
                if (recovery.TryScroll(42, hidden.HasSentence, time)) scrollAttempts++;
            Rect[] boxes = scrollAttempts == 2 ? new[] { new Rect(5, 20, 70, 12) } : new Rect[0];
            var afterScroll = PageReply.LocateBounds(boxes, null, viewport, true);
            return afterScroll.HasSentence;
        });
        Check(results, "The same visible sentence does not repeat a successful alignment.", () => {
            var recovery = new PageScrollRecovery();
            return recovery.TryScroll(42, true, 0) &&
                !recovery.TryScroll(42, true, 750);
        });
        Check(results, "A new target also respects the scroll cooldown.", () => {
            var recovery = new PageScrollRecovery();
            return recovery.TryScroll(42, false, 0) &&
                !recovery.TryScroll(43, false, 300) &&
                recovery.TryScroll(43, false, 750);
        });
        Check(results, "An unavailable sentence range preserves the verified word on page.", () => {
            var word = new Rect(5, 20, 30, 10);
            var location = PageReply.LocateBounds(null, new[] { word }, new Rect(0, 0, 100, 80), false);
            return location.HasWord && !location.HasSentence && location.Problem == "Could not resolve the sentence text range.";
        });
        Check(results, "An empty Windows result is distinct from bounds clipped by the composer.", () => {
            var viewport = ConversationViewport.ClipAboveComposer(new Rect(0, 0, 100, 100), 80);
            var empty = PageReply.LocateBounds(new Rect[0], null, viewport, true);
            var clipped = PageReply.LocateBounds(new[] { new Rect(0, 84, 80, 10) }, null, viewport, true);
            var visible = PageReply.LocateBounds(new[] { new Rect(0, 73, 80, 10) }, null, viewport, true);
            return !empty.HasSentence && empty.Problem == "Windows returned no rectangles for the sentence text range." &&
                !clipped.HasSentence && clipped.Problem == "The sentence rectangles were outside the usable conversation viewport." &&
                visible.HasSentence && visible.Sentence[0].Bottom == 80 && visible.Problem == null;
        });
        Check(results, "Targets outside the visible text can drive scrolling without rectangles.", () =>
            ConversationViewport.OffscreenDelta(800, -1, -1, -1) < 0 &&
            ConversationViewport.OffscreenDelta(800, -1, 1, 1) > 0 &&
            ConversationViewport.OffscreenDelta(800, -1, 1, -1) == 0 &&
            ConversationViewport.OffscreenDelta(800, 0, 1, 1) == 0);
        Check(results, "Opening alignment reveals just the chosen reply and leaves a visible opening near the top alone.", () => {
            var view = new Rect(10, 100, 600, 400);
            return ConversationViewport.OpeningDelta(new Rect(20, 116, 70, 20), view) == 0 &&
                ConversationViewport.OpeningDelta(new Rect(20, -700, 70, 20), view) == -824 &&
                ConversationViewport.OpeningDelta(new Rect(20, 440, 70, 20), view) == 316 &&
                ConversationViewport.OpeningDelta(Rect.Empty, view) == 0 &&
                ConversationViewport.OpeningDelta(new Rect(20, 98, 70, 20), view) < 0;
        });
        Check(results, "A sentence clipped at the top can be scrolled back below the edge.", () =>
            ConversationViewport.ScrollDelta(new Rect(5, 8, 60, 10), new Rect(0, 15, 100, 100)) < 0);
        Check(results, "A saved reply the page renders a little differently is still read.", () => {
            const string reply = "The **March close** is on track. Revenue rose 4.2 percent and [the ledger](C:/Books/ledger.xlsx) " +
                "ties to the bank. Two accruals are still open, and the audit request list goes out Friday. " +
                "I would hold the budget where it is until both accruals are booked.";
            const string rendered = "The March closeis on track. Revenue rose 4.2 percent and the ledger Copy table " +
                "ties to the bank. Two accruals are still open, and the audit request list goes out Friday. " +
                "I would hold the budget where it is until both accruals are booked.";
            double close = ActiveReply.Similarity(ActiveReply.NormalizeReply(reply), ActiveReply.NormalizeReply(rendered));
            double other = ActiveReply.Similarity(ActiveReply.NormalizeReply(reply),
                ActiveReply.NormalizeReply("A different chat about travel plans and the offsite agenda for next week."));
            return !ActiveReply.MatchesRenderedReply(reply, rendered) && close >= 0.8 && other < 0.2 &&
                ActiveReply.SavedReplySource(close, false, false) == "saved-similar" &&
                ActiveReply.Similarity("all done", "all done here") == 0 &&
                ActiveReply.Similarity("it is done", "yes it is done here") == 1;
        });
        Check(results, "A saved reply that is not on screen is read only for the chat the toolbar names.", () =>
            ActiveReply.SavedReplySource(0, true, true) == "saved-title" &&
            ActiveReply.SavedReplySource(0.79, false, true) == null &&
            ActiveReply.SavedReplySource(0, true, false) == null);
        Check(results, "An unfinished newer turn marks the saved reply as earlier.", () => {
            Func<string, string, string, Dictionary<string, object>> turn = (status, phase, text) =>
                new Dictionary<string, object> {
                    { "status", status },
                    { "items", new object[] { new Dictionary<string, object> {
                        { "type", "agentMessage" }, { "phase", phase }, { "text", text } } } }
                };
            var running = new Dictionary<string, object> { { "data", new object[] {
                turn("inProgress", "commentary", "Working on it."), turn("completed", "final_answer", "Done.") } } };
            var settled = new Dictionary<string, object> { { "data", new object[] {
                turn("completed", "commentary", "Checking."), turn("completed", "final_answer", "Done.") } } };
            bool earlier = false, current = false;
            return ActiveReply.NewestAnswer(running, ref earlier) == "Done." && earlier &&
                ActiveReply.NewestAnswer(settled, ref current) == "Done." && !current;
        });
        File.WriteAllLines(reportPath, results);
        return results.Exists(result => result.StartsWith("FAIL", StringComparison.Ordinal)) ? 1 : 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowRect { internal int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out WindowRect rect);
    [DllImport("user32.dll")] private static extern IntPtr GetThreadDpiAwarenessContext();
    [DllImport("user32.dll")] private static extern IntPtr GetWindowDpiAwarenessContext(IntPtr window);
    [DllImport("user32.dll")] private static extern int GetAwarenessFromDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")] private static extern bool AreDpiAwarenessContextsEqual(IntPtr first, IntPtr second);

    private static bool PhysicalPageMarker()
    {
        var original = GetThreadDpiAwarenessContext();
        System.Drawing.Rectangle[] screens;
        using (Native.PhysicalPixelScope.Enter())
            screens = System.Windows.Forms.Screen.AllScreens.Select(screen => screen.Bounds).ToArray();
        using (var marker = new PageHighlight(word: true))
            foreach (var screen in screens)
            {
                var expected = new System.Drawing.Rectangle(screen.Left + 123, screen.Top + 164, 72, 16);
                marker.Place(new[] { expected });
                if (marker.Visible || GetAwarenessFromDpiAwarenessContext(GetWindowDpiAwarenessContext(marker.Handle)) != 2 ||
                    !AreDpiAwarenessContextsEqual(original, GetThreadDpiAwarenessContext())) return false;
                WindowRect bounds;
                using (Native.PhysicalPixelScope.Enter())
                    if (!GetWindowRect(marker.Handle, out bounds)) return false;
                if (System.Drawing.Rectangle.FromLTRB(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom) != expected)
                    return false;
            }
        return screens.Length != 0;
    }

    private static void Check(List<string> results, string name, Func<bool> test)
    {
        results.Add((test() ? "PASS: " : "FAIL: ") + name);
    }

    private static bool ParagraphGeometry()
    {
        var rows = new[] { new Box(-600, 120, 340, 20), new Box(-600, 142, 140, 20) };
        var view = new Box(-800, 100, 700, 300);
        var point = new Pixel(-500, 150);
        var hit = ParagraphHit.FromRows(1, point, rows, view);
        if (hit == null || hit.Section != 1 || !view.Contains(hit.ButtonBounds) ||
            hit.ButtonBounds.IntersectsWith(hit.Bounds) || !hit.Contains(point) ||
            hit.Contains(new Pixel(-500, 190)) ||
            ParagraphHit.FromRows(1, new Pixel(-300, 150), rows, view) != null ||
            ParagraphHit.FromRows(1, point, rows, new Box(-600, 100, 340, 300)) != null) return false;
        var button = hit.ButtonBounds;
        for (int x = button.Left + button.Width / 2; x < point.X; x++)
            if (!hit.Contains(new Pixel(x, button.Top + button.Height / 2))) return false;
        var right = ParagraphHit.FromRows(1, point, rows, new Box(-600, 100, 500, 300));
        return right != null && right.ButtonBounds.Left >= right.Bounds.Right;
    }

    private static bool ParagraphRead()
    {
        const string text = "Same opening.\n\nMiddle.\n\nSame opening.\n\n| Hidden |\n|---|\n| Value |\n\nEnd here.";
        var window = new IntPtr(12);
        var chat = new ChatTarget(window, "Guide", new[] { 1 });
        var sections = ReadingSections.Split(text, true);
        Func<string, PageReply> page = id => new PageReply(window, "Guide", text, null, null, text) { CodexThreadId = id };
        var original = new ReplyLookupResult(text, page: page("thread"), target: chat, sections: sections);
        var point = new Pixel(200, 120);
        Func<int, ParagraphHit> hit = i => ParagraphHit.FromRows(i, point,
            new[] { new Box(150, 110, 170, 22) }, new Box(0, 0, 500, 500));
        var request = new ParagraphRequest(original, hit(2));
        var fresh = new ReplyLookupResult(text, page: page("thread"), target: chat, sections: sections) { Source = "saved-exact" };
        fresh.Page.PreparedLayout = new PageReply.Layout();
        var shifted = ParagraphHit.FromRows(2, point, new[] { new Box(150, 106, 170, 22) }, new Box(0, 0, 500, 500));
        if (request.Apply(fresh, null) != null || request.Apply(fresh, hit(0)) != null ||
            request.Apply(fresh, shifted) != null ||
            request.Apply(new ReplyLookupResult(text, page: page("thread"), target: chat), hit(2)) != null ||
            request.Apply(new ReplyLookupResult(text, page: page("thread"), target: chat, sections: new[] { "Changed." }), hit(2)) != null ||
            request.Apply(new ReplyLookupResult(text, page: page("thread"),
                target: new ChatTarget(window, "Guide", new[] { 1 }, true), sections: sections), hit(2)) != null ||
            request.Apply(new ReplyLookupResult(text, true, page("thread"), target: chat, sections: sections), hit(2)) != null ||
            request.Apply(new ReplyLookupResult(text, page: page("other"), target: chat, sections: sections), hit(2)) != null ||
            request.Apply(new ReplyLookupResult(text + " New.", page: page("thread"), target: chat, sections: sections), hit(2)) != null ||
            request.Apply(new ReplyLookupResult(text, page: page("thread"),
                target: new ChatTarget(window, "Guide", new[] { 2 }), sections: sections), hit(2)) != null) return false;
        var read = request.Apply(fresh, hit(2));
        return read != null && read.Page == fresh.Page && read.Target == chat && read.Source == "saved-exact" &&
            !read.Selected && read.Page.PreparedLayout == null && read.Sections.SequenceEqual(new[] { "Same opening.", "End here." }) &&
            read.Page.IndexNarration(new PageWords(ReadingSections.MaskRenderedMarkers(text)))[0].Start == 3;
    }

    private static bool DraftHeaders()
    {
        const string body = "Please confirm the balance.";
        foreach (string header in new[] {
            "**To** Alex Reed\\\n**Cc** Blair Lane\\\n**Subject** Re: Please confirm  \n\n",
            "To: Alex Reed\r\nCc: Blair Lane\r\nBcc: Casey Park\r\nSubject: Please confirm\r\n",
            "To Alex Reed\u2028Cc Blair Lane\u2028Subject Re: Please confirm\u2028",
            "**To:** Alex Reed\n\n**Subject:** Please confirm\n\n",
            "To: Alex Reed\nFrom: Sam (sam@example.org)\n\n",
            "**Voice:** Friendly\n**From:** Sam (sam@example.org)\n**To:** Alex Reed\n**Attachments:** None\n\n",
            "**From** Sam\n**To** Alex Reed\n\n",
            "From: Alex Reed <alex@example.org>\n\n",
            "From: Sam\nTo: Alex Reed\nSubject: Test\nAttachments: None\n\n",
            "To\tAlex Reed\nSubject\tPlease confirm\n" })
        {
            string draft = header + body;
            string mask = ReadingSections.MaskRenderedMarkers(draft);
            if (!ReadingSections.Split(draft, true).SequenceEqual(new[] { body }) ||
                mask.Length != draft.Length || mask.IndexOf("Please", StringComparison.Ordinal) != header.Length ||
                !ReadingSections.MaskRenderedMarkers(draft, true).Contains("Alex") ||
                !string.Join(" ", ReadingSections.Split(draft, false)).Contains("Alex")) return false;
        }
        const string prose = "To confirm, read this.\n\nSubject to approval, we can proceed.";
        const string route = "From the office\nTo the park";
        const string notes = "Voice: clear\nAttachments: optional";
        return ReadingSections.Split(prose, true).Count == 2 &&
            ReadingSections.Split(route, true).Single() == route &&
            ReadingSections.Split(notes, true).Single() == notes &&
            ReadingSections.Split("Introduction.\n\nFrom: Sam\nTo: Alex\n\n" + body, true)
                .SequenceEqual(new[] { "Introduction.", body });
    }

    private static bool LinkNarration()
    {
        const string trade = "[Sample Project page](https://reader.example.test/how-it-works)";
        const string report = "[Windows and Chrome test results](https://ci.example.test/runs/42)";
        const string intro = "I tested your selection on the ";
        const string facts = ". RR captured the selected text. In a separate ";
        const string result = " test, all 40 words highlighted on time.";
        if (!ReadingSections.Split(intro + trade + facts + "**2.5×**" + result + " " + report, true).SequenceEqual(
            new[] { intro + "Sample Project page" + facts + "2.5×" + result })) return false;
        var examples = new[] {
            new[] { "I used " + trade + ".", "I used Sample Project page." },
            new[] { "Visit [the project](<C:/Docs/Project notes (final).md>)'s dashboard.", "Visit the project's dashboard." },
            new[] { trade + " and [its website](https://example.invalid) worked.", "Sample Project page and its website worked." },
            new[] { "We checked. " + trade + " showed both tests.", "We checked. Sample Project page showed both tests." },
            new[] { "Open [the report](<C:/Docs/Test (final).md>) and [the log](D:/Docs/log.md).", "Open the report and the log." },
            new[] { "Confirmed (see " + report + ").", "Confirmed." },
            new[] { "Confirmed. " + report + " · [Coverage](D:/Coverage.md).", "Confirmed." },
            new[] { "On time. [Windows and Chrome test results.](D:/results.md)", "On time." },
            new[] { "On time. [Review of the tests](D:/results.md)", "On time." },
            new[] { "I checked with the U.S. [Census Bureau](D:/bureau.md).", "I checked with the U.S. Census Bureau." },
            new[] { "The note is from Dr. [Alice Taylor](D:/name.md).", "The note is from Dr. Alice Taylor." },
            new[] { "Sources:\n- [Report](D:/report.md)\n\n- Send [the invoice](D:/invoice.md) by Monday.", "Send the invoice by Monday." },
            new[] { "The survey closed[1](D:/result.md).", "The survey closed." },
            new[] { "The survey closed [source](D:/result.md).", "The survey closed." },
            new[] { "Choose [1](D:/choice.md). Then open [the source](D:/origin.md).", "Choose 1. Then open the source." },
            new[] { "## [Summary](D:/summary.md)", "Summary" },
            new[] { "Confirmed.\n\n### References\n\n- " + report + "\n- [Read the guide](D:/guide.md)\n\n## Follow-up\nCall Ana.",
                    "Confirmed.\nFollow-up\nCall Ana." },
            new[] { "Ready. [View report](D:/report.md)", "Ready." },
            new[] { "Ready.\n\n[Open sheet](D:/sheet.md) · [Download PDF](D:/file.pdf)", "Ready." },
            new[] { "Complete (see [View details](D:/file.md)).", "Complete." },
            new[] { "Approved — [Case file](D:/case.md)", "Approved" },
            new[] { "Use [the packet](D:/packet.md). [View receipt](D:/receipt.md)", "Use the packet." },
            new[] { "Use [the packet](D:/packet.md). [Receipt](D:/receipt.md)", "Use the packet." },
            new[] { "See [View report](D:/report.md)", "See View report" },
            new[] { "## Next steps\n[Open report](D:/report.md)", "Next steps\nOpen report" },
            new[] { "[Open report](D:/report.md)", "Open report" },
            new[] { "Next step. [Open the report](D:/report.md).", "Next step. Open the report." },
            new[] { "- [Review the proposal](D:/proposal.md).", "Review the proposal." },
            new[] { "## Action items\n- [ ] [The budget packet](D:/budget.md)", "Action items\nThe budget packet" },
            new[] { "I tested the\n" + trade + ".", "I tested the\nSample Project page." },
            new[] { trade + "\npassed both checks.", "Sample Project page\npassed both checks." },
            new[] { "| Evidence |\n|---|\n| " + report + " |", "" }
        };
        foreach (var example in examples)
            if (string.Join("\n", ReadingSections.Split(example[0], true)) != example[1]) return false;
        const string table = "| Status | Explanation | Evidence |\r\n|---|---|---|\r\n" +
            "| Ready | Finished after reviewing [the summary](D:/summary.md) today. [May quote](D:/quote.md) · " +
            "[December production plan](D:/plan.md) | [Source packet](D:/evidence.md) |";
        foreach (bool selected in new[] { false, true })
            if (ReadingSections.Split(table, !selected).Any() ||
                !string.IsNullOrWhiteSpace(ReadingSections.MaskRenderedMarkers(table, selected))) return false;
        if (string.Join(" ", ReadingSections.Split(report, false)) != "Windows and Chrome test results") return false;
        const string buttons = "Done. View report\r\nNext paragraph.";
        var button = new[] { Tuple.Create(6, 11) };
        string filtered = NarrationLinks.Mask(buttons, button);
        if (filtered.Contains("View report") || filtered.IndexOf("Next", StringComparison.Ordinal) != 19 ||
            NarrationLinks.Mask(buttons, button, selected: true) != buttons) return false;
        const string wrapped = "Complete. Windows and Chrome\ntest results";
        var wrap = new[] { Tuple.Create(10, wrapped.Length - 10) };
        if (NarrationLinks.Mask(wrapped, wrap).Trim() != "Complete." ||
            NarrationLinks.Mask(wrapped + " confirmed delivery.", wrap) != wrapped + " confirmed delivery.") return false;
        const string raw = "First paragraph.\r\n\r\n[Budget report](<D:/Notes/Review (final).md>)\r\n\r\nBudget report.";
        string indexed = ReadingSections.MaskRenderedMarkers(raw);
        var words = new PageWords(indexed);
        var spans = words.IndexSections(ReadingSections.Split(raw, true));
        return indexed.Length == raw.Length && !indexed.Contains("Review") && spans.Length == 2 && spans[1].HasWords &&
            words.At(spans[1].Start).Index == raw.LastIndexOf("Budget", StringComparison.Ordinal) &&
            ReadingSections.MaskRenderedMarkers(report, true).Contains("Windows and Chrome test results");
    }

    private static bool SilentEmoji()
    {
        const string icons = "\u2705\U0001F534\U0001F4C8\U0001F469\U0001F3FD\u200D\U0001F4BB\U0001F1FA\U0001F1F81\uFE0F\u20E3\u2764\uFE0F\u26A0\uFE0F";
        const string body = "Pay $1,234.56 #4 * 2 = 8.";
        string original = icons + "\r\nStart" + icons + body;
        string expected = "Start " + body;
        if (!OpenAiSpeech.Passages(original).SequenceEqual(new[] { expected }) ||
            OpenAiSpeech.Passages(icons).Any() || ChromeWordMap.Sections(icons).Count != 0) return false;
        foreach (bool automatic in new[] { true, false })
        {
            if (!ReadingSections.Split(original, automatic).SequenceEqual(new[] { expected })) return false;
            string mask = ReadingSections.MaskRenderedMarkers(original, !automatic);
            if (mask.Length != original.Length || mask.IndexOf("Pay", StringComparison.Ordinal) !=
                original.IndexOf("Pay", StringComparison.Ordinal)) return false;
        }
        return NarrationText.ForVoice("A\U0001F468\u200D\U0001F469\u200D\U0001F467\u200D\U0001F466B 3\uFE0F\u20E3 42%") == "A B 42%";
    }

    private static bool CleanNarration()
    {
        const string before = "P.S. Wait…then... continue . . . now. Pay $1,234.56 on 12/02/26.";
        const string spoken = "P.S. Wait then continue now. Pay $1,234.56 on 12/02/26.";
        const string after = "Type red | blue in your notes.";
        const string markup = "| | **Jan** | Feb |\r\n|:---|---:|---:|\r\n" +
            "| [Invoice 42](https://example.test/secret) | -$1,234.50 | (12.5%) |\r\n" +
            "| Margin \\| recurring | −$25 | 2/12/26 |\r\n| Pending |";
        foreach (string table in new[] {
            markup,
            "Account\tAmount\nOffice\t$46\nWork\t$21",
            "Month    Amount\nMarch    $46\nApril    $21",
            "Month | Amount\nMarch | $46\nApril | $21",
            "+----+----+\n|Period|Rate|\n+----+----+\n|1.|-4.5%|\n+----+----+",
            "\u250c\u2500\u252c\u2500\u2510\n\u2502 Net \u2502 Amount \u2502\n\u2502 Tax \u2502 -$25 \u2502\n\u2514\u2500\u2534\u2500\u2518",
            "| Name | Count |\n|---|---|\n| Rose | 4 | Invisible detail |",
            "Item | State | Count\n---|---|---\nStatus | [Waiting](https://example.invalid/waiting)",
            "| Detail | Notes |\n|---|---|\n| First<br>Second &amp; third | R&eacute;sum&#233; |",
            "Name | Notes\n--- | ---\nRose | Ready.\n | \nPhil | Pending.",
            "> | Name | Count |\n> | --- | --- |\n> | Rose | 4 |"
        })
        {
            string raw = before + "\n\n" + table + "\n\n" + after;
            foreach (bool marked in new[] { false, true })
            {
                if (!ReadingSections.Split(raw, marked).SequenceEqual(new[] { spoken, after }) ||
                    ReadingSections.Split(table, marked).Any()) return false;
                string indexed = ReadingSections.MaskRenderedMarkers(raw, !marked);
                if (indexed.Length != raw.Length || indexed.IndexOf(after, StringComparison.Ordinal) !=
                    raw.IndexOf(after, StringComparison.Ordinal) ||
                    !string.IsNullOrWhiteSpace(indexed.Substring(before.Length + 2, table.Length))) return false;
            }
            if (OpenAiSpeech.Passages(table).Any()) return false;
        }
        const string prose = "Eligible | subject to review\nPending | please call us";
        if (!ReadingSections.Split(prose, true).SequenceEqual(new[] { prose })) return false;
        const string following = "Name | Count\n---|---\nRose | 4 | Hidden\n## Following\nA plain sentence.";
        if (!ReadingSections.Split(following, true).SequenceEqual(new[] { "Following", "A plain sentence." })) return false;
        const string empty = "…\n. . .\n---\n|:--|--:|\n┌───┬───┐";
        if (OpenAiSpeech.Passages(empty).Any() ||
            ReadingSections.OpeningForBuffer("…") != null || ReadingSections.OpeningForBuffer(". Ready.") != ". Ready." ||
            !OpenAiSpeech.Passages(before).SequenceEqual(new[] { spoken })) return false;
        using (var http = new System.Net.Http.HttpClient())
        using (var speech = new OpenAiSpeech(http, () => { throw new InvalidOperationException("Speech credentials were requested."); }))
        {
            try { speech.StreamAsync(empty, ignored => {}, System.Threading.CancellationToken.None).GetAwaiter().GetResult(); }
            catch (OpenAiSpeechException err) { return err.Reason == SpeechError.EmptyText; }
            return false;
        }
    }
}
