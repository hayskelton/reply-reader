using System;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Linq;
using System.Text;

internal static class TrackingChecks
{
    internal static bool Visual()
    {
        var word = new Rectangle(21, 34, 24, 15);
        var row = new Rectangle(5, 27, 300, 27);
        if (ReplyTracker.AlignOcrRow(word, new[] { row }) != new Rectangle(21, 27, 24, 27) ||
            ReplyTracker.AlignOcrRow(word, new[] { row, row }) != word ||
            ReplyTracker.AlignOcrRow(word, new[] { new Rectangle(5, 0, 300, 120) }) != word ||
            ReplyTracker.AlignOcrRow(word, new[] { new Rectangle(5, 0, 300, 28) }) != word) return false;
        using (var image = new Bitmap(320, 80))
        using (var g = Graphics.FromImage(image))
        {
            g.Clear(Color.White);
            var proof = InkProof.Measure(image);
            if (proof != null) return false;
            for (int x = 5; x < 300; x += 11) g.FillRectangle(Brushes.Black, x, 25, 4, 14);
            proof = InkProof.Measure(image);
            if (proof == null) return false;
            using (var brush = new SolidBrush(Color.FromArgb(117, PageHighlight.Tint)))
                g.FillRectangle(brush, 0, 20, 160, 25);
            if (!proof.Matches(image)) return false;
            for (long t = 0; t < 2400; t += 15)
                if (!InkProof.Current(t, t - t % 300, t - t % 75)) return false;
            g.Clear(Color.White);
            for (int x = 5; x < 300; x += 11) g.FillRectangle(Brushes.Black, x, 45, 4, 14);
            return !proof.Matches(image) && !InkProof.Current(300, 0, 0) &&
                !InkProof.Current(1300, 0, 1290) && InkProof.Current(120, 0, -1);
        }
    }

    internal static bool Replay()
    {
        string folder = Path.Combine(Path.GetTempPath(), "rr-replay-" + Guid.NewGuid().ToString("N"));
        string id = Guid.NewGuid().ToString("N");
        const string phrase = "The private fixture must be encrypted.";
        string root = HighlightReplay.Root(folder);
        string file = Path.Combine(root, id + ".rrp");
        string unrelated = Path.Combine(root, "keep.rrp");
        try
        {
            var crop = new Rectangle(-200, 20, 240, 80);
            var lines = new[] { new Rectangle(-180, 21, 175, 21), new Rectangle(-195, 75, 180, 20) };
            using (var frame = new Bitmap(240, 80))
            {
                using (var g = Graphics.FromImage(frame)) g.Clear(Color.Red);
                ReplyPixels.Mask(frame, crop, lines);
                if (frame.GetPixel(24, 4).G != 0 || frame.GetPixel(50, 40).G != 255 ||
                    frame.GetPixel(4, 2).G != 255) return false;
                var recording = new HighlightReplay(folder, id, new[] { phrase }, "test");
                var tick = new ReplayTick { At = 123, Position = 1.23, Section = 0,
                    Cue = new[] { "the", "private", "fixture" }, Drawn = true, Source = "native" };
                recording.Tick(tick);
                recording.Image(tick, frame, crop);
                recording.Finish().GetAwaiter().GetResult();
            }
            if (!File.Exists(file) || Encoding.UTF8.GetString(File.ReadAllBytes(file)).Contains(phrase)) return false;
            using (var stream = new BinaryReader(File.OpenRead(file)))
            {
                var magic = stream.ReadBytes(5);
                if (Encoding.ASCII.GetString(magic) != "RRPL1") return false;
                var payload = stream.ReadBytes(stream.ReadInt32());
                var compressed = ProtectedData.Unprotect(payload, magic, DataProtectionScope.CurrentUser);
                using (var gzip = new GZipStream(new MemoryStream(compressed), CompressionMode.Decompress))
                using (var header = new StreamReader(gzip))
                    if (!header.ReadToEnd().Contains(phrase)) return false;
            }
            var records = HighlightReplay.Read(file).ToArray();
            if (!records.Any(x => x.Sections != null && x.Sections[0] == phrase) ||
                !records.Any(x => x.Ticks != null && x.Ticks.Any(t => t.At == 123 && t.Drawn)) ||
                !records.Any(x => x.Image != null && x.Image.Length > 50 && x.X == -200)) return false;
            File.WriteAllText(unrelated, "unrelated");
            var now = DateTimeOffset.UtcNow;
            File.SetLastWriteTimeUtc(unrelated, now.UtcDateTime.AddDays(-40));
            File.SetLastWriteTimeUtc(file, now.UtcDateTime.AddDays(-29));
            if (!HighlightReplay.Prune(folder, now) || !File.Exists(file)) return false;
            return HighlightReplay.Prune(folder, now.AddDays(2)) && !File.Exists(file) && File.Exists(unrelated);
        }
        finally
        {
            if (File.Exists(unrelated)) File.Delete(unrelated);
            if (File.Exists(file)) File.Delete(file);
            if (Directory.Exists(root)) Directory.Delete(root);
            if (Directory.Exists(folder)) Directory.Delete(folder);
        }
    }

