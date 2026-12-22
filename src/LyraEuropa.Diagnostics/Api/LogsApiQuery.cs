// SPDX-License-Identifier: EUPL-1.2
using LyraEuropa.Diagnostics.Logs;

namespace LyraEuropa.Diagnostics.Api;

/// <summary>The tabs of the logs.</summary>
internal enum LogsApiTab
{
    Journal,
    Excluded,
}

/// <summary>The columns the entries can be ordered by.</summary>
internal enum LogsApiSort
{
    Timestamp,
    Level,
    Category,
    Message,
    CorrelationId,
}

/// <summary>
/// The query of <c>GET {pattern}/entries</c>: what <see cref="ILogJournal"/> searches (file, minimum level, period,
/// text, order) and what the API narrows further on its result (exact level, category, correlation id and column
/// filters), before counting both tabs and cutting one page.
/// </summary>
internal sealed class LogsApiQuery
{
    /// <summary>The longest text, category or correlation id searched.</summary>
    public const int MaxTextLength = 200;

    private const int MaxFileNameLength = 260;

    /// <summary>The query parameters of <c>GET {pattern}/entries</c>, the column filters last.</summary>
    public static readonly string[] ParameterNames =
    [
        "tab", "file", "level", "minLevel", "from", "to", "text", "category", "correlationId", "sortBy", "descending",
        "page", "pageSize", LogsApiColumnFilters.Prefix,
    ];

    private LogsApiTab _tab;
    private LogSeverity? _level;
    private string? _category;
    private string? _correlationId;
    private LogsApiSort _sort;
    private bool _descending;
    private IReadOnlyList<Func<LogEntry, bool>> _columns = [];

    /// <summary>The page asked for, from 1.</summary>
    public int Page { get; private init; }

    /// <summary>The entries of a page.</summary>
    public int PageSize { get; private init; }

    /// <summary>What the journal is asked: both tabs, so both can be counted after the API's own filters.</summary>
    public LogSearch Search { get; private set; } = new();

    /// <summary>The tab asked for, as the answer names it.</summary>
    public string Tab => _tab == LogsApiTab.Excluded ? "excluded" : "journal";

    /// <summary>Reads the query; <see cref="ApiParameters.Error"/> says why it is refused.</summary>
    public static LogsApiQuery Read(ApiParameters parameters, LyraLogsApiOptions api, int pageSize, DateTimeOffset now)
    {
        var sort = parameters.Named<LogsApiSort>("sortBy") ?? LogsApiSort.Timestamp;
        var query = new LogsApiQuery
        {
            _tab = parameters.Named<LogsApiTab>("tab") ?? LogsApiTab.Journal,
            _level = parameters.Named<LogSeverity>("level"),
            _category = parameters.Text("category", MaxTextLength),
            _correlationId = parameters.Text("correlationId", MaxTextLength),
            _sort = sort,
            _descending = parameters.Flag("descending") ?? true,
            _columns = LogsApiColumnFilters.Read(parameters),
            Page = parameters.Number("page", 1, int.MaxValue) ?? 1,
            PageSize = parameters.Number("pageSize", 1, api.MaxPageSize) ?? Math.Min(pageSize, api.MaxPageSize),
        };
        query.Search = query.ReadSearch(parameters, api.MaxPeriodDays, now);
        return query;
    }

    private LogSearch ReadSearch(ApiParameters parameters, int maxPeriodDays, DateTimeOffset now)
    {
        var (from, to) = Period(parameters, maxPeriodDays, now);
        var journalOrder = _sort is LogsApiSort.Message or LogsApiSort.CorrelationId;
        return new LogSearch
        {
            File = parameters.Text("file", MaxFileNameLength),
            MinLevel = parameters.Named<LogSeverity>("minLevel") ?? _level,
            From = from,
            To = to,
            Text = parameters.Text("text", MaxTextLength),
            AllTabs = true,
            // The orders the journal knows are its own; the two others are applied to its newest-first result.
            SortBy = journalOrder ? LogSortField.Timestamp : (LogSortField)(int)_sort,
            Descending = journalOrder || _descending,
        };
    }

    /// <summary>The period searched, never longer than <paramref name="maxDays"/>: without a start, it starts that
    /// long before its end.</summary>
    private static (DateTimeOffset From, DateTimeOffset? To) Period(ApiParameters parameters, int maxDays, DateTimeOffset now)
    {
        var from = parameters.Instant("from");
        var to = parameters.Instant("to");
        var end = to ?? now;
        var longest = TimeSpan.FromDays(maxDays);
        var earliest = end - DateTimeOffset.MinValue > longest ? end - longest : DateTimeOffset.MinValue;
        if (from > to)
            parameters.Refuse("'from' is after 'to'.");
        else if (from < earliest)
            parameters.Refuse($"The period is at most {maxDays} days.");
        return (from ?? earliest, to);
    }

    /// <summary>The page of <paramref name="found"/>: the API's filters, both counts, then the tab, the order and the
    /// page.</summary>
    public LogsApiPage Answer(LogSearchResult found, IReadOnlyList<LogFileInfo> files, int followSeconds, string version, DateTimeOffset readAt)
    {
        var rows = found.Entries.Where(row => Accepts(row.Entry)).ToList();
        var excludedCount = rows.Count(row => row.Rule is not null);
        var selected = Order(rows.Where(row => (row.Rule is not null) == (_tab == LogsApiTab.Excluded))).ToList();
        var skip = (int)Math.Min((long)(Page - 1) * PageSize, selected.Count);
        return new LogsApiPage(
            Tab,
            selected.Skip(skip).Take(PageSize).Select(LogsApiEntry.Of).ToList(),
            rows.Count - excludedCount,
            excludedCount,
            selected.Count,
            Page,
            PageSize,
            Math.Max(1, (int)((selected.Count + (long)PageSize - 1) / PageSize)),
            files.Select(file => file.Name).ToList(),
            found.Rules.Count,
            found.Truncated,
            found.RulesError,
            found.Issues.Select(issue => new LogsApiIssue(issue.File, issue.Failed, issue.UnreadableCount, issue.Lines)).ToList(),
            Search.From!.Value,
            Search.To,
            followSeconds,
            version,
            readAt);
    }

    private bool Accepts(LogEntry entry) =>
        (_level is not { } level || entry.Level == level)
        && (_category is null || entry.Category?.Contains(_category, StringComparison.OrdinalIgnoreCase) == true)
        && (_correlationId is null || string.Equals(entry.CorrelationId, _correlationId, StringComparison.OrdinalIgnoreCase))
        && _columns.All(column => column(entry));

    // A stable sort: entries with the same text stay in the journal's order, newest first.
    private IEnumerable<LogRow> Order(IEnumerable<LogRow> rows) => _sort switch
    {
        LogsApiSort.Message => ByText(rows, row => row.Entry.Message),
        LogsApiSort.CorrelationId => ByText(rows, row => row.Entry.CorrelationId ?? ""),
        _ => rows,
    };

    private IEnumerable<LogRow> ByText(IEnumerable<LogRow> rows, Func<LogRow, string> key) =>
        _descending
            ? rows.OrderByDescending(key, StringComparer.OrdinalIgnoreCase)
            : rows.OrderBy(key, StringComparer.OrdinalIgnoreCase);
}
