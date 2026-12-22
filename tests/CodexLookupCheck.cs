using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Windows.Automation;
using System.Windows.Automation.Text;

internal static class CodexLookupCheck
{
    private const BindingFlags Static = BindingFlags.Static | BindingFlags.NonPublic;
    private static MethodInfo latest, exact, combined;
    private const string Passage = "The afternoon breeze reached the harbor before sunset and the last ferry carried our visitors to the island in time for dinner.";
    private const string Other = "A separate compliance review documented remaining approvals and noted the agreed next meeting date.";

    [MTAThread]
    private static int Main(string[] args)
    {
        try
        {
            var active = Assembly.LoadFrom(args[0]).GetType("ActiveReply", true);
            latest = active.GetMethod("FindLatestForHighlight", Static);
            exact = active.GetMethod("FindRenderedReply", Static);
            combined = active.GetMethod("FindSavedForHighlight", Static);
            string similar = Passage.Replace("harbor before", "harbor toolbar before");
            Check("latest exact", Passage, Passage, false, Turn(Other), Turn(Passage));
            Check("latest similar", Passage, similar, true, Turn(Other), Turn(similar));
            Check("older exact", Passage, Passage, false, Turn(Passage), Turn(Other));
            Check("older similar cannot match", Passage, null, false, Turn(similar), Turn(Other));
            Check("unfinished latest", Passage, Passage, false, Turn(Passage), Turn(similar, complete: false));
            Check("disabled footer exact", Passage, Passage, false, Turn(Passage, enabled: false));
            Check("disabled footer cannot approximate", Passage, null, false, Turn(similar, enabled: false));
            Check("unrelated", Passage, null, false, Turn(Other));
            CheckIdentity(active);
            Benchmark();
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static ClaudeFixtureNode Turn(string text, bool complete = true, bool enabled = true)
    {
        var group = new ClaudeFixtureNode(ControlType.Group).Add(
            new ClaudeFixtureNode(ControlType.Text, "ChatGPT said:") { Content = "ChatGPT said:" },
            new ClaudeFixtureNode(ControlType.Text, "Reply body") { Content = text });
        if (complete) group.Add(new ClaudeFixtureNode(ControlType.Button, "Copy"),
            new ClaudeFixtureNode(ControlType.Button, "Read aloud") { Enabled = enabled });
        return group;
    }

    private static void InDocument(ClaudeFixtureNode[] turns, Action<AutomationElement> run)
    {
        var root = new ClaudeFixtureNode(ControlType.Pane).Add(
            new ClaudeFixtureNode(ControlType.Document, "Synthetic Codex lookup").Add(turns));
        root.IndexText();
        using (var window = new ClaudeFixtureWindow(root))
        {
            var document = AutomationElement.FromHandle(window.Handle).FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document));
            if (document == null) throw new Exception("Synthetic document missing.");
            run(document);
        }
    }

    private static Tuple<string, bool> Find(AutomationElement document, string saved, bool useCombined, Func<bool> current)
    {
        object[] parameters = { document, saved, current, null, false };
        var range = (TextPatternRange)(useCombined ? combined : latest).Invoke(null, parameters);
        bool similar = (bool)parameters[4];
        if (!useCombined && range == null)
        {
            range = (TextPatternRange)exact.Invoke(null, new object[] { document, null, saved, current, null, false });
            similar = false;
        }
        return Tuple.Create(range == null ? null : range.GetText(-1).Trim(), similar);
    }

    private static void Check(string name, string saved, string rendered, bool similar, params ClaudeFixtureNode[] turns)
    {
        InDocument(turns, document => {
            var expected = Tuple.Create(rendered, similar);
            if (!expected.Equals(Find(document, saved, false, () => true)) ||
                !expected.Equals(Find(document, saved, true, () => true)) ||
                !Tuple.Create<string, bool>(null, false).Equals(Find(document, saved, true, () => false)))
                throw new Exception("Lookup lost range, classification or cancellation: " + name);
        });
        Console.WriteLine("PASS " + name);
    }

    private static void CheckIdentity(Type active)
    {
        var unique = active.GetMethod("UniqueThread", Static);
        var row = new Dictionary<string, object> { { "name", "Same title" }, { "id", "one" } };
        var another = new Dictionary<string, object> { { "name", "Same title" }, { "id", "two" } };
        var result = new Dictionary<string, object> { { "data", new[] { row } }, { "nextCursor", null } };
        if (!Equals(unique.Invoke(null, new object[] { result, "Same title" }), "one")) throw new Exception("Unique title missed.");
        result["data"] = new[] { row, another };
        if (unique.Invoke(null, new object[] { result, "Same title" }) != null) throw new Exception("Duplicate title accepted.");
        result["data"] = new[] { row };
        result["nextCursor"] = "remaining";
        if (unique.Invoke(null, new object[] { result, "Same title" }) != null) throw new Exception("Partial search accepted.");
        Console.WriteLine("PASS complete unique title only");
    }

    private static void Benchmark()
    {
        string saved = string.Join("\n", Enumerable.Repeat(Passage, 300));
        string unrelated = string.Join("\n", Enumerable.Repeat(Other, 300));
        var before = new List<double>();
        var after = new List<double>();
        InDocument(new[] { Turn(saved), Turn(unrelated) }, document => {
            foreach (bool useCombined in new[] { false, true, true, false, false, true, true, false, false, true, true, false })
            {
                var timer = Stopwatch.StartNew();
                var result = Find(document, saved, useCombined, () => true);
                timer.Stop();
                if (result.Item1 != saved || result.Item2) throw new Exception("Long lookup returned wrong body.");
                (useCombined ? after : before).Add(timer.Elapsed.TotalMilliseconds);
            }
        });
        before.Sort();
        after.Sort();
        Console.WriteLine("Synthetic long fallback ({0} saved chars, {1} unrelated chars; {2} trials each): two-pass median {3:F1} ms, combined median {4:F1} ms.",
            saved.Length, unrelated.Length, before.Count, (before[before.Count / 2 - 1] + before[before.Count / 2]) / 2, (after[after.Count / 2 - 1] + after[after.Count / 2]) / 2);
    }
}
