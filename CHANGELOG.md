# Changelog

Notable changes to this project are documented here, following the Keep a Changelog format.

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
