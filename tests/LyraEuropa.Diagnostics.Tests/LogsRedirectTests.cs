// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using Microsoft.AspNetCore.Builder;
using LyraEuropa.Diagnostics.Logs;

namespace LyraEuropa.Diagnostics.Tests;

/// <summary>The pages only ever redirect to a path of their own site, whatever path base the host runs them under.</summary>
public sealed class LogsRedirectTests : IDisposable
{
    private readonly TempLogFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("/logs/rules")]
    [InlineData("/logs/rules?done=added")]
    [InlineData("/base/logs/rules?purged=1&failed=0")]
    [InlineData("/")]
    public void ALocalPath_IsAccepted(string url) => Assert.True(LocalPath.IsLocal(url));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("https://evil.example")]
    [InlineData("http://evil.example/logs/rules")]
    [InlineData("//evil.example")]
    [InlineData("//evil.example/logs/rules")]
    [InlineData("/\\evil.example")]
    [InlineData("\\\\evil.example")]
    [InlineData("logs/rules")]
    [InlineData("/logs\r\nSet-Cookie: x=1")]
    [InlineData("/\tevil.example")]
    public void AnythingElse_IsRefused(string? url) => Assert.False(LocalPath.IsLocal(url));

    [Theory]
    [InlineData("//evil.example")]
    [InlineData("/\\evil.example")]
    public async Task ARuleChange_UnderAPathBaseThatLeavesTheSite_IsNotRedirected(string pathBase)
    {
        await using var host = await LogsHost.StartAsync(_folder.Path, beforeMap: app => app.Use((context, next) =>
        {
            context.Request.PathBase = pathBase;
            return next(context);
        }));

        var response = await host.PostWithTokenAsync("/logs/rules", ("action", "add"), ("pattern", "noise"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Null(response.Headers.Location);
    }

    [Fact]
    public async Task APurge_UnderAPathBaseThatLeavesTheSite_IsNotRedirected()
    {
        await using var host = await LogsHost.StartAsync(_folder.Path, beforeMap: app => app.Use((context, next) =>
        {
            context.Request.PathBase = "//evil.example";
            return next(context);
        }));

        var response = await host.PostWithTokenAsync("/logs/purge", ("days", "30"), ("confirm", "on"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Null(response.Headers.Location);
    }

    [Fact]
    public async Task ARuleChange_UnderALocalPathBase_RedirectsToItsRulesPage()
    {
        await using var host = await LogsHost.StartAsync(_folder.Path, beforeMap: app => app.Use((context, next) =>
        {
            context.Request.PathBase = "/base";
            return next(context);
        }));

        var response = await host.PostWithTokenAsync("/logs/rules", ("action", "add"), ("pattern", "noise"));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/base/logs/rules?done=added", response.Headers.Location?.OriginalString);
    }
}
