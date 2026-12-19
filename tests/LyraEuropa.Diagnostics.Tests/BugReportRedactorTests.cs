// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LyraEuropa.Diagnostics.BugReports;

namespace LyraEuropa.Diagnostics.Tests;

/// <summary>The server removes secrets from everything a report carries, whatever the browser already removed.</summary>
public sealed class BugReportRedactorTests
{
    private const string Jwt = "eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxIn0.abcdefghij";

    [Theory]
    [InlineData("password")]
    [InlineData("userPassword")]
    [InlineData("client_secret")]
    [InlineData("accessToken")]
    [InlineData("apiKey")]
    [InlineData("api-key")]
    [InlineData("Authorization")]
    [InlineData("cookie")]
    [InlineData("sessionId")]
    [InlineData("connectionString")]
    [InlineData("key")]
    [InlineData("storage_key")]
    [InlineData("pa\u017Fsword")]
    [InlineData("sess\u0131on_id")]
    [InlineData("AP\u0130KEY")]
    public void SensitiveNames_AreRecognised(string name) => Assert.True(BugReportRedactor.IsSensitiveName(name));

    [Theory]
    [InlineData("keys")]
    [InlineData("monkey")]
    [InlineData("url")]
    [InlineData("description")]
    public void OrdinaryNames_AreKept(string name) => Assert.False(BugReportRedactor.IsSensitiveName(name));

    /// <summary>The cases shared with the browser (<c>redaction-cases.json</c>): every secret goes, ordinary words stay.</summary>
    public static TheoryData<string, string> SharedCases()
    {
        var cases = new TheoryData<string, string>();
        var path = Path.Combine(AppContext.BaseDirectory, "redaction-cases.json");
        foreach (var item in JsonNode.Parse(File.ReadAllText(path))!.AsArray())
            cases.Add(item!["text"]!.GetValue<string>(), item["expected"]!.GetValue<string>());
        return cases;
    }

    [Theory]
    [MemberData(nameof(SharedCases))]
    public void Texts_LoseTheirCredentials(string text, string expected) => Assert.Equal(expected, BugReportRedactor.RedactText(text));

    /// <summary>The server redacts again what the browser already redacted: a second pass changes nothing.</summary>
    [Theory]
    [MemberData(nameof(SharedCases))]
    public void RedactingTwice_ChangesNothing(string text, string expected)
    {
        Assert.NotNull(text);
        Assert.Equal(expected, BugReportRedactor.RedactText(expected));
    }

    /// <summary>The rule constants of the browser script, as (name, server source), in the order of its RULES list.</summary>
    private static readonly (string Name, string Source)[] Rules =
    [
        ("DATA_URL", BugReportRedactionPatterns.DataUrl),
        ("TOKEN", BugReportRedactionPatterns.Token),
        ("PRIVATE_KEY", BugReportRedactionPatterns.PrivateKey),
        ("USERINFO", BugReportRedactionPatterns.UserInfo),
        ("SCHEME", BugReportRedactionPatterns.Scheme),
        ("HEADER", BugReportRedactionPatterns.Header),
        ("CONNECTION", BugReportRedactionPatterns.Connection),
        ("PARAM", BugReportRedactionPatterns.Param),
        ("NAMED", BugReportRedactionPatterns.Named),
    ];

    public static TheoryData<string, string> BrowserRules()
    {
        var data = new TheoryData<string, string>();
        foreach (var (name, source) in Rules)
            data.Add(name, source);
        return data;
    }

