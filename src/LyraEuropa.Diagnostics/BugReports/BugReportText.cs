// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LyraEuropa.Diagnostics.BugReports;

/// <summary>How the bug report pages word dates, users, statuses and states.</summary>
internal static class BugReportText
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>The instant in ISO 8601 UTC, for a <c>&lt;time datetime&gt;</c>.</summary>
    public static string Iso(DateTimeOffset at) => at.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    /// <summary>The instant as the reader's culture writes it, in UTC.</summary>
    public static string When(DateTimeOffset at) => at.UtcDateTime.ToString("g", CultureInfo.CurrentCulture);

    /// <summary>The user's name, else id, with the roles.</summary>
    public static string UserLabel(BugReportUser user)
    {
        var name = user.Name ?? user.Id ?? "?";
        return user.Roles.Count == 0 ? name : $"{name} ({string.Join(", ", user.Roles)})";
    }

    /// <summary>The text cut to <paramref name="max"/> characters.</summary>
    public static string Short(string text, int max) => text.Length <= max ? text : text[..max] + "…";

    /// <summary>The resource key of a status.</summary>
    public static string StatusKey(BugReportStatus status) => status == BugReportStatus.Closed ? "StatusClosed" : "StatusOpen";

    /// <summary>The resource key of an outbox state.</summary>
    public static string ForwardKey(BugReportForwardState state) => state switch
    {
        BugReportForwardState.Pending => "ForwardPending",
        BugReportForwardState.Sent => "ForwardSent",
        BugReportForwardState.Failed => "ForwardFailed",
        _ => "ForwardNotConfigured",
    };

    /// <summary>The state as indented JSON.</summary>
    public static string Json(JsonObject state) => state.ToJsonString(Indented);
}
