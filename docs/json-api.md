<!-- SPDX-License-Identifier: EUPL-1.2 -->
# JSON API: logs and performance

The `LyraEuropa.Diagnostics` package serves as JSON what its logs and performance pages show, for a host that builds
its own screens.

```csharp
builder.Logging.AddLyraFileLogging("logs");
builder.Services.AddLyraLogs();
builder.Services.AddLyraPerformance();                  // or AddLyraPerformanceCollector()

app.UseAuthentication();
app.UseAuthorization();
app.MapLyraLogsApi("Admin");                            // under /api/logs
app.MapLyraPerformanceApi("Admin");                     // under /api/performance
```

`MapLyraLogsApi(policy, pattern, configure)` and `MapLyraPerformanceApi(policy, pattern)` return the route group.
They can be mapped with or without the pages.

A UI library that knows this format has the two screens already, and the application then writes no client. This package
references no such library: `tests/LyraEuropa.Diagnostics.Tests/log-format.json`, a file of calls and answers, locks the
format, and a reader can test itself on the same file. Blazor Server and .NET MAUI read the same answers
[inside the process](#inside-the-process).

## Rules common to every route

- **Authorization**: the policy is a required argument. A caller who is not signed in gets `401`, a signed-in caller
  the policy refuses gets `403`; with cookie authentication neither is turned into a redirect to a sign-in page
  (.NET 10 and later).
- **Writes** (`POST`, `PUT`, `DELETE`) need an antiforgery token, checked by the request itself, so the host needs no
  `UseAntiforgery()`. Read it from `GET /api/logs/antiforgery`, send `token` in the header named `headerName`, and send
  back the cookie that answer set (see "A front end on another address"). Only a caller whom a
  [bearer token](#writes-with-a-bearer-token) authenticated needs none.
- **Bodies** of writes are JSON in UTF-8: `Content-Type: application/json`, with no charset or `charset=utf-8`. Another
  type or charset is `415`. A member the route does not know, or one given twice, is refused.
- **Query**: a route takes only the parameters listed for it, each once. An unknown name or a repeated one is `400`.
  A parameter with an empty value counts as absent.
- **JSON**: camelCase names, levels and operators as names, dates in ISO 8601.
- **Caching**: every answer the API gives an accepted caller carries `Cache-Control: no-store, no-cache`. A `401` or a
  `403` is written by the host's authentication and authorization before the API runs: it carries no such header
  unless the host sets one.
- **Measurements**: the calls to these APIs are not counted in the performance figures.
- **Refusals** are problem details with a `code`. A value the API does not understand is refused, never ignored.

```json
{ "type": "https://tools.ietf.org/html/rfc9110#section-15.5.1", "title": "Bad Request", "status": 400,
  "detail": "A file is named without a path.", "code": "file" }
```

| Code | Status | Meaning |
|---|---|---|
| `parameter` | 400 | A query parameter is unknown in value, malformed or beyond its bound. |
| `file` | 400, 404 | A file named with a path (400), or not a log file of the folder (404). |
| `antiforgery` | 400 | The token or its cookie is missing or not valid, and no bearer token alone authenticated the caller. |
| `body` | 400, 415 | The body is not the expected JSON (400) or not declared as JSON (415). |
| `pattern`, `enabled` | 400 | A rule without a usable pattern, or a switch or an edit without `enabled`. |
| `categoryMatch` | 400 | A category matching other than `exact` and `contains`. |
| `unsupported` | 400 | The host's own rule store does not do what was asked (see Rules). |
| `rule` | 404 | No rule with this id. |
| `rules` | 409, 500 | The stored rules cannot be read (409) or the change was not saved (500, see [Rules](#rules)). |
| `confirm`, `days` | 400 | A purge without `confirmed: true`, or without a usable number of days. |

## Writes with a bearer token

An antiforgery token protects a caller known by a cookie, which a browser sends for any page. A browser never adds an
`Authorization` header by itself, so a caller whom a bearer token authenticated needs no antiforgery token. The header
proves nothing by its presence, since it may be false beside a valid cookie: the API looks at what authenticated the
request.

| The caller sends | The user comes from | A write without an antiforgery token |
|---|---|---|
| a valid bearer token, no cookie nor client certificate | the token | accepted, unless the scheme finds the user without the header too, or throws without it: `400` `antiforgery` |
| a cookie | the cookie | `400` `antiforgery` |
| both | the token, the scheme that read it not reading the cookie | accepted |
| both | the cookie, or a policy that merges both users | `400` `antiforgery` |
| both | one scheme that reads either of them | `400` `antiforgery` |
| a cookie and a false token | the cookie | `400` `antiforgery` |
| a cookie and a false token | nothing, the scheme reads tokens only | `401` |
| neither | nothing | `401` |

Each scheme that authenticated the request is asked again, on copies of it, and all of this must hold:

- on a copy with everything but the `Authorization: Bearer` header (the other headers, cookies, session, query, `Items`,
  client certificate, addresses and ports), the same scheme does not authenticate the caller: a handler that a cookie, the
  session or a client certificate satisfies as well is refused, since nothing tells which one it used;
- when the request carries a cookie, whatever it is, or a client certificate, the same scheme authenticates the caller on a
  copy with that header alone, and the user of the request has no claim that this copy does not give.

**With the token alone**, only the first copy is made and the claims are not compared: a handler or a claims transformation may
read a tenant, the session, the address or another header, and add what it wants to the user.

**Beside a cookie or a client certificate**, the copy with the header alone has no session, no address, no query, no `Items`
and no other header, such as `X-Tenant`. A handler or a claims transformation that needs one of them there, or that adds to
the user a claim that does not come from the token or changes each time, needs the antiforgery token for such a write.

While a copy is authenticated, it is also the current request that `IHttpContextAccessor` gives, so a handler or a claims
transformation that reads a cookie there is seen too. A copy has no `AsyncLocal` value of the host either. The original
request stays the current one of the host.

This works with the handlers of ASP.NET Core (`AddJwtBearer`, `AddBearerToken`), a policy scheme that forwards to one of them
and any other handler that reads this header. Whatever is in doubt needs the antiforgery token, a handler or a claims
transformation that throws on a copy included. The write is then answered `400`, and an exception is logged as a warning under
the category `LyraEuropa.Diagnostics.Api.BearerCaller`, with the name of the scheme and the type of the exception, never its
message nor the token. For a write, the events of a handler run again on the copies: beside a cookie or a client certificate,
once more for `OnTokenValidated` and up to three times more for `OnMessageReceived`; with the token alone, up to twice more
for `OnMessageReceived` only.

### What stays up to the host

The API judges the request it receives and the user the schemes answer. It does not see what the host does elsewhere.

**Never copy a cookie into the `Authorization` header** before the authentication (a middleware, a reverse proxy): the cookie
becomes a bearer token, and a browser sends it for any page, so another site can write. A host that needs that copy leaves
the writes out of it, or protects them itself: a `SameSite=Strict` cookie, or its own antiforgery check.

The cases below do not let another site write: the request also needs a valid bearer token in its header, which a browser
sends across sites only when the CORS policy of the host allows it. They matter to a host that wants every right that comes
from a cookie to need the antiforgery token, even beside a valid bearer token.

| What the host does | What happens | What to do |
|---|---|---|
| An authorization rule (`AuthorizationHandler`, `RequireAssertion`) reads a cookie of the request and grants the right from it | The user has no such right, so the API does not see it: the write is accepted beside a valid token | Put the right in the user (a claim given by the scheme) instead of reading the cookie in the rule, or do not use the rule for these routes |
| Something adds an identity from a cookie with the same claims as the token, but another `RoleClaimType` or `NameClaimType` | Claims are compared by type and value, so nothing differs: the write is accepted | Give every identity the same `RoleClaimType` and `NameClaimType`, and name a role by a claim of that type only |
| A middleware reads a cookie, then removes the `Cookie` header | The API sees a request without a cookie and does not compare the claims: the write is accepted | Leave the `Cookie` header in place |
| A handler keeps its user in `HttpContext.Items` and answers from there when asked again | The copy without the header still finds the user: a token alone is refused, `400` | Let the handler read the header each time (ASP.NET Core already asks a handler once per request), or send the antiforgery token |

## A front end on another address

**With a bearer token** no cookie is needed: the CORS policy of the host names the origin of the front, the `PUT` and
`DELETE` methods, and the headers `Authorization`, `Content-Type` and `RequestVerificationToken` (sent by a client that asks
for the antiforgery token before each write, whether it is needed or not). It allows no credentials.

**With cookies**: the antiforgery cookie ASP.NET Core sets is `SameSite=Strict`, and the cookie of cookie authentication is
`SameSite=Lax` by default: a browser sends them for pages of the same site only (same scheme and registrable domain,
whatever the host name or the port).

- **Another origin of the same site** (`app.example.com` calling `api.example.com`): call with
  `credentials: "include"`, under a CORS policy of the host that names that origin, allows credentials, the `PUT` and
  `DELETE` methods, and the `Content-Type` and antiforgery headers.
- **Another site**: `credentials: "include"` is not enough, the cookies stay in the browser. Serve the front from the
  same site (a reverse proxy, or the front's own server calling the API). A host that accepts the exposure may instead
  set `SameSite=None` and `Secure` on both cookies (`AddAntiforgery(o => ...)` and `AddCookie(o => ...)`); a browser
  that blocks third-party cookies still withholds them.

## Inside the process

A Blazor Server or .NET MAUI application holds the logs itself. `LyraInProcessApi.CreateClient(services)`, of the Core
package (namespace `LyraEuropa.Diagnostics.Api`), gives an `HttpClient` that the services of the process answer: the same
addresses under `logs/` and `performance`, the same shapes, no network and no route to map.

```csharp
using LyraEuropa.Diagnostics.Api;

using var client = LyraInProcessApi.CreateClient(services);
var page = await client.GetFromJsonAsync<JsonElement>("logs/entries?minLevel=Error");
```

- It **knows no user and checks no right**: it answers whoever holds the client, reads and writes alike. Only the
  authorization of the page that uses it protects the logs. In Blazor that takes a router that renders its pages with
  `AuthorizeRouteView`: with a plain `RouteView`, `[Authorize]` is not applied to a navigation inside the application, and
  an ordinary user who follows a link to the page reads the logs.
- `GET logs/antiforgery` answers `null` for both members, and the writes ask for no token.
- The logs need `AddLyraLogs()` or `AddLyraLogJournal()`, the figures `AddLyraPerformance()` or
  `AddLyraPerformanceCollector()`; the addresses of what is not registered answer `404`, and with neither the creation of the
  client throws.
- The [options](#logs-options) are those of the API: the `LyraLogs:Api` section, then
  `CreateClient(services, options => ...)`.
- A refusal has the same `title`, `status`, `detail` and `code`, without `type`. An exception of a service reaches the caller
  as it is, where a host would answer `500`.

## Logs: options

In code, or in the `LyraLogs:Api` section of the host configuration; code has the last word. Reading settings (folder,
page size, size read, follow period) are those of the logs page (`LyraLogs`).

| Option | Default | Purpose |
|---|---|---|
| `Rules` | `true` | `false` maps no rules route. |
| `Purge` | `true` | `false` maps no purge route. |
| `Download` | `true` | `false` maps no download route. |
| `MaxPageSize` | `200` | The most entries of one answer, 1 to 1000. |
| `MaxPeriodDays` | `36500` | The longest period searched, 1 to 36500. Without `from`, a search starts that long before its end. |
| `RetentionDays` | none | The default of a purge. Without it, the retention of the package's file logger when the host uses it and it is above 0; else a purge has to name its days. |

A route turned off answers `404` (the host's own answer for an unknown address) and its capability reads `false`.

## Logs: routes

| Method and path | Query or body | Answer |
|---|---|---|
| `GET /api/logs/capabilities` | | what the source offers |
| `GET /api/logs/version` | | `{ version }` |
| `GET /api/logs/files` | | the log files |
| `GET /api/logs/entries` | see below | one page of entries |
| `GET /api/logs/download` | `file` | the file itself |
| `GET /api/logs/rules` | `pattern`, `category`, `categoryMatch` | the rules |
| `GET /api/logs/antiforgery` | | `{ headerName, token }` and the cookie |
| `POST /api/logs/rules` | `{ pattern, category, categoryMatch, enabled }` | `201` and the rule |
| `PUT /api/logs/rules/{id}` | `{ pattern, category, categoryMatch, enabled }` | the rule |
| `PUT /api/logs/rules/{id}/enabled` | `{ enabled }` | `204` |
| `DELETE /api/logs/rules/{id}` | | `204` |
| `GET /api/logs/purge` | `days` | what a purge would delete |
| `POST /api/logs/purge` | `{ days, confirmed }` | what was deleted |

### Capabilities

`GET /api/logs/capabilities`. A screen shows only what is `true` here.

```json
{
  "rules": true, "purge": true, "download": true, "changes": true, "ruleEditing": true,
  "categoryMatches": ["exact", "contains"],
  "source": "logs/app*.json",
  "tabs": ["journal", "excluded"],
  "levels": ["Verbose", "Debug", "Information", "Warning", "Error", "Fatal"],
  "sortFields": ["timestamp", "level", "category", "message", "correlationId"],
  "filters": [
    { "field": "timestamp", "operators": ["equals", "notEquals", "greaterThan", "greaterThanOrEqual", "lessThan", "lessThanOrEqual"] },
    { "field": "level", "operators": ["equals", "notEquals", "in", "notIn", "greaterThan", "greaterThanOrEqual", "lessThan", "lessThanOrEqual"] },
    { "field": "message", "operators": ["contains", "doesNotContain", "equals", "notEquals", "startsWith", "endsWith", "isNull", "isNotNull", "isEmpty", "isNotEmpty", "in", "notIn"] }
  ],
  "pageSize": 50, "maxPageSize": 200, "maxTextLength": 200, "maxRuleLength": 1000, "maxFilters": 20,
  "maxPeriodDays": 36500, "retentionDays": 30, "followSeconds": 5
}
```

`category`, `correlationId` and `exception` are filtered with the same operators as `message` (left out of this
example). `source` is the name of the folder read and the file pattern, never the path to the folder. (The logs page
shows the folder as the host configured it, which may be a full path.) `retentionDays` is `null` when no retention is
configured. `ruleEditing` is `false`, and `categoryMatches` only `["exact"]`, when the host keeps the rules in its own
store without `ILogRuleEditor`.

### Change signal

`GET /api/logs/version`

```json
{ "version": "93200614.5.639335670029775262" }
```

The value is opaque: compare it with the one of the last answer of `entries`, and read again when it differs. It
changes when a log file of the folder is created, written, renamed or deleted (noticed at most every two seconds),
when the rules file changes and after a write of this API. It also changes when the application restarts. Poll it
every `followSeconds`. It lists no file, so it costs little. A host that logs every request into the watched folder
changes the value at every poll: raise the minimum level of `Microsoft.AspNetCore` in that log if this matters.

### Files

`GET /api/logs/files`, most recently written first.

```json
[{ "name": "app-20260131.json", "sizeBytes": 2262, "lastModified": "2026-01-31T13:45:02.93+00:00" }]
```

`GET /api/logs/download?file=app-20260131.json` answers the file as it is, as an attachment. A name with a path, or no
name, is `400`; a name that is not a log file of the folder is `404`; a file that is there but cannot be opened at that
moment (held by another process, not readable) is `503`; all three without a body.

### Entries

`GET /api/logs/entries?minLevel=Error&pageSize=1`

| Parameter | Default | Meaning |
|---|---|---|
| `tab` | `journal` | `journal`, or `excluded` for the entries a rule excludes. |
| `file` | every file | One file, by its name. |
| `level` | | Exactly this level. |
| `minLevel` | | This level and above. |
| `from`, `to` | the longest period allowed, up to now | `2026-01-31` or `2026-01-31T13:45:00Z`; UTC without an offset; both inclusive. A date alone is its midnight. |
| `text` | | Contained in the message, the category, the exception or the correlation id, case ignored. 200 characters at most. |
| `category` | | Contained in the category, case ignored. 200 characters at most. |
| `correlationId` | | This correlation id, case ignored. |
| `sortBy` | `timestamp` | `timestamp`, `level`, `category`, `message` or `correlationId`. |
| `descending` | `true` | Newest, most severe, Z to A first. Equal texts stay newest first. |
| `page` | `1` | From 1; past the last page, `entries` is empty. |
| `pageSize` | the `PageSize` setting | 1 to `maxPageSize`. |
| `filters[i].*` | | Column filters, below. |

```json
{
  "tab": "journal",
  "entries": [{
    "timestamp": "2026-01-31T13:45:01.80+00:00",
    "level": "Error",
    "message": "Order 7 failed",
    "template": "Order {OrderId} failed",
    "category": "Shop.Orders",
    "exception": "System.InvalidOperationException: boom",
    "correlationId": "0HN8K:4",
    "request": "POST /api/orders",
    "properties": [{ "name": "OrderId", "value": "7" }],
    "file": "app-20260131.json",
    "line": 5,
    "sequence": 1006,
    "excludedBy": null
  }],
  "journalCount": 1, "excludedCount": 0, "totalCount": 1,
  "page": 1, "pageSize": 1, "pageCount": 1,
  "files": ["app-20260131.json"],
  "ruleCount": 0, "truncated": false, "rulesError": null, "issues": [],
  "from": "1926-02-24T13:45:02.90+00:00", "to": null,
  "followSeconds": 5, "version": "93200614.0.504911232000000000", "readAt": "2026-01-31T13:45:02.90+00:00"
}
```

- **Key of an entry**: `file` and `sequence`, the byte of the file where the entry starts. It stays the same while the
  file is only appended to, also when a large file is read from its end. `line` is `null` in that case. A file renamed
  (a rotation that renames, say) gives its entries a new key, and a file deleted then written again under the same name
  can give an old key to another entry. A host that replaces `ILogJournal` and does not set `LogEntry.Offset` answers
  `0`.
- **Stable paging**: each request cuts its page from the files as they are, so new entries push the older ones to later
  pages. To keep the pages in place, send the `readAt` of page 1 as `to` on the following pages (the `+` of its offset
  written `%2B` in an address), and drop it to see what is new. An entry written afterwards with an earlier time, a
  purge or a removed file still moves rows.
- `journalCount` and `excludedCount` count what the filters accept in each tab; `totalCount` is the count of the tab
  asked for.
- `excludedBy` is `{ "id", "pattern", "category", "categoryMatch" }` in the excluded tab.
- `truncated`: older entries were left out because a request reads at most `MaxBytesRead` of log text.
- `issues`: one per file that was not read entirely,
  `{ "file": "app-20260131.json", "failed": false, "unreadableCount": 1, "lines": [3] }`. `failed` is `true` for a file
  that could not be read at all (held, not readable, deleted since the listing): the page is served without it.
  `unreadableCount` counts the lines that are not events (not JSON, no date, text cut inside a character) and `lines`
  gives the first ten of their numbers. `lines` is empty when the file was read from its end because of the byte budget
  (`MaxBytesRead`): the numbers of its lines are then unknown.
- `rulesError`: why the rules could not be read, else `null`. The path of the log folder is reduced to its name.
- A log written by the file logger with `Confidential` set holds templates only, and the API answers what the file
  holds, as the page does.

#### Column filters

`filters[0].field`, `filters[0].operator`, `filters[0].value`; a second condition on the same column with
`filters[0].secondOperator`, `filters[0].secondValue` and `filters[0].logic` (`and`, the default, or `or`). A
`secondValue` or a `logic` without `secondOperator` is refused. Every filter must hold. Indexes run from 0 to 19,
written without a leading zero; values are at most 200 characters, texts compare without case.

- Fields: `timestamp`, `level`, `category`, `message`, `correlationId`, `exception`, each with the operators the
  capabilities list.
- `isNull`, `isNotNull`, `isEmpty`, `isNotEmpty` take no value: one sent with them is refused.
- `in` and `notIn` take up to 50 values joined by the unit separator U+001F (`%1F` in an address).
- Levels are compared by name, and by severity for `greaterThan`, `lessThan` and their variants.

```
filters[0].field=level&filters[0].operator=in&filters[0].value=Error%1FFatal
filters[1].field=message&filters[1].operator=contains&filters[1].value=order
```

### Rules

`GET /api/logs/rules?pattern=broken` answers the rules, what each excludes now and, when `pattern` is given (with an
optional `category` and `categoryMatch`, which need it), how many entries that rule would exclude, before adding it.

```json
{
  "rules": [{ "id": 1, "pattern": "broken endpoint", "category": null, "categoryMatch": "exact", "enabled": true,
    "matchCount": 1 }],
  "error": null,
  "truncated": false,
  "previewCount": 1
}
```

A rule excludes the entries whose message contains `pattern` (case ignored) and, when `category` is given, whose
category matches it (case ignored): is exactly it with `categoryMatch` `exact`, the default, or contains it with
`contains` (`Orders` then covers `Shop.Orders` and `Shop.OrdersArchive`). Without a category the rule applies to every
category and is `exact`. A rule saved before this setting existed stays `exact`. The logs pages mark the category of a
`contains` rule with "(contains)", in the language of the page. Pattern and category are at most 1000 characters. Excluding only
filters the view: no log is changed.

- **Add**: `POST /api/logs/rules` with `{ "pattern": "broken endpoint", "category": "Orders",
  "categoryMatch": "contains", "enabled": false }`; only `pattern` is required, `enabled` is `true` by default. The
  answer is `201` and the rule:
  `{ "id": 2, "pattern": "broken endpoint", "category": "Orders", "categoryMatch": "contains", "enabled": false }`.
- **Edit**: `PUT /api/logs/rules/2` with the same members replaces the rule, which keeps its id, and answers it. Send
  the whole rule: `pattern` and `enabled` are required, an absent `category` means every category and an absent
  `categoryMatch` means `exact`.
- **Enable or disable**: `PUT /api/logs/rules/2/enabled` with `{ "enabled": true }` answers `204`.
- **Remove**: `DELETE /api/logs/rules/2` answers `204`.

The default rule store does all of it. A host that keeps the rules in its own `ILogRuleStore` implements
`ILogRuleEditor` to offer the same. Without it, `ruleEditing` is `false`: a rule is added enabled with an exact
category (`204`, no body), switched and deleted, and anything else is `400` `unsupported`.

The default store keeps the rules in one JSON file of the log folder, replaced whole at each change:

- A reader, in the same process or another, gets the old file or the new one, never half of one.
- Within one application instance (one service container, so one store), reading the rules never makes a change fail,
  and concurrent changes are applied one after the other.
- On Windows a file held open cannot be replaced: a change waits at most one second for whatever holds it to let it go,
  then fails (`500` `rules`) and the old file is kept.
- A change waits for those of the same instance made before it, without holding a thread, as long as they are saved, and
  at most ten seconds. When one of them cannot be written, those already waiting behind it fail with it (`500` `rules`)
  and nothing of them is written; a change sent afterwards tries again. So a rules file that stays held never makes
  changes pile up: each is answered within about one second of the file being refused. In every case a change is answered
  within about eleven seconds, plus the time its own write takes.
- Each of these failures is logged as a warning under the category `LyraEuropa.Diagnostics.Logs.LogRuleStore`, with the
  name of the rules file and, when writing failed, the exception. The answer of the API never carries a path.
- The lock does not cross instances: when two instances sharing a folder change the rules at the same moment, in two
  processes or in one process that builds two service containers, the last one to write wins and the other change can be
  lost. Make the changes from one instance.
- A file that cannot be read, or that holds a `categoryMatch` this version does not know, is left as it is: no rule
  applies, `error` says why and every change answers `409`. Leaving that one rule out would delete it at the next
  change, and reading it as `exact` would exclude other lines than it says.

**Going back to 1.0.x**: it does not know `categoryMatch`. It reads a `contains` rule as `exact`, and its next change to
the rules writes the file without `categoryMatch`, so the setting is lost even after upgrading again. Keep a copy of the
rules file before going back.

### Purge

A purge deletes the log files of the folder older than a number of days (1 to 36500), never the rules file.
`GET /api/logs/purge?days=30` previews it; without `days`, the configured retention.

```json
{ "days": 30, "fileCount": 1, "bytes": 78 }
```

`POST /api/logs/purge` with `{ "days": 30, "confirmed": true }` runs it; `days` may be left out in the same way.

```json
{ "days": 30, "deleted": 1, "failed": 0 }
```

`failed` counts the files that could not be deleted (held open, read-only).

## Performance: routes

| Method and path | Answer |
|---|---|
| `GET /api/performance` | what the performance page shows |
| `GET /api/performance/capabilities` | the window and the thresholds |
| `GET /api/performance/version` | `{ version }` |

### Summary

`GET /api/performance`

```json
{
  "windowStart": "2026-01-24T13:45:00.81Z",
  "slowest": [
    { "at": "2026-01-31T13:44:11.60Z", "method": "GET", "route": "/orders/{id}", "isOperation": false,
      "statusCode": 200, "succeeded": true, "durationMs": 92.22 }
  ],
  "since": "2026-01-31T13:44:11.60Z",
  "sampleCount": 1,
  "truncated": false,
  "routes": [
    { "method": "GET", "route": "/orders/{id}", "isOperation": false, "count": 1,
      "p50Ms": 92.22, "p95Ms": 92.22, "p99Ms": 92.22, "maxMs": 92.22 }
  ],
  "version": "a29a2f8e.3",
  "readAt": "2026-01-31T13:45:02.99+00:00"
}
```

`slowest` is ordered slowest first. An operation timed by the host (`RecordOperation`, `StartOperation`) has
`isOperation: true` and `statusCode: null`. `since` is the oldest request the percentiles count (`null` when there is
none) and `truncated` says that older ones were dropped to stay within the memory limit.

### Capabilities

```json
{ "changes": true, "windowSeconds": 604800, "slowestCount": 20,
  "p95DistinctFromMaxCalls": 20, "p99DistinctFromMaxCalls": 100 }
```

Below `p95DistinctFromMaxCalls` calls a route's 95th percentile is its maximum, and likewise for the 99th: a screen
can say so or leave the figure out.

### Change signal

`GET /api/performance/version` answers `{ "version": "a29a2f8e.3" }`, opaque: it changes when a request or an
operation is recorded, and when the application restarts.
