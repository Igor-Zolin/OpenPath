using OpenPath.Core;

internal static class LogTests
{
    private const char Esc = '\u001b';

    public static void Run()
    {
        var runs = AnsiLogText.Parse($"[10:29:56] {Esc}[31mERROR{Esc}[0m [{Esc}[38;5;100m1744000596{Esc}[0m]").ToArray();
        Require(string.Concat(runs.Select(run => run.Text)) == "[10:29:56] ERROR [1744000596]",
            "Color escapes appeared in visible or copied log text.");
        Require(runs[1].Foreground is { Red: > 200, Green: < 150 } &&
                runs[3].Foreground == new LogColor(135, 135, 0) &&
                runs[2].Foreground is null && runs[4].Foreground is null,
            "Sing-box severity or connection ID colors were lost, or a reset leaked color.");

        var buffer = new BoundedLogBuffer(maxLines: 2);
        var notifications = 0;
        buffer.EntriesAvailable += () => notifications++;
        buffer.Enqueue("Visible");
        Require(notifications == 1, "The first log entry did not schedule a drain.");
        Require(buffer.TryDrain(out var appended, out _), "Log did not drain while enabled.");
        Require(appended.SequenceEqual(["Visible"]), "Drain returned unexpected appended lines.");
        Require(!buffer.TryDrain(out _, out _), "Drain repeated already-rendered lines.");
        buffer.IsEnabled = false;
        buffer.Enqueue("While disabled");
        Require(!buffer.TryDrain(out _, out _), "Disabled log accepted a new entry.");
        Require(notifications == 1, "Disabled logging scheduled a drain.");
        buffer.IsEnabled = true;
        buffer.Enqueue("After re-enabling");
        Require(buffer.TryDrain(out appended, out var trimmed) &&
                appended.SequenceEqual(["After re-enabling"]) && trimmed == 0,
            "Disabling logging changed history or queued a disabled entry.");
        Require(notifications == 2, "A new batch did not schedule a drain.");

        buffer.Enqueue("First pending");
        buffer.Enqueue("Second pending");
        buffer.Enqueue("Third pending");
        Require(notifications == 3, "A pending log batch scheduled more than one drain.");
        buffer.Clear();
        Require(!buffer.TryDrain(out _, out _), "Cleared pending entries or drop notices reappeared.");
        buffer.Enqueue("After clearing");
        Require(buffer.TryDrain(out appended, out _) && appended.SequenceEqual(["After clearing"]),
            "Cleared history reappeared or clearing stopped log capture.");
        Require(notifications == 4, "Logging did not schedule a new drain after clearing.");

        var trimming = new BoundedLogBuffer(maxLines: 3);
        trimming.Enqueue("one");
        trimming.Enqueue("two");
        Require(trimming.TryDrain(out _, out _), "First drain failed.");
        trimming.Enqueue("three");
        trimming.Enqueue("four");
        trimming.Enqueue("five");
        Require(trimming.TryDrain(out appended, out trimmed) &&
                appended.SequenceEqual(["three", "four", "five"]) && trimmed == 2,
            "Bounded buffer did not report the evicted lines it trimmed.");

        var overflow = new BoundedLogBuffer(maxLines: 2);
        overflow.Enqueue("drop me");
        overflow.Enqueue("kept");
        overflow.Enqueue("kept too");
        Require(overflow.TryDrain(out appended, out trimmed) && trimmed == 0 &&
                appended.Count == 2 && appended[0] == "kept too" &&
                appended[1].Contains("dropped 1 older lines") &&
                overflow.GetSnapshot().SequenceEqual(appended),
            "Pending overflow was not dropped or its throttle notice was lost.");

        var shortBuffer = new BoundedLogBuffer(maxLineLength: 16);
        shortBuffer.Enqueue($"{Esc}[31mERROR {Esc}[38;5;100m1744000596{Esc}[0m");
        shortBuffer.Enqueue("Next");
        Require(shortBuffer.TryDrain(out appended, out _), "Truncated log did not drain.");
        var truncatedText = string.Concat(appended.Select(line => line + Environment.NewLine));
        var truncatedRuns = AnsiLogText.Parse(truncatedText).ToArray();
        Require(truncatedRuns[0].Text == "ERROR " &&
                truncatedRuns[1].Text == $" ... [truncated]{Environment.NewLine}Next{Environment.NewLine}" &&
                truncatedRuns[1].Foreground is null,
            "A truncated color sequence leaked control text or color into subsequent log entries.");

        LogColor? foreground = null;
        var first = AnsiLogText.Parse($"{Esc}[31mred{Environment.NewLine}", foreground, out foreground);
        Require(first.Single().Foreground is { Red: > 200 } && foreground == first[0].Foreground,
            "Parse did not report the trailing color state.");
        var second = AnsiLogText.Parse($"still red{Environment.NewLine}", foreground, out foreground);
        Require(second.Single().Foreground == first[0].Foreground,
            "Foreground color state did not carry into the next line.");
        var third = AnsiLogText.Parse($"{Esc}[0mplain{Environment.NewLine}", foreground, out foreground);
        Require(third.Single().Foreground is null && foreground is null,
            "Reset did not clear the carried color state.");
        Console.WriteLine("PASS: ANSI log colors, truncation, capture toggle, clearing, incremental drain");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
