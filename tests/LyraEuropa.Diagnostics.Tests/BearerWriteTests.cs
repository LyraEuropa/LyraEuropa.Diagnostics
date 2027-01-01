// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.BearerToken;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace LyraEuropa.Diagnostics.Tests;

/// <summary>
/// Who may write without the antiforgery token: a caller whom the bearer token of the <c>Authorization</c> header
/// authenticated, and nobody a cookie did, whatever the header says. Over real HTTP, with the cookie and bearer handlers
/// of ASP.NET Core and the ways a host combines them. The purge only ever runs on a temporary <c>zz-</c> folder.
/// </summary>
public sealed class BearerWriteTests : IDisposable
{
    private const string Cookie = CookieAuthenticationDefaults.AuthenticationScheme;
    private const string Bearer = BearerTokenDefaults.AuthenticationScheme;
    private const string TokenCookie = "zz-token";

    private static readonly (string Method, string Url)[] Writes =
    [
        ("POST", "/api/logs/rules"), ("PUT", "/api/logs/rules/1"), ("PUT", "/api/logs/rules/1/enabled"),
        ("POST", "/api/logs/purge"), ("DELETE", "/api/logs/rules/1"),
    ];

    private readonly TempLogFolder _folder = new("zz-bearer-");

    public void Dispose() => _folder.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>How the host tells who is calling.</summary>
    public enum Host
    {
        /// <summary>Cookie by default, the other scheme registered and used by nothing.</summary>
        CookieByDefault,

        /// <summary>Bearer by default.</summary>
        BearerByDefault,

        /// <summary>A default scheme that forwards to the bearer one when the header is there, to the cookie otherwise.</summary>
        ChosenByHeader,

        /// <summary>A policy that names both schemes and merges their users.</summary>
        BothInThePolicy,

        /// <summary>Bearer by default, the token being read from a cookie when there is one.</summary>
        TokenInACookie,

        /// <summary>Bearer by default, then a middleware that replaces the user by the one of the cookie.</summary>
        UserReplacedByTheCookie,
    }

