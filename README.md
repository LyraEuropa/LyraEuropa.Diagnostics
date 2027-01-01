<!-- SPDX-License-Identifier: EUPL-1.2 -->
```text
██████╗ ██╗ █████╗  ██████╗ ███╗   ██╗ ██████╗ ███████╗████████╗██╗ ██████╗███████╗
██╔══██╗██║██╔══██╗██╔════╝ ████╗  ██║██╔═══██╗██╔════╝╚══██╔══╝██║██╔════╝██╔════╝
██║  ██║██║███████║██║  ███╗██╔██╗ ██║██║   ██║███████╗   ██║   ██║██║     ███████╗
██║  ██║██║██╔══██║██║   ██║██║╚██╗██║██║   ██║╚════██║   ██║   ██║██║     ╚════██║
██████╔╝██║██║  ██║╚██████╔╝██║ ╚████║╚██████╔╝███████║   ██║   ██║╚██████╗███████║
╚═════╝ ╚═╝╚═╝  ╚═╝ ╚═════╝ ╚═╝  ╚═══╝ ╚═════╝ ╚══════╝   ╚═╝   ╚═╝ ╚═════╝╚══════╝
            Performance  ·  Logs  ·  Bug reports  ·  Remote assistance
```

# LyraEuropa.Diagnostics

