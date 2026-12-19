// SPDX-License-Identifier: EUPL-1.2
namespace LyraEuropa.Diagnostics.BugReports;

/// <summary>
/// The free-text redaction rules. <see cref="All"/> joins them, in this order, into one alternation that
/// <see cref="BugReportRedactor.RedactText"/> runs in a single pass on the server, and <c>redact()</c> in
/// <c>wwwroot/lyra-bug-report.js</c> builds the same alternation from the same sources in the browser (a test compares
/// them character for character), both case-insensitive. Where several rules could start at the same place, the first
/// one wins; a match is replaced by its group 1 (the part kept: a name, a delimiter) followed by
/// <see cref="BugReportRedactor.Redacted"/>, and no rule has another capturing group.
/// <para>
/// Every pattern uses only the syntax both engines read the same way: no <c>\b</c>, <c>\w</c>, <c>\s</c> nor
/// <c>.</c> (their Unicode meaning differs between the two engines), only explicit ASCII classes. And every pattern
/// keeps the work linear in the length of the text: no nested quantifiers over overlapping classes, a run is scanned
/// from at most a few starting points (a delimiter before it, or the start of a token), and a lookahead inside a
/// repetition never scans a run that the next repetition scans again.
/// </para>
/// <para>
/// An unquoted value ends at the end of its line, or just before a <c>&amp;</c>, <c>;</c>, <c>,</c>, <c>#</c>, space or
/// tab that starts the next parameter (<c>&amp;state=</c>, <c>; path=</c>, <c>#key=</c>, <c> user: </c>, <c>, "n": </c>):
/// any other character, those delimiters included, belongs to the secret (<c>password: a#b&amp;c;d e</c> goes whole). A
/// quoted value ends at its closing quote (escaped <c>\"</c> and doubled <c>""</c> quotes included; an unclosed quote at
/// the end of the line), with anything glued after it up to a delimiter. A value quoted inside a JSON string (a logged
/// <c>JSON.stringify</c> body: <c>\"password\":\"value\"</c>), once or twice escaped, ends at its own closing escaped
/// quote: its escaped quotes and backslashes, commas and braces included, belong to the secret.
/// </para>
/// <para>
/// The names and separators are matched in ASCII, plus the no-break space (U+00A0) as a space; the long s, the dotless
/// i and the dotted capital I are read as <c>s</c>, <c>i</c> and <c>I</c> before the rules run (see
/// <see cref="BugReportRedactor.Folded"/>). Out of scope: look-alike
/// letters (Cyrillic or Greek homoglyphs, full-width forms), zero-width characters inside a name, and other Unicode
/// spaces; a secret written that way is not recognised by its name, only by its shape (a token, a key block).
/// </para>
/// </summary>
internal static class BugReportRedactionPatterns
{
    /// <summary>A double-quoted value (escaped and doubled quotes included), or a single-quoted one, then anything
    /// glued after the closing quote up to a delimiter.</summary>
    private const string Quoted = """(?:"(?:[^"\\\r\n]|\\[^\r\n]|"")*"?|'(?:[^'\\\r\n]|\\[^\r\n]|'')*'?)[^&;,# \t\r\n)}\]]*""";

    /// <summary>
    /// A value quoted inside a JSON string, its quotes escaped once (<c>\"value\"</c>, from one
    /// <c>JSON.stringify</c>) or twice (<c>\\\"value\\\"</c>): it ends at its closing quote, the one preceded by as many
    /// backslashes as the opening one, modulo the pairs a further escape adds (1 modulo 4 once escaped, 3 modulo 8 twice).
    /// Its own escaped quotes (3 modulo 4, 7 modulo 8 backslashes) and every other character up to the end of the line
    /// belong to the value; a quote of the enclosing string (fewer backslashes) ends it unclosed. Each run of backslashes
    /// is read once, so the work stays linear.
    /// </summary>
    private const string Escaped = """\\"(?:[^"\\\r\n]|\\+[^"\\\r\n]|(?:\\{4})*\\{3}")*(?:(?:\\{4})*\\")?|\\{3}"(?:[^"\\\r\n]|\\+[^"\\\r\n]|(?:\\{8})*\\{7}")*(?:(?:\\{8})*\\{3}")?""";

