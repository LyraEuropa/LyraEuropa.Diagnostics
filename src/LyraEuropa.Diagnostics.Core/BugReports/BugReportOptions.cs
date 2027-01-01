// SPDX-License-Identifier: EUPL-1.2
using Microsoft.Extensions.Options;

namespace LyraEuropa.Diagnostics.BugReports;

/// <summary>
/// The settings of the bug reports, bound to the <c>LyraBugReports</c> configuration section. Every value has a
/// working default except the collector, which is off until <see cref="Collector"/> carries an address and a key.
/// </summary>
public sealed class BugReportOptions
{
    /// <summary>The configuration section the options are read from.</summary>
    public const string ConfigurationSection = "LyraBugReports";

    /// <summary>The largest screenshot accepted, in bytes: 8 MiB, so a report stays under the collector's 10 MB.</summary>
    public const long DefaultMaxScreenshotBytes = 8L * 1024 * 1024;

    /// <summary>The largest report (text and states) accepted, in bytes: 1 MiB.</summary>
    public const long DefaultMaxReportBytes = 1024L * 1024;

    /// <summary>
    /// The folder the reports are kept in, one sub-folder per report. Null: <c>bug-reports</c> under the content root
    /// in Development, <c>CommonApplicationData/&lt;ApplicationName&gt;/bug-reports</c> elsewhere, the same rule as
    /// the file logger's folder.
    /// </summary>
    public string? Directory { get; set; }

    /// <summary>The application's name in the reports; the host environment's <c>ApplicationName</c> when null.</summary>
    public string? AppName { get; set; }

    /// <summary>The application's version in the reports; the entry assembly's informational version when null.</summary>
    public string? AppVersion { get; set; }

    /// <summary>The largest screenshot accepted, in bytes.</summary>
    public long MaxScreenshotBytes { get; set; } = DefaultMaxScreenshotBytes;

    /// <summary>The largest report part (description and states) accepted, in bytes.</summary>
    public long MaxReportBytes { get; set; } = DefaultMaxReportBytes;

    /// <summary>How far back the server's recent log entries go, 30 minutes by default.</summary>
    public TimeSpan RecentLogWindow { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>How many recent warnings and errors the server keeps in memory for the reports, 200 by default.</summary>
    public int RecentLogCapacity { get; set; } = 200;

    /// <summary>
    /// The authorization policy a signed-in user must meet to send a report, evaluated by the submit endpoint itself.
    /// Null (the default): the policy the host put on the route group <c>MapLyraBugReports</c> returns, else the host's
    /// fallback policy, else any signed-in user. A signed-out user gets 401, a signed-in user the policy refuses 403. A
    /// name the host never registered stops the start.
    /// </summary>
    public string? SubmitPolicy { get; set; }

    /// <summary>The optional central collector the reports are also sent to.</summary>
    public BugReportCollectorOptions Collector { get; set; } = new();
}

/// <summary>
/// The central collector (<c>LyraBugReports:Collector</c>). Both <see cref="BaseUrl"/> and <see cref="Key"/> are
/// needed: give the key through the host's secrets (user secrets, environment variables, a vault), never in a
/// tracked file. Without them the reports stay in the application.
/// </summary>
public sealed class BugReportCollectorOptions
{
    /// <summary>The collector's base address; the reports are posted to <c>{BaseUrl}/api/bug-reports</c>. An
    /// <c>https</c> address: the key and the reports never travel in clear, except a plain <c>http</c> address of the
    /// local machine (<c>localhost</c>, <c>127.0.0.1</c>, <c>[::1]</c>), for a collector run beside the
    /// application.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>The application's key at the collector, sent as the <c>X-Bug-Report-Key</c> header.</summary>
    public string? Key { get; set; }

    /// <summary>The wait before the second attempt, doubled at each further failure up to
    /// <see cref="MaxRetryDelay"/>; 30 seconds by default.</summary>
    public TimeSpan InitialRetryDelay { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>The longest wait between two attempts, one hour by default.</summary>
    public TimeSpan MaxRetryDelay { get; set; } = TimeSpan.FromHours(1);

    /// <summary>How long one attempt may take, the collector's answer read whole included, 60 seconds by default:
    /// a collector that sends its headers and then trickles its body is given up on at this deadline too.</summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>The path, under <see cref="BaseUrl"/>, the reports are posted to.</summary>
    internal const string EndpointPath = "api/bug-reports";

    /// <summary>Whether both the address and the key are set.</summary>
    public bool IsConfigured => !string.IsNullOrWhiteSpace(BaseUrl) && !string.IsNullOrWhiteSpace(Key);

    /// <summary>The address the reports are posted to, <c>{BaseUrl}/api/bug-reports</c>, or null when
    /// <see cref="BaseUrl"/> is missing or is not an absolute <c>https</c> address (nor an <c>http</c> one of the local
    /// machine).</summary>
    internal Uri? Endpoint() =>
        !string.IsNullOrWhiteSpace(BaseUrl)
        && Uri.TryCreate(BaseUrl.Trim().TrimEnd('/') + "/", UriKind.Absolute, out var root)
        && (root.Scheme == Uri.UriSchemeHttps || (root.Scheme == Uri.UriSchemeHttp && root.IsLoopback))
            ? new Uri(root, EndpointPath)
            : null;
}

/// <summary>
/// Checks <see cref="BugReportOptions"/> when the host starts, so a wrong setting stops the start with a message naming
/// it instead of failing later in the outbox: a collector address that is not an absolute <c>https</c> address (nor a
/// plain <c>http</c> one of the local machine), a request timeout or a retry delay that is not positive.
/// </summary>
internal sealed class BugReportOptionsValidator : IValidateOptions<BugReportOptions>
{
    /// <inheritdoc />
    public ValidateOptionsResult Validate(string? name, BugReportOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        const string Section = BugReportOptions.ConfigurationSection + ":Collector:";
        var collector = options.Collector;
        var failures = new List<string>();
        if (!string.IsNullOrWhiteSpace(collector.BaseUrl) && collector.Endpoint() is null)
            failures.Add(Section + "BaseUrl must be an absolute https address (https://collector.example.org, say), or http on the local machine only (http://localhost:5080).");
        if (collector.RequestTimeout <= TimeSpan.Zero && collector.RequestTimeout != Timeout.InfiniteTimeSpan)
            failures.Add(Section + "RequestTimeout must be positive (or infinite).");
        if (collector.InitialRetryDelay <= TimeSpan.Zero || collector.MaxRetryDelay < collector.InitialRetryDelay)
            failures.Add(Section + "InitialRetryDelay must be positive and MaxRetryDelay at least as long.");
        return failures.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(failures);
    }
}
