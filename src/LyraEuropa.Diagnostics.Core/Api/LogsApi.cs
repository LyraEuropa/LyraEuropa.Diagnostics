// SPDX-License-Identifier: EUPL-1.2
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using LyraEuropa.Diagnostics.FileLogging;
using LyraEuropa.Diagnostics.Logs;

namespace LyraEuropa.Diagnostics.Api;

/// <summary>The logs API: what a host offers, and its routes.</summary>
internal static class LogsApi
{
    /// <summary>The configuration section <see cref="LyraLogsApiOptions"/> is read from.</summary>
    public const string ConfigurationSection = "LyraLogs:Api";

    /// <summary>The routes of the logs API of the host, as its configuration then <paramref name="configure"/> set it.</summary>
    /// <exception cref="ArgumentOutOfRangeException">A limit is out of range.</exception>
    public static IReadOnlyList<ApiRoute> Routes(IServiceProvider services, Action<LyraLogsApiOptions>? configure)
    {
        var options = new LyraLogsApiOptions();
        // The host's sources first (appsettings, environment variables), then code, which has the last word.
        services.GetService<IConfiguration>()?.GetSection(ConfigurationSection).Bind(options);
        configure?.Invoke(options);
        Check(options);

        var retentionDays = options.RetentionDays ?? LoggerRetention(services);
        var writes = new LogsApiWrites(retentionDays);
        return
        [
            .. Reads(new LogsApiReads(options, retentionDays), options),
            .. options.Rules ? RuleWrites(writes) : [],
            .. options.Purge ? [new ApiRoute("POST", "/purge", writes.Purge) { Change = ApiChange.Body }] : Array.Empty<ApiRoute>(),
        ];
    }

    private static IEnumerable<ApiRoute> Reads(LogsApiReads reads, LyraLogsApiOptions options)
    {
        yield return new ApiRoute("GET", "/capabilities", reads.Capabilities);
        yield return new ApiRoute("GET", "/version", reads.Version);
        yield return new ApiRoute("GET", "/files", reads.Files);
        yield return new ApiRoute("GET", "/entries", reads.Entries) { Query = LogsApiQuery.ParameterNames };
        if (options.Rules)
            yield return new ApiRoute("GET", "/rules", reads.Rules) { Query = ["pattern", "category", "categoryMatch"] };
        if (options.Purge)
            yield return new ApiRoute("GET", "/purge", reads.PurgePreview) { Query = ["days"] };
        if (options.Rules || options.Purge)
            yield return new ApiRoute("GET", "/antiforgery", reads.NoToken) { IsToken = true };
        if (options.Download)
            yield return new ApiRoute("GET", "/download", reads.Download) { Query = ["file"] };
    }

    private static ApiRoute[] RuleWrites(LogsApiWrites writes) =>
    [
        new("POST", "/rules", writes.AddRule) { Change = ApiChange.Body },
        new("PUT", $"/rules/{ApiRoute.IdSegment}", writes.EditRule) { Change = ApiChange.Body },
        new("PUT", $"/rules/{ApiRoute.IdSegment}/enabled", writes.SwitchRule) { Change = ApiChange.Body },
        new("DELETE", $"/rules/{ApiRoute.IdSegment}", writes.DeleteRule) { Change = ApiChange.Address },
    ];

    private static void Check(LyraLogsApiOptions options)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxPageSize, 1, "options.MaxPageSize");
        ArgumentOutOfRangeException.ThrowIfGreaterThan(options.MaxPageSize, LogsOptions.MaxPageSize, "options.MaxPageSize");
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxPeriodDays, 1, "options.MaxPeriodDays");
        ArgumentOutOfRangeException.ThrowIfGreaterThan(options.MaxPeriodDays, LyraLogsApiOptions.DefaultMaxPeriodDays, "options.MaxPeriodDays");
        if (options.RetentionDays is < 1 or > LogPurge.MaxDays)
            throw new ArgumentOutOfRangeException("options.RetentionDays", options.RetentionDays, "The retention is from 1 to 36500 days.");
    }

    // Only a host that writes its files with the file logger has its retention; 0 keeps every file, so it is none.
    private static int? LoggerRetention(IServiceProvider services)
    {
        if (!services.GetServices<ILoggerProvider>().OfType<FileLoggerProvider>().Any())
            return null;
        var days = services.GetRequiredService<IOptions<FileLoggingOptions>>().Value.RetentionDays;
        return days > 0 ? days : null;
    }
}