    /// <summary>A quoted value that starts a PEM block (<c>'-----BEGIN PRIVATE KEY-----</c>, any type): it runs over its
    /// lines up to its <c>-----END ...-----</c> line and the closing quote, with anything glued after it up to a delimiter
    /// (a <c>\n'</c> left by a JSON string), or up to the next <c>-----BEGIN</c> or the end of the text when the block was
    /// cut; each line is read once, as in <see cref="PrivateKey"/>.</summary>
    private const string QuotedPem = """["']-----BEGIN [A-Z0-9 ]{0,40}-----(?:[^-]|-(?!----(?:END|BEGIN) ))*(?:-----END [A-Z0-9 ]{0,40}-----["']?[^&;,# \t\r\n)}\]]*)?""";

    /// <summary>A value quoted with doubled quotes, as a CSV field writes the quotes of a JSON text it holds
    /// (<c>"{""password"": ""value""}"</c>), after a name quoted the same way and its colon: it ends at the next doubled
    /// quote.</summary>
    private const string CsvQuoted = """(?<=""[ \t\u00A0]*:[ \t\u00A0]*)""(?:[^"\r\n]|"(?!"))*(?:"")?""";

    /// <summary>The spaces allowed around the <c>=</c> or <c>:</c> after a name: spaces, tabs and no-break
    /// spaces.</summary>
    private const string Space = """[ \t\u00A0]*""";

    /// <summary>A value an earlier pass already replaced (<c>[redacted]</c> followed by a delimiter, an escape such as
    /// <c>\n</c>, <c>\"</c> or <c>\\</c> that a JSON string goes on with, or the end), taken
    /// whole like a quoted value: the server redacts again what the browser sent, and a second pass changes
    /// nothing.</summary>
    private const string Marker = """\[redacted\](?![^&;,# \t\r\n)}\]\\]|\\[^"'\\/nrtu])""";

    /// <summary>An unquoted value: up to the end of the line, or a delimiter that starts the next parameter.</summary>
    private const string Unquoted = """(?:[^&;,# \t\r\n]|[&;,# \t](?![ \t]?["']?[A-Za-z0-9_.-]+["']?(?:[ \t]*=|:[ \t])))*""";

    /// <summary>The names of the parameters that hold a secret: <c>code</c>, <c>auth</c>; <c>pass</c>, <c>jwt</c>,
    /// <c>sid</c> or <c>otp</c> not glued to a letter or digit before them (<c>db_pass</c>, not <c>bypass</c> nor
    /// <c>inside</c>), or right after an escape read as written that ends with one, an escaped control character of a
    /// JSON string (<c>\npass=</c>), an escaped <c>\u0026</c> or a percent-encoded character (<c>a=1\u0026sid=</c>,
    /// <c>%26otp=</c>); the boundary is checked once the short name
    /// has matched, so that it costs nothing where none is; or a name ending with <c>token</c>, <c>secret</c>,
    /// <c>key</c>, <c>password</c>, <c>passwd</c>, <c>passphrase</c>, <c>pwd</c>, <c>signature</c>, <c>sig</c>,
    /// <c>credential</c>, <c>sas</c>, <c>cookie</c>, <c>session id</c>, <c>sessid</c> (<c>PHPSESSID</c>) or
    /// <c>authorization</c>. Each may end with the index a parameter log adds (<c>@__password_0</c>,
    /// <c>__secret_1</c>).</summary>
    private const string SecretName = """(?:code|auth|[A-Za-z0-9_.-]*(?:token|secret|key|passw(?:or)?d|passphrase|pwd|signature|sig|credentials?|sas|cookies?|sess(?:ion)?[-_]?id|authori[sz]ation|(?:pass|jwt|sid|otp)(?<=(?:^|[^A-Za-z0-9]|\\[nrtbf]|\\u0026|%(?:25){0,2}[0-9A-F]{2})(?:pass|jwt|sid|otp))))(?:_[0-9]+)?""";

    /// <summary>The payload of a <c>data:</c> address in base64 (an image, a file), whatever its size: group 1 (the
    /// scheme, the media type and its parameters) is kept.</summary>
    public const string DataUrl = """(data:[A-Za-z0-9.+/_-]*(?:;[A-Za-z0-9.+=_%-]*)*;base64,)[A-Za-z0-9+/=_-]+""";

    /// <summary>JSON Web Tokens, unsigned ones included (<c>header.payload.</c>), and ASP.NET Core data protection payloads
    /// (cookies, antiforgery), replaced whole. A token
    /// starts a run of token characters, or follows an escape (<c>%22</c>, <c>\n</c>, <c>\u0022</c>): a token start in
    /// the middle of a longer run is not one, which keeps a long run with many <c>eyJ</c> in it linear.</summary>
    public const string Token = """(?:(?<![A-Za-z0-9_-])|(?<=%[0-9A-F]{2}|\\[A-Z]|\\u[0-9A-F]{4}))(?:eyJ[A-Za-z0-9_-]{4,}\.[A-Za-z0-9_-]{4,}\.[A-Za-z0-9_-]*|CfDJ8[A-Za-z0-9_-]{8,})""";

