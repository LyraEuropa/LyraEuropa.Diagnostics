// SPDX-License-Identifier: EUPL-1.2
using System.Buffers;
using System.Collections.Frozen;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace LyraEuropa.Diagnostics.BugReports;

/// <summary>
/// Removes secrets from a report before it is stored or sent. The server applies it to everything the browser sent and
/// to its own state, whatever the browser already removed: it never trusts the client.
/// <list type="bullet">
/// <item>A property whose name says it holds a secret (password, secret, token, api key, authorization, cookie,
/// credential, session id, private key, connection string) gets <see cref="Redacted"/> as its whole value; every
/// property name is redacted like a text too (a state keyed by address or by token).</item>
/// <item>In every string, the rules of <see cref="BugReportRedactionPatterns"/>, in one pass: base64 payloads of
/// <c>data:</c> addresses, JSON Web Tokens and data protection payloads, PEM private key blocks, passwords and
/// tokens in the user information of an address (<c>https://user:password@host</c>), <c>Bearer</c> and <c>Basic</c>
/// credentials, secret header lines (<c>Cookie:</c>, <c>Authorization:</c>, <c>X-Api-Key:</c>,
/// <c>Ocp-Apim-Subscription-Key:</c>...), connection string secrets (<c>Password=</c>, <c>AccountKey=</c>...) up to
/// the next segment, the values of parameters whose name ends with a sensitive word (<c>client_secret=</c>,
/// <c>X-Amz-Signature=</c>...), and unquoted <c>password: value</c>, <c>secret: value</c>, <c>apikey: value</c>
/// lines: an unquoted value up to the end of its line or the next parameter, a quoted value whole. The rules read the
/// text with its <c>\uXXXX</c> escapes of quotes and name characters decoded (see
/// <see cref="BugReportRedactionPatterns.Unescaped"/>).</item>
/// <item>Then every word (a run of characters without a space or a line break) that carries an encoding, a
/// percent-encoded byte, a <c>\uXXXX</c> escape, an HTML character reference or a shell-quoted quote, is decoded in a
/// copy (see <see cref="BugReportRedactionPatterns.Decode"/>, three rounds, so a value encoded three times is read):
/// when the same rules find a secret in that copy, the whole word is replaced by <see cref="Redacted"/>. An address
/// carried by another (<c>?next=%2Fcb%3Fcode%3D...</c>) goes whole, wherever its value ends; a word whose secrets are
/// already replaced stays.</item>
/// <item>A state keeps at most <see cref="MaxStateProperties"/> properties per object and
/// <see cref="MaxStateNodes"/> nodes in all; what is dropped leaves a marker.</item>
/// </list>
/// </summary>
public static partial class BugReportRedactor
{
    /// <summary>What a removed value is replaced with.</summary>
    public const string Redacted = "[redacted]";

    /// <summary>The most properties an object of a state keeps, in their order: the browser keeps as many of a host's
    /// state (<c>MAX_STATE_ITEMS</c> in <c>lyra-bug-report.js</c>). The rest is replaced by one <see cref="Dropped"/>
    /// property saying how many went.</summary>
    public const int MaxStateProperties = 100;

    /// <summary>The most nodes (objects, arrays and values) a state keeps, counted in document order: a browser state
    /// holds about 3,000 at most, the server's own a few hundred plus the host's providers. Past it, each array and object
    /// being read ends with a marker saying how many of its items went.</summary>
    public const int MaxStateNodes = 10_000;

    /// <summary>The name of the marker property that ends an object past its limits, and the start of nothing else:
    /// its value says how many properties went (<c>[50 more dropped]</c>); an array ends with that text as its last
    /// item.</summary>
    public const string Dropped = "…";

