# Bug reports

A "Report a bug" entry an application drops into its user menu. A click captures the current page, opens a dialog
where the user describes the bug in writing or by voice, and sends the report to the application's own server, which
adds its own state, redacts secrets, stores the report and, when configured, forwards it to a central collector.
Administrators read the reports on a **Bugs** page beside the performance and logs pages.

## Setup

ASP.NET Core host (Blazor Server, or the server of a Blazor WebAssembly application):

```csharp
builder.Services.AddLyraBugReports();                       // store, server state, outbox, dialog services
app.MapLyraBugReports("Admin");                             // POST /bugs/reports + the admin pages under /bugs
```

`MapLyraBugReports(adminPolicy, pattern = "/bugs")` maps:

| Endpoint | Who | What |
|---|---|---|
| `POST {pattern}/reports` | a signed-in user the host's policy accepts (see Storage) | receives a report from the dialog |
| `GET {pattern}?status=open\|closed\|all` | `adminPolicy` | the list (open reports by default) |
| `GET {pattern}/{id}` | `adminPolicy` | one report: context, description, transcript, screenshot, both states, outbox state, status form |
| `GET {pattern}/{id}/screenshot` | `adminPolicy` | the PNG, with `X-Content-Type-Options: nosniff` |
| `POST {pattern}/{id}/status` | `adminPolicy` | `status=open\|closed` (antiforgery token checked) |

Every answer is `Cache-Control: no-cache, no-store`; the pages are left out of the request metrics.

Layout of the interactive application (Server, WebAssembly or Auto render mode):

```razor
@* once, in the layout *@
<LyraBugReportDialog />

@* in the user menu, for signed-in users; OnOpening closes the menu before the capture *@
<LyraBugReportMenuItem OnOpening="CloseMenu" />
```

A WebAssembly client registers the dialog's services itself with `builder.Services.AddLyraBugReportDialog()` and, when
its API lives on another origin, sets `<LyraBugReportDialog Endpoint="https://api.example.org/bugs/reports" />`.
A host that draws its own menu button calls `BugReportLauncher.OpenAsync()` (scoped service) from it instead of using
`LyraBugReportMenuItem`. The components carry stable class names (`lyra-bug-report`, `lyra-bug-report__*`,
`lyra-bug-report-menu-item`) and no style: the host styles them.

## What a report carries

| Part | Source | Content |
|---|---|---|
| `description`, `voiceTranscript` | user | text, and the speech recognition transcript when the user dictated |
| `page` | browser | address and document title |
| `user` | **server** (claims) | `NameIdentifier` or `sub`, name, roles; never taken from the browser |
| `appName`, `appVersion`, `environment` | server | `LyraBugReports:AppName`/`AppVersion`, else the host's application name and the entry assembly's informational version |
| `jsState` | browser | URL, referrer, user agent, languages, time zone, online state, viewport and device pixel ratio, colour scheme, JS heap when the browser exposes it, Blazor error and reconnect UI state, the last 50 `console.error`/`console.warn` messages, the last 30 unhandled errors and promise rejections, the last 30 failed (or slower than 3 s) `fetch` calls (method, address, status, duration, `traceparent` and correlation headers when the server sends them), the last 20 navigations, and the host's own state hooks |
| `dotnetState` | server | application, framework, OS and process start; request culture; the recent warnings and errors of the process (in-memory ring, 30 minutes, at most 100), the warning and error lines of the log files when `AddLyraLogs()` is registered (at most 50), the performance summary when `AddLyraPerformance()` is registered (10 slowest calls, 20 routes), and every `IBugReportStateProvider` |
| screenshot | browser | PNG of the visible page |

Host extension points:

- **Server state**: register `IBugReportStateProvider` implementations; each result lands under
  `dotnetState.providers.{Name}`; a provider that throws is recorded with its error.
- **Browser state**: `window.LyraBugReport.registerState("name", () => ({ ... }))` (sync or async) lands under
  `jsState.app.name`.
- **Request headers** of the report (a token-authenticated API):
  `window.LyraBugReport.setRequestHeaders(async () => ({ Authorization: "Bearer " + token }))`.

