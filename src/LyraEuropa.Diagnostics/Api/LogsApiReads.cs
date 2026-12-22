// SPDX-License-Identifier: EUPL-1.2
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using LyraEuropa.Diagnostics.Logs;

namespace LyraEuropa.Diagnostics.Api;

/// <summary>The <c>GET</c> requests of the logs API, over <see cref="ILogJournal"/> and <see cref="ILogRuleStore"/>.</summary>
/// <param name="api">What the host offers and its limits.</param>
/// <param name="retentionDays">The configured retention, or null when the host has none.</param>
internal sealed class LogsApiReads(LyraLogsApiOptions api, int? retentionDays)
{
    public Task<IResult> Capabilities(HttpContext context)
    {
        var options = Options(context);
        var directory = context.RequestServices.GetRequiredService<LogDirectory>();
        var editing = api.Rules && context.RequestServices.GetRequiredService<ILogRuleStore>() is ILogRuleEditor;
        return Task.FromResult(ApiAnswers.Ok(new LogsApiCapabilities(
            api.Rules, api.Purge, api.Download, Changes: true, directory.PublicSource,
            ["journal", "excluded"],
            Enum.GetNames<LogSeverity>(),
            Enum.GetNames<LogsApiSort>().Select(System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName).ToList(),
            LogsApiColumnFilters.Capabilities,
            Math.Min(options.PageSize, api.MaxPageSize), api.MaxPageSize, LogsApiQuery.MaxTextLength, LogRule.MaxLength,
            LogsApiColumnFilters.MaxFilters, api.MaxPeriodDays, retentionDays, options.FollowRefreshSeconds, editing,
            (editing ? Enum.GetValues<LogCategoryMatch>() : [LogCategoryMatch.Exact]).Select(LogsApiRule.NameOf).ToList())));
    }

    /// <summary>The token the writes send, with the cookie it goes with.</summary>
    public Task<IResult> Token(HttpContext context)
    {
        var tokens = context.RequestServices.GetRequiredService<IAntiforgery>().GetAndStoreTokens(context);
        return Task.FromResult(ApiAnswers.Ok(new LogsApiToken(tokens.HeaderName, tokens.RequestToken)));
    }

    public Task<IResult> Version(HttpContext context) =>
        Task.FromResult(ApiAnswers.Ok(new LogsApiRevision(context.RequestServices.GetRequiredService<LogsApiVersion>().Current)));

    public async Task<IResult> Files(HttpContext context)
    {
        var files = await Journal(context).ListFilesAsync(context.RequestAborted);
        return ApiAnswers.Ok(files.Select(file => new LogsApiFile(file.Name, file.Length, file.LastWriteUtc)).ToList());
    }

    public async Task<IResult> Entries(HttpContext context)
    {
        var options = Options(context);
        var now = Now(context);
        var parameters = new ApiParameters(context.Request.Query);
        var query = LogsApiQuery.Read(parameters, api, options.PageSize, now);
        if (parameters.Error is { } error)
            return ApiAnswers.Refused("parameter", error);

        // Read before the files: a change made while they are read gives a new value at the next poll.
        var version = context.RequestServices.GetRequiredService<LogsApiVersion>().Current;
        var journal = Journal(context);
        var files = await journal.ListFilesAsync(context.RequestAborted);
        if (FileRefusal(query.Search.File, files) is { } refusal)
            return refusal;
        var found = await journal.SearchAsync(query.Search, context.RequestAborted);
        var page = query.Answer(found, files, options.FollowRefreshSeconds, version, now);
        return ApiAnswers.Ok(page with { RulesError = Directory(context).WithoutFolderPath(page.RulesError) });
    }

    /// <summary>The rules with what each excludes, and what the rule of <c>?pattern=</c>, <c>?category=</c> and
    /// <c>?categoryMatch=</c> would.</summary>
    public async Task<IResult> Rules(HttpContext context)
    {
        var parameters = new ApiParameters(context.Request.Query);
        var pattern = parameters.Text("pattern", LogRule.MaxLength);
        var category = parameters.Text("category", LogRule.MaxLength);
        var match = parameters.Named<LogCategoryMatch>("categoryMatch");
        if (pattern is null && (category is not null || match is not null))
            parameters.Refuse("'category' and 'categoryMatch' preview a rule: they need 'pattern'.");
        if (parameters.Error is { } error)
            return ApiAnswers.Refused("parameter", error);

        var read = await Journal(context).SearchAsync(new LogSearch { AllTabs = true }, context.RequestAborted);
        var preview = pattern is null
            ? null
            : new LogRule(0, pattern, category, Enabled: true) { CategoryMatch = match ?? LogCategoryMatch.Exact };
        return ApiAnswers.Ok(new LogsApiRuleList(
            read.Rules.Select(rule => new LogsApiRule(rule.Id, rule.Pattern, rule.Category,
                LogsApiRule.NameOf(rule.CategoryMatch), rule.Enabled, rule.Enabled ? read.CountOf(rule) : 0)).ToList(),
            Directory(context).WithoutFolderPath(read.RulesError),
            read.Truncated,
            preview is null ? null : read.CountOf(preview)));
    }

    /// <summary>What a purge of <c>?days=</c> (the configured retention without it) would delete.</summary>
    public async Task<IResult> PurgePreview(HttpContext context)
    {
        var parameters = new ApiParameters(context.Request.Query);
        var asked = parameters.Number("days", 1, LogPurge.MaxDays);
        if (parameters.Error is { } error)
            return ApiAnswers.Refused("parameter", error);
        if ((asked ?? retentionDays) is not { } days)
            return ApiAnswers.Refused("days", "No retention is configured: name the days.");

        var files = await Journal(context).ListFilesAsync(context.RequestAborted);
        var (count, bytes) = LogPurge.Preview(files, days, Now(context));
        return ApiAnswers.Ok(new LogsApiPurgePreview(days, count, bytes));
    }

    private static IResult? FileRefusal(string? name, IReadOnlyList<LogFileInfo> files) => LogDirectory.Find(name, files).Lookup switch
    {
        LogFileLookup.Invalid => ApiAnswers.Refused("file", "A file is named without a path."),
        LogFileLookup.Missing => ApiAnswers.Refused("file", "No such log file.", StatusCodes.Status404NotFound),
        _ => null,
    };

    private static LogDirectory Directory(HttpContext context) => context.RequestServices.GetRequiredService<LogDirectory>();

    private static ILogJournal Journal(HttpContext context) => context.RequestServices.GetRequiredService<ILogJournal>();

    private static LogsOptions Options(HttpContext context) =>
        context.RequestServices.GetRequiredService<IOptions<LogsOptions>>().Value;

    private static DateTimeOffset Now(HttpContext context) =>
        (context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
}