    private async Task<ApiHost> StartAsync(Host kind)
    {
        _folder.Write("app-old.json", [Clef.Line(Clef.Noon, "Old noise")], DateTime.UtcNow.AddDays(-10));
        _folder.Write("app-new.json", [Clef.Line(Clef.Noon, "Recent noise")]);
        return await ApiHost.StartAsync(
            _folder.Path,
            configure: builder =>
            {
                builder.Services.AddAuthentication().AddBearerToken(options =>
                {
                    if (kind == Host.TokenInACookie)
                        options.Events.OnMessageReceived = received =>
                        {
                            received.Token = received.Request.Cookies[TokenCookie];
                            return Task.CompletedTask;
                        };
                }).AddPolicyScheme("Chosen", null, options => options.ForwardDefaultSelector =
                    context => context.Request.Headers.Authorization.Count > 0 ? Bearer : Cookie);
                builder.Services.PostConfigure<AuthenticationOptions>(options => options.DefaultScheme = kind switch
                {
                    Host.CookieByDefault or Host.BothInThePolicy => Cookie,
                    Host.ChosenByHeader => "Chosen",
                    _ => Bearer,
                });
                if (kind == Host.BothInThePolicy)
                    builder.Services.AddAuthorizationBuilder().AddPolicy(ApiHost.Policy,
                        policy => policy.AddAuthenticationSchemes(Cookie, Bearer).RequireRole("Admin"));
            },
            pipeline: app =>
            {
                app.MapPost("/token/{name}", (string name) => TypedResults.SignIn(
                    new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, name), new Claim(ClaimTypes.Role, "Admin")], Bearer)),
                    authenticationScheme: Bearer));
                if (kind == Host.UserReplacedByTheCookie)
                    app.Use(async (context, next) =>
                    {
                        if (await context.AuthenticateAsync(Cookie) is { Succeeded: true } found)
                            context.User = found.Principal;
                        await next(context);
                    });
            });
    }

    private static async Task<string> TokenAsync(ApiHost host, string name = "Bea")
    {
        var response = await host.Client.PostAsync($"/token/{name}", content: null, Ct);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement.GetProperty("accessToken").GetString()!;
    }

    private static async Task<HttpResponseMessage> WriteAsync(ApiHost host, string? bearer, string method = "POST", string url = "/api/logs/rules", string? cookie = null)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), url)
        {
            Content = method == "DELETE" ? null
                : new StringContent(url.EndsWith("purge", StringComparison.Ordinal) ? """{"days":1,"confirmed":true}"""
                    : url.EndsWith("enabled", StringComparison.Ordinal) ? """{"enabled":true}""" : """{"pattern":"noise","enabled":true}""", Encoding.UTF8, "application/json"),
        };
        if (bearer is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (cookie is not null)
            request.Headers.Add("Cookie", $"{TokenCookie}={cookie}");
        return await host.Client.SendAsync(request, Ct);
    }

    private async Task RefusedAsync(ApiHost host, HttpResponseMessage response, string what)
    {
        await host.AssertRefusalAsync(response, HttpStatusCode.BadRequest, "antiforgery", what);
        Assert.False(File.Exists(_folder.File(LogsOptions.DefaultRulesFile)), what);
        Assert.True(File.Exists(_folder.File("app-old.json")), what);
    }

    [Theory]
    [InlineData(Host.BearerByDefault)]
    [InlineData(Host.ChosenByHeader)]
    [InlineData(Host.BothInThePolicy)]
    public async Task ABearerTokenAlone_WritesWithoutAntiforgery(Host kind)
    {
        await using var host = await StartAsync(kind);
        var token = await TokenAsync(host);

        foreach (var (method, url) in Writes)
        {
            var response = await WriteAsync(host, token, method, url);
            Assert.True(response.IsSuccessStatusCode, $"{method} {url}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync(Ct)}");
        }

        Assert.False(File.Exists(_folder.File("app-old.json")));
        Assert.True(File.Exists(_folder.File("app-new.json")));
        Assert.Empty(host.Warnings.Events);
    }

    [Theory]
    [InlineData(Host.CookieByDefault)]
    [InlineData(Host.ChosenByHeader)]
    [InlineData(Host.BothInThePolicy)]
    public async Task ACookieAlone_StillNeedsAntiforgery(Host kind)
    {
        await using var host = await StartAsync(kind);
        await host.SignInAsync();

        foreach (var (method, url) in Writes)
            await RefusedAsync(host, await WriteAsync(host, bearer: null, method, url), $"{method} {url}");

        Assert.Equal(HttpStatusCode.Created, (await host.SendAsync(HttpMethod.Post, "/api/logs/rules", new { pattern = "noise" })).StatusCode);
    }

    [Theory]
    [InlineData(Host.CookieByDefault)]
    [InlineData(Host.BothInThePolicy)]
    [InlineData(Host.UserReplacedByTheCookie)]
    public async Task ACookieAndAValidBearerToken_StillNeedAntiforgery_WhenTheCookieGivesTheUser(Host kind)
    {
        await using var host = await StartAsync(kind);
        var token = await TokenAsync(host);
        await host.SignInAsync();

        await RefusedAsync(host, await WriteAsync(host, token), kind.ToString());
    }

    // The cookie travels too, but the scheme that answered never looked at it.
    [Theory]
    [InlineData(Host.BearerByDefault)]
    [InlineData(Host.ChosenByHeader)]
    public async Task ACookieBesideABearerTokenThatGivesTheUser_ChangesNothing(Host kind)
    {
        await using var host = await StartAsync(kind);
        var token = await TokenAsync(host);
        await host.SignInAsync();

        Assert.Equal(HttpStatusCode.Created, (await WriteAsync(host, token)).StatusCode);
    }

    [Theory]
    [InlineData(Host.CookieByDefault)]
    [InlineData(Host.BothInThePolicy)]
    public async Task AFalseHeaderBesideACookie_StillNeedsAntiforgery(Host kind)
    {
        await using var host = await StartAsync(kind);
        await host.SignInAsync();

        await RefusedAsync(host, await WriteAsync(host, "zz-false"), kind.ToString());
    }

    [Fact]
    public async Task ATokenReadFromACookie_StillNeedsAntiforgery_WhateverTheHeaderSays()
    {
        await using var host = await StartAsync(Host.TokenInACookie);
        var ada = await TokenAsync(host, "Ada");
        var bea = await TokenAsync(host);

        await RefusedAsync(host, await WriteAsync(host, bearer: null, cookie: ada), "no header");
        await RefusedAsync(host, await WriteAsync(host, "zz-false", cookie: ada), "a false header");
        await RefusedAsync(host, await WriteAsync(host, bea, cookie: ada), "the token of someone else");
        Assert.Equal(HttpStatusCode.Created, (await WriteAsync(host, bea)).StatusCode);
    }

    [Theory]
    [InlineData(Host.CookieByDefault)]
    [InlineData(Host.BearerByDefault)]
    [InlineData(Host.ChosenByHeader)]
    [InlineData(Host.BothInThePolicy)]
    public async Task WithoutAuthentication_NothingIsWritten(Host kind)
    {
        await using var host = await StartAsync(kind);

        foreach (var bearer in new[] { null, "zz-false" })
        {
            foreach (var (method, url) in Writes)
                Assert.Equal(HttpStatusCode.Unauthorized, (await WriteAsync(host, bearer, method, url)).StatusCode);
        }

        Assert.False(File.Exists(_folder.File(LogsOptions.DefaultRulesFile)));
        Assert.True(File.Exists(_folder.File("app-old.json")));
    }
}