    private static FollowAlong.LocalClip DecodeTimings(string source, params int[] spans)
    {
        var clip = new FollowAlong.LocalClip { Pcm = new byte[24000] };
        using (var data = new MemoryStream())
        {
            var writer = new BinaryWriter(data);
            writer.Write(spans.Length / 4);
            foreach (int value in spans) writer.Write(value);
            writer.Flush();
            data.Position = 0;
            LocalVoice.ReadTimings(new BinaryReader(data), source, clip);
            return clip;
        }
    }

    internal static bool DisplayLabels()
    {
        const string script = "A gentle breeze moved through the orchard.";
        var speech = new PageWords(script);
        var partial = new PageWords("A gentle wind moved through the orchard.").PartialOrder(speech);
        if (partial[2] >= 0 || partial[3] != 3 || partial[6] != 6 ||
            new PageWords(script + " " + script).PartialOrder(speech).Any(i => i >= 0) ||
            new PageWords("We owe +500 today").PartialOrder(new PageWords("We owe -500 today"))[2] >= 0 ||
            new PageWords("A gentle breeze gentle breeze moved").PartialOrder(speech)[1] >= 0) return false;
        var words = new PageWords("A gentle Preview breeze moved through the orchard.");
        var span = speech.IndexSections(new[] { script });
        var layout = new PageReply.Layout {
            Words = words, Spoken = speech, SpokenSections = span,
            Sections = words.UniqueSections(new[] { script }), Ordered = words.OrderedReply(speech)
        };
        var cue = new[] { null, null, "A", "gentle", "breeze" };
        if (layout.Sections[0].HasWords || layout.Ordered == null ||
            !layout.Ordered.SequenceEqual(new[] { 0, 1, 3, 4, 5, 6, 7 }) ||
            layout.Resolve(0, cue, 1) != 0 || layout.Resolve(0, cue, 0) != -1 ||
            layout.Resolve(0, new[] { null, "unrelated", "words" }, 1) != -1) return false;
        var box = new[] { new Rectangle(20, 40, 80, 20) };
        layout.Positions[0] = new PageLocation { Word = box, Sentence = box };
        bool unresolved;
        var hit = layout.Near(0, new WordCue(0, cue, 0) { Ordinal = 1 }, out unresolved);
        return !unresolved && hit.HasWord && !hit.HasSentence &&
            new PageWords(script + " " + script).OrderedReply(speech) == null &&
            new PageWords(script.Replace("breeze", "breeze breeze")).OrderedReply(speech) == null &&
            new PageWords(script.Replace("breeze", "wind")).OrderedReply(speech) == null &&
            new PageWords(script.Replace("breeze", "one two three four five breeze")).OrderedReply(speech) == null &&
            new PageWords("We owe +500 today").OrderedReply(new PageWords("We owe -500 today")) == null &&
            new PageWords("We owe $12.50 today").OrderedReply(new PageWords("We owe $12 today")) == null;
    }