    /// <summary>PEM private key blocks (<c>-----BEGIN ... PRIVATE KEY-----</c>, any key type, over several lines),
    /// replaced whole up to their <c>-----END ... PRIVATE KEY-----</c> line, or up to the next <c>-----BEGIN</c> or the
    /// end of the text when the block was cut before its end. The words around <c>PRIVATE KEY</c> in a header line are
    /// bounded (40 characters on each side): an unbounded run there is read again for every <c>PRIVATE KEY</c> in it,
    /// which is quadratic on a text repeating those words.</summary>
    public const string PrivateKey = """-----BEGIN [A-Z0-9 ]{0,40}PRIVATE KEY[A-Z ]{0,40}-----(?:[^-]|-(?!----(?:END|BEGIN) ))*(?:-----END [A-Z0-9 ]{0,40}PRIVATE KEY[A-Z ]{0,40}-----)?""";

    /// <summary>
    /// Credentials in the user information of an address (<c>scheme://user:password@host</c>): group 1 (the scheme,
    /// the <c>//</c> and the user name with its colon) is kept, the password goes, the <c>@</c> stays; a user
    /// information without a colon (<c>scheme://TOKEN@host</c>) is a bearer token and goes whole. The user information
    /// stops at the first <c>/</c>, <c>?</c>, <c>#</c> or space, as an address parser reads it.
    /// </summary>
    public const string UserInfo = """((?:^|[^A-Za-z0-9+.-])[A-Za-z][A-Za-z0-9+.-]*:\/\/(?:[^\/?#@: \t\r\n\f\v]*:)?)[^\/?# \t\r\n\f\v]+(?=@)""";

    /// <summary><c>Bearer</c> and <c>Basic</c> credentials, after anything but an ASCII letter, digit or
    /// underscore: group 1 (the character before, the scheme and the spaces after it, no-break spaces and the <c>+</c> a
    /// form encoding writes for a space included) is kept.</summary>
    public const string Scheme = """((?:^|[^A-Za-z0-9_])(?:Bearer|Basic)[ \t\r\n\f\v\u00A0+]+)[A-Za-z0-9._~+/=-]{6,}""";

    /// <summary>
    /// Header lines <c>Cookie:</c>, <c>Set-Cookie:</c>, <c>Authorization:</c>, <c>Proxy-Authorization:</c>,
    /// <c>X-…Key:</c>, <c>X-…Token:</c>, <c>X-…Secret:</c>, <c>X-…Signature:</c>, and any name ending in <c>-Key</c>,
    /// <c>-Token</c>, <c>-Secret</c> or <c>-Signature</c> (<c>Ocp-Apim-Subscription-Key:</c>), also written as a quoted
    /// JSON name: group 1 (the name and the colon) is kept, the value goes, a quoted one up to its closing quote, an
    /// unquoted one up to the end of the line.
    /// </summary>
    public const string Header = """((?:^|[^A-Za-z0-9_.-])(?:Set-Cookie|Cookie|Proxy-Authorization|Authorization|X-[A-Za-z0-9-]*(?:Key|Token|Secret|Signature)|[A-Za-z0-9-]*-(?:Key|Token|Secret|Signature))["']?[ \t]*:[ \t]*)(?:""" + Quoted + "|" + Marker + """|[^\r\n]+)""";

    /// <summary>
    /// Connection string segments <c>Password=</c>, <c>Pwd=</c>, <c>AccountKey=</c>, <c>SharedAccessKey=</c>,
    /// <c>SharedAccessSignature=</c>: group 1 is kept, the value goes up to the <c>;</c> that starts the next segment
    /// (<c>;Database=</c>) or the end of the line, spaces, <c>&amp;</c> and other <c>;</c> included; a quoted value
    /// whole, with anything after it up to that segment.
    /// </summary>
    public const string Connection = """((?:^|[^A-Za-z0-9_.-])(?:Password|Pwd|AccountKey|SharedAccessKey|SharedAccessSignature)[ \t]*=[ \t]*)(?:["']-----BEGIN [A-Z0-9 ]{0,40}-----(?:[^-]|-(?!----(?:END|BEGIN) ))*(?:-----END [A-Z0-9 ]{0,40}-----["']?[^&;,# \t\r\n)}\]]*)?|\[redacted\](?![^&;,# \t\r\n)}\]\\]|\\[^"'\\/nrtu])|(?:"(?:[^"\\\r\n]|\\[^\r\n]|"")*"?|'(?:[^'\\\r\n]|\\[^\r\n]|'')*'?)?(?:[^;\r\n]|;(?![A-Za-z0-9_. \t-]+=))*)""";

