// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Localization;
using LyraEuropa.Diagnostics.Logs;

namespace LyraEuropa.Diagnostics.Components;

/// <summary>
/// The journal of the host's Serilog files, a complete unstyled HTML document: the journal and excluded tabs, the
/// filters, one page of entries newest first and their details. Rendered by the endpoint <c>MapLyraLogs</c> maps,
/// which reads the files and hands the page its model.
/// </summary>
public partial class LogsPage
{
    [Inject] private LogsPageState State { get; set; } = default!;
    [Inject] private IStringLocalizer<LogsStrings> L { get; set; } = default!;

    private LogsJournalModel Model => State.Journal!;

    private LogsLinks Links => Model.Links;

    private LogQuery Filters => Model.Query.Filters();

    private string Tab(string key, int count) => Format(key, LogsFormat.Count(count));

    private string Format(string key, params object[] values) => string.Format(CultureInfo.CurrentCulture, L[key], values);

    /// <summary>The level as the reader says it; the enum name stays the value of the form and the links.</summary>
    private string Severity(LogSeverity level) => L["Severity" + level].Value;

    /// <summary>The detail's id: unique over every page, so a link to it stays valid while the page changes.</summary>
    private string Anchor(int index) =>
        (Model.Query.Excluded ? "excluded-" : "entry-") + (Model.Offset + index + 1).ToString(CultureInfo.InvariantCulture);

    private string IssueText(LogFileIssue issue) => LogsFormat.IssueText(issue, L);
}