    internal static bool Hazel()
    {
        var totals = new PageWords("$1,500 $2,495.00 remaining");
        var span = totals.IndexSections(new[] { "$1,500 $2,495.00 remaining" })[0];
        if (totals.FindTimedWord(new[] { null, "1", "2" }, span, 1) != 0 ||
            totals.FindTimedWord(new[] { "1", "2", "remaining" }, span, 3) != 2 ||
            totals.FindTimedWord(new[] { "2", "remaining", null }, span, 6) != 5 ||
            totals.FindTimedWord(new[] { "7", "2", "absent" }, span, 3) != -1) return false;
        var valid = DecodeTimings("Save $1,500 now.", 0,1,96,1300, 1,3,1340,8800, 3,4,9000,11900);
        if (!valid.ModelTimed || valid.TokenCount != 4 || valid.Marks.Count != 3 ||
            valid.Marks[1].Ordinal != 2 || valid.Marks[2].Ordinal != 4 ||
            valid.Marks[0].Text != "save" || Math.Abs(valid.Marks[0].Start - .004) > .00001) return false;
        foreach (var invalid in new[] {
            DecodeTimings("Two words", 0,1,80,1400),
            DecodeTimings("One", 0,1,100,12500),
            DecodeTimings("Two words", 0,2,0,3000),
            DecodeTimings("Two words", 0,1,80,2000, 1,2,1500,3000),
            DecodeTimings("Two words", 0,1,80,2000, 0,1,2200,3000) })
            if (invalid.ModelTimed || invalid.Marks.Count != 0) return false;

        var audio = new SpeechBuffer(2) { LocalTiming = new FollowAlong.LocalTimeline() };
        audio.BeginSection(0);
        var phrase = DecodeTimings("Read it again.", 0,1,96,2100, 1,2,2400,3900, 2,3,4200,8400);
        audio.LocalTiming.Publish(audio, phrase);
        audio.LocalTiming.Publish(audio, phrase);
        audio.BeginSection(1);
        audio.LocalTiming.Publish(audio, phrase);
        audio.Finish();
        var text = "Read it again. Read it again.";
        var words = new PageWords(text);
        var range = words.IndexSections(new[] {text})[0];
        using (var follow = new FollowAlong(audio))
        {
            var first = follow.GetPageWordCue(.11, 2, 0);
            var second = follow.GetPageWordCue(.61, 2, 0);
            var reset = follow.GetPageWordCue(1.11, 2, 1);
            int section;
            var next = follow.UpcomingWord(-.01, 2, 0, 1, out section);
            return first.Ordinal == 2 && second.Ordinal == 5 && reset.Ordinal == 2 && next.Ordinal == 1 &&
                words.FindTimedWord(second.Context, range, second.Ordinal) == 4 &&
                words.FindTimedWord(new[] { "wrong", "reply", "text" }, range, 5) < 0;
        }
    }

    internal static bool MarkerInterior()
    {
        var word = new Rectangle(18, 6, 68, 27);
        using (var frame = new Bitmap(170, 39))
        using (var g = Graphics.FromImage(frame))
        using (var ink = new SolidBrush(Color.FromArgb(117, PageHighlight.Tint)))
        {
            g.Clear(Color.White);
            g.FillRectangle(ink, 13, 6, 73, 27);
            g.FillRectangle(Brushes.Black, 19, 18, 9, 10);
            g.FillRectangle(Brushes.White, 21, 20, 5, 6);
            g.FillRectangle(ink, 21, 20, 5, 6);
            if (PageSampleCheck.Compare(frame, new[] { word }, true) != PageSampleResult.Matched)
                return false;
            g.FillRectangle(ink, 102, 6, 46, 27);
            return PageSampleCheck.Compare(frame, new[] { word }, true) == PageSampleResult.Unverified;
        }
    }

