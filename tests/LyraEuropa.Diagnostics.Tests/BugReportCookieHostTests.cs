// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using LyraEuropa.Diagnostics.BugReports;

namespace LyraEuropa.Diagnostics.Tests;

/// <summary>
/// The submit endpoint on a host with real cookie authentication and a sign-in page (<c>LoginPath</c>), as most hosts
/// and the sample have: a signed-out user gets 401, never the redirect to the sign-in page that a browser's fetch
/// follows into a 200 HTML page the dialog would read as "sent"; a signed-in user's cookie submits; the
/// administrators' pages still send a signed-out visitor to the sign-in page.
/// </summary>
public sealed class BugReportCookieHostTests : IAsyncDisposable
{
    private readonly TempLogFolder _folder = new();
    private WebApplication? _app;
    private HttpClient? _client;

    /// <param name="fallback">Whether the host requires a signed-in user on every endpoint without its own
    /// authorization (a fallback policy).</param>
    /// <param name="groupPolicy">A policy the host adds to the whole route group the bug reports return.</param>
    /// <param name="fallbackRole">A role the fallback policy requires besides a signed-in user.</param>
    /// <param name="submitPolicy">The policy named in <see cref="BugReportOptions.SubmitPolicy"/>.</param>
    private async Task StartAsync(bool fallback = false, string? groupPolicy = null, string? fallbackRole = null, string? submitPolicy = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(options => options.LoginPath = "/signin");
        var authorization = builder.Services.AddAuthorizationBuilder().AddPolicy("Admin", policy => policy.RequireRole("Admin"));
        if (fallback)
            authorization.SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());
        if (fallbackRole is not null)
            authorization.SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireRole(fallbackRole).Build());
        builder.Services.AddLyraBugReports(options =>
        {
            options.Directory = _folder.Path;
            options.SubmitPolicy = submitPolicy;
        });
        _app = builder.Build();
        _app.UseAuthentication();
        _app.UseAuthorization();
        _app.MapGet("/signin", () => Results.Content("<!DOCTYPE html><title>Sign in</title>", "text/html")).AllowAnonymous();
        _app.MapPost("/test-signin/{role}", async (HttpContext context, string role) =>
        {
            var identity = new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "u-" + role), new Claim(ClaimTypes.Name, role), new Claim(ClaimTypes.Role, role)],
                CookieAuthenticationDefaults.AuthenticationScheme);
            await context.SignInAsync(new ClaimsPrincipal(identity));
            return Results.NoContent();
        }).AllowAnonymous();
        var group = _app.MapLyraBugReports("Admin");
        if (groupPolicy is not null)
            group.RequireAuthorization(groupPolicy);
        await _app.StartAsync(TestContext.Current.CancellationToken);
        _client = _app.GetTestClient();
    }

    private async Task<string> SignInAsync(string role)
    {
        var response = await _client!.PostAsync("/test-signin/" + role, null, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        return string.Join("; ", response.Headers.GetValues("Set-Cookie").Select(cookie => cookie.Split(';')[0]));
    }

    private Task<HttpResponseMessage> SubmitAsync(Guid id, string? cookie)
    {
        var content = new MultipartFormDataContent();
        var report = new ByteArrayContent(Encoding.UTF8.GetBytes($$$"""{"reportId":"{{{id}}}","description":"It broke","page":{"url":"/","title":"Home"},"jsState":{}}"""));
        report.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        content.Add(report, "report", "report.json");
        var request = new HttpRequestMessage(HttpMethod.Post, "/bugs/reports") { Content = content };
        request.Headers.Add("X-Lyra-Bug-Report", "1");
        if (cookie is not null)
            request.Headers.Add("Cookie", cookie);
        return _client!.SendAsync(request, TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(false, "Admin")]
    public async Task ASignedOutUser_Gets401_NotTheSignInRedirect_AndNothingIsStored(bool fallback, string? groupPolicy)
    {
        await StartAsync(fallback, groupPolicy);
        var ct = TestContext.Current.CancellationToken;

        var response = await SubmitAsync(Guid.NewGuid(), cookie: null);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Null(response.Headers.Location);
        Assert.Empty(await _app!.Services.GetRequiredService<IBugReportStore>().ListAsync(ct));
    }

    [Fact]
    public async Task ASignedInUser_SubmitsWithTheCookie()
    {
        await StartAsync(fallback: true);
        var ct = TestContext.Current.CancellationToken;
        var cookie = await SignInAsync("User");
        var id = Guid.NewGuid();

        var response = await SubmitAsync(id, cookie);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Contains(id.ToString(), await response.Content.ReadAsStringAsync(ct));
        var stored = await _app!.Services.GetRequiredService<IBugReportStore>().GetAsync(id, ct);
        Assert.Equal("u-User", stored!.Report.User.Id);
    }

    /// <summary>The host's policy still applies to the submit endpoint, evaluated by the endpoint itself: a signed-in
    /// user it refuses gets 403 and nothing is stored, a user it accepts submits. The policy is, in this order, the
    /// one named in <see cref="BugReportOptions.SubmitPolicy"/>, the one the host put on the route group, the fallback
    /// policy.</summary>
    [Theory]
    [InlineData("group")]
    [InlineData("fallback")]
    [InlineData("option")]
    public async Task ASignedInUser_TheHostsPolicyRefuses_Gets403_AndOneItAccepts_Submits(string where)
    {
        await StartAsync(
            fallback: false,
            groupPolicy: where == "group" ? "Admin" : null,
            fallbackRole: where == "fallback" ? "Admin" : null,
            submitPolicy: where == "option" ? "Admin" : null);
        var ct = TestContext.Current.CancellationToken;
        var store = _app!.Services.GetRequiredService<IBugReportStore>();

        var refused = await SubmitAsync(Guid.NewGuid(), await SignInAsync("User"));

        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Null(refused.Headers.Location);
        Assert.Empty(await store.ListAsync(ct));

        var id = Guid.NewGuid();
        var accepted = await SubmitAsync(id, await SignInAsync("Admin"));

        Assert.Equal(HttpStatusCode.Created, accepted.StatusCode);
        Assert.NotNull(await store.GetAsync(id, ct));
        Assert.Equal(HttpStatusCode.Unauthorized, (await SubmitAsync(Guid.NewGuid(), cookie: null)).StatusCode);
    }

    /// <summary>The option names a policy the host never registered: the host refuses to start, naming the setting,
    /// rather than failing at the first report.</summary>
    [Fact]
    public async Task AnUnknownSubmitPolicy_StopsTheStart_NamingTheSetting()
    {
        var error = await Assert.ThrowsAsync<Microsoft.Extensions.Options.OptionsValidationException>(() => StartAsync(submitPolicy: "Nobody"));

        Assert.Contains("LyraBugReports:SubmitPolicy 'Nobody'", error.Message, StringComparison.Ordinal);
    }
    /// <summary>A host whose authorization policy provider is scoped, with scope validation on, can still check its
    /// submit policy at start: the check asks the provider inside a scope of its own, not from the root provider that
    /// refuses a scoped service, and still refuses a name the provider does not know.</summary>
    [Theory]
    [InlineData("Admin", true)]
    [InlineData("Nobody", false)]
    public void AScopedPolicyProvider_IsAskedInAScope_WhenTheOptionsAreChecked(string submitPolicy, bool valid)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<Microsoft.Extensions.Configuration.IConfiguration>(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
        services.AddAuthorizationBuilder().AddPolicy("Admin", policy => policy.RequireRole("Admin"));
        services.AddScoped<IAuthorizationPolicyProvider, ScopedPolicyProvider>();
        services.AddLyraBugReports(options =>
        {
            options.Directory = _folder.Path;
            options.SubmitPolicy = submitPolicy;
        });
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        var check = () => provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<BugReportOptions>>().Value;

        if (valid)
        {
            Assert.Equal("Admin", check().SubmitPolicy);
            return;
        }
        var error = Assert.Throws<Microsoft.Extensions.Options.OptionsValidationException>(check);
        Assert.Contains("LyraBugReports:SubmitPolicy 'Nobody'", error.Message, StringComparison.Ordinal);
    }
    private sealed class ScopedPolicyProvider(Microsoft.Extensions.Options.IOptions<AuthorizationOptions> options) : DefaultAuthorizationPolicyProvider(options);
    [Fact]
    public async Task TheAdministratorsPages_StillSendASignedOutVisitorToTheSignInPage()
    {
        await StartAsync();

        var response = await _client!.GetAsync("/bugs", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.StartsWith("http://localhost/signin", response.Headers.Location!.ToString(), StringComparison.Ordinal);
    }

    public async ValueTask DisposeAsync()
    {
        _client?.Dispose();
        if (_app is not null)
            await _app.DisposeAsync();
        _folder.Dispose();
    }
}