    /// <summary>
    /// A parameter whose name holds a secret (see <c>SecretName</c>), whatever comes before the sensitive word
    /// (<c>client_secret=</c>, <c>X-Amz-Signature=</c>): group 1 (the name and its separator) is kept, the value goes.
    /// Written <c>name=value</c> (a query string, a text, an environment variable), also with a quoted name
    /// (<c>"password" = "value"</c>), the value is quoted, or unquoted up to the next parameter. Written as a quoted JSON
    /// name, <c>"name": value</c>, also inside a JSON string (<c>\"name\": \"value\"</c>, once or twice escaped), the
    /// value is quoted up to its closing quote, or unquoted (a number, <c>true</c>, <c>null</c>) up to the next
    /// <c>,</c>, <c>}</c> or <c>]</c>; written in a CSV field that doubles its quotes (<c>""name"": ""value""</c>), the
    /// value ends at its closing doubled quote. A quoted value that starts a PEM block (<c>@password='-----BEGIN PRIVATE
    /// KEY-----</c>) runs over its lines to its <c>-----END ...-----</c> line.
    /// <para>
    /// The name may also follow an <c>\u0026</c>, the <c>&amp;</c> System.Text.Json writes escaped
    /// (<c>?state=1\u0026code=</c>): that escape is read as written (see
    /// <see cref="Unescaped"/>), and its last digit would otherwise glue to the name. An <c>=</c> or <c>:</c> escaped
    /// right after the name (<c>password\u003D</c>) is read as written too, and is not a separator.
    /// </para>
    /// <para>
    /// Both forms are one rule, the name and the value kinds written once: the server's regular expression runs as one
    /// generated method, and past a certain size the JIT compiles it without optimizations, which made the whole
    /// redaction three to four times slower (two copies of these parts were enough).
    /// </para>
    /// </summary>
    public const string Param = """((?:^|[^A-Za-z0-9_.-](?:u0026)?)""" + SecretName + """(?:(?:\\{0,3}["'])?""" + Space + "=|" + """(?:\\{0,3}["']|"")""" + Space + ":)"
        + Space + ")(?:" + QuotedPem + "|" + CsvQuoted + "|" + Quoted + "|" + Escaped + "|" + Marker + """|(?<=:[ \t\u00A0]*)[^,}\]\r\n]*|""" + Unquoted + ")";

    /// <summary>
    /// An unquoted <c>name: value</c> (YAML, a log line, a text) whose name ends with a strong word only
    /// (<c>password</c>, <c>passwd</c>, <c>pwd</c>, <c>secret</c>, <c>token</c>, <c>apikey</c>, <c>api_key</c>,
    /// <c>api-key</c>, <c>private_key</c>, <c>credential</c>: <c>client_secret</c>, <c>access_token</c>,
    /// <c>refresh_token</c> included), or <c>pass</c>, <c>jwt</c>, <c>sid</c> or <c>otp</c> not glued to a letter or
    /// digit before it, or right after an escaped <c>\u0026</c> or a percent-encoded character (<c>db_pass</c>,
    /// <c>otp: 123456</c>, <c>user_sid</c>, <c>path\u0026pass</c>), so that <c>primary key: id</c>, <c>bypass: true</c>,
    /// <c>sidebar: open</c> and <c>xsid: 1</c> stay: group 1 is kept, the value goes. The separator may also be a
    /// <c>|</c> when the name starts its line (<c>psql -x</c> writes <c>password | value</c>), or a space after a command
    /// line option (<c>--password value</c>); both are checked by a lookbehind only once the <c>|</c> or the space has
    /// matched, so that it costs nothing where none is.
    /// </summary>
    public const string Named = """((?:^|[^A-Za-z0-9_.-])[A-Za-z0-9_.-]*(?:passw(?:or)?d|pwd|secret|token|api[-_]?key|private[-_]?key|credentials?|(?:pass|jwt|sid|otp)(?<=(?:^|[^A-Za-z0-9]|\\[nrtbf]|\\u0026|%(?:25){0,2}[0-9A-F]{2})(?:pass|jwt|sid|otp)))(?:_[0-9]+)?(?:""" + Space + """(?::|\|(?<=(?:^|[\r\n])[ \t]*[A-Za-z0-9_.-]+[ \t\u00A0]*\|))""" + Space + """|[ \t](?<=(?:^|[ \t])--[A-Za-z0-9_.-]+[ \t])[ \t]*))(?:""" + Quoted + "|" + Marker + "|" + Unquoted + ")";