    internal static bool ReplayScoreCheck()
    {
        var model = new ReplayScore();
        var cue = new[] { "above", "quiet", "rivers" };
        model.Observe(new ReplayTick { At = 10, Position = .02, Speed = 2, Index = 0, Ordinal = 1, Cue = cue });
        model.Observe(new ReplayTick { At = 75, Position = .15, Speed = 2, Index = 2, Ordinal = 4, Cue = cue });
        model.Observe(new ReplayTick { At = 80, Position = .16, Speed = 2, Index = 3, Ordinal = 6, Cue = cue });
        model.Observe(new ReplayTick { At = 90, Position = 7.22, Speed = 2, Index = 27, Ordinal = 28, Cue = cue });
        model.Observe(new ReplayTick { At = 95, Position = 7.23, Speed = 2, Index = 31, Ordinal = 32, Cue = cue, Epoch = 1 });
        if (model.Unobserved != 1) return false;
        var score = new ReplayScore();
        score.Observe(new ReplayTick { At = 20, Position = .04, Speed = 2, Cue = cue });
        score.Observe(new ReplayTick { At = 110, Position = .22, Speed = 2, Cue = cue });
        score.Observe(new ReplayTick { At = 200, Position = .40, Speed = 2, Index = 1,
            Onset = .37, PaintMs = 3, Cue = cue, Drawn = true });
        score.Observe(new ReplayTick { At = 240, Position = .48, Speed = 2, Between = true, Cue = cue });
        score.Observe(new ReplayTick { At = 280, Position = .56, Speed = 2, Index = 2, Cue = cue });
        score.Observe(new ReplayTick { At = 9100, Position = .51, Speed = 2, Epoch = 1, Index = 2,
            Onset = .50, Cue = cue, Drawn = true });
        score.Complete();
        return score.Words == 4 && score.Shown == 2 && score.Sampled == 5 && score.Drawn == 2 &&
            score.LongestGapMs == 180 && score.GapsOver150Ms == 1 && score.LongestTickMs == 90 &&
            score.OnsetP95Ms == 18;
    }

