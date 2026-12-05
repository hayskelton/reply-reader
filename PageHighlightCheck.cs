using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;

internal static class PageHighlightCheck
{
    internal static int Verify(string reportPath)
    {
        var results = new List<string>();
        Check(results, "Native narration reads table headers and values in order, preserving figures and ignoring formatting.", CleanNarration);
        Check(results, "Narration keeps integrated link labels and action items, and skips only supporting citations.", LinkNarration);
        Check(results, "Chrome cues map to the original browser passage across sections.", ChromeWordMapCheck.Verify);
        Check(results, "OCR maps visible words across viewports without guessing.", ScreenshotWordMapCheck.Verify);
        Check(results, "Screenshot tracking preserves word-only native hits and short speech gaps.", ScreenshotWordMapCheck.Playback);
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

    private static void Check(List<string> results, string name, Func<bool> test)
    {
        results.Add((test() ? "PASS: " : "FAIL: ") + name);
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
            new[] { "Next step. [Open the report](D:/report.md).", "Next step. Open the report." },
            new[] { "- [Review the proposal](D:/proposal.md).", "Review the proposal." },
            new[] { "## Action items\n- [ ] [The budget packet](D:/budget.md)", "Action items\nThe budget packet" },
            new[] { "I tested the\n" + trade + ".", "I tested the\nSample Project page." },
            new[] { trade + "\npassed both checks.", "Sample Project page\npassed both checks." },
            new[] { "| Evidence |\n|---|\n| " + report + " |", "Evidence\nWindows and Chrome test results" }
        };
        foreach (var example in examples)
            if (string.Join("\n", ReadingSections.Split(example[0], true)) != example[1]) return false;
        if (string.Join(" ", ReadingSections.Split(report, false)) != "Windows and Chrome test results") return false;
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

    private static bool CleanNarration()
    {
        const string before = "P.S. Wait…then... continue . . . now. Pay $1,234.56 on 12/02/26.";
        const string spoken = "P.S. Wait then continue now. Pay $1,234.56 on 12/02/26.";
        const string after = "Type red | blue in your notes.";
        const string markup = "| | **Jan** | Feb |\r\n|:---|---:|---:|\r\n" +
            "| [Invoice 42](https://example.test/secret) | -$1,234.50 | (12.5%) |\r\n" +
            "| Margin \\| recurring | −$25 | 2/12/26 |\r\n| Pending |";
        const string markupRows = "Jan Feb\nInvoice 42 -$1,234.50 (12.5%)\nMargin | recurring −$25 2/12/26\nPending";
        var samples = new[] {
            new[] { markup, markupRows },
            new[] { "Account\tAmount\nOffice\t$46\nWork\t$21", "Account Amount\nOffice $46\nWork $21" },
            new[] { "Month    Amount\nMarch    $46\nApril    $21", "Month Amount\nMarch $46\nApril $21" },
            new[] { "Month | Amount\nMarch | $46\nApril | $21", "Month Amount\nMarch $46\nApril $21" },
            new[] { "+----+----+\n|Period|Rate|\n+----+----+\n|1.|-4.5%|\n+----+----+", "Period Rate\n1. -4.5%" },
            new[] { "┌───┬───┐\n│ Net │ Amount │\n├───┼───┤\n│ Tax │ −$25 │\n└───┴───┘", "Net Amount\nTax −$25" },
            new[] { "| Item | Amount |\n|---|---|\n| Unit<!-- ignore --> cost | 3.25 |", "Item Amount\nUnit cost 3.25" },
            new[] { "| Name | Count |\n|---|---|\n| Rose | 4 | Invisible detail |", "Name Count\nRose 4" },
            new[] { "Item | State | Count\n---|---|---\nStatus | [Waiting](https://example.invalid/waiting)",
                "Item State Count\nStatus Waiting" },
            new[] { "| Detail | Notes |\n|---|---|\n| First<br>Second &amp; third | R&eacute;sum&#233; |\n| Caf&eacute;<br/>ready | &#8722;$25 |",
                "Detail Notes\nFirst Second & third Résumé\nCafé ready −$25" }
        };
        foreach (string[] sample in samples)
        {
            string table = sample[0];
            string raw = before + "\n\n" + table + "\n\n" + after;
            var expected = sample[1].Split('\n');
            foreach (bool marked in new[] { false, true })
                if (!ReadingSections.Split(raw, marked).SequenceEqual(new[] { spoken }.Concat(expected).Concat(new[] { after })) ||
                    !ReadingSections.Split(table, marked).SequenceEqual(expected)) return false;
            if (!System.Text.RegularExpressions.Regex.Replace(string.Join(" ", OpenAiSpeech.Passages(table)), @"\s+", " ")
                .Equals(string.Join(" ", expected), StringComparison.Ordinal)) return false;
            string indexed = ReadingSections.MaskRenderedMarkers(raw);
            if (indexed.Length != raw.Length || indexed.IndexOf(after, StringComparison.Ordinal) !=
                raw.IndexOf(after, StringComparison.Ordinal)) return false;
        }
        const string prose = "Eligible | subject to review\nPending | please call us";
        if (!ReadingSections.Split(prose, true).SequenceEqual(new[] { prose })) return false;
        const string following = "Name | Count\n---|---\nRose | 4 | Hidden\n## Following\nA plain sentence.";
        if (!ReadingSections.Split(following, true).SequenceEqual(new[] { "Name Count", "Rose 4", "Following", "A plain sentence." })) return false;
        foreach (string word in new[] { "R&eacute;sum&#233;", "Résumé" })
        {
            string source = "| Head | Count |\n|---|---|\n| " + word + " | 3 | Hidden |";
            var words = new PageWords(ReadingSections.MaskRenderedMarkers(source));
            var spans = words.IndexSections(ReadingSections.Split(source, true));
            if (spans.Length != 2 || !spans[1].HasWords || words.Count != 4) return false;
            var found = words.At(spans[1].Start);
            if (found.Index != source.IndexOf(word, StringComparison.Ordinal) || found.Length != word.Length) return false;
        }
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
