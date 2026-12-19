// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json.Nodes;
using LyraEuropa.Diagnostics.BugReports;

namespace LyraEuropa.Diagnostics.Tests;

/// <summary>The timed redaction tests run alone, so that their measure is the redaction's, not the other tests'.</summary>
[CollectionDefinition(nameof(BugReportRedactionTimingTests), DisableParallelization = true)]
public sealed class BugReportRedactionTimingCollection;

/// <summary>Huge and hostile texts cost the server a bounded, linear amount of work.</summary>
[Collection(nameof(BugReportRedactionTimingTests))]
public sealed class BugReportRedactionTimingTests(ITestOutputHelper output)
{
    /// <summary>The large texts shared with the browser runner (<c>redaction-large-texts.json</c>): each shape is
    /// expanded to its length (1.27 million characters) exactly as <c>tests/redaction-cases.mjs</c> does.</summary>
    public static TheoryData<string> LargeTexts()
    {
        var data = new TheoryData<string>();
        foreach (var item in LargeTextShapes())
            data.Add(item!["name"]!.GetValue<string>());
        return data;
    }

    private static JsonArray LargeTextShapes() =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "redaction-large-texts.json")))!.AsArray();

    private static (string Text, string[] Secrets) LargeText(string name, int? length = null)
    {
        var shape = LargeTextShapes().Single(item => item!["name"]!.GetValue<string>() == name)!;
        var unit = shape["unit"]!.GetValue<string>();
        var size = length ?? shape["length"]!.GetValue<int>();
        var builder = new System.Text.StringBuilder(shape["prefix"]!.GetValue<string>(), size + unit.Length);
        while (builder.Length < size)
            builder.Append(unit);
        return (builder.ToString(0, size), shape["secrets"]!.AsArray().Select(secret => secret!.GetValue<string>()).ToArray());
    }

    /// <summary>A report string of 1.27 million characters is read up to <see cref="BugReportRedactor.MaxTextLength"/>,
    /// redacted and cut in well under a second, and none of its secrets survive the cut.</summary>
    [Theory]
    [MemberData(nameof(LargeTexts))]
    public void LargeTexts_AreRedactedAndCut_InWellUnderASecond(string name)
    {
        var (text, secrets) = LargeText(name);
        BugReportRedactor.RedactText("warm up the rules");

        // The best of three runs: a pause of the machine (another process, a collection) lengthens one run, never the
        // three, while a quadratic rule is slow on every run.
        var redacted = "";
        var best = TimeSpan.MaxValue;
        for (var run = 0; run < 3; run++)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            redacted = BugReportRedactor.RedactText(text);
            clock.Stop();
            best = clock.Elapsed < best ? clock.Elapsed : best;
        }
        output.WriteLine($"{name}: {best.TotalMilliseconds:F1} ms for {text.Length} characters (best of 3)");

        Assert.True(best.TotalMilliseconds < 500, $"{name}: {best.TotalMilliseconds:F0} ms on {text.Length} characters.");
        Assert.EndsWith("…", redacted, StringComparison.Ordinal);
        foreach (var secret in secrets)
            Assert.DoesNotContain(secret, redacted, StringComparison.Ordinal);
    }

    /// <summary>The shape's prefix followed by its unit <paramref name="count"/> times: whole units, so that no secret
    /// is cut in two.</summary>
    private static (string Text, string[] Secrets) Repeated(string name, int count)
    {
        var shape = LargeTextShapes().Single(item => item!["name"]!.GetValue<string>() == name)!;
        var unit = shape["unit"]!.GetValue<string>();
        var builder = new System.Text.StringBuilder(shape["prefix"]!.GetValue<string>(), unit.Length * (count + 1));
        builder.Insert(builder.Length, unit, count);
        return (builder.ToString(), shape["secrets"]!.AsArray().Select(secret => secret!.GetValue<string>()).ToArray());
    }

    /// <summary>How many characters the shorter text of the linearity measure has; the longer has four times as many
    /// (64 Ki, twice the longest text the server reads).</summary>
    private const int LinearCharacters = 16 * 1024;

    /// <summary>
    /// The two passes, the rules with the decoding of escapes they read through and the encoded words, without the
    /// length limit, stay linear: on four times the text (about 64 Ki characters of
    /// each shape) they take at most ten times as long (a linear rule measures 4 to 7 times, the caches filling up; a
    /// quadratic one 16 times), plus 5 ms of timer noise. The two lengths are measured back to back, so that a load of the
    /// machine, or the coverage instrumentation, weighs on both alike, and the pair is taken again, up to fifteen times,
    /// until one shows the rules linear: a load passes, a quadratic rule fails every pair. The rules' own time limit of
    /// one second stays a guard (a quadratic rule takes seconds there: the former token rule took 6.6 s on 100,000
    /// characters in a browser).
    /// </summary>
    [Theory]
    [MemberData(nameof(LargeTexts))]
    public void TheRules_AreLinear_OnLargeTexts(string name)
    {
        var shape = LargeTextShapes().Single(item => item!["name"]!.GetValue<string>() == name)!;
        var units = (int)Math.Ceiling(LinearCharacters / (double)shape["unit"]!.GetValue<string>().Length);
        var (shorter, _) = Repeated(name, units);
        var (longer, secrets) = Repeated(name, 4 * units);
        static string Run(string text) => BugReportRedactor.RedactWhole(text);
        Run(shorter);
        var redacted = Run(longer);

        // Each round measures the two lengths back to back, so that both run under the same load (the coverage
        // instrumentation's counters and the other tests running in parallel change it from one moment to the next):
        // the rules are linear when one such pair is.
        var best = (Short: TimeSpan.MaxValue, Long: TimeSpan.MaxValue);
        static bool IsLinear((TimeSpan Short, TimeSpan Long) pair) => pair.Long.TotalMilliseconds <= 10 * pair.Short.TotalMilliseconds + 5;
        for (var round = 0; round < 15 && (round == 0 || !IsLinear(best)); round++)
        {
            var pair = (Short: Measure(() => Run(shorter)), Long: Measure(() => Run(longer)));
            if (round == 0 || pair.Long - 10 * pair.Short < best.Long - 10 * best.Short)
                best = pair;
        }
        output.WriteLine($"{name}: {best.Short.TotalMilliseconds:F2} ms for {shorter.Length} characters, {best.Long.TotalMilliseconds:F2} ms for {longer.Length}");

        Assert.True(IsLinear(best), $"{name}: {best.Short.TotalMilliseconds:F1} ms on {shorter.Length} characters, then {best.Long.TotalMilliseconds:F1} ms on {longer.Length}.");
        foreach (var secret in secrets)
            Assert.DoesNotContain(secret, redacted, StringComparison.Ordinal);
    }

    /// <summary>An object whose <paramref name="count"/> keys all become <c>Bearer [redacted]</c> once redacted, so
    /// that each needs its own <c>(n)</c> suffix.</summary>
    private static JsonObject CollidingKeys(int count)
    {
        var builder = new System.Text.StringBuilder("{");
        for (var i = 0; i < count; i++)
            builder.Append(System.Globalization.CultureInfo.InvariantCulture, $"\"Bearer abcdef{i}\":0,");
        builder.Length--;
        return JsonNode.Parse(builder.Append('}').ToString())!.AsObject();
    }

    /// <summary>
    /// Names that collide once redacted are made unique in linear time, whatever the property cap: four times the names
    /// take at most ten times as long (a suffix search restarting at <c>(2)</c> for each name is quadratic: sixteen
    /// times), plus 5 ms of timer noise, measured back to back as in <see cref="TheRules_AreLinear_OnLargeTexts"/>. The
    /// naming is measured alone: the redaction of each name, linear, would hide the quadratic part at these sizes.
    /// </summary>
    [Fact]
    public void CollidingPropertyNames_AreMadeUnique_InLinearTime()
    {
        const int Keys = 2_000;
        TimeSpan Run(int keys)
        {
            var obj = new JsonObject();
            var next = new Dictionary<string, int>(StringComparer.Ordinal);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            for (var i = 0; i < keys; i++)
                obj.Add(BugReportRedactor.UniqueName(obj, "Bearer [redacted]", next), i);
            clock.Stop();
            Assert.Equal(keys, obj.Count);
            Assert.True(obj.ContainsKey($"Bearer [redacted] ({keys})"));
            return clock.Elapsed;
        }
        Run(Keys);

        // The shortest measure of each length: a pause of the machine only ever lengthens a measure, so that a pause
        // during a short run cannot make a quadratic naming look linear.
        var best = (Short: TimeSpan.MaxValue, Long: TimeSpan.MaxValue);
        static bool IsLinear((TimeSpan Short, TimeSpan Long) pair) => pair.Long.TotalMilliseconds <= 10 * pair.Short.TotalMilliseconds + 5;
        for (var round = 0; round < 5 && (round == 0 || !IsLinear(best)); round++)
        {
            var (shorter, longer) = (Run(Keys), Run(4 * Keys));
            best = (shorter < best.Short ? shorter : best.Short, longer < best.Long ? longer : best.Long);
        }
        output.WriteLine($"colliding keys: {best.Short.TotalMilliseconds:F2} ms for {Keys}, {best.Long.TotalMilliseconds:F2} ms for {4 * Keys}");

        Assert.True(IsLinear(best), $"{best.Short.TotalMilliseconds:F1} ms on {Keys} colliding keys, then {best.Long.TotalMilliseconds:F1} ms on {4 * Keys}.");
    }

    /// <summary>The shapes of a forged browser state of about 1 MB, the largest report part the server reads.</summary>
    public static TheoryData<string> ForgedStates() => ["colliding keys", "objects of colliding keys", "flat array"];

    private static JsonObject ForgedState(string shape)
    {
        const int Bytes = 1024 * 1024;
        var builder = new System.Text.StringBuilder("{\"app\":", Bytes + 64);
        switch (shape)
        {
            case "colliding keys":
                builder.Append('{');
                for (var i = 0; builder.Length < Bytes; i++)
                    builder.Append(System.Globalization.CultureInfo.InvariantCulture, $"\"Bearer abcdef{i}\":0,");
                builder.Length--;
                builder.Append('}');
                break;
            case "objects of colliding keys":
                builder.Append('[');
                for (var i = 0; builder.Length < Bytes; i++)
                    builder.Append(System.Globalization.CultureInfo.InvariantCulture, $"{{\"Bearer abcdef{i}\":0,\"Bearer abcdeg{i}\":0,\"Bearer abcdeh{i}\":0}},");
                builder.Length--;
                builder.Append(']');
                break;
            default:
                builder.Append('[');
                while (builder.Length < Bytes)
                    builder.Append("0,");
                builder.Length--;
                builder.Append(']');
                break;
        }
        return JsonNode.Parse(builder.Append('}').ToString())!.AsObject();
    }

    private static int Nodes(JsonNode? node) => node switch
    {
        JsonObject obj => 1 + obj.Sum(property => Nodes(property.Value)),
        JsonArray array => 1 + array.Sum(Nodes),
        _ => 1,
    };

    /// <summary>
    /// A forged browser state of about 1 MB is redacted in well under a second: at most
    /// <see cref="BugReportRedactor.MaxStateProperties"/> properties per object and
    /// <see cref="BugReportRedactor.MaxStateNodes"/> nodes are kept, and what is dropped leaves a visible marker. A
    /// run ten times over the bound is not a pause of the machine: it ends the measure.
    /// </summary>
    [Theory]
    [MemberData(nameof(ForgedStates))]
    public void AForgedMegabyteState_IsRedactedInWellUnderASecond_WithItsExcessDropped(string shape)
    {
        const double BoundMs = 500;
        BugReportRedactor.Redact(CollidingKeys(10));
        JsonObject redacted = [];
        var best = TimeSpan.MaxValue;
        for (var run = 0; run == 0 || (run < 3 && best.TotalMilliseconds >= BoundMs && best.TotalMilliseconds < 10 * BoundMs); run++)
        {
            var state = ForgedState(shape);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            redacted = (JsonObject)BugReportRedactor.Redact(state)!;
            clock.Stop();
            best = clock.Elapsed < best ? clock.Elapsed : best;
        }
        output.WriteLine($"{shape}: {best.TotalMilliseconds:F1} ms");

        Assert.True(best.TotalMilliseconds < BoundMs, $"{shape}: {best.TotalMilliseconds:F0} ms.");
        Assert.True(Nodes(redacted) <= BugReportRedactor.MaxStateNodes + 2, $"{shape}: {Nodes(redacted)} nodes kept.");
        Assert.Contains(" more dropped]", redacted.ToJsonString(), StringComparison.Ordinal);
        Assert.DoesNotContain("abcdef1", redacted.ToJsonString(), StringComparison.Ordinal);
    }

    private static TimeSpan Measure(Action run)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        run();
        return clock.Elapsed;
    }
}