    internal static bool ReplayPixels()
    {
        const string script = "Distant herons glide above quiet rivers each morning.";
        string[] context = { "glide", "above", "quiet", "rivers", "each" };
        var folder = Path.Combine(Path.GetTempPath(), "rr-score-" + Guid.NewGuid().ToString("N"));
        var id = Guid.NewGuid().ToString("N");
        var root = HighlightReplay.Root(folder);
        var file = Path.Combine(root, id + ".rrp");
        var report = Path.Combine(folder, "score.json");
        try
        {
            var writer = new HighlightReplay(folder, id, new[] { script }, "test", "hazel");
            using (var image = new Bitmap(760, 68))
            using (var font = new Font("Arial", 24, GraphicsUnit.Pixel))
            using (var format = StringFormat.GenericTypographic)
            using (var highlight = new SolidBrush(Color.FromArgb(117, PageHighlight.Tint)))
            {
                for (int i = 0; i < 3; i++)
                {
                    using (var g = Graphics.FromImage(image))
                    {
                        g.Clear(Color.White);
                        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                        int x = 18;
                        foreach (var token in script.Split(' '))
                        {
                            int width = (int)Math.Ceiling(g.MeasureString(token, font, 1000, format).Width);
                            g.DrawString(token, font, Brushes.Black, new PointF(x, 15), format);
                            if ((i == 0 && token == "quiet") || (i == 1 && token == "herons"))
                                g.FillRectangle(highlight, x, 15, width, 29);
                            x += width + 8;
                        }
                    }
                    var tick = new ReplayTick { At = 15 + 180*i, Position = .03 + .36*i, Onset = .36*i,
                        Index = i, Section = 0, Drawn = true, Cue = context, Speed = 2, Source = "native",
                        Box = new[] { 4, 1, 17, 14 } };
                    writer.Tick(tick);
                    writer.Image(tick, image, new Rectangle(Point.Empty, image.Size));
                }
            }
            writer.Finish().GetAwaiter().GetResult();
            if (ReplayReview.Benchmark(folder, report) != 0) return false;
            var json = File.ReadAllText(report);
            if (json.Contains("herons") || json.Contains("quiet") || json.Contains(id)) return false;
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-29));
            var info = new FileInfo(file);
            var score = ReplayReview.Evaluate(info, () => true);
            string summary = Path.ChangeExtension(file, ".rrs");
            ReplayReview.SaveScore(info, score);
            using (var viewer = new FileStream(summary, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            {
                ReplayReview.SaveScore(info, score);
                if (viewer.ReadByte() != '{' || File.GetLastWriteTimeUtc(summary) != info.LastWriteTimeUtc) return false;
            }
            var restored = ReplayReview.Cached(info);
            if (restored == null || !restored.Checks.SequenceEqual(new[] {
                PageSampleResult.Matched, PageSampleResult.WrongWord, PageSampleResult.Missing })) return false;
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddSeconds(-8));
            ReplayReview.SaveScore(info, score);
            if (ReplayReview.Cached(new FileInfo(file)) != null || Directory.GetFiles(root, "*.tmp").Length != 0)
                return false;
            if (!HighlightReplay.Prune(folder, DateTimeOffset.UtcNow.AddDays(2)) ||
                !File.Exists(file) || File.Exists(summary)) return false;
            return score.App == "test" && score.Voice == "hazel" && score.Speed == 2 &&
                score.Images == 3 && score.Matched == 1 && score.Wrong == 1 && score.Missing == 1 &&
                score.OnReportedBox == 0 && score.LocatedOffline == 3;
        }
        finally
        {
            if (File.Exists(report)) File.Delete(report);
            if (File.Exists(Path.ChangeExtension(file, ".rrs"))) File.Delete(Path.ChangeExtension(file, ".rrs"));
            if (File.Exists(file)) File.Delete(file);
            if (Directory.Exists(root)) Directory.Delete(root);
            if (Directory.Exists(folder)) Directory.Delete(folder);
        }
    }

    internal static bool SentenceWash()
    {
        var section = new[] { "Look across the river" };
        var words = new PageWords(section[0]);
        var spans = words.IndexSections(section);
        var layout = new PageReply.Layout { Words = words, Sections = spans, Spans = spans };
        var pieces = new[] {
            new Rectangle(2, 3, 30, 20), new Rectangle(40, 4, 44, 18),
            new Rectangle(132, 3, 20, 20), new Rectangle(2, 25, 34, 20)
        };
        for (int i = 0; i < pieces.Length; i++)
            layout.Positions[i] = new PageLocation { Word = new[] { pieces[i] } };
        var visible = section[0].Split(' ').Select((text, i) =>
            new OcrPageWord(text, pieces[i], i == 3 ? 1 : 0)).ToArray();
        var ocr = new ScreenshotWordMap(section, visible, new Rectangle(0, 0, 200, 60));
        var cue = new WordCue(1, new[] { "look", "across", "the" });
        bool unresolved;
        var native = layout.Near(0, cue, out unresolved);
        foreach (var hit in new[] { native, ocr.Locate(0, cue.Context) })
        {
            if (!hit.HasSentence || !hit.HasWord || hit.Word[0] != pieces[1]) return false;
            var rows = PageHighlight.SentenceRows(hit.Sentence);
            if (!rows.SequenceEqual(new[] { new Rectangle(2, 3, 82, 20), pieces[2], pieces[3] }) ||
                !hit.Sentence.SequenceEqual(pieces) || hit.Word[0] != pieces[1]) return false;
        }
        return !unresolved;
    }

    internal static bool Recovery()
    {
        if (PageReply.RetryDue(24, true, false) || !PageReply.RetryDue(25, true, false) ||
            PageReply.RetryDue(59, false, true) || !PageReply.RetryDue(60, false, true) ||
            PageReply.RetryDue(349, false, false)) return false;
        var audio = new SpeechBuffer(1) { LocalTiming = new FollowAlong.LocalTimeline() };
        audio.BeginSection(0);
        var phrase = DecodeTimings("Read it again.", 0,1,96,2100, 1,2,2400,3900, 2,3,4200,8400);
        var fallback = new FollowAlong.LocalClip { TokenCount = 3, Pcm = new byte[24000] };
        fallback.Marks.Add(new FollowAlong.TimedWord { Text = "[unk]", Start = .03, End = .15 });
        audio.LocalTiming.Publish(audio, phrase);
        audio.LocalTiming.Publish(audio, fallback);
        audio.LocalTiming.Publish(audio, phrase);
        audio.Finish();
        using (var follow = new FollowAlong(audio))
        {
            var cue = follow.GetPageWordCue(1.11, 2, 0);
            var text = new[] { "Read it again. Wait for instructions. Read it again." };
            var words = new PageWords(text[0]);
            var span = words.IndexSections(text)[0];
            return follow.GetPageWordCue(.55, 2, 0).Ordinal == 0 && cue.Ordinal == 8 &&
                words.FindTimedWord(cue.Context, span, cue.Ordinal) == 7 &&
                words.FindTimedWord(new[] { "read", "wrong", "again" }, span, cue.Ordinal) < 0;
        }
    }

    // Synthetic 2x burst: a short recognizer horizon, two provider lookups per
    // refresh, 50 ms until the verified frame is published, and occasional
    // temporary missing bounds. Compare against the previous cue-only queue.
    internal static int[] GapBenchmark(bool lookahead)
    {
        const int count = 36, interval = 10;
        var script = string.Join(" ", Enumerable.Range(0, count).Select(i => "word" + i));
        var words = new PageWords(script);
        var map = new PageReply.Layout { Words = words, Sections = words.IndexSections(new[] { script }) };
        var cues = Enumerable.Range(0, count).Select(i => new WordCue(i, new[] { "word" + i }) { Ordinal = i + 1 }).ToArray();
        var boxes = Enumerable.Range(0, count).Select(i => new Rectangle(i * 30, 5, 24, 18)).ToArray();
        var onset = new int[count + 1];
        for (int i = 0; i < count; i++) onset[i + 1] = onset[i] + (i % 6 < 3 ? 50 : 120);
        var misses = new System.Collections.Generic.Dictionary<int, long>();
        PageReply.Layout pending = null;
        int sampled = 0, shown = 0, wrong = 0, gap = 0, longest = 0, publishAt = 0;
        for (int now = -140; now < onset[count]; now += interval)
        {
            if (pending != null && now >= publishAt) { map = pending; pending = null; }
            int current = Array.FindLastIndex(onset, t => t <= now);
            if (now % 70 == 0)
            {
                var plan = Enumerable.Range(Math.Max(0, current), count - Math.Max(0, current))
                    .TakeWhile(i => onset[i] <= now + 180).Select(i => new Prediction(0, cues[i])).ToArray();
                var queue = lookahead ? map.GeometryPriorities(plan) : map.Priorities(plan);
                pending = map.Fork();
                publishAt = now + 50;
                int attempts = 0;
                foreach (int i in queue)
                {
                    long missed;
                    if (misses.TryGetValue(i, out missed))
                    {
                        bool live = i == current, upcoming = i == current + 1;
                        int delay = lookahead ? PageReply.RetryAfter(live, upcoming) : live ? 40 : upcoming ? 100 : 350;
                        if (now - missed < delay) continue;
                    }
                    if (++attempts > 2) break;
                    if (i % 5 == 2 && !misses.ContainsKey(i)) { misses[i] = now; continue; }
                    misses.Remove(i);
                    pending.Positions[i] = new PageLocation { Word = new[] { boxes[i] } };
                }
            }
            if (current < 0) continue;
            bool unresolved;
            var hit = map.Near(0, cues[current], out unresolved);
            sampled++;
            if (hit.HasWord)
            {
                if (hit.Word.Length != 1 || hit.Word[0] != boxes[current] || unresolved) wrong++;
                else shown++;
                gap = 0;
            }
            else { gap += interval; longest = Math.Max(gap, longest); }
        }
        return new[] { sampled, shown, wrong, longest };
    }

    internal static bool Predict()
    {
        string[] sections = { "Distant herons glide above quiet rivers each morning.", "The afternoon arrives." };
        var words = new PageWords(string.Join("\n", sections));
        var layout = new PageReply.Layout { Words = words, Sections = words.IndexSections(sections) };
        var plan = new[] {
            new Prediction(0, new WordCue(4, new[] { "above", "quiet", "rivers" })),
            new Prediction(0, new WordCue(5, new[] { "quiet", "rivers", "each" })),
            new Prediction(1, new WordCue(8, new[] { "morning", "the", "afternoon" })),
            new Prediction(1, new WordCue(9, new[] { "other", "unrelated", "text" }))
        };
        if (!ReplyTracker.ProbeDue(125, 0, 60) || ReplyTracker.ProbeDue(100, 0, 85) ||
            ReplyTracker.ProbeDue(901, 0, 820) || ReplyTracker.ProbeDue(200, 0, -1)) return false;
        if (ReplyTracker.RefreshDelay(64, 210) != 0 || ReplyTracker.RefreshDelay(35, 20) != 35 ||
            ReplyTracker.RefreshDelay(64, 110) != 10) return false;
        // Start near the end of a long reply after switching back to it.
        // No earlier row should take precedence over the current phrase.
        var longSections = Enumerable.Repeat(sections[0], 150).Concat(sections).ToArray();
        var longWords = new PageWords(string.Join("\n", longSections));
        var tail = new PageReply.Layout { Words = longWords, Sections = longWords.IndexSections(longSections) };
        var resumed = plan.Select(p => new Prediction(p.Section + 150, p.Cue)).ToArray();
        if (!tail.Priorities(resumed).SequenceEqual(new[] { 1204, 1205, 1208 })) return false;
        if (!layout.Priorities(plan).SequenceEqual(new[] { 4, 5, 8 })) return false;
        layout.Positions[4] = new PageLocation { Word = new[] { new Rectangle(50, 5, 12, 12) } };
        if (!layout.Priorities(plan).SequenceEqual(new[] { 5, 8 })) return false;
        if (!layout.GeometryPriorities(plan).SequenceEqual(new[] { 5, 8, 6, 7 })) return false;
        // Unresolved and partially aligned sections cannot establish a new
        // speculative geometry window. A section boundary is never inferred.
        var edge = new[] { new Prediction(0, new WordCue(7, new[] { "each", "morning", null })) };
        if (!layout.GeometryPriorities(edge).SequenceEqual(new[] { 7 })) return false;
        var unknown = new[] { new Prediction(-1, plan[0].Cue), new Prediction(0, default(WordCue)), plan[3] };
        if (layout.GeometryPriorities(unknown).Any() || layout.Resolve(0, null, 0) != -1 ||
            layout.Resolve(-1, plan[0].Cue.Context, 1) != -1) return false;
        var partial = layout.Fork();
        partial.Sections = new PageSection[2];
        if (partial.GeometryPriorities(plan).Any()) return false;
        var earlier = GapBenchmark(false);
        var improved = GapBenchmark(true);
        if (earlier[0] != improved[0] || improved[2] != 0 || improved[1] <= earlier[1] || improved[3] >= earlier[3]) return false;
        if (ConversationViewport.Movement(0, 5, 0) != ConversationViewport.StepState.Waiting ||
            ConversationViewport.Movement(0, 5, 2) != ConversationViewport.StepState.Waiting ||
            ConversationViewport.Movement(0, 5, 4.7) != ConversationViewport.StepState.Reached ||
            ConversationViewport.Movement(0, 5, 30) != ConversationViewport.StepState.Interrupted ||
            ConversationViewport.Movement(5, 0, 9) != ConversationViewport.StepState.Interrupted ||
            ConversationViewport.Movement(5, 0, 2) != ConversationViewport.StepState.Waiting ||
            ConversationViewport.Movement(5, 0, 0) != ConversationViewport.StepState.Reached) return false;
        double[] steps = ConversationViewport.Motion(310, 800);
        return steps.Length > 2 && Math.Abs(steps.Sum()-310) < .001 && steps.All(n => n > 0 && n <= 80) &&
            steps[0] < steps[steps.Length / 2] && steps.Last() < steps[steps.Length / 2] &&
            ConversationViewport.Motion(PageReply.FollowDelta(-300, 800, false), 800).Length == 0;
    }
}
