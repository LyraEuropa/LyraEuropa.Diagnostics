// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using LyraEuropa.Diagnostics.Logs;

namespace LyraEuropa.Diagnostics.BugReports;

/// <summary>
/// Assembles what the server adds to a report: the application, the user (from the claims, never from the browser),
/// the request culture, the recent warnings and errors (the in-memory ring, and the log files when the host reads them
/// with <c>AddLyraLogs()</c>), the performance figures when the host measures them, and the host's own
/// <see cref="IBugReportStateProvider"/> states.
/// </summary>
internal sealed class BugReportServerState(
    IOptions<BugReportOptions> options,
    IHostEnvironment environment,
    BugReportLogRing ring,
    TimeProvider time,
    ILogger<BugReportServerState> logger)
{
    private const int MaxRingEntries = 100;
    private const int MaxJournalEntries = 50;
    private const int MaxSlowest = 10;
    private const int MaxRoutes = 20;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The application's name: the option, else the host's application name.</summary>
    public string AppName => options.Value.AppName ?? environment.ApplicationName;

    /// <summary>The application's version: the option, else the entry assembly's informational version.</summary>
    public string AppVersion => options.Value.AppVersion ?? EntryVersion();

    /// <summary>The host environment's name.</summary>
    public string Environment => environment.EnvironmentName;

    /// <summary>The user as the claims describe them.</summary>
    public static BugReportUser UserOf(ClaimsPrincipal principal)
    {
        var id = principal.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? principal.FindFirst("sub")?.Value;
        var roles = principal.Claims
            .Where(claim => claim.Type is ClaimTypes.Role or "role" or "roles")
            .Select(claim => claim.Value)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        return new BugReportUser(id, principal.Identity?.Name, roles);
    }

    /// <summary>The server's state for the report <paramref name="reportId"/>, posted with <paramref name="jsState"/>.</summary>
    public async Task<JsonObject> CollectAsync(HttpContext context, Guid reportId, string pageUrl, JsonObject jsState)
    {
        var cancellationToken = context.RequestAborted;
        var since = time.GetUtcNow() - options.Value.RecentLogWindow;
        var traces = TraceIds(jsState);
        var state = new JsonObject
        {
            ["collectedAt"] = time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture),
            ["application"] = new JsonObject
            {
                ["name"] = AppName,
                ["version"] = AppVersion,
                ["environment"] = Environment,
                ["framework"] = RuntimeInformation.FrameworkDescription,
                ["os"] = RuntimeInformation.OSDescription,
                ["processStartedAt"] = ProcessStart(),
            },
            ["culture"] = new JsonObject
            {
                ["culture"] = CultureInfo.CurrentCulture.Name,
                ["uiCulture"] = CultureInfo.CurrentUICulture.Name,
                ["acceptLanguage"] = context.Request.Headers.AcceptLanguage.ToString(),
            },
            ["request"] = new JsonObject { ["traceIdentifier"] = context.TraceIdentifier },
            ["recentLogs"] = RingEntries(since, traces),
        };
        if (await JournalEntriesAsync(context.RequestServices, since, cancellationToken) is { } journal)
            state["logFiles"] = journal;
        if (Performance(context.RequestServices) is { } performance)
            state["performance"] = performance;
        var providers = await ProvidersAsync(context, new BugReportContext(reportId, context.User, pageUrl));
        if (providers.Count > 0)
            state["providers"] = providers;
        return state;
    }

    /// <summary>The trace ids the browser saw on its failed calls (W3C <c>traceparent</c>) and their correlation ids.</summary>
    internal static HashSet<string> TraceIds(JsonObject jsState)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (jsState["failedCalls"] is not JsonArray calls)
            return ids;
        foreach (var call in calls.OfType<JsonObject>())
        {
            if (Text(call["traceparent"]) is { } parent && parent.Split('-') is { Length: 4 } parts)
                ids.Add(parts[1]);
            if (Text(call["correlationId"]) is { } correlation)
                ids.Add(correlation);
        }
        return ids;
    }

    private JsonObject RingEntries(DateTimeOffset since, HashSet<string> traces)
    {
        var entries = ring.Since(since);
        var kept = entries.Skip(Math.Max(0, entries.Count - MaxRingEntries));
        var array = new JsonArray();
        foreach (var entry in kept)
        {
            array.Add(new JsonObject
            {
                ["at"] = entry.Timestamp.ToString("O", CultureInfo.InvariantCulture),
                ["level"] = entry.Level.ToString(),
                ["category"] = entry.Category,
                ["message"] = entry.Message,
                ["exception"] = entry.Exception,
                ["traceId"] = entry.TraceId,
                ["matchesFailedCall"] = entry.TraceId is not null && traces.Contains(entry.TraceId),
            });
        }
        return new JsonObject
        {
            ["scope"] = "process",
            ["note"] = "Warnings and errors of the whole process in the window; matchesFailedCall marks those of the user's failed calls.",
            ["since"] = since.ToString("O", CultureInfo.InvariantCulture),
            ["total"] = entries.Count,
            ["entries"] = array,
        };
    }

    private async Task<JsonObject?> JournalEntriesAsync(IServiceProvider services, DateTimeOffset since, CancellationToken cancellationToken)
    {
        if (services.GetService<ILogJournal>() is not { } journal)
            return null;
        try
        {
            var result = await journal.SearchAsync(new LogSearch { MinLevel = LogSeverity.Warning, From = since }, cancellationToken);
            var array = new JsonArray();
            foreach (var row in result.Entries.Take(MaxJournalEntries))
            {
                var entry = row.Entry;
                array.Add(new JsonObject
                {
                    ["at"] = entry.Timestamp.ToString("O", CultureInfo.InvariantCulture),
                    ["level"] = entry.Level.ToString(),
                    ["category"] = entry.Category,
                    ["message"] = entry.Message,
                    ["exception"] = entry.Exception,
                    ["correlationId"] = entry.CorrelationId,
                    ["request"] = entry.Request,
                });
            }
            return new JsonObject { ["total"] = result.JournalCount, ["truncated"] = result.Truncated, ["entries"] = array };
        }
        catch (IOException exception)
        {
            logger.LogWarning(exception, "The log files could not be read for a bug report");
            return new JsonObject { ["error"] = exception.Message };
        }
    }

    private static JsonNode? Performance(IServiceProvider services)
    {
        if (services.GetService<RequestPerformanceRecorder>() is not { } recorder)
            return null;
        var summary = recorder.Summarize();
        var node = JsonSerializer.SerializeToNode(summary, Json) as JsonObject;
        if (node is null)
            return null;
        Trim(node, "slowest", MaxSlowest);
        Trim(node, "routes", MaxRoutes);
        return node;
    }

    private static void Trim(JsonObject node, string name, int max)
    {
        if (node[name] is JsonArray array)
        {
            while (array.Count > max)
                array.RemoveAt(array.Count - 1);
        }
    }

    private async Task<JsonObject> ProvidersAsync(HttpContext context, BugReportContext report)
    {
        var result = new JsonObject();
        foreach (var provider in context.RequestServices.GetServices<IBugReportStateProvider>())
        {
            try
            {
                result[provider.Name] = await provider.GetStateAsync(report, context.RequestAborted);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning(exception, "The bug report state provider {Provider} failed", provider.Name);
                result[provider.Name] = new JsonObject { ["error"] = exception.GetType().Name + ": " + exception.Message };
            }
        }
        return result;
    }

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) ? text : null;

    private static string? ProcessStart()
    {
        try
        {
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            return new DateTimeOffset(process.StartTime.ToUniversalTime()).ToString("O", CultureInfo.InvariantCulture);
        }
        catch (InvalidOperationException)
        {
            // Some sandboxes do not expose the process start time: the report goes without it.
            return null;
        }
    }

    private static string EntryVersion()
    {
        var assembly = Assembly.GetEntryAssembly();
        return assembly?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly?.GetName().Version?.ToString()
            ?? "unknown";
    }
}
