// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Net.Http.Headers;
using LyraEuropa.Diagnostics.Logs;

namespace LyraEuropa.Diagnostics.Api;

/// <summary>
/// The requests of the logs API that change something. Each checks the antiforgery token, as the posts of the pages
/// do (<see cref="IAntiforgery.IsRequestValidAsync"/>), before reading its JSON body.
/// </summary>
/// <param name="retentionDays">The configured retention, or null when the host has none.</param>
internal sealed class LogsApiWrites(int? retentionDays)
{
    /// <summary>Adds a rule. A store that edits answers it with its id; another one only adds an enabled rule with an
    /// exact category, and answers nothing.</summary>
    public Task<IResult> AddRule(HttpContext context) => Guarded<LogsApiRuleBody>(context, async body =>
    {
        var (rule, refusal) = Definition(body, body.Enabled ?? true);
        if (rule is null)
            return refusal!;
        var store = Rules(context);
        if (store is ILogRuleEditor editor)
            return Saved(context, await editor.CreateAsync(rule, context.RequestAborted), StatusCodes.Status201Created);
        if (!rule.Enabled || rule.CategoryMatch != LogCategoryMatch.Exact)
            return Unsupported();
        return Answer(context, await store.AddAsync(rule.Pattern, rule.Category, context.RequestAborted));
    });

    /// <summary>Replaces a rule's text, category, matching and state.</summary>
    public Task<IResult> EditRule(HttpContext context) => Guarded<LogsApiRuleBody>(context, async body =>
    {
        if (body.Enabled is not { } enabled)
            return ApiAnswers.Refused("enabled", "'enabled' is true or false.");
        var (rule, refusal) = Definition(body, enabled);
        if (rule is null)
            return refusal!;
        if (Rules(context) is not ILogRuleEditor editor)
            return Unsupported();
        return Saved(context, await editor.UpdateAsync(RuleId(context), rule, context.RequestAborted), StatusCodes.Status200OK);
    });

    public Task<IResult> SwitchRule(HttpContext context) => Guarded<LogsApiRuleSwitch>(context, async body =>
    {
        if (body.Enabled is not { } enabled)
            return ApiAnswers.Refused("enabled", "'enabled' is true or false.");
        return Answer(context, await Rules(context).SetEnabledAsync(RuleId(context), enabled, context.RequestAborted));
    });

    public async Task<IResult> DeleteRule(HttpContext context)
    {
        if (await TokenRefusal(context) is { } refusal)
            return refusal;
        return Answer(context, await Rules(context).DeleteAsync(RuleId(context), context.RequestAborted));
    }

    public Task<IResult> Purge(HttpContext context) => Guarded<LogsApiPurgeRequest>(context, async body =>
    {
        if (body.Confirmed != true)
            return ApiAnswers.Refused("confirm", "A purge is confirmed: 'confirmed' is true.");
        if ((body.Days ?? retentionDays) is not { } days)
            return ApiAnswers.Refused("days", "No retention is configured: name the days.");
        if (days is < 1 or > LogPurge.MaxDays)
            return ApiAnswers.Refused("days", $"'days' is a whole number from 1 to {LogPurge.MaxDays}.");
        var journal = context.RequestServices.GetRequiredService<ILogJournal>();
        var purged = await journal.PurgeAsync(days, context.RequestAborted);
        Version(context).Bump();
        return ApiAnswers.Ok(new LogsApiPurged(days, purged.Deleted, purged.Failed));
    });

    private static async Task<IResult?> TokenRefusal(HttpContext context)
    {
        var antiforgery = context.RequestServices.GetRequiredService<IAntiforgery>();
        return await antiforgery.IsRequestValidAsync(context)
            ? null
            : ApiAnswers.Refused("antiforgery", "The antiforgery token is missing or not valid.");
    }