    [GeneratedRegex(@"(pass(word|wd|phrase)?|secret|token|api[-_]?key|authori[sz]ation|cookie|credential|session[-_]?id|private[-_]?key|connection[-_]?string|^key$|[-_]key$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SensitiveName();

    /// <summary>How long the rules may take on one text before the text is dropped whole. They are linear in the
    /// length of the text (see <see cref="BugReportRedactionPatterns"/>): this is a guard, not a budget.</summary>
    internal const int MatchTimeoutMilliseconds = 1000;

    /// <summary>Every free-text rule in one alternation, run in a single pass.</summary>
    [GeneratedRegex(BugReportRedactionPatterns.All, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeoutMilliseconds)]
    internal static partial Regex TextRules();

    [GeneratedRegex(BugReportRedactionPatterns.Word, RegexOptions.CultureInvariant)]
    internal static partial Regex Words();

    [GeneratedRegex(BugReportRedactionPatterns.Decode, RegexOptions.CultureInvariant)]
    internal static partial Regex Encodings();

    [GeneratedRegex(BugReportRedactionPatterns.Unescaped, RegexOptions.CultureInvariant)]
    private static partial Regex UnescapedCharacter();

    /// <summary>The characters a <c>\uXXXX</c> escape is decoded to before the rules read a text.</summary>
    private static readonly SearchValues<char> Unescaped = SearchValues.Create(
        Enumerable.Range(0, 128).Select(code => (char)code).Where(character => UnescapedCharacter().IsMatch(character.ToString())).ToArray());

    /// <summary>Whether a property called <paramref name="name"/> holds a secret.</summary>
    /// <param name="name">The property's name.</param>
    public static bool IsSensitiveName(string name) => SensitiveName().IsMatch(Folded(name ?? ""));

    /// <summary>The letters outside ASCII that the case-insensitive rules would not equate with the ASCII letter they
    /// stand for: the long s (U+017F, an <c>s</c>), the dotless i (U+0131, an <c>i</c>) and the dotted capital I (U+0130,
    /// an <c>I</c>). The Kelvin sign needs nothing here: .NET already matches it as a <c>k</c>.</summary>
    private static readonly SearchValues<char> FoldedLetters = SearchValues.Create("\u017F\u0131\u0130");

    /// <summary><paramref name="text"/> with its <see cref="FoldedLetters"/> read as the ASCII letter they stand for,
    /// character for character: <c>paſsword</c> reads <c>password</c>.</summary>
    internal static string Folded(string text)
    {
        if (text.AsSpan().IndexOfAny(FoldedLetters) < 0)
            return text;
        return string.Create(text.Length, text, static (span, source) =>
        {
            for (var i = 0; i < source.Length; i++)
            {
                span[i] = source[i] switch
                {
                    '\u017F' => 's',
                    '\u0131' => 'i',
                    '\u0130' => 'I',
                    var other => other,
                };
            }
        });
    }

    /// <summary>The longest part of a text the rules read: past it, the rest of the text is dropped before the
    /// redaction, so a huge string in a report costs the same as a long one.</summary>
    public const int MaxTextLength = 32 * 1024;

    /// <summary>What ends a word when a text is cut: a space, a quote, a comma, a bracket, a brace, a parenthesis or an
    /// angle bracket, as <c>cut()</c> in the browser reads it.</summary>
    private static readonly SearchValues<char> WordEnds = SearchValues.Create(" \t\r\n\"',[]{}()<>");

    /// <summary><paramref name="text"/> with its base64 payloads, tokens, credentials, secret headers, connection string
    /// secrets and sensitive parameter values replaced (see <see cref="BugReportRedactionPatterns"/>), in one pass. A
    /// text longer than <see cref="MaxTextLength"/> is cut to it first, then loses its last word too (what follows its
    /// last space, quote, comma, bracket, brace, parenthesis or angle bracket), followed by <c>…</c>: a secret cut in
    /// two by the limit never shows. A text the rules cannot finish in time is replaced whole: a secret never goes
    /// through because the redaction gave up.</summary>
    /// <remarks>Case-insensitive matching in .NET equates one non-ASCII character with an ASCII letter, the Kelvin sign
    /// (U+212A) with <c>k</c>; the browser's <c>redact()</c> reads that sign as a <c>K</c> too, so both sides match the
    /// same texts.</remarks>
    /// <param name="text">Any text: a message, an address, a description.</param>
    public static string RedactText(string text)
    {
        if (string.IsNullOrEmpty(text))
            return text ?? "";
        if (text.Length <= MaxTextLength)
            return RedactWhole(text);
        var redacted = RedactWhole(text[..MaxTextLength]);
        return string.Concat(redacted.AsSpan(0, redacted.AsSpan().LastIndexOfAny(WordEnds) + 1), "…");
    }

    /// <summary>The two passes on the whole of <paramref name="text"/>: the rules, then the encoded words (see
    /// <see cref="RedactEncodedWords"/>).</summary>
    internal static string RedactWhole(string text) => RedactEncodedWords(Apply(TextRules(), text));

    /// <summary>
    /// <paramref name="text"/> with each word that hides a secret behind an encoding replaced whole by
    /// <see cref="Redacted"/>: a copy of the word is decoded (see <see cref="Decoded"/>), and when the rules take
    /// something out of that copy (a marker they only add, after a name whose value is the next word, takes nothing
    /// out), the word goes; so does it when they take something out of the copy read with its decoded spaces as
    /// separators (see <see cref="TakesFromSpaced"/>). When the copy ends with a name and its separator
    /// (<c>password&amp;colon;</c>), its value is the next word on the same line: that word is replaced whole, unless it
    /// already starts with <see cref="Redacted"/>. The rules already ran on the text, so the names they anchor on (<c>Bearer</c>,
    /// <c>Authorization:</c>, <c>secret:</c>) were handled before a word that swallows them is replaced; a word with no
    /// encoding is left as the rules left it. Both regular expressions of this pass are a single linear scan, without
    /// backtracking.
    /// </summary>
    internal static string RedactEncodedWords(string text)
    {
        var valueNext = false;
        var end = 0;
        return Words().Replace(text, word =>
        {
            var follows = valueNext && text.AsSpan(end, word.Index - end).IndexOfAny('\r', '\n') < 0;
            valueNext = false;
            end = word.Index + word.Length;
            if (follows)
                return word.Value.StartsWith(Redacted, StringComparison.Ordinal) ? word.Value : Redacted;
            var decoded = Decoded(word.Value);
            if (decoded == word.Value)
                return word.Value;
            var applied = Apply(TextRules(), decoded);
            if (WithoutMarkers(applied) != WithoutMarkers(decoded) || TakesFromSpaced(decoded))
                return Redacted;
            valueNext = applied.EndsWith(Redacted, StringComparison.Ordinal) && !decoded.EndsWith(Redacted, StringComparison.Ordinal);
            return word.Value;
        });
    }

    /// <summary>Whether the rules take something out of <paramref name="decoded"/>, a decoded word, once each run of the
    /// spaces and line breaks its encodings stood for (<c>password%0Avalue</c>, <c>token&amp;Tab;value</c>) reads as a
    /// <c>: </c> separator: a word holds no space as written, so these all come from an encoding.</summary>
    private static bool TakesFromSpaced(string decoded)
    {
        if (decoded.AsSpan().IndexOfAny(DecodedSpaces) < 0)
            return false;
        var spaced = Spaces().Replace(decoded, ": ");
        return WithoutMarkers(Apply(TextRules(), spaced)) != WithoutMarkers(spaced);
    }

    /// <summary>The spaces and line breaks an encoding may stand for in a decoded word.</summary>
    private static readonly SearchValues<char> DecodedSpaces = SearchValues.Create(" \t\r\n\f\v\u00A0");

    [GeneratedRegex(BugReportRedactionPatterns.Spaces, RegexOptions.CultureInvariant)]
    private static partial Regex Spaces();

    /// <summary><paramref name="text"/> without its <see cref="Redacted"/> markers.</summary>
    private static string WithoutMarkers(string text) => text.Replace(Redacted, "", StringComparison.Ordinal);

    /// <summary><paramref name="word"/> with its encodings decoded (see <see cref="BugReportRedactionPatterns.Decode"/>),
    /// three rounds at most, each linear: an address encoded three times inside others reads plain.</summary>
    internal static string Decoded(string word)
    {
        for (var round = 0; round < 3; round++)
        {
            var next = Encodings().Replace(word, DecodedCharacter);
            if (next == word)
                break;
            word = next;
        }
        return word;
    }

    /// <summary>The groups of <see cref="BugReportRedactionPatterns.Decode"/> that hold a character code, with the way
    /// each is written: the byte, the <c>\u</c> code and the hexadecimal reference in hexadecimal, the decimal reference
    /// in decimal.</summary>
    private static readonly (int Group, NumberStyles Style)[] CodeGroups =
    [
        (1, NumberStyles.AllowHexSpecifier),
        (2, NumberStyles.AllowHexSpecifier),
        (4, NumberStyles.AllowHexSpecifier),
        (3, NumberStyles.None),
    ];

    /// <summary>The characters the named HTML references of <see cref="BugReportRedactionPatterns.Decode"/> stand for.</summary>
    private static readonly FrozenDictionary<string, string> NamedCharacters = new Dictionary<string, string>
    {
        ["quot"] = "\"",
        ["QUOT"] = "\"",
        ["apos"] = "'",
        ["amp"] = "&",
        ["AMP"] = "&",
        ["lt"] = "<",
        ["LT"] = "<",
        ["gt"] = ">",
        ["GT"] = ">",
        ["equals"] = "=",
        ["colon"] = ":",
        ["sol"] = "/",
        ["quest"] = "?",
        ["num"] = "#",
        ["semi"] = ";",
        ["comma"] = ",",
        ["period"] = ".",
        ["lowbar"] = "_",
        ["percnt"] = "%",
        ["plus"] = "+",
        ["Tab"] = "\t",
        ["NewLine"] = "\n",
        ["nbsp"] = "\u00A0",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>The character an encoding stands for, or the encoding as written when it is a character reference past
    /// U+FFFF.</summary>
    private static string DecodedCharacter(Match match)
    {
        if (CodeOf(match.Groups) is { } code)
            return code <= 0xFFFF ? ((char)code).ToString() : match.Value;
        return NamedCharacters.GetValueOrDefault(match.Groups[5].Value) ?? QuoteOf(match.Value);
    }

    /// <summary>The character code a byte, <c>\u</c> or numeric reference encoding holds; null for a named or a quote
    /// encoding.</summary>
    private static int? CodeOf(GroupCollection groups)
    {
        foreach (var (group, style) in CodeGroups)
        {
            if (groups[group].Success)
                return int.Parse(groups[group].Value, style, CultureInfo.InvariantCulture);
        }
        return null;
    }

    /// <summary>The quote an escaped quote (<c>\"</c>, any number of backslashes) or a shell-quoted quote
    /// (<c>'"'"'</c>, <c>'\''</c>) stands for: the last character of an escape, else a single quote.</summary>
    private static string QuoteOf(string encoding) => encoding[0] == '\\' ? encoding[^1..] : "'";

    /// <summary>
    /// <paramref name="rule"/> run on <paramref name="text"/> read with its escapes decoded, each match replaced in the
    /// text itself by the part its rule keeps (its group 1, at the start of the match) and <see cref="Redacted"/>; or
    /// <see cref="Redacted"/> alone when the rule runs past its time limit.
    /// </summary>
    internal static string Apply(Regex rule, string text)
    {
        try
        {
            var (subject, map) = Readable(text);
            var match = rule.Match(subject);
            if (!match.Success)
                return text;
            var result = new StringBuilder(text.Length);
            var last = 0;
            for (; match.Success; match = match.NextMatch())
            {
                var kept = At(map, match.Index + KeptLength(match));
                result.Append(text, last, kept - last).Append(Redacted);
                last = At(map, match.Index + match.Length);
            }
            return result.Append(text, last, text.Length - last).ToString();
        }
        catch (RegexMatchTimeoutException)
        {
            return Redacted;
        }
    }

    /// <summary>The length of the part a match keeps: its first group that took part, else nothing.</summary>
    private static int KeptLength(Match match)
    {
        for (var group = 1; group < match.Groups.Count; group++)
        {
            if (match.Groups[group].Success)
                return match.Groups[group].Length;
        }
        return 0;
    }

    /// <summary>Where the character at <paramref name="index"/> of the decoded text starts in the text.</summary>
    private static int At(List<int>? map, int index) => map is null ? index : map[index];

    /// <summary>
    /// <paramref name="text"/> as the rules read it, and, when it changed, where each of its characters starts in the
    /// text (the characters an escape is decoded to all start where the escape does). A run of backslashes followed by
    /// <c>uXXXX</c> or <c>/</c> is read as JSON reads it:
    /// <list type="bullet">
    /// <item>A quote (<c>\u0022</c>, <c>\u0027</c>) stays an escaped quote: <c>\u0022</c> is read <c>\"</c>, so that a
    /// quote inside a quoted value never closes it, while the quotes of a JSON text nested in a string
    /// (<c>{\u0022password\u0022:\u0022v\u0022}</c>) read as the escaped JSON the rules know. Each further level of
    /// escaping doubles the run (<c>\\u0022</c>, written by a serializer run twice, is read <c>\\\"</c>), so a run of
    /// n backslashes is read as n of them when n is odd, as 2 q(n/2) + 1 when it is even.</item>
    /// <item>Another character of <see cref="BugReportRedactionPatterns.Unescaped"/> (<c>pass\u0077ord</c>, an
    /// escaped slash <c>https:\/\/</c>) is decoded when the run is odd, the pairs before it kept; an even run escapes
    /// the backslash itself and is read as written.</item>
    /// </list>
    /// Any other escape is read as written: <c>&amp;</c>, <c>:</c>, <c>=</c>, a space or a line break written as an
    /// escape never ends a value early. The HTML character references of a quote (see <see cref="QuoteEntityAt"/>) are
    /// read as an escaped quote too (<c>{&amp;quot;password&amp;quot;: &amp;quot;v&amp;quot;}</c> reads as the escaped
    /// JSON <c>{\"password\": \"v\"}</c>), and the <see cref="FoldedLetters"/> as the ASCII letter they stand for.
    /// </summary>
    private static (string Subject, List<int>? Map) Readable(string text)
    {
        text = Folded(text);
        if (!text.Contains("\\u", StringComparison.Ordinal) && !text.Contains("\\/", StringComparison.Ordinal) && !text.Contains('&', StringComparison.Ordinal))
            return (text, null);
        var subject = new StringBuilder(text.Length);
        var map = new List<int>(text.Length + 1);
        var index = 0;
        while (index < text.Length)
        {
            if (text[index] == '&' && QuoteEntityAt(text, index) is var (quote, entityLength) && entityLength > 0)
            {
                subject.Append('\\').Append(quote);
                map.Add(index);
                map.Add(index);
                index += entityLength;
                continue;
            }
            if (text[index] != '\\')
            {
                subject.Append(text[index]);
                map.Add(index++);
                continue;
            }
            var end = text.AsSpan(index).IndexOfAnyExcept('\\') is var length and >= 0 ? index + length : text.Length;
            var (character, size) = EscapeAt(text, end);
            var kept = KeptBackslashes(character, end - index);
            if (kept < 0)
            {
                for (; index < end; index++)
                {
                    subject.Append('\\');
                    map.Add(index);
                }
                continue;
            }
            subject.Append('\\', kept).Append(character);
            map.AddRange(Enumerable.Repeat(index, kept + 1));
            index = end + size;
        }
        map.Add(text.Length);
        return (subject.ToString(), map);
    }

    /// <summary>
    /// The quote an HTML character reference at <paramref name="index"/> stands for, with its length: <c>&amp;quot;</c>,
    /// <c>&amp;apos;</c>, <c>&amp;#34;</c>, <c>&amp;#39;</c>, <c>&amp;#x22;</c>, <c>&amp;#x27;</c> (leading zeros and
    /// either case of the <c>x</c> and the digits allowed), and <c>&amp;quot</c> or a numeric one without its semicolon,
    /// as a browser reads them; a length of 0 for anything else.
    /// </summary>
    private static (char Quote, int Length) QuoteEntityAt(string text, int index)
    {
        var rest = text.AsSpan(index);
        var named = NamedQuoteAt(rest);
        return named.Length > 0 ? named : NumericQuoteAt(rest);
    }

    /// <summary>The quote a named reference at the start of <paramref name="rest"/> stands for (<c>&amp;quot</c>,
    /// <c>&amp;QUOT</c>, <c>&amp;apos;</c>), with its length; a length of 0 for anything else.</summary>
    private static (char Quote, int Length) NamedQuoteAt(ReadOnlySpan<char> rest)
    {
        if (rest.StartsWith("&quot", StringComparison.Ordinal) || rest.StartsWith("&QUOT", StringComparison.Ordinal))
            return ('"', rest.Length > 5 && rest[5] == ';' ? 6 : 5);
        return rest.StartsWith("&apos;", StringComparison.Ordinal) ? ('\'', 6) : ('\0', 0);
    }

    /// <summary>The quote a numeric reference at the start of <paramref name="rest"/> stands for (decimal 34 or 39,
    /// hexadecimal 22 or 27, up to 7 digits, leading zeros allowed), with its length; a length of 0 for anything
    /// else.</summary>
    private static (char Quote, int Length) NumericQuoteAt(ReadOnlySpan<char> rest)
    {
        if (!rest.StartsWith("&#", StringComparison.Ordinal))
            return ('\0', 0);
        var hex = rest.Length > 2 && rest[2] is 'x' or 'X';
        var start = hex ? 3 : 2;
        var digits = DigitCount(rest[start..], hex);
        if (digits is 0 or > 7)
            return ('\0', 0);
        var code = int.Parse(rest.Slice(start, digits), hex ? NumberStyles.AllowHexSpecifier : NumberStyles.None, CultureInfo.InvariantCulture);
        var length = start + digits + (start + digits < rest.Length && rest[start + digits] == ';' ? 1 : 0);
        return QuoteOfCode(code) is var quote and not '\0' ? (quote, length) : ('\0', 0);
    }

    /// <summary>The number of leading digits of <paramref name="text"/>, hexadecimal or decimal.</summary>
    private static int DigitCount(ReadOnlySpan<char> text, bool hex)
    {
        var count = text.IndexOfAnyExcept(hex ? "0123456789abcdefABCDEF" : "0123456789");
        return count >= 0 ? count : text.Length;
    }

    /// <summary>The quote a character code stands for (34 the double quote, 39 the single quote); <c>\0</c> for any
    /// other.</summary>
    private static char QuoteOfCode(int code) => code switch
    {
        34 => '"',
        39 => '\'',
        _ => '\0',
    };

    /// <summary>How many backslashes a run of <paramref name="run"/> of them followed by an escape of
    /// <paramref name="character"/> is read with (see <see cref="Readable"/>); -1 when the run is read as written.</summary>
    private static int KeptBackslashes(char character, int run) => character switch
    {
        '\0' => -1,
        '"' or '\'' => QuoteBackslashes(run),
        _ => run % 2 == 1 ? run - 1 : -1,
    };

    /// <summary>The backslashes of an escaped quote after a run of <paramref name="run"/> of them: the run itself when
    /// it is odd, else one level of escaping more than half of it.</summary>
    private static int QuoteBackslashes(int run) => run % 2 == 1 ? run : 2 * QuoteBackslashes(run / 2) + 1;

    /// <summary>What follows a run of backslashes at <paramref name="index"/>: an escaped slash, or a <c>uXXXX</c> escape
    /// of a character of <see cref="BugReportRedactionPatterns.Unescaped"/>, with its length; <c>\0</c> for anything
    /// else.</summary>
    private static (char Character, int Size) EscapeAt(string text, int index)
    {
        if (index < text.Length && text[index] == '/')
            return ('/', 1);
        if (index + 5 > text.Length || text[index] != 'u'
            || !ushort.TryParse(text.AsSpan(index + 1, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var code)
            || !Unescaped.Contains((char)code))
            return ('\0', 0);
        return ((char)code, 5);
    }
    /// <summary>Redacts <paramref name="node"/> in place: sensitive properties, every property name (a cache keyed by
    /// address, say) and every string under it; past <see cref="MaxStateProperties"/> properties in an object, or
    /// <see cref="MaxStateNodes"/> nodes in all, the rest is dropped and a marker says how much.</summary>
    /// <param name="node">An object, an array or a value; null is left as it is.</param>
    /// <returns>The node to keep: the same one, or a new string value when <paramref name="node"/> was a string.</returns>
    public static JsonNode? Redact(JsonNode? node) => Redact(node, MaxStateProperties, MaxStateNodes);

    /// <summary><see cref="Redact(JsonNode)"/> with other limits.</summary>
    internal static JsonNode? Redact(JsonNode? node, int maxProperties, int maxNodes) =>
        Redact(node, new Budget(maxProperties, maxNodes));

    private static JsonNode? Redact(JsonNode? node, Budget budget)
    {
        budget.Nodes--;
        switch (node)
        {
            case JsonObject obj:
                RedactProperties(obj, budget);
                return obj;
            case JsonArray array:
                RedactItems(array, budget);
                return array;
            case JsonValue value when value.TryGetValue<string>(out var text):
                var redacted = RedactText(text);
                return redacted == text ? value : JsonValue.Create(redacted);
            default:
                return node;
        }
    }

    /// <summary>The items of <paramref name="array"/> redacted, up to the end of the node budget: the rest is replaced
    /// by one marker item.</summary>
    private static void RedactItems(JsonArray array, Budget budget)
    {
        for (var i = 0; i < array.Count; i++)
        {
            if (budget.Nodes <= 0)
            {
                var dropped = array.Count - i;
                while (array.Count > i)
                    array.RemoveAt(array.Count - 1);
                array.Add(MoreDropped(dropped));
                return;
            }
            var child = array[i];
            var cleaned = Redact(child, budget);
            if (!ReferenceEquals(cleaned, child))
                array[i] = cleaned;
        }
    }

    /// <summary>The values of <paramref name="obj"/> redacted, a sensitive one replaced whole, and its names redacted
    /// like any text, up to <see cref="Budget.MaxProperties"/> properties and the end of the node budget: the rest is
    /// replaced by one <see cref="Dropped"/> property. Two names that become the same (<c>Bearer [redacted]</c>) stay
    /// apart: the second and next get <c> (2)</c>, <c> (3)</c>... appended, in the order of the object.</summary>
    private static void RedactProperties(JsonObject obj, Budget budget)
    {
        var properties = obj.ToList();
        obj.Clear();
        var next = new Dictionary<string, int>(StringComparer.Ordinal);
        var kept = 0;
        while (kept < properties.Count && kept < budget.MaxProperties && budget.Nodes > 0)
        {
            var (name, child) = (properties[kept].Key, properties[kept].Value);
            JsonNode? cleaned;
            if (IsSensitiveName(name))
            {
                budget.Nodes--;
                cleaned = JsonValue.Create(Redacted);
            }
            else
            {
                cleaned = Redact(child, budget);
            }
            obj.Add(UniqueName(obj, RedactText(name), next), cleaned);
            kept++;
        }
        if (kept < properties.Count)
            obj.Add(UniqueName(obj, Dropped, next), MoreDropped(properties.Count - kept));
    }

    private static JsonValue MoreDropped(int count) =>
        JsonValue.Create(string.Create(CultureInfo.InvariantCulture, $"[{count} more dropped]"));

    /// <summary>
    /// <paramref name="name"/>, or the first of <c>name (2)</c>, <c>name (3)</c>... that <paramref name="obj"/> does not
    /// have yet. <paramref name="next"/> remembers, per name, the suffix to try first: the suffixes below it are taken
    /// for good (an object's names are only ever added), so that n names that collide cost n tries, not n²/2.
    /// </summary>
    internal static string UniqueName(JsonObject obj, string name, Dictionary<string, int> next)
    {
        if (!obj.ContainsKey(name))
            return name;
        var count = next.GetValueOrDefault(name, 2);
        var unique = Suffixed(name, count);
        while (obj.ContainsKey(unique))
            unique = Suffixed(name, ++count);
        next[name] = count + 1;
        return unique;
    }

    private static string Suffixed(string name, int count) => string.Create(CultureInfo.InvariantCulture, $"{name} ({count})");

    /// <summary>The report with every text and state redacted.</summary>
    /// <param name="report">The report as assembled.</param>
    public static BugReport Redact(BugReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        return report with
        {
            Description = RedactText(report.Description),
            VoiceTranscript = report.VoiceTranscript is null ? null : RedactText(report.VoiceTranscript),
            Page = new BugReportPage(RedactText(report.Page.Url), RedactText(report.Page.Title)),
            JsState = (JsonObject)Redact(report.JsState)!,
            DotnetState = (JsonObject)Redact(report.DotnetState)!,
        };
    }

    /// <summary>What is left to keep of one state.</summary>
    private sealed class Budget(int maxProperties, int nodes)
    {
        public int MaxProperties { get; } = maxProperties;

        public int Nodes { get; set; } = nodes;
    }
}