    /// <summary>
    /// The characters whose <c>\uXXXX</c> escape (hexadecimal digits in either case) the rules read decoded: the quotes,
    /// the ASCII letters and digits, and <c>+</c>, <c>/</c>, <c>_</c>, <c>.</c>, <c>-</c>; an escaped slash <c>\/</c>
    /// too. A quote is read as an escaped quote (<c>\u0022</c> as <c>\"</c>): System.Text.Json writes the quotes inside a
    /// value as <c>\u0022</c>, which must not close the value, and the quotes of a JSON text nested in a string as
    /// <c>\u0022</c> too, which then read as the escaped JSON the rules know (<c>{\u0022password\u0022:\u0022v\u0022}</c>).
    /// A name written with escapes (<c>pass\u0077ord</c>) and an address with escaped slashes (<c>https:\/\/u:p@h</c>)
    /// are read as written plain. The escapes around what is kept stay as they were. Every other escape, <c>&amp;</c>,
    /// <c>:</c>, <c>=</c>, a space, a line break or a character outside ASCII included, is read as written, so that none
    /// ends a value early.
    /// </summary>
    public const string Unescaped = """[A-Za-z0-9"'+/_.-]""";

    /// <summary>A word for the second pass of <see cref="BugReportRedactor.RedactText"/>: a run of characters other than
    /// the ASCII spaces, tabs and line breaks.</summary>
    public const string Word = """[^ \t\r\n\f\v]+""";

    /// <summary>
    /// The encodings the second pass decodes in a copy of a word, each into one character: a percent-encoded byte
    /// (<c>%27</c>), its percent sign encoded again at any depth at once (<c>%252527</c>); a run of backslashes before <c>uXXXX</c>, <c>/</c> or <c>"</c> (<c>\u0027</c>, <c>\\u0026</c>,
    /// <c>\/</c>, the <c>\\\"</c> of JSON escaped three times), only from the first backslash of the run so that a
    /// long run is read once; an HTML character reference, decimal
    /// (<c>&amp;#39;</c>, up to 7 digits) or hexadecimal (<c>&amp;#x27;</c>, up to 6), kept as written past U+FFFF, its
    /// semicolon optional as a browser reads it, or named: <c>&amp;quot;</c>, <c>&amp;amp;</c>, <c>&amp;lt;</c>,
    /// <c>&amp;gt;</c> (either case, semicolon optional), <c>&amp;apos;</c> and the HTML5 <c>&amp;equals;</c>,
    /// <c>&amp;colon;</c>, <c>&amp;sol;</c>, <c>&amp;quest;</c>, <c>&amp;num;</c>, <c>&amp;semi;</c>, <c>&amp;comma;</c>,
    /// <c>&amp;period;</c>, <c>&amp;lowbar;</c>, <c>&amp;percnt;</c>, <c>&amp;plus;</c>, <c>&amp;Tab;</c>,
    /// <c>&amp;NewLine;</c>, <c>&amp;nbsp;</c> (with their semicolon); and the quote a shell
    /// writes inside a single-quoted word (<c>'"'"'</c>, <c>'\''</c>). Groups: 1 the byte, 2 the <c>\u</c> code, 3 the
    /// decimal and 4 the hexadecimal reference, 5 the named one.
    /// </summary>
    public const string Decode = """%(?:25)*([0-9A-Fa-f]{2})|(?<!\\)\\+(?:u([0-9A-Fa-f]{4})|[\/"])|&#(?:([0-9]{1,7})|[xX]([0-9A-Fa-f]{1,6}));?|&(quot|amp|lt|gt|QUOT|AMP|LT|GT|(?:apos|equals|colon|sol|quest|num|semi|comma|period|lowbar|percnt|plus|Tab|NewLine|nbsp)(?=;));?|'"'"'|'\\''""";

    /// <summary>A run of the spaces and line breaks an encoding may stand for in a decoded word (the second pass reads it
    /// as a <c>: </c> separator, see <see cref="BugReportRedactor.RedactEncodedWords"/>).</summary>
    public const string Spaces = """[ \t\r\n\f\v\u00A0]+""";

    /// <summary>Every rule, in the order the alternation tries them at one place.</summary>
    public const string All = "(?:" + DataUrl + ")|(?:" + Token + ")|(?:" + PrivateKey + ")|(?:" + UserInfo + ")|(?:" + Scheme
        + ")|(?:" + Header + ")|(?:" + Connection + ")|(?:" + Param + ")|(?:" + Named + ")";
}
