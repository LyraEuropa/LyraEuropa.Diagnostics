<!-- SPDX-License-Identifier: EUPL-1.2 -->
# Interface components of this package

The packages depend on no component library: their views are their own, semantic HTML without a stylesheet, so a host
of any design can place them and style them. The `Lyra` prefix of some names is the package's own.

## Components

| Component | Role | Own markup |
|---|---|---|
| `LyraBugReportMenuItem` | The "Report a bug" entry of the host's user menu | One plain button with a stable class |
| `LyraBugReportDialog` | The bug report dialog, placed once in the host's layout | A native modal `<dialog>` with stable class names |
| `LyraLogsView` | The journal as a fragment: tabs, filters, follow mode, export, rules, purge | Semantic HTML, no class or style |
| `LyraPerformanceView` | The request figures as a fragment | Semantic HTML, no class or style |
| `LogsPage` | The journal as a complete document | Plain links and a GET form |
| `LogRulesPage` | The exclusion rules and the purge | Forms posted with the antiforgery token |
| `PerformancePage` | The request figures as a complete document | `LyraPerformanceView` rendered statically |
| `BugReportsPage` | The administrators' list of bug reports | A complete document, no stylesheet or script |
| `BugReportDetailPage` | One bug report for the administrators | A complete document |

A new component that is not a routed page adds its line here.
