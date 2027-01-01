// SPDX-License-Identifier: EUPL-1.2
using LyraEuropa.Diagnostics.Logs;

namespace LyraEuropa.Diagnostics.Api;

// The shapes of the logs API, written in camelCase. Levels travel as their names.

/// <summary><c>GET {pattern}/capabilities</c>: what the source offers.</summary>
internal sealed record LogsApiCapabilities(
    bool Rules, bool Purge, bool Download, bool Changes, string Source, IReadOnlyList<string> Tabs,
    IReadOnlyList<string> Levels, IReadOnlyList<string> SortFields, IReadOnlyList<LogsApiColumnCapability> Filters,
    int PageSize, int MaxPageSize, int MaxTextLength, int MaxRuleLength, int MaxFilters, int MaxPeriodDays,
    int? RetentionDays, int FollowSeconds, bool RuleEditing, IReadOnlyList<string> CategoryMatches);

/// <summary>A filterable column and its operators.</summary>
internal sealed record LogsApiColumnCapability(string Field, IReadOnlyList<string> Operators);

/// <summary>A listed log file.</summary>
internal sealed record LogsApiFile(string Name, long SizeBytes, DateTimeOffset LastModified);

/// <summary>A property of an event.</summary>
internal sealed record LogsApiProperty(string Name, string Value);

/// <summary>The rule that excludes an entry.</summary>
internal sealed record LogsApiExclusion(int Id, string Pattern, string? Category, string CategoryMatch);

/// <summary>One event. <see cref="File"/> and <see cref="Sequence"/> together are its key.</summary>
internal sealed record LogsApiEntry(
    DateTimeOffset Timestamp, string Level, string Message, string? Template, string? Category, string? Exception,
    string? CorrelationId, string? Request, IReadOnlyList<LogsApiProperty> Properties, string File, int? Line,
    long Sequence, LogsApiExclusion? ExcludedBy)
{
    public static LogsApiEntry Of(LogRow row)
    {
        var entry = row.Entry;
        return new LogsApiEntry(
            entry.Timestamp, entry.Level.ToString(), entry.Message, entry.Template, entry.Category, entry.Exception,
            entry.CorrelationId, entry.Request,
            entry.Properties.Select(property => new LogsApiProperty(property.Key, property.Value)).ToList(),
            entry.File, entry.Line, entry.Offset,
            row.Rule is { } rule
                ? new LogsApiExclusion(rule.Id, rule.Pattern, rule.Category, LogsApiRule.NameOf(rule.CategoryMatch))
                : null);
    }
}

/// <summary>A file that had unreadable lines or could not be read.</summary>
internal sealed record LogsApiIssue(string File, bool Failed, int UnreadableCount, IReadOnlyList<int> Lines);

/// <summary><c>GET {pattern}/entries</c>: one page of a tab.</summary>
internal sealed record LogsApiPage(
    string Tab, IReadOnlyList<LogsApiEntry> Entries, int JournalCount, int ExcludedCount, int TotalCount, int Page,
    int PageSize, int PageCount, IReadOnlyList<string> Files, int RuleCount, bool Truncated, string? RulesError,
    IReadOnlyList<LogsApiIssue> Issues, DateTimeOffset From, DateTimeOffset? To, int FollowSeconds, string Version,
    DateTimeOffset ReadAt);

/// <summary><c>GET {pattern}/version</c>: a value that changes when the logs or the rules do.</summary>
internal sealed record LogsApiRevision(string Version);

/// <summary>A rule and the entries it excludes from the files read: 0 while disabled.</summary>
internal sealed record LogsApiRule(int Id, string Pattern, string? Category, string CategoryMatch, bool Enabled, int MatchCount)
{
    /// <summary>The name a category matching travels as: <c>exact</c> or <c>contains</c>.</summary>
    public static string NameOf(LogCategoryMatch match) => System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(match.ToString());
}

/// <summary>A rule as just saved, answered by <c>POST {pattern}/rules</c> and <c>PUT {pattern}/rules/{id}</c>.</summary>
internal sealed record LogsApiSavedRule(int Id, string Pattern, string? Category, string CategoryMatch, bool Enabled)
{
    public static LogsApiSavedRule Of(LogRule rule) =>
        new(rule.Id, rule.Pattern, rule.Category, LogsApiRule.NameOf(rule.CategoryMatch), rule.Enabled);
}

/// <summary><c>GET {pattern}/rules</c>.</summary>
internal sealed record LogsApiRuleList(IReadOnlyList<LogsApiRule> Rules, string? Error, bool Truncated, int? PreviewCount);

/// <summary>The body of <c>POST {pattern}/rules</c> and of <c>PUT {pattern}/rules/{id}</c>.</summary>
internal sealed record LogsApiRuleBody(string? Pattern, string? Category, bool? Enabled, string? CategoryMatch);

/// <summary>The body of <c>PUT {pattern}/rules/{id}/enabled</c>.</summary>
internal sealed record LogsApiRuleSwitch(bool? Enabled);

/// <summary><c>GET {pattern}/antiforgery</c>: the token every <c>POST</c>, <c>PUT</c> and <c>DELETE</c> sends.</summary>
internal sealed record LogsApiToken(string? HeaderName, string? Token);

/// <summary><c>GET {pattern}/purge</c>: what a purge would delete.</summary>
internal sealed record LogsApiPurgePreview(int Days, int FileCount, long Bytes);

/// <summary>The body of <c>POST {pattern}/purge</c>.</summary>
internal sealed record LogsApiPurgeRequest(int? Days, bool? Confirmed);

/// <summary>What a purge did.</summary>
internal sealed record LogsApiPurged(int Days, int Deleted, int Failed);