### Redaction

The browser cuts and redacts what it collects, and the **server redacts again everything** before storing (it never
trusts the client): a property whose name says it holds a secret (password, secret, token, api key, authorization,
cookie, credential, session id, private key, connection string, `key`) gets `[redacted]` as its whole value, and
every property name is redacted like a text (a state keyed by address or by token; two names that become the same get
` (2)`, ` (3)`... appended, on both sides, in linear time: the server remembers per name the next suffix to try). The
server keeps at most 100 properties per object (as many as the browser keeps of a host's state) and 10,000 nodes per
state (`BugReportRedactor.MaxStateProperties`, `MaxStateNodes`): past them, an object ends with a `…` property and an
array with a last item saying how many went (`[50 more dropped]`), so a forged state of 1 MiB costs the server a few
milliseconds. In every
string, the browser and the server apply the same rules, joined into one case-insensitive alternation and run in a
single pass; where several rules could start at the same place, the first one in this list wins. The pattern sources
are identical on both sides (a .NET test compares them character for character), and they use only explicit ASCII
classes (plus the no-break space, U+00A0, read as a space around a name), never `\b`, `\w`, `\s` or `.`, whose Unicode
meaning differs between the two regular expression engines. The letters outside ASCII that case-insensitive matching
would not equate with the ASCII letter they stand for are read as that letter before the rules run, on both sides: the
long s `ſ` (U+017F) as `s`, the dotless `ı` (U+0131) as `i`, the dotted `İ` (U+0130) as `I` (`paſsword=` loses its
value, and a state property so named too); the Kelvin sign is already a `k` for .NET, and the browser reads it as a
`K`. Out of scope: look-alike letters (Cyrillic or Greek homoglyphs, full-width forms), zero-width characters inside a
name and other Unicode spaces; a secret written that way is recognised only by its shape (a token, a key block), not by
its name.

Both sides read a text as JSON reads its escapes (`Readable()` on the server, `readable()` in the browser, the same
characters in `BugReportRedactionPatterns.Unescaped` and `UNESCAPED`): a `\uXXXX` escape (hexadecimal digits in either
case) of a quote stays an escaped quote, `\u0022` read as `\"`, so a quote inside a quoted value never closes it
(System.Text.Json writes `{"password":"correct \u0022horse\u0022 battery staple"}`, which loses its whole value), while
the quotes of a JSON text nested in a string (`{"body":"{\u0022password\u0022:\u0022value\u0022}"}`) read as the
escaped JSON of rule 9; each further level of escaping doubles the run of backslashes (`\\u0022` is read `\\\"`). The
escapes of ASCII letters and digits, `+`, `/`, `_`, `.` and `-`, and an escaped slash `\/`, are decoded
(`pass\u0077ord=`, `https:\/\/user:password@host`). Every other escape (`&`, `:`, `=`, a space, a line break, a
character outside ASCII) is read as written, so that none ends a value early: `token=ab\u0026x=1` loses `ab\u0026x=1`
whole. The HTML character references of a quote (`&quot;`, `&apos;`, `&#34;`, `&#39;`, `&#x22;`, `&#x27;`, leading
zeros allowed, and `&quot` or a numeric one without its semicolon, as a browser reads them) are read as an escaped
quote too, so a JSON text written into an HTML page (`{&quot;password&quot;: &quot;two words&quot;}`) loses its value
as escaped JSON does. The result keeps the text as written around what goes (`{\u0022password\u0022:[redacted]}`).
What this reading leaves as written (an escaped `&`, `?`, `=`, `:`, `@` or space, JSON escaped three times or
more) is read by the second pass below, which decodes every encoding of a word.
A shared list of cases (`tests/LyraEuropa.Diagnostics.Tests/redaction-cases.json`) is executed by the .NET tests
against the server's rules, and by `node tests/redaction-cases.mjs` (no dependency, run by `scripts/browser-tests.ps1` and CI)
against the browser's `redact()` and `cut()` as they ship. The files write the lines of their made-up private keys
`<<BEGIN ...>>` and `<<END ...>>`; both runners put the dashes back before they read them:

1. The base64 payload of a `data:` address (an image, a file) is replaced whole, the media type stays
   (`data:image/png;base64,[redacted]`).
2. JSON Web Tokens, unsigned ones included (`header.payload.`), and ASP.NET Core data protection payloads (`CfDJ8...`)
   are replaced whole. A token is recognised
   where a run of letters and digits starts, or right after an escape (`%22`, `\n`, `\u0022`); a token glued to a
   letter or digit before it (`xeyJ...`) is not.
3. PEM private key blocks (`-----BEGIN ... PRIVATE KEY-----` to `-----END ... PRIVATE KEY-----`, over several lines,
   or to the next `-----BEGIN` or the end of the text when the block was cut) are replaced whole; the words around
   `PRIVATE KEY` on a header line are bounded to 40 characters on each side.
4. Credentials in the user information of an address lose their password, the scheme and user name stay
   (`postgres://app:[redacted]@db:5432/main`); a user information without a colon is a token and goes whole
   (`https://[redacted]@github.com/o/r.git`, also `ssh://[redacted]@host` for a plain user name).
5. `Bearer` and `Basic` credentials lose their value (also after a no-break space, or a `+` that a form encoding
   writes for a space: `Bearer+value`).
6. Header lines `Cookie:`, `Set-Cookie:`, `Authorization:`, `Proxy-Authorization:`, `X-...Key:`, `X-...Token:`,
   `X-...Secret:`, `X-...Signature:` and any name ending in `-Key`, `-Token`, `-Secret` or `-Signature`
   (`Ocp-Apim-Subscription-Key:`), also as a quoted JSON name, lose their value up to the end of the line, or a quoted
   value up to its closing quote.
7. Connection string segments `Password=`, `Pwd=`, `AccountKey=`, `SharedAccessKey=`, `SharedAccessSignature=` lose
   their value up to the `;` that starts the next segment (`;Database=`) or the end of the line: spaces, `&`, `#` and
   a `;` not followed by a segment name are part of the value (`Password=a;b;Database=x` keeps only `;Database=x`).
8. Parameters `name=value` whose name is `code` or `auth`; or `pass`, `jwt`, `sid` or `otp`, not glued to a letter or
   digit before them (`db_pass=`, not `bypass=` nor `inside=`); or ends with `token`, `secret`, `key`, `password`, `passwd`,
   `passphrase`, `pwd`, `signature`, `sig`, `credential`, `sas`, `cookie`, `session id`, `sessid` (`PHPSESSID=`) or
   `authorization`, whatever comes before (`client_secret=`, `X-Amz-Signature=`, `AccountKey=`...), lose their value;
   also with a quoted name (`"password" = "value"`). Every one of these names may also follow the `\u0026` System.Text.Json
   writes for `&` (`?state=1\u0026code=`, `a=1\u0026sid=`), an escaped control character in a JSON string
   (`line\npass=`, `\tsid=`) or a percent-encoded character (`%26pass=`), and end with the
   index a parameter log adds (`@__password_0=`, `__secret_1=`). A quoted value that starts a PEM block
   (`@password='-----BEGIN PRIVATE KEY-----`, also after `Password=` in a connection string) runs over its lines to its
   `-----END ...-----` line and its closing quote, with anything glued after it up to a delimiter.
9. The same names as a quoted JSON name (`"client_secret": value`) lose their value: a quoted one up to its closing
   quote, an unquoted one (a number, `true`, `null`) up to the next `,`, `}` or `]`. So do they inside a JSON string,
   once or twice escaped, as a logged `JSON.stringify` body carries them (`\"password\":\"value\"`): the value ends
   at its own closing escaped quote, its escaped quotes, commas and braces included. And so do they in a CSV field,
   which doubles the quotes of the JSON text it holds (`"{""password"": ""value""}"`): the value ends at its closing
   doubled quote.
10. A **word** (a run of characters without a space, a tab or a line break) that carries an encoding is decoded in a
    copy: percent-encoded bytes (`%3D`, a percent sign encoded at any depth at once: `%2525253D`), `\uXXXX` escapes after any run of backslashes
    escaped slashes and escaped quotes (`\u0027`, `\\u0026`, `\/`, the `\\\"` of JSON escaped three times), HTML character references (`&#39;`, `&#x27;`, `&quot;`,
    `&amp;`, the HTML5 `&equals;`, `&colon;`, `&sol;`, `&quest;`, `&num;`... and, as a browser reads them, numeric
    references and `&quot`, `&amp`, `&lt`, `&gt` without their semicolon) and the quote a shell writes inside a quoted
    word (`'"'"'`, `'\''`), three rounds of these at most. When rules 1 to 9 and 11 take
    something out of that copy, the **whole word** is replaced by `[redacted]`: an address carried by another
    (`?next=%2Fcb%3Fcode%3D...`, `redirect_uri=...%3Faccess_token%3D...`) goes whole, whatever surrounds its value
    (`30|...%3Dp'secret|200`, `1,...%3Dv,Bearer x`, `'...%3Dp'"'"'secret'`, `href="...%3Dp&#x27;secret"`), and so
    does a word written with escapes (`https://h/cb\u003Fcode=...`, `password\u003D...`,
    `https://user:pw\u0040host`). This pass runs after the rules: the names they anchor on (`Bearer`,
    `Authorization:`, `secret:`, `-----BEGIN`) were handled before a word that swallows them is replaced, so
    `1,...%3Dv,Bearer x` becomes `[redacted] [redacted]`. A word with no encoding, or whose secrets are already
    `[redacted]`, stays as the rules left it. A space or line break an encoding stands for inside the word
    (`password%0Avalue`, `token&Tab;value`) is also read as a `: ` separator, in a second copy: when the rules take
    something out of that one, the word goes too. A word whose copy ends with a name and its separator
    (`password&colon;`, `{&quot;password&quot;:`, `password\u003D`) leaves its value to the next word on the same line,
    which is replaced whole (unless the rules already made it `[redacted]`): `password&colon; secret` becomes
    `password&colon; [redacted]`. Accepted limit: the pass reads one word at a time, so an encoded value holding a space loses only
    its first word (`%3Fpassword%3Dtwo%20words` goes whole, `password%3Dtwo words` keeps `words`; JSON escaped three
    times keeps what follows a space in its value). The price is fidelity: a whole cell, attribute or JSON line goes with its secret
    (`INSERT INTO "t" [redacted] [redacted]');`), the safe side.
11. Unquoted `name: value` (YAML, log lines) whose name ends with a strong word only, `password`, `passwd`, `pwd`,
    `secret`, `token`, `apikey`, `api_key`, `api-key`, `private_key` or `credential` (`client_secret:`,
    `access_token:`...), or is `pass`, `jwt`, `sid` or `otp` not glued to a letter or digit before it (`db_pass:`,
    `otp: 123456`, `user_sid:`, also after `\u0026` or `%26`), lose their value; `primary key: id`, `bypass: true`,
    `sidebar: open`, `xsid: 1` and `otps: 2` stay. The same names lose their value after a `|` when they start their
    line (`psql -x` writes `password | value`; `cat passwd | grep root` stays), and after a space when they are a
    command line option (`--password value`, `--password "two words"`). Not recognised by name (accepted limits): a name
    and its value separated by a space only in free text (`password hunter2`: a description that names the password
    field would lose its next word), `totp:`, `hotp:`
    and `otp_code:` (the short name glued to a letter, or followed by a word), and a name separated from its colon by
    a Unicode space other than the no-break space (U+2003, U+202F, U+3000) or followed by a full-width colon (U+FF1A).

Where a value ends, for rules 8 and 11 (rule 10 does not delimit a value, it takes the whole word): an **unquoted value** runs to the end of its line, and stops earlier only
before a `&`, `;`, `,`, `#`, space or tab that starts the next parameter, that is one followed by a name and `=`, or a
name, `:` and a space (`&state=1`, `; theme=dark`, `#key=zz`, ` user=bob`, `, user: bob`, `, "n": 1`). Every other
character belongs to the secret: `password: a#b&c;d e`, `password=a'b"c` and `token=a&b&state=1` lose `a#b&c;d e`,
`a'b"c` and `a&b`. A **quoted value** (`"..."` or `'...'`, escaped `\"` and doubled `""` quotes included; an unclosed
quote runs to the end of the line) ends at its closing quote, with any character glued after it up to a delimiter. A
value an earlier pass already replaced, `[redacted]` followed by a delimiter, an escape (`\n`, `\"`, `\\`) or the end, is taken whole like a quoted
value: the server redacts again what the browser sent, and a second pass changes nothing (a test checks it on every
shared case, on both sides).

The rules err on the side of removing: a name such as `monkey=` loses its value too, a password followed by more
words on its line takes them along (`password: hunter2 failed` keeps only `password: [redacted]`), while ordinary
words (`keyboard=1`, `Passwords page`, `Tokens: 3`) stay. The one ambiguity left is a value that itself contains a
delimiter followed by `name=` (`password=a b=c`): the rules read `b=c` as the next parameter.

**Cost.** Every rule is linear in the length of the text: no nested quantifiers over overlapping classes, every run
of characters is scanned from at most a few starting points, and a lookahead inside a repetition never scans a run
that the next repetition scans again. The work is also bounded: the browser reads at most 16,384 characters of a
captured text and keeps 1,000; the server reads at most 32,768 characters of each string of a report
(`BugReportRedactor.MaxTextLength`). When a text is cut at that limit, its last word (what follows its last space,
quote, comma, bracket, brace, parenthesis or angle bracket) goes too, followed by `…`, so a secret cut in two (a token
without its signature, a password before its `@`) never shows, while a long JSON text keeps all but its last value. A shared list of large
texts (`tests/LyraEuropa.Diagnostics.Tests/redaction-large-texts.json`: 1.27 million characters of an image data
address, base64 of JSON, thousands of token starts, key headers, `PRIVATE KEY` words, escaped JSON, delimiters,
schemes, System.Text.Json escaped quotes...) is measured on both sides. The browser cuts each (what the page runs) in well under half a second, and its
`redact()` stays linear: on four times the text (about 128 Ki, then 512 Ki characters) it takes at most ten times as
long, plus a few milliseconds (a linear rule measures 4 to 7 times, a quadratic one 16). The server redacts and cuts
each in well under half a second, and its rules alone pass the same linearity measure on 16 Ki then 64 Ki characters.
Each measure keeps the fastest of several runs, the two lengths in turn, and is taken again up to three times when it
fails, so a loaded machine passes and a quadratic rule does not. On the server the rules' one-second time limit stays
as a guard: a text the rules cannot finish in time is replaced whole.

**Case-insensitive matching on both sides.** .NET's case-insensitive matching (invariant culture) equates exactly one
character outside ASCII with an ASCII letter: the Kelvin sign (U+212A) with `k`. JavaScript's (`i` flag, without
`u`) equates none. So `redact()` in the browser reads the Kelvin sign as a `K` (in a copy of the text it matches on,
the result being built from the original), and both sides redact `to\u212Aen=...` alike; the long s `ſ` (U+017F) is
matched as an `s` by neither. A .NET test enumerates the characters .NET equates with ASCII letters, and fails if a
runtime adds another one.

