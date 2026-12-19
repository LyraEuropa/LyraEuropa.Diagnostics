// SPDX-License-Identifier: EUPL-1.2
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using LyraEuropa.Diagnostics.Components;

namespace LyraEuropa.Diagnostics.BugReports;

/// <summary>
/// The administrators' pages of the bug reports: the list (<c>GET {pattern}?status=open|closed|all</c>), a report
/// (<c>GET {pattern}/{id}</c>), its screenshot (<c>GET {pattern}/{id}/screenshot</c>) and its status
/// (<c>POST {pattern}/{id}/status</c>, antiforgery checked here, answered with a redirect to the report).
/// </summary>
internal sealed class BugReportAdminHandlers(string pattern)
{
    private readonly string _base = "/" + pattern.Trim().Trim('/');

    private string Base(HttpContext context) => context.Request.PathBase.Add(new PathString(_base)).Value ?? _base;

    /// <summary>The list.</summary>
    public async Task<IResult> List(HttpContext context, IBugReportStore store)
    {
        var filter = context.Request.Query["status"].ToString() switch
        {
            "closed" => (BugReportStatus?)BugReportStatus.Closed,
            "all" => null,
            _ => BugReportStatus.Open,
        };
        var reports = (await store.ListAsync(context.RequestAborted))
            .Where(stored => filter is not { } status || stored.Status == status)
            .ToList();
        var model = new BugReportListModel(Base(context), filter, reports);
        return new RazorComponentResult<BugReportsPage>(new { Model = model });
    }

    /// <summary>One report.</summary>
    public async Task<IResult> Detail(HttpContext context, Guid id, IBugReportStore store, IAntiforgery antiforgery)
    {
        if (await store.GetAsync(id, context.RequestAborted) is not { } stored)
            return TypedResults.NotFound();
        var tokens = antiforgery.GetAndStoreTokens(context);
        var model = new BugReportDetailModel(Base(context), stored, tokens.FormFieldName, tokens.RequestToken ?? "",
            context.Request.Query["done"] == "status");
        return new RazorComponentResult<BugReportDetailPage>(new { Model = model });
    }

    /// <summary>The screenshot, as a PNG the browser must not sniff as anything else
    /// (<c>X-Content-Type-Options: nosniff</c>).</summary>
    public async Task<IResult> Screenshot(HttpContext context, Guid id, IBugReportStore store)
    {
        if (await store.ReadScreenshotAsync(id, context.RequestAborted) is not { } bytes)
            return TypedResults.NotFound();
        context.Response.Headers.XContentTypeOptions = "nosniff";
        return TypedResults.File(bytes, "image/png");
    }

    /// <summary>Sets the status from the form's <c>status</c> field (<c>open</c> or <c>closed</c>).</summary>
    public async Task<IResult> SetStatus(HttpContext context, Guid id, IBugReportStore store, IAntiforgery antiforgery)
    {
        if (!await antiforgery.IsRequestValidAsync(context))
            return TypedResults.BadRequest();
        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        var status = form["status"].ToString() switch
        {
            "open" => (BugReportStatus?)BugReportStatus.Open,
            "closed" => BugReportStatus.Closed,
            _ => null,
        };
        if (status is not { } value)
            return TypedResults.BadRequest();
        return await store.SetStatusAsync(id, value, context.RequestAborted)
            ? TypedResults.LocalRedirect($"{Base(context)}/{id:D}?done=status")
            : TypedResults.NotFound();
    }
}

/// <summary>What the list page shows.</summary>
/// <param name="Base">The pages' base address.</param>
/// <param name="Filter">The status shown, null for all.</param>
/// <param name="Reports">The reports, newest first.</param>
public sealed record BugReportListModel(string Base, BugReportStatus? Filter, IReadOnlyList<StoredBugReport> Reports);

/// <summary>What the report page shows.</summary>
/// <param name="Base">The pages' base address.</param>
/// <param name="Stored">The report.</param>
/// <param name="TokenField">The antiforgery field's name.</param>
/// <param name="Token">The antiforgery token.</param>
/// <param name="StatusSaved">Whether the status was just saved.</param>
public sealed record BugReportDetailModel(string Base, StoredBugReport Stored, string TokenField, string Token, bool StatusSaved);
