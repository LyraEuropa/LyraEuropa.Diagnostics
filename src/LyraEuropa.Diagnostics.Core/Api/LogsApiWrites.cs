// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using LyraEuropa.Diagnostics.Logs;

namespace LyraEuropa.Diagnostics.Api;

/// <summary>The requests of the logs API that change something. Over HTTP, what proves that the caller means them (the
/// antiforgery token or a bearer token) and that the body is JSON is checked before.</summary>
/// <param name="retentionDays">The configured retention, or null when the host has none.</param>
internal sealed class LogsApiWrites(int? retentionDays)
{
    /// <summary>Adds a rule. A store that edits answers it with its id; another one only adds an enabled rule with an
    /// exact category, and answers nothing.</summary>
    public Task<ApiAnswer> AddRule(ApiRequest request) => Read<LogsApiRuleBody>(request, async body =>
    {
        var (rule, refusal) = Definition(body, body.Enabled ?? true);
        if (rule is null)
            return refusal!;
        var store = Rules(request);
        if (store is ILogRuleEditor editor)
            return Saved(request, await editor.CreateAsync(rule, request.Aborted), HttpStatusCode.Created);
        if (!rule.Enabled || rule.CategoryMatch != LogCategoryMatch.Exact)
            return Unsupported();
        return Answer(request, await store.AddAsync(rule.Pattern, rule.Category, request.Aborted));
    });

    /// <summary>Replaces a rule's text, category, matching and state.</summary>
    public Task<ApiAnswer> EditRule(ApiRequest request) => Read<LogsApiRuleBody>(request, async body =>
    {
        if (body.Enabled is not { } enabled)
            return ApiAnswer.Refused("enabled", "'enabled' is true or false.");
        var (rule, refusal) = Definition(body, enabled);
        if (rule is null)
            return refusal!;
        if (Rules(request) is not ILogRuleEditor editor)
            return Unsupported();
        return Saved(request, await editor.UpdateAsync(request.Id, rule, request.Aborted), HttpStatusCode.OK);
    });

    public Task<ApiAnswer> SwitchRule(ApiRequest request) => Read<LogsApiRuleSwitch>(request, async body =>
    {
        if (body.Enabled is not { } enabled)
            return ApiAnswer.Refused("enabled", "'enabled' is true or false.");
        return Answer(request, await Rules(request).SetEnabledAsync(request.Id, enabled, request.Aborted));
    });

    public async Task<ApiAnswer> DeleteRule(ApiRequest request) =>
        Answer(request, await Rules(request).DeleteAsync(request.Id, request.Aborted));

    public Task<ApiAnswer> Purge(ApiRequest request) => Read<LogsApiPurgeRequest>(request, async body =>
    {
        if (body.Confirmed != true)
            return ApiAnswer.Refused("confirm", "A purge is confirmed: 'confirmed' is true.");
        if ((body.Days ?? retentionDays) is not { } days)
            return ApiAnswer.Refused("days", "No retention is configured: name the days.");
        if (days is < 1 or > LogPurge.MaxDays)
            return ApiAnswer.Refused("days", $"'days' is a whole number from 1 to {LogPurge.MaxDays}.");
        var journal = request.Services.GetRequiredService<ILogJournal>();
        var purged = await journal.PurgeAsync(days, request.Aborted);
        Version(request).Bump();
        return ApiAnswer.Ok(new LogsApiPurged(days, purged.Deleted, purged.Failed));
    });

    private static async Task<ApiAnswer> Read<T>(ApiRequest request, Func<T, Task<ApiAnswer>> change)
        where T : class
    {
        T? body;
        try
        {
            body = await JsonSerializer.DeserializeAsync<T>(request.Body, ApiJson.Body, request.Aborted);
        }
        catch (JsonException)
        {
            return ApiAnswer.Refused("body", "The body is not the expected JSON.");
        }
        return body is null ? ApiAnswer.Refused("body", "The body is empty.") : await change(body);
    }

    /// <summary>The rule a body describes, trimmed, or why it is refused.</summary>
    private static (LogRuleDefinition? Rule, ApiAnswer? Refusal) Definition(LogsApiRuleBody body, bool enabled)
    {
        var pattern = body.Pattern?.Trim();
        var category = string.IsNullOrWhiteSpace(body.Category) ? null : body.Category.Trim();
        if (string.IsNullOrEmpty(pattern) || pattern.Length > LogRule.MaxLength || category?.Length > LogRule.MaxLength)
            return (null, ApiAnswer.Refused("pattern", $"A rule needs a pattern; pattern and category are at most {LogRule.MaxLength} characters."));
        var match = body.CategoryMatch is null ? LogCategoryMatch.Exact : LogValues.NameOf<LogCategoryMatch>(body.CategoryMatch);
        if (match is not { } asked)
            return (null, ApiAnswer.Refused("categoryMatch", "'categoryMatch' is exact or contains."));
        // Without a category there is nothing to compare.
        return (new LogRuleDefinition(pattern, category, enabled, category is null ? LogCategoryMatch.Exact : asked), null);
    }

    private static ApiAnswer Unsupported() =>
        ApiAnswer.Refused("unsupported", "The rule store of this host only adds enabled rules with an exact category.");

    private static ApiAnswer Saved(ApiRequest request, LogRuleChange change, HttpStatusCode status)
    {
        if (change is not { Update: LogRuleUpdate.Saved, Rule: { } rule })
            return Answer(request, change.Update);
        Version(request).Bump();
        return ApiAnswer.Ok(LogsApiSavedRule.Of(rule), status);
    }

    private static ApiAnswer Answer(ApiRequest request, LogRuleUpdate update)
    {
        if (update == LogRuleUpdate.Saved)
            Version(request).Bump();
        return update switch
        {
            LogRuleUpdate.Saved => new ApiAnswer(HttpStatusCode.NoContent),
            LogRuleUpdate.NotFound => ApiAnswer.Refused("rule", "No such rule.", HttpStatusCode.NotFound),
            LogRuleUpdate.Unreadable => ApiAnswer.Refused("rules", "The stored rules cannot be read.", HttpStatusCode.Conflict),
            _ => ApiAnswer.Refused("rules", "The rules could not be written.", HttpStatusCode.InternalServerError),
        };
    }

    private static ILogRuleStore Rules(ApiRequest request) => request.Services.GetRequiredService<ILogRuleStore>();

    private static LogsApiVersion Version(ApiRequest request) => request.Services.GetRequiredService<LogsApiVersion>();
}
