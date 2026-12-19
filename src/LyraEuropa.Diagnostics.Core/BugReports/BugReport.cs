// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace LyraEuropa.Diagnostics.BugReports;

/// <summary>
/// One bug report, exactly as it is stored and as it is sent to a central collector (the <c>report</c> part of the
/// collector contract, see <c>docs/bug-reports.md</c>). The property names are the contract's camelCase names.
/// </summary>
public sealed record BugReport
{
    /// <summary>The identifier the browser draws when the dialog opens; resending the same report keeps it, so the
    /// application and the collector recognise a report they already have.</summary>
    [JsonPropertyName("reportId")]
    public required Guid ReportId { get; init; }

    /// <summary>When the application received the report, in UTC.</summary>
    [JsonPropertyName("createdAt")]
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>The application's name.</summary>
    [JsonPropertyName("appName")]
    public required string AppName { get; init; }

    /// <summary>The application's version.</summary>
    [JsonPropertyName("appVersion")]
    public required string AppVersion { get; init; }

    /// <summary>The host environment (Development, Production...).</summary>
    [JsonPropertyName("environment")]
    public required string Environment { get; init; }

    /// <summary>The signed-in user, read from the server's claims, never from the browser.</summary>
    [JsonPropertyName("user")]
    public required BugReportUser User { get; init; }

    /// <summary>The page the user was on.</summary>
    [JsonPropertyName("page")]
    public required BugReportPage Page { get; init; }

    /// <summary>What the user wrote (secrets redacted).</summary>
    [JsonPropertyName("description")]
    public required string Description { get; init; }

    /// <summary>What the browser's speech recognition transcribed, when the user dictated; null otherwise.</summary>
    [JsonPropertyName("voiceTranscript")]
    public string? VoiceTranscript { get; init; }

    /// <summary>The state the browser collected (console, errors, failed calls, the host's own state hooks).</summary>
    [JsonPropertyName("jsState")]
    public required JsonObject JsState { get; init; }

    /// <summary>The state the server collected (version, culture, recent logs, performance, the host's providers).</summary>
    [JsonPropertyName("dotnetState")]
    public required JsonObject DotnetState { get; init; }
}

/// <summary>The user of a <see cref="BugReport"/>.</summary>
/// <param name="Id">The user's identifier claim (<c>NameIdentifier</c> or <c>sub</c>), or null.</param>
/// <param name="Name">The user's name, or null.</param>
/// <param name="Roles">The user's role claims.</param>
public sealed record BugReportUser(
    [property: JsonPropertyName("id")] string? Id,
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("roles")] IReadOnlyList<string> Roles);

/// <summary>The page of a <see cref="BugReport"/>.</summary>
/// <param name="Url">The page's address, with the values of sensitive query parameters redacted.</param>
/// <param name="Title">The document's title.</param>
public sealed record BugReportPage(
    [property: JsonPropertyName("url")] string Url,
    [property: JsonPropertyName("title")] string Title);

/// <summary>Where a report stands for the application's administrators.</summary>
public enum BugReportStatus
{
    /// <summary>Not dealt with yet: the state of every new report.</summary>
    Open,

    /// <summary>Dealt with.</summary>
    Closed,
}

/// <summary>Where the sending of a report to the central collector stands.</summary>
public enum BugReportForwardState
{
    /// <summary>No collector is configured: the report stays in the application only.</summary>
    NotConfigured,

    /// <summary>Waiting for its first or next attempt.</summary>
    Pending,

    /// <summary>The collector answered 201 or 200: it has the report.</summary>
    Sent,

    /// <summary>The collector refused it for good (a bad key, too large, invalid): no further attempt.</summary>
    Failed,
}

/// <summary>The sending of one report to the central collector, as the outbox keeps it.</summary>
public sealed record BugReportForwarding
{
    /// <summary>Where it stands.</summary>
    public BugReportForwardState State { get; init; } = BugReportForwardState.NotConfigured;

    /// <summary>The attempts made so far.</summary>
    public int Attempts { get; init; }

    /// <summary>When the next attempt is due, for a <see cref="BugReportForwardState.Pending"/> report.</summary>
    public DateTimeOffset? NextAttemptAt { get; init; }

    /// <summary>Why the last attempt failed, or null.</summary>
    public string? LastError { get; init; }

    /// <summary>The identifier the collector gave the report, once sent.</summary>
    public string? RemoteId { get; init; }
}

/// <summary>A stored report with what the application keeps about it.</summary>
/// <param name="Report">The report.</param>
/// <param name="Status">Open or closed.</param>
/// <param name="HasScreenshot">Whether a screenshot came with it.</param>
/// <param name="Forwarding">Its sending to the central collector.</param>
public sealed record StoredBugReport(BugReport Report, BugReportStatus Status, bool HasScreenshot, BugReportForwarding Forwarding);