    private static async Task<IResult> Guarded<T>(HttpContext context, Func<T, Task<IResult>> change)
        where T : class
    {
        if (await TokenRefusal(context) is { } refusal)
            return refusal;
        if (!DeclaresJson(context.Request))
            return ApiAnswers.Refused("body", "The body is JSON in UTF-8 (Content-Type: application/json).",
                StatusCodes.Status415UnsupportedMediaType);
        T? body;
        try
        {
            body = await JsonSerializer.DeserializeAsync<T>(context.Request.Body, ApiAnswers.Body, context.RequestAborted);
        }
        catch (JsonException)
        {
            return ApiAnswers.Refused("body", "The body is not the expected JSON.");
        }
        return body is null ? ApiAnswers.Refused("body", "The body is empty.") : await change(body);
    }

    // JSON travels in UTF-8 (RFC 8259): another charset, known or not, is refused before the body is read.
    private static bool DeclaresJson(HttpRequest request) =>
        request.HasJsonContentType()
        && MediaTypeHeaderValue.TryParse(request.ContentType, out var media)
        && (!media.Charset.HasValue
            || HeaderUtilities.RemoveQuotes(media.Charset).Equals("utf-8", StringComparison.OrdinalIgnoreCase));

    /// <summary>The rule a body describes, trimmed, or why it is refused.</summary>
    private static (LogRuleDefinition? Rule, IResult? Refusal) Definition(LogsApiRuleBody body, bool enabled)
    {
        var pattern = body.Pattern?.Trim();
        var category = string.IsNullOrWhiteSpace(body.Category) ? null : body.Category.Trim();
        if (string.IsNullOrEmpty(pattern) || pattern.Length > LogRule.MaxLength || category?.Length > LogRule.MaxLength)
            return (null, ApiAnswers.Refused("pattern", $"A rule needs a pattern; pattern and category are at most {LogRule.MaxLength} characters."));
        var match = body.CategoryMatch is null ? LogCategoryMatch.Exact : ApiParameters.NameOf<LogCategoryMatch>(body.CategoryMatch);
        if (match is not { } asked)
            return (null, ApiAnswers.Refused("categoryMatch", "'categoryMatch' is exact or contains."));
        // Without a category there is nothing to compare.
        return (new LogRuleDefinition(pattern, category, enabled, category is null ? LogCategoryMatch.Exact : asked), null);
    }

    private static IResult Unsupported() =>
        ApiAnswers.Refused("unsupported", "The rule store of this host only adds enabled rules with an exact category.");

    private static IResult Saved(HttpContext context, LogRuleChange change, int status)
    {
        if (change is not { Update: LogRuleUpdate.Saved, Rule: { } rule })
            return Answer(context, change.Update);
        Version(context).Bump();
        return TypedResults.Json(LogsApiSavedRule.Of(rule), ApiAnswers.Json, statusCode: status);
    }

    private static IResult Answer(HttpContext context, LogRuleUpdate update)
    {
        if (update == LogRuleUpdate.Saved)
            Version(context).Bump();
        return update switch
        {
            LogRuleUpdate.Saved => TypedResults.NoContent(),
            LogRuleUpdate.NotFound => ApiAnswers.Refused("rule", "No such rule.", StatusCodes.Status404NotFound),
            LogRuleUpdate.Unreadable => ApiAnswers.Refused("rules", "The stored rules cannot be read.", StatusCodes.Status409Conflict),
            _ => ApiAnswers.Refused("rules", "The rules could not be written.", StatusCodes.Status500InternalServerError),
        };
    }

    // The route constraint already made it a number.
    private static int RuleId(HttpContext context) =>
        int.Parse((string)context.Request.RouteValues["id"]!, CultureInfo.InvariantCulture);

    private static ILogRuleStore Rules(HttpContext context) => context.RequestServices.GetRequiredService<ILogRuleStore>();

    private static LogsApiVersion Version(HttpContext context) => context.RequestServices.GetRequiredService<LogsApiVersion>();
}