A Razor class library that adds **a request performance page**, **an application logs page**, **bug reports** (a
"Report a bug" entry with a page screenshot, and a Bugs page) and **remote assistance** (a live, read-only view of a
user's page, opened with a one-time code) to an ASP.NET Core application, kept to the bare minimum:
**no theme, no styling, no third-party NuGet dependency**, with a collector memory budget of 2 MiB by default.
Licensed under EUPL-1.2, in three NuGet packages:

| Package | For | Holds |
|---|---|---|
| `LyraEuropa.Diagnostics` | an ASP.NET Core host | the pages and their endpoints (`MapLyraPerformance`, `MapLyraLogs`, `MapLyraBugReports`, `MapLyraRemoteAssistance`), the JSON APIs of performance and logs, antiforgery, `AddLyraPerformance`, `AddLyraLogs`, `AddLyraBugReports`, `AddLyraRemoteAssistance`; depends on Core |
| `LyraEuropa.Diagnostics.Core` | any host, a Blazor Hybrid application included | the recorder, the operations API, the `LyraPerformanceView` component, the file logger, the log reading services, the bug report dialog and menu item, store and outbox; no ASP.NET Core shared framework |
| `LyraEuropa.Diagnostics.Maui` | a .NET MAUI Blazor Hybrid application on Windows | one registration call (`UseLyraDiagnostics`): file logs in the application data folder, the log reading services, the recorder started at application start, the save dialog export; depends on Core |

The namespaces are the same in Core and the ASP.NET Core package: moving a type between them only needs a recompile.

## Usage

```powershell
dotnet add package LyraEuropa.Diagnostics
```

```csharp
builder.Services.AddLyraPerformance();                      // collector + what the page needs
app.MapLyraPerformance().RequireAuthorization("Admin");     // the page, on /performance
```

`MapLyraPerformance("/admin/performance")` changes the address. The figures describe the site: protect the page with
the application's authorization policy.

A host that shows the figures itself (an API serving `RequestPerformanceRecorder.Summarize()`, a page in its own
look) registers the collector alone with `AddLyraPerformanceCollector()`, same settings: it gets neither the Razor
component services nor localization. `MapLyraPerformance` then refuses to start, since the page requires
`AddLyraPerformance()`.

## Settings

The `LyraPerformance` section of the host configuration (appsettings, `LyraPerformance__Window` environment
variables...), then `AddLyraPerformance(o => ...)`, which has the last word:

| Setting | Default | Purpose |
|---|---|---|
| `Window` | `7.00:00:00` (7 days) | How far back the figures go, in memory, reset on restart. |
| `SlowestCount` | `20` | How many of the slowest requests of the whole window are listed. |
| `MemoryLimitBytes` | `2097152` (2 MiB) | Memory held by the collector, allocated once at startup. |
| `RouteFilter` | probes, framework and static files left out | Routes measured (code only); never applies to operations. |
| `Instruments` | none | The host's own histograms recorded as operations (see below). |

A setting that leaves nothing to measure (a zero window or count, a window reaching back before the first calendar
date, a limit too low for the chosen window) is refused when the application starts.

## What the package does

- **Server-side collector, no middleware**: `RequestPerformanceRecorder` listens to the duration measurement
  ASP.NET Core already publishes for every request (`http.server.request.duration`), grouped by route template
  (`/orders/{id}`, never the concrete address). Two hosts in one process never mix their figures.
- **Bounded memory**: the limit is shared between the list of the slowest requests (served first) and a ring of
  requests for the percentiles, allocated once: when it is full, the newest request takes the oldest one's place.
  Nothing grows with traffic; a test measures the bytes allocated by a full week and checks they stay under the
  limit. Outside that limit: the route template cache (one entry per application route) and, while the page renders,
  a single copy of the ring for the percentiles, also measured under the limit by a test.
- **Slowest requests first**: the `SlowestCount` slowest requests of the whole window are kept apart from the ring
  (the `SlowestCount` worst of each hour), so a busy site never loses them. One limit: on the oldest hour, partly out
  of the window, a request that was not in its hour's ranking cannot replace an expired one.
- **Per-route percentiles**: call count, median, 95th and 99th percentiles, maximum, computed on the requests in the
  ring; the page states since when they count and when the ring dropped some. Nearest rank, no interpolation: every
  figure is a real request.
- **Page**: a complete HTML document, served by an ordinary endpoint (independent of the application's Blazor
  router) and left out of the measurements, so it never ranks among the slow calls. Texts in French, English served
  according to the request culture (`UseRequestLocalization`).
- **Long-lived connections left out**: a WebSocket (status `101`, or a `CONNECT` over HTTP/2) stays open for as long as its
  page does: its duration says nothing of the application, and it never enters the figures. With `AddLyraPerformance()` the
  same goes for a `GET` that succeeds as a stream of server-sent events (`text/event-stream`) or as the wait of a SignalR hub
  by long polling. No duration is a criterion: a slow request is always measured, as are a streamed answer to a `POST`, a
  hub's negotiation and its messages, and every failure. `AddLyraPerformanceCollector()` alone sees no request, only its
  method and status: an ASP.NET Core host that streams events prefers `AddLyraPerformance()`.
- **For a live page**: `RequestPerformanceRecorder.WaitForChangeAsync(ct)` completes as soon as a measured request
  has been recorded since the previous wait; the requests arriving between two waits give a single signal, a route
  the filter leaves out gives none. It is meant for one consumer (a background service that tells the open pages and
  spaces its announcements itself): two simultaneous waits share the signals, each one waking a single wait. If the
  pages read the figures through an application endpoint, leave it out of the measurements (`.DisableHttpMetrics()`),
  otherwise every read raises the signal again.

## Operations timed by the host

Besides the requests, the recorder keeps the operations the application times itself (reading a file, loading a
screen). They share the window, the slowest list, the memory limit and the change signal with the requests, are
grouped by name like routes, and are never filtered by `RouteFilter`:

```csharp
var recorder = services.GetRequiredService<RequestPerformanceRecorder>();
recorder.RecordOperation("Import file", elapsed, succeeded: true);

using (var timing = recorder.StartOperation("Load screen"))   // timed on the recorder's TimeProvider
{
    try { await LoadAsync(); }
    catch { timing.Fail(); throw; }
}
```

The name is kept as given, trimmed, case included; like a route template it names a family, never an identifier
(each distinct name stays in memory for the life of the process). On a `RequestTimingSample` an operation has an empty
`Method` and a `StatusCode` of 0 (succeeded) or 1 (failed); `IsOperation` and `Succeeded` read that convention.

An application that already publishes its own histograms names them in `Instruments`:

```csharp
builder.Services.AddLyraPerformanceCollector(o => o.Instruments.Add(new PerformanceInstrument
{
    MeterName = "MyApp.Import", InstrumentName = "myapp.import.duration", NameTag = "operation", // the default tag
}));
```

Such a histogram is heard whatever its meter's scope (a `new Meter(...)` has none), with `double` or `long`
measurements, and only when its unit is `s` (seconds) or `ms` (milliseconds): any other unit, or none, is not heard,
since its scale would be a guess. The operation is named by the tag's value (a measurement without it is ignored)
and failed when the measurement carries an `error.type` tag or an `outcome` tag equal to `failure` or `error`.

## Without ASP.NET Core: the Core package

`LyraEuropa.Diagnostics.Core` references only packages (`Microsoft.AspNetCore.Components.Web` and
`Microsoft.Extensions.*`), never the `Microsoft.AspNetCore.App` shared framework, so a .NET MAUI Blazor Hybrid or other
desktop application can use it:

```csharp
builder.Services.AddLocalization();
builder.Services.AddLyraPerformanceCollector();             // the recorder, without any page
builder.Services.AddLyraLogJournal(o => o.Directory = logFolder); // an absolute folder; ILogJournal, ILogRuleStore, ILogChanges
var app = builder.Build();
app.Services.GetRequiredService<RequestPerformanceRecorder>().Start(); // no hosted service runs in such a host
```

`Start()` is idempotent and is what the host's `StartAsync` calls; `RecordOperation` and `StartOperation` work even
when it is never called. Without a usable `IHostEnvironment` (none registered, or the one a .NET MAUI application
registers, whose content root is not implemented), a relative log folder is relative to
`AppContext.BaseDirectory`.

The figures are shown in any Blazor page of the host by the embeddable `LyraPerformanceView` component, a fragment
(no `<html>`, no class, no style, no script) placed under the host's own heading, layout and authorization; its
section headings are `h2`, an operation shows its outcome instead of a method and a status, and a refresh button
reads the figures again in an interactive render mode or a Blazor Hybrid web view (static rendering shows none):

```razor
@page "/diagnostics/performance"
@using LyraEuropa.Diagnostics.Components

<h1>Performance</h1>
<LyraPerformanceView />
```

The logs are read in the same way by the embeddable `LyraLogsView`, an interactive, unstyled component for a Blazor
Hybrid web view or any interactive render mode (it talks to the services directly: no HTTP, no query string, no
script). It lists the journal and excluded tabs with their counts, the filters (file, minimum level, from and to read
as UTC, text) with a button to apply them and one to clear them, one page of entries newest first (`LogsOptions.PageSize`),
each entry's details (message, exception, properties) and a button to filter on its correlation id, the exclusion rules
(add, enable, disable, delete) and the purge of old files, which first shows how many files it would delete and asks
for a confirmation. A follow mode reads again whenever `ILogChanges` reports a change, and stops with the component.
A failing service is shown as text, never thrown out of the component; static rendering draws the first page of the
journal without any control.

```csharp
builder.Logging.AddLyraFileLogging(logFolder);                    // the files the view reads
builder.Services.AddLocalization();
builder.Services.AddLyraLogJournal(o => o.Directory = logFolder); // ILogJournal, ILogRuleStore, ILogChanges
builder.Services.AddSingleton<ILogFileExport, MyLogFileExport>(); // optional: export and download
```

```razor
@using LyraEuropa.Diagnostics.Components

<h1>Logs</h1>
<LyraLogsView />
```

`LyraInProcessApi.CreateClient(services)`, of the namespace `LyraEuropa.Diagnostics.Api`, gives the same data as an
`HttpClient` with the addresses and the shapes of the JSON API, answered inside the process ([docs/json-api.md](docs/json-api.md#inside-the-process)): a screen reads it as it
reads a server. It checks no right: only the authorization of the page that uses it protects the logs.

Exporting the selection (CSV, cells that a spreadsheet could run as a formula neutralised) and downloading the
selected file go through the `ILogFileExport` the host registers (a save dialog on the desktop, say): the package
registers none, and without one those two buttons are not drawn.

## .NET MAUI Blazor Hybrid (Windows): the MAUI package

`LyraEuropa.Diagnostics.Maui` (Windows only for now: it targets `net11.0-windows10.0.19041.0`, the platform it is
built and proved on) depends on Core and `Microsoft.Maui.Controls`. One call in `MauiProgram.CreateMauiApp`
registers everything a Blazor Hybrid application needs:

```csharp
var builder = MauiApp.CreateBuilder();
builder.UseMauiApp<App>();
builder.Services.AddMauiBlazorWebView();
builder.UseLyraDiagnostics();            // optionally: builder.UseLyraDiagnostics(o => o.LogDirectory = "...")
return builder.Build();
```

- **File logs**: the file logger writes into the `logs` folder of `FileSystem.AppDataDirectory`
  (`LyraMauiDiagnosticsOptions.LogDirectory`, or `LyraLogs:File:Directory` in the configuration, overrides it).
- **Log reading**: `ILogJournal`, `ILogRuleStore` and `ILogChanges` read the same folder, listing `*.json;*.log` by
  default (`LogFilePattern`, or `LyraLogs:FilePattern`, overrides it), so a plain-text `.log` the application already
  writes, a crash log for instance, stays readable next to the JSON files; `.log` files are read as plain text.
- **Performance**: the recorder is registered and **started at application start** by an `IMauiInitializeService`,
  since a MAUI host runs no hosted service and would otherwise never start it. The initializer first checks the options
  as a server host does when it starts: an invalid option stops the application at launch. The recorder and the file
  logger are disposed with the container.
- **Export**: an `ILogFileExport` offers an exported log file through the Windows save dialog (`FileSavePicker`
  attached to the current window); cancelling the dialog writes nothing. It is registered only when the host has not
  registered its own, so a host can replace it.
- `ConfigureFileLogging`, `ConfigureLogs` and `ConfigurePerformance` on `LyraMauiDiagnosticsOptions` reach the
  options of the underlying services (retention, page size, instruments...).

The pages are the host's own Razor components, as in the previous section (`LyraPerformanceView`, `LyraLogsView`). A runnable
Windows sample, unpackaged, lives in `samples/LyraEuropa.Diagnostics.Sample.Maui`; the MAUI projects have their own
solution, `LyraEuropa.Diagnostics.Maui.slnx` (workload `maui-windows`), so that `LyraEuropa.Diagnostics.slnx` still
builds anywhere.

## What it deliberately does not do

- **No theme or styling**: no CSS, no icons, no layout. The markup is semantic (headings, tables) so it
  stays readable without a stylesheet. Scripts are the two exceptions it has to make: the bug report dialog's module
  (capture, dictation, sending), loaded by that component alone, and remote assistance, which ships two scripts (it
  reads and shows a live page) and gives its banner a plain frame and background, so it stays visible whatever the
  page's styles. Styling belongs to the application or its component library, which depends on
  this package, never the other way round.
- **No standalone Blazor WebAssembly for the pages**: the request collector and the pages of `LyraEuropa.Diagnostics`
  live in the server process and require an ASP.NET Core host (Blazor Web App, Blazor Server, API). The Core package
  runs in any .NET process that hosts Blazor components, a Blazor Hybrid application included; it ships no routable
  page.
- Nothing beyond the page: the page provided does not refresh itself (reloading it reads the figures again; the
  signal above serves the application's own pages), no history beyond the window or across a restart, no data sent
  anywhere except the bug reports to the central collector the host configures, if it configures one.

## Logs page

A second page reads the host's JSON log files. The package writes them itself, or the host writes them with
Serilog; the package depends on neither Serilog nor any other logging library.

With the package's own file logger:

```csharp
builder.Logging.AddLyraFileLogging("logs");                 // or the LyraLogs:File section of the configuration
builder.Services.AddLyraLogs();                             // reads the logger's folder when LyraLogs:Directory is empty
app.MapLyraLogs().RequireAuthorization("Admin");            // the pages, under /logs
```

With Serilog, for instance `Serilog.Sinks.File` and `Serilog.Formatting.Compact`:

```csharp
builder.Host.UseSerilog((context, configuration) => configuration
    .ReadFrom.Configuration(context.Configuration)
    .WriteTo.File(new CompactJsonFormatter(), "logs/app-.json", rollingInterval: RollingInterval.Day));

builder.Services.AddLyraLogs(o => o.Directory = "logs");    // or the LyraLogs section of the configuration
app.MapLyraLogs().RequireAuthorization("Admin");            // the pages, under /logs
```

**The pages show the application's logs and delete files: they MUST be protected.** `MapLyraLogs` returns a route
group: one `.RequireAuthorization(...)` covers the journal, the download, the rules and the purge.

- **Journal** (`GET /logs`): entries newest first, one page at a time, with a GET filter form (file, minimum level,
  from and to in UTC, text searched in the message, the category, the exception and the correlation id), a detail
  per entry (message, exception, properties, a link to every entry of the same request), follow mode (`?follow=1`,
  the page reloads itself), the download of the selected file and the CSV export of the whole selection, named after the
  site, its content and the local date and time (`shop-logs-2026-01-31-1405.csv`), the clock its dates are written on.
- **Exclusion rules** (`/logs/rules`): a rule moves to the "excluded lines" tab the entries whose rendered message
  contains a text (ignoring case) and, optionally, whose category is exactly a given one (a rule added through the
  JSON API or the store may ask for "contains" instead). A rule only filters the
  view, nothing is deleted. The rules are saved as JSON in the rules file of the folder, replaced whole at each change;
  [docs/json-api.md](docs/json-api.md#rules) says what is guaranteed when several processes share it, and what 1.0.x
  does with a "contains" rule.
- **Purge** (`POST /logs/purge`): deletes the log files older than a number of days, after a confirmation box; it
  only touches the files of the folder matching the pattern, never the rules file.
- **Formats**: Serilog's compact JSON (CLEF: `@t`, `@l`, `@mt`, `@m`, `@x`, `@tr` and the properties), the plain
  `JsonFormatter` (`Timestamp`, `Level`, `MessageTemplate`, `RenderedMessage`, `Exception`, `Properties`) and a flat
  JSON line (`Timestamp`, `Level`, `Message`, `SourceContext`, `Exception`, `CorrelationId` and the other
  properties at the top level). Levels are Serilog's names or Microsoft's (`Trace` reads as Verbose, `Critical` as
  Fatal). The
  message is the rendered one when the file has it, otherwise the template with its properties substituted
  (strings without quotes, `{Name:format}` for numbers and dates, invariant culture). A line that is not such an
  event is skipped and counted on the page; a last line still being written is left for the next read.
- **Safety**: a `file` parameter must be a bare name present in the folder listing (no separator, no `..`, no rooted
  path), otherwise the request is refused; every output is HTML-encoded; the CSV export neutralises cells starting
  with `=`, `+`, `-`, `@`; every form carries an antiforgery token that the posts validate themselves
  (`IAntiforgery.IsRequestValidAsync`), so the host needs no `UseAntiforgery()` for these pages (calling it does no
  harm); files are opened shared for writing and deleting, so the sink keeps writing and rolling.

The `LyraLogs` section of the host configuration, then `AddLyraLogs(o => ...)`, which has the last word:

| Setting | Default | Purpose |
|---|---|---|
| `Directory` | required, or the file logger's | The folder the log files are written to; relative to the content root. Only its own files are read. Left empty with `AddLyraFileLogging()`, it is the logger's folder. |
| `FilePattern` | `*.json` | The log files of the folder (file-name wildcards, no path; several separated by `;`, `*.json;*.log`). With the logger's folder, `{FilePrefix}*.json`. A `.log` file is read as plain text: a line starting with an ISO date, bare or between brackets (`[2026-11-12 11:09:34.613 +01:00]`), opens an entry; a level name after it (`Warning`, `[WRN]`, `Critical`...) sets its level (Information otherwise) and a word ending with a colon right after the level is its category; the lines after it without a date continue its message (a stack trace, a detail line), and lines made only of dashes or equal signs are skipped. A file without dates keeps one entry per line, dated by its last write. |
| `RulesFile` | `lyra-log-rules.json` | The rules file, inside the folder; never listed as a log, never purged. |
| `PageSize` | `50` | Entries per page, 1 to 1000. |
| `MaxBytesRead` | `16777216` (16 MiB) | Log text read per request, 4 KiB to 1 GiB: newest files first, a large file from its end; the page says when older entries were left out. |
| `SiteName` | the application's assembly name | What the name of an exported file starts with. |
| `FollowRefreshSeconds` | `5` | Reload period of follow mode, 1 to 3600. |

A missing folder setting or an out-of-range value is refused when the application starts.

### File logger

`builder.Logging.AddLyraFileLogging(...)` adds an `ILoggerProvider` (alias `LyraFile`, so the usual filters apply:
`Logging:LyraFile:LogLevel:Default`) that writes one JSON object per line in the compact Serilog format: `@t`,
`@l`, `@mt`, `@m`, `@x`, `@tr`, `@sp`, the category as `SourceContext`, `EventId`, the entry's properties and its
scopes' properties (ASP.NET Core adds `RequestId`, `RequestPath`...) at the top level. Logging only queues the line:
one background task writes it, so a request never waits for the disk; a full queue or a failed write loses the
entry, counts it and reports the count in one warning line once writing works again. Nothing is ever thrown into
the application. After a failed flush or close the count is an upper bound (the disk may already hold part of
the lines counted), and lines still queued when shutdown stops waiting for the writer (five seconds) are neither
written nor counted.

Files are named `{FilePrefix}[-{Instance}]-yyyyMMdd.json` (UTC day), continued in `.1.json`, `.2.json`... above the
size cap; two processes sharing a folder give themselves different `Instance` values. Retention treats every file
named `{FilePrefix}-...-yyyyMMdd.json` as its own, so prefix `app` also deletes the old files of another
application writing `app-web-...` to the same folder: give each application its own folder, or a prefix that is
not another prefix followed by `-`. The `LyraLogs:File` section,
then `AddLyraFileLogging(o => ...)`, which has the last word:

| Setting | Default | Purpose |
|---|---|---|
| `Directory` | `logs` in Development, else `{CommonApplicationData}/{ApplicationName}/logs` | The folder the files are written to; relative to the content root. The default applies when a host environment is registered with an application name; without one (a MAUI application) the folder is required. The account running the application needs write access to a default under `CommonApplicationData`. |
| `FilePrefix` | `app` | The start of every file name: letters, digits, `-`, `_`, `.`, 64 at most. |
| `Instance` | none | Added to the file name, cleaned to a host-name-like token. |
| `MinLevel` | `Information` | The lowest level written. |
| `RetentionDays` | `30` | Files of this prefix (every instance, and any prefix that continues it after a `-`) older than that are deleted, at most once an hour; `0` never deletes. A file that cannot be deleted (held open, read-only) is kept and reported by a warning line in the current log file. |
| `MaxFileBytes` | `104857600` (100 MiB) | Size above which the day continues in the next numbered file, 4 KiB to 1 GiB. |
| `QueueCapacity` | `8192` | Entries waiting to be written, 16 to 1048576. |
| `Confidential` | `false` | `true` writes the message template but neither the rendered message nor the values of the properties and scopes, and for an exception its type, HResult and throwing method but neither its message nor its stack trace; the log view then shows the template. The template is written as logged: a message interpolated with `$"..."` carries its values in the template, so log with message templates (`{Path}` holes, analyzer CA2254) when this mode matters. |

In code only, `Filter` (a `Func<FileLogCandidate, bool>`: category, level, event id, message, exception) drops the
entries it refuses before they are formatted, without counting them as lost; a filter that throws keeps the entry.

### Reading the logs in your own screens

`AddLyraLogs()` also registers what the pages are built on, for a host that shows the logs in its own UI;
`AddLyraLogJournal()` (Core package) registers them alone, without pages, Razor components or antiforgery:

- **`ILogJournal`** (scoped): `ListFilesAsync`, `SearchAsync(LogSearch)` (file, minimum level, dates, text, journal
  or excluded tab; every matching entry within `MaxBytesRead`, newest first by default, with the tab counts, the
  rules, the truncation flag and the unreadable lines), `OpenFileAsync` (a shared read stream, null when the name is
  not a listed file) and `PurgeAsync`. `LogSearch.SortBy` (`Timestamp`, `Level`, `Category`, `Message` or `CorrelationId`) and
  `LogSearch.Descending` (true by default: newest, most severe, Z to A) order the whole result before the tab
  split; entries of the same level or category stay newest first. `LogSearch.Filters` takes the column filters of a grid (`LogColumnFilter`: a column, an operator, a
  value and, if need be, a second condition), the ones the JSON API reads from its query. The caller pages the ordered entries
  (`Skip`/`Take`) without re-sorting, so a virtualized grid stays correct across pages. `LogSearch.Exclusions` takes the caller's
  own exclusions (`LogExclusion`: category and/or message, "contains", case ignored): an entry they match is in
  neither tab nor count. The search reads with asynchronous streams and the opened stream is asynchronous; listing
  and deleting files only touch metadata and run within the call.
- **`ILogRuleStore`**: the exclusion rules (load, add, enable or disable, delete). The default keeps them in the
  rules file; a host that registers its own (a database, say), before or after `AddLyraLogs()`, gets it used by the
  pages and by the journal alike. **`ILogRuleEditor`** extends it: create a rule disabled or matching its category as
  "contains" and get it back with its id, and edit a rule in place. The default store implements it.
- **`ILogChanges`**: a `Changed` event raised, at most every two seconds and once more at the end of a busy period,
  when a log file of the folder is created, written, renamed or deleted. The folder is watched only while someone
  listens; a missing folder is looked for again every ten seconds. An exception thrown by a handler does not stop the other handlers; its first failure is logged once as a warning through `ILogger<LogChangeWatcher>`.

## JSON API

For screens of your own, in this application or in another front end, the same data as the two pages is served as
JSON by two more calls. Each takes the authorization policy that protects it: there is no anonymous way to map it.

```csharp
app.MapLyraPerformanceApi("Admin");      // under /api/performance, needs AddLyraPerformance()
app.MapLyraLogsApi("Admin");             // under /api/logs, needs AddLyraLogs()
```

The logs API lists files and entries (filters, sorting, paging, the excluded lines), manages the exclusion rules,
previews then runs a purge, downloads a file, says what it offers and gives a value to poll to see changes. Writes
carry an antiforgery token; every answer to an accepted caller is sent with `Cache-Control: no-store`, and what a
route does not understand is refused. Every route, parameter and shape,
with examples: [docs/json-api.md](docs/json-api.md).

A bearer token that alone authenticated the caller replaces the antiforgery token of a write, so a front end on another
address needs no cookie.

A UI library that shows it reads this JSON over an `HttpClient`. In Blazor Server and .NET MAUI the same answers come from
inside the process, without a route: `LyraInProcessApi.CreateClient(services)` (`LyraEuropa.Diagnostics.Api`) gives that
client.

## Bug reports

```csharp
builder.Services.AddLyraBugReports();                       // store, server state, outbox, dialog services
app.MapLyraBugReports("Admin");                             // POST /bugs/reports (signed-in users, host policy), Bugs pages (policy)
```

```razor
<LyraBugReportDialog />                                     @* once, in the interactive layout *@
<LyraBugReportMenuItem OnOpening="CloseMenu" />             @* in the user menu *@
```

A click captures the current page, then opens a dialog: a description, voice dictation where the browser has speech
recognition (with a transcript the user may edit or clear), a preview of the screenshot the user may remove. The server adds the user from its claims, the version,
the culture, the recent warnings and errors, the performance figures and the host's own `IBugReportStateProvider`
states, redacts secrets, and stores the report; administrators read it on `/bugs`. An optional outbox forwards each
report to a central collector (`LyraBugReports:Collector:BaseUrl` and `Key`), with retry and backoff, idempotent by
report id. Contract, settings, captured state, redaction and limits: [docs/bug-reports.md](docs/bug-reports.md).

## Remote assistance

A user lets an assistant see their page, live and read-only, with a one-time code, the way a tax office helpline works:

1. the user asks for a code (a button of the application): six digits, valid 5 minutes, shown in a banner;
2. they read it to the assistant, who enters it on the assistant's page (`/remote-assistance/view`);
3. the assistant sees the user's page and its changes as they happen; the user's banner names the assistant and keeps
   a stop button on screen: while it cannot, the page is not sent;
4. the user, the assistant or the expiry (30 minutes) ends the session, as does a user who closes the tab or signs out,
   about a minute later; every step is journaled.

```csharp
builder.Services.AddLyraRemoteAssistance();          // sessions, journal, the "LyraRemoteAssistanceViewer" policy
app.UseAuthentication();
app.UseAuthorization();
app.MapLyraRemoteAssistance();                        // /remote-assistance/..., authorization set by the package
```

In the application's layout, the user's script and a trigger (a menu item of the user menu, say). Every other address is
found from the script's: relative to the page's `<base href>` as here, it follows an application served under a base path
(`UsePathBase`, a virtual application). Without a `<base href>`, a relative address only works on the pages of the first
level (`/orders`, not `/orders/12`): write the whole path of the script there.

```html
<script src="remote-assistance/client.js" defer></script>
<button type="button" data-lyra-remote-assistance-start>Get an assistance code</button>
```

`LyraRemoteAssistance.start()` and `LyraRemoteAssistance.stop()` do the same from the application's own script. A link
to `remote-assistance/view` goes in the assistants' menu.

**Who may assist**: the `LyraRemoteAssistanceViewer` policy (`RemoteAssistanceDefaults.ViewerPolicy`), by default any
role of `ViewerRoles`, `Admin` and the dedicated `RemoteAssistant` role while it is left empty. Roles given in
`ViewerRoles` (configuration section or code) replace those two, they never add to them: `LyraRemoteAssistance:ViewerRoles:0`
set to `Support` lets only `Support` assist. A host that registers its own policy under that name replaces the check.
Generating a code only needs an authenticated user. The policy is checked again while a page is watched. The assistant's
page asks the server one question at a time, at least every 5 seconds: what comes after the part of the page it has. The
page comes in the answers, in parts of 4 to 256 KB that each take a second or two, and a part only leaves once the one
before was received. Every answer goes through the policy and the session. An assistant who signed out, lost the role, was
disabled or changed organisation therefore loses the page within 5 seconds, plus the time their link takes to carry one
part, and so does one whose user stopped. The page is removed from their screen, which says so. A page is only shown once a
question asked after it had arrived whole was answered: one that was on its way when the user stopped, or when the assistant
lost their rights, never shows. Without an answer, the page is put away 15 seconds after the last question that got one was
asked, until the server answers again.

These delays hold over a slow link, whatever keeps bytes on the way: HTTP/2, where the browser carries everything through
one connection, a reverse proxy, the buffers of the system. Measured in Chrome over HTTPS, at 5 KB per second, with 300 KB
of buffers on the way, with pages of 20 KB that change every second and during a page of 400 KB:

| What happens | The page is put away and the assistant told, HTTP/2 | HTTP/1.1 |
|---|---|---|
| The assistant signs out, or loses the role | within 2 seconds | within 1.8 seconds |
| The user stops | within 1.7 seconds | within 0.1 seconds |
| The link dies without a word | within 14.4 seconds | within 14.4 seconds |

The application ran on Windows and on Linux, and over HTTP/2 also behind nginx with its default buffers. No other page showed
after any of them. When nobody leaves, the page of 400 KB arrives in 90 seconds, each part asked for once.

Two limits: a browser slows down the timers of a tab in the background, where the question is asked about once a minute; and
all this is only as fresh as the host's own check: a role or an account written in a cookie stays valid until the host
validates that cookie again (ASP.NET Core Identity does it every 30 minutes by default,
`SecurityStampValidatorOptions.ValidationInterval`). The user's banner still names that assistant until the session ends.

**A page of your own for the assistant** hears from `GET {pattern}/sessions/{id}/viewer-events?paged` (server-sent events)
that something changed, never the page itself, and asks for it with
`GET {pattern}/sessions/{id}/viewer-page?number={n}&from={bytes}&size={bytes}`: the number of the page it has and how much
of it, `0` and `0` at the start, and how many bytes it wants. The answer is a part of that page until it is whole, then of
the newest one (`200`, bytes, the header `X-Lyra-Remote-Assistance-Page` with the number of the page and its size, separated
by a space), or `204` when there is nothing newer. The parts put together are JSON: `html`, `url`, `title`, `width`,
`height`, `scrollX`, `scrollY`. A `404` means that the session is over, a `401`, a `403` or a redirect that the assistant
may no longer watch: remove the page. Ask one question at a time, also when nothing changes, show a page only after the
answer to a question asked once it was whole, and put it away when no answer comes.

**Consent and control**: nothing is sent before the user generated a code and an assistant entered it; generating a new
code ends the user's previous one; the banner stays from the code to the end of the session, on every page that loads the
script, comes back when the page drops it, and its button stops the sending at once, in that tab and in every page it shows next,
whether the server confirmed the stop or not. Another tab that holds the same session sends its own page until the server has
confirmed the stop: the browser copies the session storage of a tab, where the session is kept, into a window the page opens
and into a duplicated tab, and puts it back in a closed tab that is opened again. A frame of the page that loads the script too
shares that storage: a stop in one is a stop in the other. Do not load the script there: the frame sends its own page in turn with
the page around it, and the assistant sees now one, now the other.
Just before each page is sent, the script checks that the middle of the banner's button is on top of the page, in view and
enabled, and the button at least 10 pixels wide and high. When it is not, the banner is brought back above everything: modal
dialogs and popovers (in open shadow roots too), an element in full screen, a cover with the highest `z-index`, a style
sheet that hides it, `inert`. A banner that had to be brought back must still be there after the next two frames the browser
draws, or after two waits of 250 ms when it draws none (a tab in the background), with a second try, before the page is sent.
No page is sent when the banner cannot be brought back (a modal dialog in a
closed shadow root, a `<video>` or an `<iframe>` in full screen, a window too small for the button, a style that shrinks it
to nothing, `inert` on `<html>`), nor while a script of the page removes, disables or covers it again as soon as it is back:
the banner and the console say so, a page on its way is given up, the assistant's page says that it is out of date, and the sending resumes by itself,
within about a second, once the button can be pressed again. A page that never stops removing the banner is therefore never
shown to the assistant, and its user, who does not see the banner, finds the reason in the console only. The application may
restyle the banner with `#lyra-remote-assistance-banner` and `!important`, not hide it.
One press is enough to stop, also in a page that takes the banner away again and again (a cleaner of `<body>`, a framework
that renders it anew): the stop is done when the mouse button, the finger or the key (Enter, space) goes down, not when it is
released. A press where the button was less than two seconds ago counts as well, as does Enter or space when the user had put
the focus on the button and the page took it, with the banner or for a dialog of its own, less than two seconds ago.
That press does nothing else: the page under the banner does not get it. A press made up by a script of the page is not taken
for the user's; a click it makes on the button is, and can only stop. The page stops being sent before the server is asked to
end the session, so a server or a storage that fails does not hold the stop back.
A style sheet cannot make the banner transparent, faded or cut off; its colours, and what a style sheet draws over it with
`::before` or `::after`, are the application's responsibility.
The check is about that button alone: a layer over it that lets the clicks through, a script that takes every press on the
window before this one does (load `client.js` early) and an `<iframe>` that covers the button for an instant are not seen. A
tab in the background goes on sending its page.
The assistant can only watch: their page shows the user's page in a frame sandboxed without any permission (no script,
no form, no navigation), under a content security policy that loads nothing from another site, and the only thing
they can ask for after the code is the stop.

**When something fails**, the banner says so and the browser's console gets the cause: a page that could not be sent (too
large, a server error, a lost network, a user signed out) is sent again, after 1 to 10 seconds, or at the next change when
the server refused that very page; a stop the server did not confirm is never shown as done, nothing more is sent, and it is
asked again, after a page load too, until the server answers (a browser that refuses the session storage keeps nothing over
a page load: the next page sends nothing, and the server ends the session as that of a user who left). A code, a stop or the
state of the session gets ten seconds to answer. A page gets thirty seconds to reach the server, then twice as long after
each try that was too short, up to four minutes: over a slow link it is said not to be sent, then arrives. Once a page
arrived within thirty seconds, the next ones get thirty seconds again. To the assistant a page of any size arrives, however
slow the link, and the one before stays on screen meanwhile: a part that does not come within ten seconds is asked for
again, the others are kept, and an unchanged page is not sent again. When the page changes faster than the link carries it,
the assistant sees one page out of several, always the newest one there was when the one before had arrived. An assistant's
page that lost its connection, also one that died without a word, puts the last page away after 15 seconds at most until the
server answers again, and tries again by itself: the session may be over. So does one whose link is so slow, or so busy with
the images and style sheets of the page it just showed, that no answer comes in that time. The assistant's page says when
the server refused the latest page or the user's browser kept it back, when its own connection is lost and when a code or a
stop got no answer. The server logs a page it refused as a warning, once until a page is shown again. A user's browser that
goes away while it sends the page, or sends it too slowly for the server (Kestrel's `MinRequestBodyDataRate`, answered 408),
is no failure and is not logged as one; the assistant is told that the page is out of date in the second case. A failure
outside this server's own reading of the page (the user's network is cut, a proxy refuses the page, the user signed out) is
said to the user only: the assistant keeps the last page, with no word of it, until the user is back or the session ends.

**A user who leaves** ends the session: closing the tab, signing out (in another tab too) or losing the network. The server
asks the user's browser for a sign of life several times a minute, and only a request signed in as that user counts, not an
open connection. Without one for `UserAbsenceTimeout` (60 seconds by default, 30 seconds to 30 minutes) the session is over,
its reason is `user-left` in the journal, and the assistant no longer sees the last page. Until then it stays on their
screen: **when the user signs out or closes the tab, the assistant still sees the last page for about one minute**, with
the default time. Another tab of the application does
not keep it, except a window opened by the assisted page, which holds the same session and shows its banner. A page with the
script that a signed-out user is led to says that the session is over once that time has passed. Loading a page again and going
to another page that has the script do not end it. A network cut may, even one shorter than `UserAbsenceTimeout`: the time
counts from the last sign of life, up to a quarter of it (25 seconds at most) before the cut, and the browser takes a few
seconds to connect again, ten or more after several failures. With the default, a cut of about half a minute does not end the
session, a longer one may: set a longer time where the network is poor. A phone that suspends the browser ends it in the same
way. A code nobody entered yet waits until its own expiry. To end the session at once, call `LyraRemoteAssistance.stop()`,
and wait for the promise it returns, before signing out. These requests renew a cookie with a sliding expiration, as do the
questions of the assistant's page: an application that signs idle users out does not while they are assisted, nor while they
assist.

**The code**: six digits from a cryptographic generator, distinct from every code waiting, compared in constant time
with every waiting code, usable once. Wrong codes are limited (5 per assistant and 50 for all assistants within
15 minutes, then every attempt is refused until the window moves on), as are generated codes (10 per user within
15 minutes, 1 000 waiting at once). In a multi-tenant application, set `TenantClaimType`: a code is then only accepted
from an assistant of the user's tenant.

**What is never sent**: the value of password fields, of `input` and `textarea` fields whose `autocomplete` names a
password, a one-time code or a card (`current-password`, `new-password`, `one-time-code`, and every card token of the
WHATWG autofill list: `cc-name`, `cc-given-name`, `cc-additional-name`, `cc-family-name`, `cc-number`, `cc-exp`,
`cc-exp-month`, `cc-exp-year`, `cc-csc`, `cc-type`; the tokens may be separated by any ASCII whitespace, as the browser
reads them), of hidden fields (antiforgery tokens), and every text and value inside an element marked
`data-lyra-sensitive` (mark there what the application considers private, the page's `<html>` included). Inside
such an element, the elements keep only presentation attributes (`class`, `style`, `id`, `role`,
`type` and the like): no `title`, `aria-label`, `alt`, `placeholder`, `data-*` value, address, nor checked or selected
state, their inline `style` loses every declaration holding `url(`, a quoted string or an escape (a token could ride in
it), and every field shows the mask, filled or not. Their `class` and `id` are kept as they are: they may tell a
validity state (`is-invalid`) or a card brand (`card-visa`), so do not put a secret in them. A choice whose `autocomplete` names one of those
secrets (a `select` such as `cc-exp-month` with its options, an `option`, a radio button or a checkbox such as
`cc-type`) is treated the same way: neither the selected option nor the checked state is sent, and the option texts
show the mask. A
field that was a password field, or hid its text with `-webkit-text-security`, stays masked once a "show password" button
shows it; only the browser's script can know that, from the moment it is loaded: load it on every page, and mark a field
shown before that or one the page replaces by another. Only the value is masked: the `placeholder`, the `title` and the
other attributes of a password field are sent as they are, so put no secret in them.
The page's address is sent without its query, fragment and
credentials (a reset token, an `#access_token`). The browser masks them before sending and the server masks them again,
so a modified script leaks nothing the server recognises. Scripts, frames, event handlers, script addresses and SVG
animations never reach the assistant. An attribute sent twice under names that differ only by case is written once,
the first kept, as a browser does.

**What the host must mark**: outside `data-lyra-sensitive`, texts, images and addresses are sent as the page shows
them. Mark with `data-lyra-sensitive` the pages or blocks whose content is itself a secret: a two-factor setup page
(its QR code is often a `data:` image, which is sent), a page of recovery codes, secrets shown in a `contenteditable`
element (its text is an ordinary text), and signed or tokenised links (only the page's own address loses its query;
the query strings of the links and images outside a sensitive element are kept).

**Journal**: `IRemoteAssistanceJournal` receives every step (`CodeIssued`, `CodeWithdrawn`, `CodeRejected`,
`AttemptRefused`, `SessionStarted`, `SessionEnded`) with the session, the user, the assistant, the time and the reason.
The default writes structured log events in the `LyraEuropa.Diagnostics.RemoteAssistance` category (refused attempts as
warnings); register your own implementation to keep an audit table.

Every `POST` carries the `X-Lyra-Remote-Assistance` header the scripts send, which no other site can send without the
host's consent (CORS). The state travels as server-sent events, the page in answers to the assistant's browser, over the
application's own cookie authentication. Settings, in the `LyraRemoteAssistance` section or `AddLyraRemoteAssistance(o => ...)`, all checked at
startup: `CodeLifetime`, `SessionLifetime`, `UserAbsenceTimeout`, `AttemptWindow`, `MaxFailedAttemptsPerViewer`,
`MaxFailedAttemptsTotal`, `MaxCodesPerUser`, `MaxPendingCodes`, `MaxSnapshotBytes`, `MaxSnapshotNodes`,
`MaxSnapshotsPerMinute`, `ViewerRoles`, `UserIdClaimType`, `TenantClaimType`. A page is read only from the user of a
running session, at most `MaxSnapshotsPerMinute` pages per session and minute (300 by default; beyond, `429` and the script
sends it again a little later): any other caller is refused before the body is read.

**The assistant's frame and the application's cookies**: the user's page is shown in a frame sandboxed without
`allow-same-origin`, so its document has an opaque origin, yet the images and style sheets it names are loaded from the
application itself. Those loads are cross-site requests for the browser: a session cookie marked `SameSite=None` goes
with them (the assistant's own cookie, not the user's), while `Lax` or `Strict` cookies do not. The content security
policy only lets the frame load addresses of the application itself, with `GET`, but those addresses come from the
user's browser, which a modified script controls. A host must therefore have no `GET` that changes state (a "delete" or
"log out" link), which is good practice anyway, and should keep its authentication cookie `SameSite=Lax` (the ASP.NET
Core default) or `Strict` rather than `None`.

Limits: the sessions live in the application's memory, so an application served by several instances routes a
session's requests to one of them (sticky sessions); a server restart ends them. The assistant sees the page's
structure, styles and images from the application itself, not a picture of the screen: canvas drawings, videos, the
content of frames and styles loaded from another site are not shown, and the user's scroll position is given as a
figure. An application authenticating its API calls with bearer tokens only (no cookie) cannot use the server-sent
events as they are.

## Dependencies

- Runtime, `LyraEuropa.Diagnostics`: the `Microsoft.AspNetCore.App` shared framework and `LyraEuropa.Diagnostics.Core`.
- Runtime, `LyraEuropa.Diagnostics.Core`: Microsoft packages only, all MIT: `Microsoft.AspNetCore.Components.Web`,
  `Microsoft.Extensions.Diagnostics`, `Microsoft.Extensions.Hosting.Abstractions`, `Microsoft.Extensions.Localization`
  and `Microsoft.Extensions.Options.ConfigurationExtensions`, in the version of the target framework (10.0.x for
  `net10.0`, 11.0.x for `net11.0`). No third-party package. One third-party script ships as a static web asset of
  Core: `modern-screenshot` 4.7.0 (MIT, licence in `docs/third-party-licenses/modern-screenshot.txt`), with the changes
  listed at the top of its file (it clones nothing of the page), the DOM rasterizer of the bug report screenshot,
  chosen because it captures the page without a permission prompt, in every browser and in WebView2, and is actively
  maintained; loaded on the first capture only.
- Runtime, `LyraEuropa.Diagnostics.Maui`: `LyraEuropa.Diagnostics.Core` and `Microsoft.Maui.Controls` (MIT), 11.0.x.
  Its Windows save dialog uses the Windows App SDK that MAUI brings, nothing more.
- Sample only (`samples/LyraEuropa.Diagnostics.Sample.Web`, not packed): nothing beyond the ASP.NET Core shared framework.
- Sample only (`samples/LyraEuropa.Diagnostics.Sample.Maui`, not packed): `Microsoft.AspNetCore.Components.WebView.Maui`
  and `Microsoft.Extensions.Logging.Debug` (MIT).
- Tests only: `xunit.v3` (Apache-2.0), `bunit` (MIT), `Microsoft.AspNetCore.TestHost` (MIT), `coverlet.MTP` (MIT),
  `Microsoft.Testing.Extensions.TrxReport` (MIT). The browser scripts are tested with Node.js 18 or later and an installed Chromium browser, no package.
- Development only: `dotnet-reportgenerator-globaltool` (Apache-2.0), a local tool pinned in `.config/dotnet-tools.json`
  that merges coverage reports for a local coverage run (continuous integration does not use it); restored on demand, no global install needed.

## Development

```powershell
dotnet build LyraEuropa.Diagnostics.slnx --configuration Release
dotnet test --project tests/LyraEuropa.Diagnostics.Tests/LyraEuropa.Diagnostics.Tests.csproj --configuration Release
./scripts/browser-tests.ps1
```

`scripts/browser-tests.ps1` runs the Node.js tests of the browser scripts (what the remote assistance page serializer masks,
its banner, stop and failures, the redaction, the bug report client, its screenshot). Three of them, one about three and a
half minutes long, drive a real browser without a window. The last one runs the sample application and watches a page
through a slow link over HTTP/2, in less than a minute;
`node tests/remote-assistance-link.mjs samples/LyraEuropa.Diagnostics.Sample.Web/bin/Release/net11.0 all` measures every
case of the table above, in about twenty minutes. Node.js 18 or later and Chrome, Edge or Chromium are required: the script
fails without them. The environment variable `BROWSER_PATH` names the browser when it is not in its usual place. Continuous
integration runs the same script.

The MAUI package, its tests and the sample build apart, on Windows with the `maui-windows` workload
(`dotnet workload install maui-windows`):

```powershell
dotnet build LyraEuropa.Diagnostics.Maui.slnx --configuration Release
dotnet test --project tests/LyraEuropa.Diagnostics.Maui.Tests/LyraEuropa.Diagnostics.Maui.Tests.csproj --configuration Release
```

Continuous integration fails under 95 % of lines or 85 % of branches covered (`scripts/coverage-gate.ps1`), then if a method scores
above 30 on CRAP (`scripts/crap-gate.ps1`, justified exceptions in `.config/crap-exceptions.json`, none so far).
The repository opens no automatic update request.

Git flow: `main` for released versions, `develop` for integration. Contributors branch `feature/*` from `develop` and
open a pull request to `develop`; the maintainer commits to `develop` directly. A published GitHub release
(tag `1.2.0` or `v1.2.0`, equal to the version of the three packages, on a commit of `main`) triggers the NuGet
publication of the packages validated by continuous integration. Create it on `main`
(`gh release create <version> --target main`): the publication refuses a release whose tag is not on `main` and
publishes nothing, the release and its tag then have to be deleted and created again on `main`.

## Licence

EUPL-1.2, see [LICENSE](https://licenses.nuget.org/EUPL-1.2).
