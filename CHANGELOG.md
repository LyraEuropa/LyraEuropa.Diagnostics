# Changelog

Notable changes to this project are documented here, following the Keep a Changelog format.

## [1.2.0]

In short: two security fixes in the screenshot of a bug report; remote assistance ends when the user leaves, stops at one press
whatever happens to the network, and works over a slow link; the JSON API accepts a bearer token without cookies, and an
application can read it inside its own process. Before you update, read "Changed" and "Upgrading".

### Security

- Bug reports: taking the screenshot could run a script contained in the page's content, in the name of the user who
  reports the bug, in an application that shows content written by someone else without a Content-Security-Policy that
  forbids inline scripts. The screenshot is no longer drawn from a clone of the page: its elements are built anew, from a
  list of allowed ones and without event handlers, in a document where nothing runs or loads. What differs from the page is listed in
  [docs/bug-reports.md](docs/bug-reports.md#screenshot).
- Bug reports: the screenshot no longer requests an image, a font or a style sheet that the Content-Security-Policy of the
  page, or of the iframe that shows it, blocks. Each address is judged alone, by the page's own loader, before it is
  requested for the picture: that the page shows another image in the same element, or another file of the same font
  family, does not count. The one limit, a server that redirects only the second request, is in
  [docs/bug-reports.md](docs/bug-reports.md#screenshot).

### Added

- `RemoteAssistanceOptions.UserAbsenceTimeout` (`LyraRemoteAssistance:UserAbsenceTimeout`), 60 seconds by default, and the
  journal reason `RemoteAssistanceJournalEntry.ReasonUserLeft` (`user-left`). New address:
  `POST {pattern}/sessions/{id}/present`, the user's browser answering that it is still there; `POST {pattern}/codes` also
  answers `userAbsenceSeconds`. `GET {pattern}/sessions/{id}/viewer-page` brings the user's page to the assistant's, in parts it asks
  for one at a time. `GET {pattern}/sessions/{id}/viewer-events?check` tells whether the session runs and the assistant may still
  watch (`204`), without opening a stream.
- `LyraInProcessApi.CreateClient(services)` (Core package, namespace `LyraEuropa.Diagnostics.Api`): an `HttpClient` answered
  by the services of the process, with the addresses and the shapes of the JSON API. A Blazor Server or .NET MAUI application
  gives it in one line to the UI library that shows them, without a route and without copying an adapter. It checks no
  right: the page that uses it does
  ([docs/json-api.md](docs/json-api.md#inside-the-process)).
- JSON API of the logs: a write (rule, purge) needs no antiforgery token when the bearer token of the `Authorization` header,
  and it alone, authenticated the caller, so a front end on another address works without cookies. The authentication itself
  is checked, never the presence of the header: a caller known by a cookie still needs the token, also beside a valid
  bearer token
  ([docs/json-api.md](docs/json-api.md#writes-with-a-bearer-token)).
- `LogSearch.Filters`: the column filters of a grid (`LogColumnFilter`, `LogFilterField`, `LogFilterOperator`), so a screen
  in the server's own process filters like the JSON API does. `LogSortField.Message` and `LogSortField.CorrelationId`.
- `LogsOptions.SiteName` (`LyraLogs:SiteName`): what the name of an exported file starts with. The application's assembly
  name when it is empty.

### Changed

- The CSV export of the logs is named after the site, its content and the local date and time
  (`shop-logs-2026-01-31-1405.csv`) instead of `logs.csv`, and its dates are written on the same clock, with their offset,
  instead of UTC. **Its first column is called `Date`** instead of `Timestamp`: a script that reads it by name follows.
- The logs and performance pages write `UTC` beside each time of their tables; the column of the slowest calls is called
  "Date" instead of "Date (UTC)".
- `LyraLogsView` and `LyraBugReportDialog` now need an `ILogger` of their own type from the application's services. Every .NET
  host registers one; a component test that builds its own services must call `AddLogging()`.
- Build and test tools: bUnit 2.16.3 and ReportGenerator 5.6.5. The dependencies of the packages do not change.

### Upgrading

- Remote assistance: a host that uses the package's own scripts has nothing to change, but:
  - one that only lets listed addresses through (a reverse proxy, a firewall, its own middleware) adds
    `POST {pattern}/sessions/{id}/present`, `POST {pattern}/sessions/{id}/withheld` and `GET {pattern}/sessions/{id}/viewer-page`.
    Without the first, a session whose user does nothing ends after a minute; without the last, the assistant sees nothing;
  - one that wrote its own client for the user answers each `ping` event of `user-events` with `POST .../present`, signed in as the
    user and with the `X-Lyra-Remote-Assistance` header. A session without any request of its user for 60 seconds
    (`UserAbsenceTimeout`) ends;
  - one that wrote its own page for the assistant no longer gets the user's page from `viewer-events`, which has no `page` event any
    more: it asks for it with `viewer-page` (README, "A page of your own for the assistant"). Until it does, it shows nothing and
    `pageRefused` is `true`. It also opens `viewer-events` again when it ends, every 60 seconds after a `renew` event; a browser's
    `EventSource` does it by itself. A `401`, a `403` or a redirect means that the assistant lost their rights: remove the page;
  - an assistant's page that was open before the update shows no page either and says that it is out of date: load it again;
  - these requests renew a cookie with a sliding expiration: an idle user is not signed out while they are assisted, nor an
    assistant while they assist.
- Nothing to change for an application that signs in with a cookie. One that calls the JSON API with a bearer token may stop
  sending cookies: remove `AllowCredentials()` from its CORS policy and `credentials: "include"` from its calls when nothing
  else needs them.
- `LyraLogsApiOptions` is now in the assembly of the Core package, under the same namespace; a host built against 1.1.0 still
  finds it.
- An application that copied an adapter for its screens (`DiagnosticsJournalSource`, `InProcessJournalSource`) may delete it
  when the UI library that shows the logs reads this JSON itself: see the documentation of that library.

### Fixed

- Remote assistance: an assistant who signs out, loses the role, is disabled or changes organisation no longer sees the page
  until the session expires: their rights are checked again at every part of a page and every 5 seconds, about every minute in a tab
  in the background. The page goes within that time, plus the one or two seconds of a part over a slow link; without any answer, it
  is put away after 15 seconds. This is as fresh as the host's own validation of its cookie.
- Remote assistance: this holds over HTTP/2 and behind a reverse proxy too, where the pages the server had already written used to go
  before everything else. The server only sends a part of a page once the assistant's browser received the one before. Over
  HTTPS at 5 KB per second, a sign-out, a lost role and a stop take less than two seconds to reach the assistant.
- Remote assistance: a stop the server did not confirm holds in the next page too when the page filled its session storage or
  the browser refuses it, in a page the browser gives back as it was left, and in a frame of the page or the page around a
  frame, which share the session. A stop pressed while a code is being asked for withdraws that code. The script no longer
  fails to load when the browser refuses the session storage.
- Remote assistance: when the user closes the tab or signs out, the session ends about a minute later, and the assistant no
  longer sees the last page until the session expires. A page load or a short network cut does not end it.
- Remote assistance: one press stops the session, with the mouse, a finger or the keyboard, also in a page that takes the
  banner away again as soon as it is back: the stop is done when the button is pressed, no longer when it is released, and
  the button keeps the keyboard focus when the banner comes back. A page that filled its session storage no longer prevents the
  stop.
- Remote assistance: a stop the server does not confirm no longer keeps the session alive, and a page opened after a sign-out
  says that the session is over instead of trying to connect for ever.
- Remote assistance: a style sheet of the page can no longer fade, mask or cut off the banner.
- Remote assistance: an assistant's page that lost its connection puts the last page away until it hears from the server again,
  also when the link dies without a word (after 15 seconds at most), and tries again by itself; the address and the title of the
  last page go with the session. A page that was on its way when the user stops is never shown.
- Bug reports: "Report a bug" did nothing, and nothing was logged, when its script did not load. A warning is logged, the
  script is asked for again, and a dialog says that the bug cannot be reported from this page. A call that was cancelled, as when
  the user leaves the page while the script loads, is logged only once they asked for the dialog.
- Performance: a connection kept open is no longer counted as a request that took as long as its page stayed open. A
  WebSocket (status `101`, or `CONNECT` over HTTP/2) is left out for every host; with `AddLyraPerformance()` so are a `GET`
  that succeeds as server-sent events and the waits of a SignalR hub by long polling. Nothing is left out for its duration:
  slow requests, streamed answers to a `POST` and failures stay measured. An ASP.NET Core host that registered
  `AddLyraPerformanceCollector()` and streams events takes `AddLyraPerformance()` instead.
- Remote assistance: a page that could not be sent (too large, a server error, a lost network, a user signed out) is said
  in the user's banner and sent again, instead of leaving the assistant with an old page and no word of it; the
  assistant's page says it too when the server refused the page, and the server logs it.
- Remote assistance: "The assistance is over" is shown once the server confirmed it, for the user and the assistant. Until
  then nothing more is sent and the stop is asked again, after a page load too. A lost connection is no longer shown as
  the end, a code that could not be checked no longer as a wrong one, and a new code refused by the server leaves the
  running session and its banner in place.
- Remote assistance: the banner comes back at once when the page drops it, while the code waits as well, shows as soon as
  a page loads, and its button is no longer replaced at every page sent.
- Remote assistance: the page is sent only while the banner's button is on top and can be pressed, checked just before each
  page. The banner is brought back over modal dialogs (in open shadow roots too), popovers, an element in full screen, a
  cover and a style sheet that hides it, and must still be there two frames later: a page whose script removes or disables
  it at once, or a style that shrinks its button to nothing, is not sent. While that fails, no page is sent, the banner, the
  console and the assistant's page say so, and the sending resumes by itself. New address:
  `POST {pattern}/sessions/{id}/withheld`.
- Remote assistance: a stop, a code or a session state that gets no answer within ten seconds is told and handled as any
  other failure, for the user and the assistant, instead of waiting without a word. A page that takes longer over a slow link
  still arrives: the assistant's browser receives it part by part, each one asked for once, and the user's gives it more time at each
  try, up to four minutes, until a page arrives within thirty seconds again.
- Remote assistance: a page on its way when the banner is covered is given up, as the banner says. A user's browser that goes
  away while it sends the page, or sends it too slowly, is no longer logged as a warning and an error; a page sent too slowly
  is answered `408`.
- Remote assistance: the assistant's page works in an application served under a base path.
- Remote assistance: an element or attribute name ending with a line feed no longer passes the server's filter, a password
  shown by a "show password" button stays masked, and `data-lyra-sensitive` on `<html>` masks the whole page.
- Bug reports: an SVG file whose icons use one another, millions of shapes in all, no longer freezes the page when the
  screenshot is taken: past 50,000 elements, icons are left out.
- Bug reports: an SVG icon whose id is not a plain name (`#set:1`) no longer makes the whole screenshot fail, and a very
  long address in a style no longer freezes the page.
- Bug reports: a video is on the screenshot as the page shows it, with a live stream too, and is no longer loaded again;
  the capture no longer starts the application's custom elements a second time.
- Bug reports: the screenshot no longer fails in an application whose Content-Security-Policy forbids inline styles.

## [1.1.0]

### Added

- A JSON API for the logs, mapped by `MapLyraLogsApi(policy)`: files, entries with a stable key, filters, column
  filters, sorting and paging over the journal and the excluded lines, exclusion rules with a preview, purge with a
  preview and a confirmation, download, the capabilities of the source and a change signal
  ([docs/json-api.md](docs/json-api.md)). `LyraLogsApiOptions`, or the `LyraLogs:Api` configuration section, turns
  the rules, the purge or the download off and bounds the page size and the period. Its purge defaults to the
  configured retention, not to the 30 days the logs page proposes. A route refuses a query parameter it does not know,
  a query parameter given more than once, a body member it does not know or that is given twice, and a charset other
  than UTF-8. Its capabilities name the log folder and the file pattern, never the path to the folder.
- A JSON API for performance, mapped by `MapLyraPerformanceApi(policy)`: what the performance page shows, the window
  and a change signal.
- `LogEntry.Offset`, the byte of its file where an entry starts, and `LogPurge.Preview`, what a purge would delete.
- `ILogRuleEditor`, implemented by the default rule store: create a rule, disabled if asked, and get it back with its
  id; edit a rule in place. A rule may match its category as "contains" (`LogRule.CategoryMatch`,
  `LogCategoryMatch.Contains`). Exact matching stays the default, and the rules already saved keep it. A host's own
  `ILogRuleStore` keeps working unchanged. A rules file holding a `categoryMatch` this version does not know is
  reported as unreadable and left as it is.

### Changed

- LyraEuropa.Diagnostics.Maui depends on Microsoft.Maui.Controls 11.0.20 (the MAUI sample also on
  Microsoft.AspNetCore.Components.WebView.Maui 11.0.20 and Microsoft.Extensions.Logging.Debug 11.0.1). The build and
  test tooling moves to xunit.v3 4.0.4 and ReportGenerator 5.6.4.

### Fixed

- The bug report dialog: closing it while the report is being sent cancels the send, and "Report a bug" opens it again
  instead of doing nothing until the page is reloaded.
- The bug report's screenshot also masks `current-password` and `new-password` fields, `cc-*` tokens anywhere in an
  `autocomplete` list, the checked state of such a choice, and the fields of same-origin iframes.
- The bug report's screenshot no longer shows a marked (`data-lyra-sensitive`) image, canvas, video, iframe or SVG
  drawing, nor the background, placeholder and `::before` or `::after` text of a marked element. It also blanks a
  password shown by a "show password" button, whether that button changes the field's type or its style, and a field
  hidden with `-webkit-text-security`.
- The voice transcript can be edited or cleared, a dictated sentence removed from the description is no longer sent in
  it unless the user has edited the transcript, and dictation stops at 10,000 characters.
- The last dictated words are in the report that is sent, and the words of a cancelled report no longer reach the next
  one. A report with a transcript and no description is stored with the transcript as its description.
- The bug report dialog says so when the server had already stored an earlier version of a report corrected and sent
  again. Closing it while the connection to the server is lost cancels the send, and it opens again once the connection
  is back. The report's browser state says whether Blazor's own reconnection display is shown, not only the host's.
- A script call of the bug report dialog that times out shows a failure and keeps the text, instead of ending the
  Blazor circuit.
- Saving a rule no longer fails on Windows while the rules are being read, by a journal screen that polls for example
  (also in 1.0.0). A change of the default store waits its turn behind the changes made before it, holding no thread, as
  long as they are saved and at most ten seconds, then at most one second for another process holding the file. When a
  change cannot be written, those waiting behind it fail with it. Each failure is reported, logged as a warning, and
  keeps the old file.
- One of the first requests of the process could answer 500 when two came at the same moment, on the remote assistance
  endpoints (also in 1.0.0).
- A JSON log line holding half of a surrogate pair (an emoji cut in two) or bytes that are not UTF-8 no longer makes the
  whole journal fail: it is counted among the unreadable lines (also in 1.0.0).
- Downloading a log file held by another process answers 503 instead of 500, a log folder deleted while it is listed reads
  as an absent one, and a host instrument measurement too large to count in milliseconds is ignored (also in 1.0.0).

### Downgrading

1.0.x does not know `categoryMatch`: it reads a "contains" rule as "exact", and its next change to the rules writes the
file without it. Keep a copy of the rules file before going back.

## [1.0.0]

Formerly OmniEurope.Diagnostics. The packages are renamed LyraEuropa.Diagnostics.Core, LyraEuropa.Diagnostics and
LyraEuropa.Diagnostics.Maui, and their version restarts at 1.0.0.

### Renamed

For a host that used OmniEurope.Diagnostics, every public name changes with its prefix, and nothing else:

- Namespaces, assemblies and package ids: `OmniEurope.Diagnostics*` becomes `LyraEuropa.Diagnostics*`.
- Types, components and extension methods: `Omni*` becomes `Lyra*` (`OmniBugReportDialog` is `LyraBugReportDialog`,
  `AddOmniBugReports` is `AddLyraBugReports`, `AddOmniFileLogging` is `AddLyraFileLogging`, `OmniLogsView` is
  `LyraLogsView`).
- Configuration sections: `OmniLogs`, `OmniPerformance`, `OmniBugReports`, `OmniRemoteAssistance` and the logging
  provider alias `OmniFile` become `LyraLogs`, `LyraPerformance`, `LyraBugReports`, `LyraRemoteAssistance` and
  `LyraFile`; the policy `OmniRemoteAssistanceViewer` is `LyraRemoteAssistanceViewer`.
- Browser side: the script `omni-bug-report.js` is `lyra-bug-report.js`, the attribute `data-omni-sensitive` is
  `data-lyra-sensitive`, `data-omni-remote-assistance-start` is `data-lyra-remote-assistance-start`, the request
  headers `X-Omni-Bug-Report` and `X-Omni-Remote-Assistance` are `X-Lyra-Bug-Report` and `X-Lyra-Remote-Assistance`,
  and the `omni-*` CSS classes and element ids are `lyra-*`.
- The default rules file of the logs folder is `lyra-log-rules.json` instead of `omni-log-rules.json`: rename the
  existing file, or set `LogsOptions.RulesFile`, to keep the rules already written.

### Added

- `LyraEuropa.Diagnostics.Core`, without the ASP.NET Core shared framework, usable in a Blazor Hybrid application: the
  performance recorder and its summaries, the file logger, the log reading services and their texts, the `Lyra*`
  Razor components.
- `LyraEuropa.Diagnostics`: the performance and logs pages, their endpoints and antiforgery, bug reports and remote
  assistance, behind `MapLyraPerformance`, `MapLyraLogs`, `MapLyraBugReports` and `MapLyraRemoteAssistance`.
- `LyraEuropa.Diagnostics.Maui` (Windows): the MAUI integration of the logs and performance views.
- Performance: request timing with a bounded ring, the slowest requests, routes and percentiles (nearest rank),
  operations timed by the host (`RecordOperation`, `StartOperation`), the host's own histograms
  (`PerformanceOptions.Instruments`), a change signal, a memory limit, and the page and the embeddable view.
- Logs: a JSON (CLEF) file logger with size rotation and retention (`AddLyraFileLogging`), a public reader
  (`ILogJournal`) with search, sorting (`LogSearch.SortBy`, `Descending`) and export, replaceable exclusion rules
  (`ILogRuleStore`), a change signal (`ILogChanges`), and the logs and rules pages. No Serilog dependency.
- Bug reports: `LyraBugReportMenuItem` and `LyraBugReportDialog` capture the current page (sensitive fields masked),
  take a written or dictated description and send the report with the browser's state; `AddLyraBugReports` and
  `MapLyraBugReports` receive it, add the server's state, redact secrets on both sides with shared rules (checked by
  `node tests/redaction-cases.mjs`), store it (`IBugReportStore`) and show it on admin-only pages; an optional central
  collector (`BugReportForwarder`) follows the contract in `docs/bug-reports.md`.
- Remote assistance (`AddLyraRemoteAssistance`, `MapLyraRemoteAssistance`): a user generates a six-digit one-time
  code, an assistant enters it and sees the user's page live and read-only in a sandboxed frame, with sensitive
  values masked in the browser and again on the server, and every step journaled (`IRemoteAssistanceJournal`).
- `samples/LyraEuropa.Diagnostics.Sample.Web` and `samples/LyraEuropa.Diagnostics.Sample.Maui`.
