# Changelog

Notable changes to this project are documented here, following the Keep a Changelog format.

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
