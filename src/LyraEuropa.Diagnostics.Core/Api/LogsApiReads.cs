// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using LyraEuropa.Diagnostics.Logs;

namespace LyraEuropa.Diagnostics.Api;

/// <summary>The <c>GET</c> requests of the logs API, over <see cref="ILogJournal"/> and <see cref="ILogRuleStore"/>.</summary>
/// <param name="api">What the host offers and its limits.</param>
/// <param name="retentionDays">The configured retention, or null when the host has none.</param>
internal sealed class LogsApiReads(LyraLogsApiOptions api, int? retentionDays)
{
    public Task<ApiAnswer> Capabilities(ApiRequest request)
    {
        var options = Options(request);
        var directory = request.Services.GetRequiredService<LogDirectory>();
        var editing = api.Rules && request.Services.GetRequiredService<ILogRuleStore>() is ILogRuleEditor;
        return Task.FromResult(ApiAnswer.Ok(new LogsApiCapabilities(
            api.Rules, api.Purge, api.Download, Changes: true, directory.PublicSource,
            ["journal", "excluded"],
            Enum.GetNames<LogSeverity>(),
            Enum.GetNames<LogSortField>().Select(System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName).ToList(),
            LogsApiColumnFilters.Capabilities,
            Math.Min(options.PageSize, api.MaxPageSize), api.MaxPageSize, LogsApiQuery.MaxTextLength, LogRule.MaxLength,
            LogsApiColumnFilters.MaxFilters, api.MaxPeriodDays, retentionDays, options.FollowRefreshSeconds, editing,
            (editing ? Enum.GetValues<LogCategoryMatch>() : [LogCategoryMatch.Exact]).Select(LogsApiRule.NameOf).ToList())));
    }

    /// <summary>The answer to a caller whose writes need no token. ASP.NET Core answers its own, with the cookie it goes with.</summary>
    public Task<ApiAnswer> NoToken(ApiRequest request) => Task.FromResult(ApiAnswer.Ok(new LogsApiToken(null, null)));

    public Task<ApiAnswer> Version(ApiRequest request) =>
        Task.FromResult(ApiAnswer.Ok(new LogsApiRevision(request.Services.GetRequiredService<LogsApiVersion>().Current)));

    public async Task<ApiAnswer> Files(ApiRequest request)
    {
        var files = await Journal(request).ListFilesAsync(request.Aborted);
        return ApiAnswer.Ok(files.Select(file => new LogsApiFile(file.Name, file.Length, file.LastWriteUtc)).ToList());
    }

    public async Task<ApiAnswer> Entries(ApiRequest request)
    {
        var options = Options(request);
        var now = request.Now;
        var parameters = new ApiParameters(request.Query);
        var query = LogsApiQuery.Read(parameters, api, options.PageSize, now);
        if (parameters.Error is { } error)
            return ApiAnswer.Refused("parameter", error);

        // Read before the files: a change made while they are read gives a new value at the next poll.
        var version = request.Services.GetRequiredService<LogsApiVersion>().Current;
        var journal = Journal(request);
        var files = await journal.ListFilesAsync(request.Aborted);
        if (FileRefusal(query.Search.File, files) is { } refusal)
            return refusal;
        var found = await journal.SearchAsync(query.Search, request.Aborted);
        var page = query.Answer(found, files, options.FollowRefreshSeconds, version, now);
        return ApiAnswer.Ok(page with { RulesError = Directory(request).WithoutFolderPath(page.RulesError) });
    }

    /// <summary>The rules with what each excludes, and what the rule of <c>?pattern=</c>, <c>?category=</c> and
    /// <c>?categoryMatch=</c> would.</summary>
    public async Task<ApiAnswer> Rules(ApiRequest request)
    {
        var parameters = new ApiParameters(request.Query);
        var pattern = parameters.Text("pattern", LogRule.MaxLength);
        var category = parameters.Text("category", LogRule.MaxLength);
        var match = parameters.Named<LogCategoryMatch>("categoryMatch");
        if (pattern is null && (category is not null || match is not null))
            parameters.Refuse("'category' and 'categoryMatch' preview a rule: they need 'pattern'.");
        if (parameters.Error is { } error)
            return ApiAnswer.Refused("parameter", error);

        var read = await Journal(request).SearchAsync(new LogSearch { AllTabs = true }, request.Aborted);
        var preview = pattern is null
            ? null
            : new LogRule(0, pattern, category, Enabled: true) { CategoryMatch = match ?? LogCategoryMatch.Exact };
        return ApiAnswer.Ok(new LogsApiRuleList(
            read.Rules.Select(rule => new LogsApiRule(rule.Id, rule.Pattern, rule.Category,
                LogsApiRule.NameOf(rule.CategoryMatch), rule.Enabled, rule.Enabled ? read.CountOf(rule) : 0)).ToList(),
            Directory(request).WithoutFolderPath(read.RulesError),
            read.Truncated,
            preview is null ? null : read.CountOf(preview)));
    }

    /// <summary>What a purge of <c>?days=</c> (the configured retention without it) would delete.</summary>
    public async Task<ApiAnswer> PurgePreview(ApiRequest request)
    {
        var parameters = new ApiParameters(request.Query);
        var asked = parameters.Number("days", 1, LogPurge.MaxDays);
        if (parameters.Error is { } error)
            return ApiAnswer.Refused("parameter", error);
        if ((asked ?? retentionDays) is not { } days)
            return ApiAnswer.Refused("days", "No retention is configured: name the days.");

        var files = await Journal(request).ListFilesAsync(request.Aborted);
        var (count, bytes) = LogPurge.Preview(files, days, request.Now);
        return ApiAnswer.Ok(new LogsApiPurgePreview(days, count, bytes));
    }

    /// <summary>The file named <c>?file=</c>, as it is on disk; a refusal has no body.</summary>
    public async Task<ApiAnswer> Download(ApiRequest request)
    {
        var (status, file) = await LogDownload.OpenAsync(Journal(request), request.Query["file"], request.Aborted);
        return file is null ? new ApiAnswer(status) : ApiAnswer.Of(file);
    }

    private static ApiAnswer? FileRefusal(string? name, IReadOnlyList<LogFileInfo> files) => LogDirectory.Find(name, files).Lookup switch
    {
        LogFileLookup.Invalid => ApiAnswer.Refused("file", "A file is named without a path."),
        LogFileLookup.Missing => ApiAnswer.Refused("file", "No such log file.", HttpStatusCode.NotFound),
        _ => null,
    };

    private static LogDirectory Directory(ApiRequest request) => request.Services.GetRequiredService<LogDirectory>();

    private static ILogJournal Journal(ApiRequest request) => request.Services.GetRequiredService<ILogJournal>();

    private static LogsOptions Options(ApiRequest request) =>
        request.Services.GetRequiredService<IOptions<LogsOptions>>().Value;
}