Cookies, request bodies, form values, `localStorage` and `sessionStorage` are never read. The host's own browser
state hooks (`registerState`) are copied with their texts redacted and cut to 1,000 characters, at most 100 items per
list or object, 6 levels deep, 2,000 values and 200,000 characters in all, so a large store never makes the report
too large for the server.

### Screenshot

The page is rasterized in the browser by [modern-screenshot](https://github.com/qq15725/modern-screenshot) (MIT),
shipped with the package as a static web asset and loaded on the first capture only. Why this method: no permission
prompt, the capture is instant at the click, it works in every browser and in WebView2, and nothing outside the
application is captured. The capture is taken after the menu closes and before the dialog opens, so neither is on it.
In the copy that is rasterized, these are blanked, unchecked and greyed, in the page, its open shadow roots and its
same-origin iframes:

- password fields, and text fields that hide what is typed in them with `-webkit-text-security`;
- every field that has been one of these since the dialog was first rendered: a "show password" button that turns the
  field into a text one, or takes that style off, does not make it readable;
- fields whose `autocomplete` (a list of tokens, such as `billing cc-number`) holds `current-password`,
  `new-password`, `one-time-code` or a `cc-` token;
- every element marked `data-lyra-sensitive`, with all it contains, its background, its placeholder and its `::before`
  and `::after` texts. A marked image (also through its `picture` or its `source`), `canvas`, `video`, `iframe`,
  `object`, `embed`, `input type="image"` or SVG element is left out of the picture instead of greyed, so what follows
  it may move; so is an SVG `use` that draws a marked element.

The script sees that a field is hidden when the field is added, when its `type`, `class` or `style` changes, when a style
sheet loads, when the field takes the focus or is typed in, and at each press, before the page handles it. It cannot tell
in two cases, where the application must mark the field `data-lyra-sensitive`: a component that shows the password in
another, new text field, and a field hidden by a class of one of its parents, then shown by code alone, without the user
having used the field or pressed anything in between.

Nothing in the copy runs. No node of the page is cloned: each element of the copy, those of a same-origin iframe and of an
open shadow root included, is a new one of a known list, with the attributes that draw it and never an event handler, and
belongs to a document that no window shows, where no script, custom element or animation starts and nothing loads. An
SVG `use` draws an icon of the page, or of an SVG file served by the application's own origin: the script copies its
shapes, one by one, and never inserts the file in the page. The images and the fonts are requested again to be put in the
picture, from the browser's cache when it keeps them, but only those that the page, or the iframe that shows them, loads
under its own Content-Security-Policy:

- an image is judged by its address: the one the page shows in that very element, or one that the page's own loader has
  just loaded;
- a font is taken only for a face the page has loaded (its family, style, weight, stretch and `unicode-range`), and each
  source of its `src` is loaded alone, in order, by the page's own loader: the first that loads is the one requested for the
  picture. Another weight, another range or another source of the same family is not requested because of it.

What the policy blocks is refused by the browser before any request leaves. The browser may then report it as it did for the
page itself (a `securitypolicyviolation` event, the policy's report address): a blocked image named by a style, or a blocked
source written before the one that loads. A face the page has not loaded is not tried, so it is not reported. One limit:
when a server lets nothing be kept in the cache and answers the second request with a redirect that the first one did not
have, the browser follows it under the policy's `connect-src`.

So some elements differ from the page or are missing from the picture:

- an address of another kind (`data:`, `blob:`, another origin, also through a redirect) is not loaded; browsers do not
  draw it either;
- of an icon drawn by a `use`, HTML content (`foreignObject`), animations, links, images other than `data:image/` and
  the `<style>` of its file are left out: an icon coloured by that style is drawn in black. Attributes such as `fill`,
  `currentColor` and gradients are kept;
- a file that does not answer within five seconds or is not well-formed XML is left out, and so are the icons past
  50,000 elements drawn in all; the browser's console says so;
- an SVG animation is left out: a shape it moves is drawn where it is written;
- the content of a closed shadow root, which no script can read, is missing, and so is what an `object` or an `embed`
  shows;
- a video of another origin comes out as its poster or empty, unless the page loads it with `crossorigin`;
- a font declared by a style sheet of another origin, or only inside an iframe, is replaced by another one;
- a font, or an image other than the one an `<img>` shows, that takes more than five seconds to load again is left out,
  the check by the page's loader and the request together; the image of an `<img>` after thirty seconds;
- where the Content-Security-Policy holds `require-trusted-types-for`, the icons of SVG files are left out.

Limits: only the application's page (not other windows nor the browser's own UI); cross-origin iframes and images
served without CORS come out empty; a WebGL canvas may come out blank; the image is scaled down to at most 2560 px wide
and 16 megapixels. When the capture fails, the dialog says so and the report goes without a screenshot, never with an
empty image. The user can remove the screenshot before sending.

### Voice

Dictation uses the browser's own speech recognition (`SpeechRecognition` / `webkitSpeechRecognition`), in the UI
culture's language; each final sentence is appended to the description and to a transcript, sent as
`voiceTranscript`. The browser may send
the audio to its vendor's service, which the dialog states. Where the API is absent (Firefox, some WebViews), no
dictation button is shown and a sentence says so; nothing pretends to listen.

The user can edit or clear the transcript, and what is shown there is what is sent. A dictated sentence that is no
longer in the description (removed or reworded there) leaves the transcript, so nothing taken out is sent behind the
user's back. Once the user edits the transcript, what it holds is their own text: no change of the description touches
it any more, and only the sentences dictated after that edit still follow the description. Dictation is bounded like typing, 10,000 characters:
a sentence that does not fit is not added, the dictation stops and says so.

Sending stops the dictation and waits for its last words, two seconds at most, so what the dialog shows is what is
sent; words that come later are dropped, and so are the words of a report cancelled meanwhile. A report whose description
is empty and whose transcript is not is stored with the transcript as its description.

### When the script does not load

The dialog needs its script, a static web asset of the package. When the browser cannot load or start it (a lost network, a
proxy, a page older than the last deployment), a warning is logged with the browser's reason, and "Report a bug" tries once
more, then opens a plain dialog that says that a bug cannot be reported from this page, with a Close button. A click made while
the script is still loading waits for it. The dialog needs an `ILogger<LyraBugReportDialog>` from the application's services.

### Cancelling and slow browsers

Cancel and Escape stay active while the report is sent: they cancel the send (nothing more is posted, a request on its
way is aborted) and the dialog can be opened again at once. A report the server had already received in full stays
stored. The browser cancels the send itself, so closing the dialog works even while the connection to the server is lost:
the console says so, and the dialog can be opened again once the connection is back. The script knows it by the classes
Blazor sets (`components-reconnect-show`, `-retrying`, `-failed`, `-paused`, `-resume-failed`, `-rejected`) on the
application's own `#components-reconnect-modal`, however the application hides that element, or by Blazor's built-in
display. A script call the browser does not answer within the interop timeout (one minute by default on Blazor Server)
is shown as a failure and the text stays; sending again is safe, the server recognises the report by its id. It keeps
the first version it received: when the text was changed between two attempts and the first had been stored after all, the
dialog says that the last changes may not be in the report.

## Storage

`FileSystemBugReportStore` (the default `IBugReportStore`) writes one folder per report under
`LyraBugReports:Directory` (default: `bug-reports` under the content root in Development,
`CommonApplicationData/<ApplicationName>/bug-reports` elsewhere): `report.json` (the contract JSON below),
`screenshot.png`, and `meta.json` (status, outbox state), written last. Nothing is ever deleted by the package:
retention is the host's decision. A host may register its own `IBugReportStore` before `AddLyraBugReports()`.

Limits on submission: report part 1 MiB (`MaxReportBytes`), screenshot 8 MiB (`MaxScreenshotBytes`), description and
transcript 10,000 characters each. Answers: 201 `{id}` stored, 200 `{id}` already stored (same `reportId`), 400 invalid
(no description nor transcript, bad id, missing `X-Lyra-Bug-Report` header), 401 not signed in, 403 refused by the host's policy, 413 too large (also for a chunked body found too large while it is read), 415 not
multipart or a screenshot that is not a PNG. The `X-Lyra-Bug-Report` header makes the request one a cross-site form
cannot send. The submit endpoint checks who sends it itself, the authorization middleware letting it through (a cookie
scheme with a sign-in page, `LoginPath`, or an OpenID Connect scheme would otherwise redirect a signed-out user, and
the browser would follow that redirect into a 200 page for a report never stored), but the host's policy still applies:
`LyraBugReports:SubmitPolicy` when set (a name the host never registered stops the start), else a policy the host adds to the returned route group, else the fallback
policy, else any signed-in user. A user that policy's authentication does not sign in gets 401 through the host's
authentication challenge, so a scheme that announces itself (Negotiate, a bearer scheme) adds its `WWW-Authenticate`
header, while a redirect it answers with, and any page it writes, is dropped (a plain 401 when no scheme can challenge,
several schemes and no default one); a signed-in user the policy refuses gets
403. An `.AllowAnonymous()` the host adds to the returned group changes nothing for the submission: it always needs a
signed-in user. The browser does not follow redirects either (`redirect: 'manual'`, a redirect reads as 401), and announces a
report as saved only when the server's JSON answer carries its id. The dialog tells a user who is not signed in (401)
to sign in, and when the screenshot alone is too large (413) it sends the report again without it and says so: the
report is never lost to the screenshot's size. `node tests/bug-report-client.mjs` (run by `scripts/browser-tests.ps1` and CI) runs
the browser module as it ships against a local HTTP server for these answers, the screenshot's mask and the cancelling
of a send. `node tests/bug-report-browser.mjs`, run by the same script, takes the screenshot in a real browser: no
script runs because of it, and the icons are on it.

## Central collector (optional)

```json
"LyraBugReports": {
  "Collector": { "BaseUrl": "https://collector.example.org" }
}
```

and the key from the host's secrets (user secrets, environment variable `LyraBugReports__Collector__Key`, a vault),
never in a tracked file. Without both the address and the key the outbox does nothing and the reports show
"not configured". `RequestTimeout` (60 seconds by default) bounds a whole attempt, the collector's answer included:
a collector that sends its headers and then trickles its body is given up on at that deadline, the report waits for its
next attempt and the outbox moves on. The address is `https`: the key and the reports never travel in clear, except to a plain `http`
address of the local machine (`localhost`, `127.0.0.1`, `[::1]`). A `BaseUrl` that is not such an address, a
`RequestTimeout` or
`InitialRetryDelay` that is not positive, or a `MaxRetryDelay` shorter than `InitialRetryDelay` stops the host at
startup with an `OptionsValidationException` naming the setting.

### Contract

`POST {BaseUrl}/api/bug-reports`

- Header `X-Bug-Report-Key: <key>` (one key per project).
- Body `multipart/form-data`, at most 10 MB in total:
  - part `report`, `Content-Type: application/json`, sent as a form field (no file name):

    ```json
    {
      "reportId": "guid",
      "createdAt": "2026-12-18T12:00:00+00:00",
      "appName": "string",
      "appVersion": "string",
      "environment": "string",
      "user": { "id": "string|null", "name": "string|null", "roles": ["string"] },
      "page": { "url": "string", "title": "string" },
      "description": "string",
      "voiceTranscript": "string|null",
      "jsState": { },
      "dotnetState": { }
    }
    ```

    `createdAt` is ISO 8601 in UTC (offset `+00:00`).
  - optional part `screenshot`, `Content-Type: image/png`, file name `screenshot.png`.
- Answers: `201 {id}` created; `200 {id}` already received (same `reportId`); `401` bad key; `413` too large.

### Outbox

Each stored report gets an outbox state: `NotConfigured`, `Pending`, `Sent` (with the collector's `id`) or `Failed`.
The outbox (a hosted service) sends the pending reports, oldest first, as soon as one is stored and at least every
30 seconds:

- 201 or 200: `Sent`. Every attempt carries the same `reportId`, so a report whose answer was lost is acknowledged
  with 200 on the next attempt, never duplicated.
- 400, 401, 403, 413, 415, 422, or a report above 10 MB: `Failed`, never retried; the error shows on the report page.
- a redirect (3xx): `Failed`; it is never followed, so the key goes only to the configured address (set the
  collector's final address in `BaseUrl`).
- anything else (network error, timeout, 404 while the collector is not deployed, 408, 429, 5xx, a report the store
  cannot read): retried after `Collector:InitialRetryDelay` (30 s), doubled at each failure up to
  `Collector:MaxRetryDelay` (1 h); the reports after it still go.

The collector's answer is read for its `id` up to 64 KiB; a longer answer still counts as received, without the id. A
pass that fails (the store unreadable, whatever the exception) is logged as an error and the outbox tries again later:
it never stops the host.

## Known limits

- The recent server log entries are those of the whole process in the window, not of the user alone (a log entry
  carries no user); the entries sharing a trace id with one of the user's failed calls are marked `matchesFailedCall`,
  which needs the server to send a `traceparent` (or `X-Correlation-Id`) response header.
- The MAUI (Blazor Hybrid) package has no server to post to: the dialog targets an ASP.NET Core host.
