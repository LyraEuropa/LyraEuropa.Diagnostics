// SPDX-License-Identifier: EUPL-1.2
using System.Security.Claims;
using System.Text.Json.Nodes;

namespace LyraEuropa.Diagnostics.BugReports;

/// <summary>
/// A piece of the application's own state joined to every bug report, under <c>dotnetState.providers.{Name}</c>:
/// the exercise in progress, the selected organisation, a feature flag. Register as many as needed
/// (<c>services.AddSingleton&lt;IBugReportStateProvider, MyState&gt;()</c>, or scoped). The result is redacted like
/// the rest of the report; a provider that throws is recorded with its error and never stops the report.
/// </summary>
public interface IBugReportStateProvider
{
    /// <summary>The key of this state in the report, unique among the providers.</summary>
    string Name { get; }

    /// <summary>The state to join, or null for none.</summary>
    /// <param name="context">The report being assembled.</param>
    /// <param name="cancellationToken">Cancelled when the request is.</param>
    ValueTask<JsonNode?> GetStateAsync(BugReportContext context, CancellationToken cancellationToken);
}

/// <summary>What a <see cref="IBugReportStateProvider"/> knows of the report being assembled.</summary>
/// <param name="ReportId">The report's identifier.</param>
/// <param name="User">The signed-in user who reports.</param>
/// <param name="PageUrl">The page the user was on (redacted).</param>
public sealed record BugReportContext(Guid ReportId, ClaimsPrincipal User, string PageUrl);
