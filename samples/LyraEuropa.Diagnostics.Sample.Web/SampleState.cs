// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json.Nodes;
using LyraEuropa.Diagnostics.BugReports;

namespace LyraEuropa.Diagnostics.Sample.Web;

/// <summary>The sample's own state in every report: what an application would put there (the current exercise, the
/// selected organisation...). The token is there to show it is redacted.</summary>
internal sealed class SampleState : IBugReportStateProvider
{
    public string Name => "sample";

    public ValueTask<JsonNode?> GetStateAsync(BugReportContext context, CancellationToken cancellationToken) =>
        ValueTask.FromResult<JsonNode?>(new JsonObject
        {
            ["selectedOrganisation"] = "org-42",
            ["featureFlags"] = new JsonArray("new-editor"),
            ["accessToken"] = "never-shown",
        });
}
