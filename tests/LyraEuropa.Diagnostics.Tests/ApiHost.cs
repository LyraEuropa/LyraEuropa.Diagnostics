// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LyraEuropa.Diagnostics.Tests;

/// <summary>
/// A real ASP.NET Core host of the JSON APIs, listening on a loopback port (Kestrel, not the test server), with cookie
/// authentication and an "Admin" policy, called over real HTTP.
/// </summary>
internal sealed class ApiHost : IAsyncDisposable
{
    public const string Policy = "Admin";

    private readonly WebApplication _app;
    private readonly HttpClientHandler _handler = new() { AllowAutoRedirect = false };

    private ApiHost(WebApplication app, WarningCapture warnings)
    {
        _app = app;
        Warnings = warnings;
        Client = new HttpClient(_handler) { BaseAddress = new Uri(app.Urls.First()) };
    }

    public HttpClient Client { get; }

    public WarningCapture Warnings { get; }

    public IServiceProvider Services => _app.Services;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static async Task<ApiHost> StartAsync(
        string directory, Action<LyraLogsApiOptions>? api = null, Action<WebApplicationBuilder>? configure = null,
        Action<LogsOptions>? logs = null, Action<WebApplication>? pipeline = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        // The address is this host's own: the .NET container images set a port in the environment, which would log a warning.
        builder.WebHost.UseSetting(WebHostDefaults.HttpPortsKey, "");
        builder.Logging.ClearProviders();
        var warnings = new WarningCapture();
        builder.Logging.AddProvider(warnings);
        builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(options => options.LoginPath = "/signin");
        builder.Services.AddAuthorizationBuilder().AddPolicy(Policy, policy => policy.RequireRole("Admin"));
        builder.Services.AddLyraPerformance();
        builder.Services.AddLyraLogs(options =>
        {
            options.Directory = directory;
            logs?.Invoke(options);
        });
        builder.Services.AddTestKeyRing();
        configure?.Invoke(builder);
        var app = builder.Build();
        app.UseAuthentication();
        pipeline?.Invoke(app);
        app.UseAuthorization();
        app.MapPost("/signin/{role}", async (HttpContext context, string role) =>
        {
            var identity = new ClaimsIdentity(
                [new Claim(ClaimTypes.Name, "Ada"), new Claim(ClaimTypes.Role, role)], CookieAuthenticationDefaults.AuthenticationScheme);
            await context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity));
        });
        app.MapGet("/orders/{id}", (string id) => Results.Text(id));
        app.MapLyraLogsApi(Policy, configure: api);
        app.MapLyraPerformanceApi(Policy);
        await app.StartAsync(Ct);
        return new ApiHost(app, warnings);
    }

    public async Task SignInAsync(string role = "Admin")
    {
        var response = await Client.PostAsync($"/signin/{role}", content: null, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    /// <summary>A <c>GET</c> that must answer 200, as JSON.</summary>
    public async Task<JsonElement> GetAsync(string url)
    {
        var response = await Client.GetAsync(url, Ct);
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"GET {url}: {(int)response.StatusCode} {body}{Warnings.Describe()}");
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString(), StringComparison.Ordinal);
        return JsonDocument.Parse(body).RootElement;
    }

    /// <summary>A refusal: its status and its <c>code</c>.</summary>
    public async Task AssertRefusedAsync(HttpStatusCode status, string code, string url)
    {
        var response = await Client.GetAsync(url, Ct);
        await AssertRefusalAsync(response, status, code, url);
    }

    public async Task AssertRefusalAsync(HttpResponseMessage response, HttpStatusCode status, string code, string what)
    {
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.StatusCode == status, $"{what}: {(int)response.StatusCode} {body}{Warnings.Describe()}");
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(code, JsonDocument.Parse(body).RootElement.GetProperty("code").GetString());
    }

    /// <summary>A write with the token of <c>GET /api/logs/antiforgery</c>, its cookie kept by the client.</summary>
    public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, object? body = null, HttpContent? content = null)
    {
        var token = await GetAsync("/api/logs/antiforgery");
        using var request = new HttpRequestMessage(method, url) { Content = content ?? (body is null ? null : JsonContent.Create(body)) };
        request.Headers.Add(token.GetProperty("headerName").GetString()!, token.GetProperty("token").GetString());
        return await Client.SendAsync(request, Ct);
    }

    public async ValueTask DisposeAsync()
    {
        // With the result of the test, passed or not: an unexpected answer then says what the host met.
        if (Warnings.Events.Count > 0)
            TestContext.Current.TestOutputHelper?.WriteLine(Warnings.Describe());
        Client.Dispose();
        _handler.Dispose();
        await _app.DisposeAsync();
    }
}