    private static string BrowserScript() => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "lyra-bug-report.js"));

    [Theory]
    [MemberData(nameof(BrowserRules))]
    public void BrowserScript_UsesTheServersPatterns(string name, string pattern)
    {
        var literal = Regex.Match(BrowserScript(), "^const " + name + " = /(?<source>.*)/(?<flags>[a-z]*);$", RegexOptions.Multiline);

        Assert.True(literal.Success, $"The browser script has no {name} pattern.");
        Assert.Equal(pattern, literal.Groups["source"].Value);
        Assert.Equal("", literal.Groups["flags"].Value);
    }

    [Theory]
    [MemberData(nameof(BrowserRules))]
    public void EveryRule_KeepsAtMostItsFirstGroup(string name, string pattern)
    {
        var groups = new Regex(pattern).GetGroupNumbers().Length - 1;

        Assert.True(groups <= 1, $"{name} has {groups} capturing groups; the replacement keeps group 1 only.");
    }

    /// <summary>The browser decodes the escapes of the same characters as the server before its rules read a
    /// text.</summary>
    [Fact]
    public void BrowserScript_DecodesTheServersEscapedCharacters()
    {
        var literal = Regex.Match(BrowserScript(), "^const UNESCAPED = /(?<source>.*)/(?<flags>[a-z]*);$", RegexOptions.Multiline);

        Assert.True(literal.Success, "The browser script has no UNESCAPED pattern.");
        Assert.Equal(BugReportRedactionPatterns.Unescaped, literal.Groups["source"].Value);
        Assert.Equal("", literal.Groups["flags"].Value);
    }
    /// <summary>The browser's second pass reads the same words and decodes the same encodings as the server's.</summary>
    [Theory]
    [InlineData("WORD", BugReportRedactionPatterns.Word)]
    [InlineData("DECODE", BugReportRedactionPatterns.Decode)]
    [InlineData("SPACES", BugReportRedactionPatterns.Spaces)]
    public void BrowserScript_ReadsTheServersEncodedWords(string name, string pattern)
    {
        var literal = Regex.Match(BrowserScript(), "^const " + name + " = /(?<source>.*)/(?<flags>[a-z]*);$", RegexOptions.Multiline);

        Assert.True(literal.Success, $"The browser script has no {name} pattern.");
        Assert.Equal(pattern, literal.Groups["source"].Value);
        Assert.Equal("", literal.Groups["flags"].Value);
    }

    /// <summary>Each encoding the second pass knows decodes to its character, three levels deep at most, a percent
    /// encoding of percent signs at any depth at once; a character reference past U+FFFF, a named one outside the legacy
    /// set without its semicolon and a lone backslash stay as written.</summary>
    [Theory]
    [InlineData("%3Fcode%3D", "?code=")]
    [InlineData("%25253D", "=")]
    [InlineData("%2525253D", "=")]
    [InlineData("%252525252526", "&")]
    [InlineData("&equals;&colon;&sol;&quest;&num;&QUOT;&amp&#61&#x3d", "=:/?#\"&==")]
    [InlineData("&apos&equals", "&apos&equals")]
    [InlineData("\\u0027a\\\\u0026b\\/c", "'a&b/c")]
    [InlineData("\\\\\\\"a\\\"b\\\\/c", "\"a\"b/c")]
    [InlineData("&#39;&#x27;&#X2F;&quot;&apos;&amp;&lt;&gt;", "''/\"'&<>")]
    [InlineData("&#128512;&#x1F600;&#12345678;", "&#128512;&#x1F600;&#12345678;")]
    [InlineData("'\"'\"'x'\\''", "'x'")]
    [InlineData("C:\\users\\uZZZZ\\n", "C:\\users\\uZZZZ\\n")]
    public void EncodedWords_AreDecodedInACopy(string word, string expected) => Assert.Equal(expected, BugReportRedactor.Decoded(word));

    [Fact]
    public void BrowserScript_JoinsTheRulesAsTheServerDoes()
    {
        var script = BrowserScript();
        var names = string.Join(", ", Rules.Select(rule => rule.Name));

        Assert.Contains("const RULES = [" + names + "];", script, StringComparison.Ordinal);
        Assert.Contains("const REDACT = new RegExp(RULES.map(rule => `(?:${rule.source})`).join('|'), 'gi');", script, StringComparison.Ordinal);
        Assert.Equal(BugReportRedactionPatterns.All, string.Join("|", Rules.Select(rule => "(?:" + rule.Source + ")")));
    }

    [Fact]
    public void ServerRules_RunAsOneCaseInsensitivePass()
    {
        var rules = BugReportRedactor.TextRules();

        Assert.Equal(BugReportRedactionPatterns.All, rules.ToString());
        Assert.Equal(RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, rules.Options & ~RegexOptions.Compiled);
        Assert.Equal(TimeSpan.FromMilliseconds(BugReportRedactor.MatchTimeoutMilliseconds), rules.MatchTimeout);
    }

    /// <summary>The browser reads the Kelvin sign as a K because it is the only character outside ASCII that .NET's
    /// case-insensitive matching equates with an ASCII letter; a runtime that adds another breaks this test.</summary>
    [Fact]
    public void CaseInsensitiveMatching_EquatesOnlyTheKelvinSignWithAnAsciiLetter()
    {
        var letter = new Regex("^[A-Za-z]$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        var equated = Enumerable.Range(0x80, 0x10000 - 0x80)
            .Where(code => code is < 0xD800 or > 0xDFFF)
            .Where(code => letter.IsMatch(((char)code).ToString()))
            .ToArray();

        Assert.Equal([0x212A], equated);
    }

    [Fact]
    public void ALongJsonText_KeepsItsStart_WhenTheLimitCutsIt()
    {
        var text = "{\"items\":[" + string.Join(",", Enumerable.Range(0, 5000).Select(i => "{\"id\":" + i + ",\"name\":\"item" + i + "\"}")) + "]}";

        var redacted = BugReportRedactor.RedactText(text);

        Assert.StartsWith("{\"items\":[{\"id\":0,\"name\":\"item0\"}", redacted, StringComparison.Ordinal);
        Assert.EndsWith("…", redacted, StringComparison.Ordinal);
        Assert.True(redacted.Length > BugReportRedactor.MaxTextLength - 40, $"{redacted.Length} characters kept.");
    }

    [Fact]
    public void ALongText_LosesItsLastWord_WhenTheLimitCutsIt()
    {
        var text = new string('x', BugReportRedactor.MaxTextLength - 12) + " Bearer abcdefghijklmnopqrstuvwxyz0123456789";

        var redacted = BugReportRedactor.RedactText(text);

        Assert.EndsWith(" Bearer …", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("abcd", redacted, StringComparison.Ordinal);
    }

    [Fact]
    public void ARuleThatRunsOutOfTime_DropsTheWholeText()
    {
        var catastrophic = new Regex("(a+)+$", RegexOptions.None, TimeSpan.FromMilliseconds(1));

        var redacted = BugReportRedactor.Apply(catastrophic, new string('a', 40) + "! secret=kept-if-it-gave-up");

        Assert.Equal(BugReportRedactor.Redacted, redacted);
    }

    [Fact]
    public void Nodes_AreRedactedInPlace_InObjectsAndArrays()
    {
        var node = new JsonObject
        {
            ["password"] = "hunter2",
            ["nested"] = new JsonObject { ["apiKey"] = 42, ["note"] = "Bearer abcdefghijkl" },
            ["list"] = new JsonArray("plain", new JsonObject { ["token"] = "t" }, Jwt, 7),
            ["count"] = 3,
        };

        BugReportRedactor.Redact(node);

        Assert.Equal(BugReportRedactor.Redacted, node["password"]!.GetValue<string>());
        Assert.Equal(BugReportRedactor.Redacted, node["nested"]!["apiKey"]!.GetValue<string>());
        Assert.Equal("Bearer [redacted]", node["nested"]!["note"]!.GetValue<string>());
        Assert.Equal("plain", node["list"]![0]!.GetValue<string>());
        Assert.Equal(BugReportRedactor.Redacted, node["list"]![1]!["token"]!.GetValue<string>());
        Assert.Equal(BugReportRedactor.Redacted, node["list"]![2]!.GetValue<string>());
        Assert.Equal(7, node["list"]![3]!.GetValue<int>());
        Assert.Equal(3, node["count"]!.GetValue<int>());
    }

    /// <summary>A state keyed by address or by token (a cache) loses the secrets of its keys, and two keys that become
    /// the same stay apart.</summary>
    [Fact]
    public void PropertyNames_LoseTheirSecrets_AndStayUnique()
    {
        var node = JsonNode.Parse("""
            {"cache":{"https://api.x.com/v1?access_token=SECRET6":"ok","Bearer TOPAZ7abcdef":1,"Bearer OTHER8abcdef":2,
             "Bearer [redacted] (2)":3,"plain":{"Bearer RUBY9abcdef":"Bearer JADE0abcdef"},"password":"p"}}
            """)!.AsObject();

        BugReportRedactor.Redact(node);

        var cache = node["cache"]!.AsObject();
        Assert.Equal(
            ["https://api.x.com/v1?access_token=[redacted]", "Bearer [redacted]", "Bearer [redacted] (2)", "Bearer [redacted] (2) (2)", "plain", "password"],
            cache.Select(property => property.Key));
        // The original name holds "token": a sensitive name, its value goes whole.
        Assert.Equal(BugReportRedactor.Redacted, cache["https://api.x.com/v1?access_token=[redacted]"]!.GetValue<string>());
        Assert.Equal(1, cache["Bearer [redacted]"]!.GetValue<int>());
        Assert.Equal(2, cache["Bearer [redacted] (2)"]!.GetValue<int>());
        Assert.Equal("Bearer [redacted]", cache["plain"]!["Bearer [redacted]"]!.GetValue<string>());
        Assert.Equal(BugReportRedactor.Redacted, cache["password"]!.GetValue<string>());
        foreach (var secret in new[] { "SECRET6", "TOPAZ7", "OTHER8", "RUBY9", "JADE0" })
            Assert.DoesNotContain(secret, node.ToJsonString(), StringComparison.Ordinal);
    }

    /// <summary>Past <see cref="BugReportRedactor.MaxStateProperties"/> properties an object keeps its first ones and a
    /// <c>…</c> property saying how many were dropped; past the node budget, an array and an object end the same
    /// way.</summary>
    [Fact]
    public void AStatePastItsLimits_KeepsItsStart_AndSaysWhatWasDropped()
    {
        var wide = new JsonObject();
        for (var i = 0; i < BugReportRedactor.MaxStateProperties + 50; i++)
            wide["p" + i] = i;
        var deep = new JsonObject { ["list"] = new JsonArray(1, 2, 3, 4, 5, 6), ["after"] = 7 };

        BugReportRedactor.Redact(wide);
        BugReportRedactor.Redact(deep, maxProperties: 10, maxNodes: 5);

        Assert.Equal(BugReportRedactor.MaxStateProperties + 1, wide.Count);
        Assert.Equal("p0", wide.First().Key);
        Assert.Equal("p99", wide.ElementAt(BugReportRedactor.MaxStateProperties - 1).Key);
        Assert.Equal("[50 more dropped]", wide[BugReportRedactor.Dropped]!.GetValue<string>());
        // The root, the list and three of its items make the five nodes; the rest of the list and the next property go.
        Assert.Equal("""{"list":[1,2,3,"[3 more dropped]"],"\u2026":"[1 more dropped]"}""", deep.ToJsonString());
    }

    [Fact]
    public void Report_RedactsTextsPageAndBothStates()
    {
        var report = BugReportSamples.Report() with
        {
            Description = "it broke, my token is " + Jwt,
            VoiceTranscript = "Bearer abcdefghijklmn",
            Page = new BugReportPage("https://app/x?token=abc", "Title"),
            JsState = new JsonObject { ["console"] = new JsonArray("fetch /a?api_key=zzz") },
            DotnetState = new JsonObject { ["providers"] = new JsonObject { ["secret"] = "s" } },
        };

        var redacted = BugReportRedactor.Redact(report);

        Assert.Equal("it broke, my token is [redacted]", redacted.Description);
        Assert.Equal("Bearer [redacted]", redacted.VoiceTranscript);
        Assert.Equal("https://app/x?token=[redacted]", redacted.Page.Url);
        Assert.Equal("fetch /a?api_key=[redacted]", redacted.JsState["console"]![0]!.GetValue<string>());
        Assert.Equal(BugReportRedactor.Redacted, redacted.DotnetState["providers"]!["secret"]!.GetValue<string>());
    }
}

/// <summary>Reports for the tests.</summary>
internal static class BugReportSamples
{
    public static readonly DateTimeOffset Noon = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

    public static BugReport Report(Guid? id = null, DateTimeOffset? at = null) => new()
    {
        ReportId = id ?? Guid.NewGuid(),
        CreatedAt = at ?? Noon,
        AppName = "Sample",
        AppVersion = "1.2.3",
        Environment = "Test",
        User = new BugReportUser("u-1", "Ada", ["Admin"]),
        Page = new BugReportPage("https://app/page", "Page"),
        Description = "Something broke",
        JsState = new JsonObject { ["url"] = "https://app/page" },
        DotnetState = new JsonObject { ["application"] = new JsonObject { ["name"] = "Sample" } },
    };

    /// <summary>The smallest valid PNG: its signature and an empty image header are enough for the size checks.</summary>
    public static byte[] Png(int extra = 16) => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, .. new byte[extra]];
}
