// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using LyraEuropa.Diagnostics.BugReports;

namespace LyraEuropa.Diagnostics.Tests;

/// <summary>
/// The server side on a real ASP.NET Core test host: any signed-in user submits, only the admin policy reads; the
/// server adds its own state from the claims, the logs and the host's providers, redacts it all, stores it once.
/// </summary>
public sealed class BugReportEndpointTests : IAsyncDisposable
{
    /// <summary>A policy that names its authentication scheme.</summary>
    private const string SchemePolicy = "Test scheme";
    private readonly TempLogFolder _folder = new();
    private WebApplication? _app;
    private HttpClient? _client;

    /// <param name="submitPolicy">The policy named in <see cref="BugReportOptions.SubmitPolicy"/>.</param>
    /// <param name="noDefaultScheme">Two schemes and no default one: nothing to challenge by default.</param>
    private async Task<HttpClient> StartAsync(string? submitPolicy = null, bool noDefaultScheme = false)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        // The failures these tests provoke (a broken provider, a missing antiforgery token, an invalid option) are logged
        // on purpose; the tests read them through their own capture, the console of the test run stays clean.
        builder.Logging.ClearProviders();
        if (noDefaultScheme)
        {
            builder.Services.AddAuthentication()
                .AddScheme<AuthenticationSchemeOptions, TestAuth>(TestAuth.SchemeName, null)
                .AddScheme<AuthenticationSchemeOptions, TestAuth>("Other", null);
        }
        else
        {
            builder.Services.AddAuthentication(TestAuth.SchemeName).AddScheme<AuthenticationSchemeOptions, TestAuth>(TestAuth.SchemeName, null);
        }
        builder.Services.AddAuthorizationBuilder()
            .AddPolicy("Admin", policy => policy.RequireRole("Admin"))
            .AddPolicy(SchemePolicy, policy => policy.AddAuthenticationSchemes(TestAuth.SchemeName).RequireAuthenticatedUser());
        builder.Services.AddLyraBugReports(options =>
        {
            options.Directory = _folder.Path;
            options.AppName = "Tested app";
            options.AppVersion = "9.9.9";
            options.MaxScreenshotBytes = 1024;
            options.SubmitPolicy = submitPolicy;
        });
        builder.Services.AddSingleton<IBugReportStateProvider>(new State("good", new JsonObject { ["step"] = 3, ["apiKey"] = "k" }));
        builder.Services.AddSingleton<IBugReportStateProvider>(new State("broken", null));
        _app = builder.Build();
        _app.Use((context, next) =>
        {
            CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("fr-FR");
            return next(context);
        });
        _app.UseAuthentication();
        _app.UseAuthorization();
        _app.MapLyraBugReports("Admin");
        _app.MapGet("/fail", (ILogger<BugReportEndpointTests> logger) =>
        {
            logger.LogError("Failure while saving with token=abc");
            return Results.StatusCode(500);
        });
        await _app.StartAsync(TestContext.Current.CancellationToken);
        _client = _app.GetTestClient();
        return _client;
    }

    private static HttpRequestMessage Submit(string? user, Guid id, string description = "It broke", byte[]? png = null, bool marker = true, string? jsState = null, string? transcript = null)
    {
        var content = new MultipartFormDataContent();
        var json = $$"""
            {"reportId":"{{id}}","description":"{{description}}","voiceTranscript":{{(transcript is null ? "null" : $"\"{transcript}\"")}},
             "page":{"url":"https://app/page?token=secret1","title":"Page"},
             "jsState":{{jsState ?? """{"console":[{"message":"Bearer abcdefghijkl"}],"failedCalls":[{"traceparent":"00-0123456789abcdef0123456789abcdef-0123456789abcdef-01"}]}"""}}}
            """;
        var report = new ByteArrayContent(Encoding.UTF8.GetBytes(json));
        report.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        content.Add(report, "report", "report.json");
        if (png is not null)
        {
            var image = new ByteArrayContent(png);
            image.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            content.Add(image, "screenshot", "screenshot.png");
        }
        var request = new HttpRequestMessage(HttpMethod.Post, "/bugs/reports") { Content = content };
        if (user is not null)
            request.Headers.Add(TestAuth.Header, user);
        if (marker)
            request.Headers.Add("X-Lyra-Bug-Report", "1");
        return request;
    }

    private Task<HttpResponseMessage> SendAsync(HttpRequestMessage request) => _client!.SendAsync(request, TestContext.Current.CancellationToken);

    [Fact]
    public async Task ASignedInUser_SubmitsAReport_WithTheServersStateRedactedAndStored()
    {
        await StartAsync();
        var ct = TestContext.Current.CancellationToken;
        await _client!.GetAsync("/fail", ct);
        var id = Guid.NewGuid();

        var response = await SendAsync(Submit("User", id, "Saving failed with " + "eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxIn0.abcdefghij", BugReportSamples.Png()));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Contains(id.ToString(), await response.Content.ReadAsStringAsync(ct));
        var stored = await _app!.Services.GetRequiredService<IBugReportStore>().GetAsync(id, ct);
        Assert.NotNull(stored);
        var report = stored.Report;
        Assert.Equal("Tested app", report.AppName);
        Assert.Equal("9.9.9", report.AppVersion);
        Assert.Equal("id-User", report.User.Id);
        Assert.Equal("Name User", report.User.Name);
        Assert.Equal(["User"], report.User.Roles);
        Assert.Equal("Saving failed with [redacted]", report.Description);
        Assert.Equal("https://app/page?token=[redacted]", report.Page.Url);
        Assert.Equal("Bearer [redacted]", report.JsState["console"]![0]!["message"]!.GetValue<string>());
        Assert.True(stored.HasScreenshot);
        var state = report.DotnetState;
        Assert.Equal("fr-FR", state["culture"]!["uiCulture"]!.GetValue<string>());
        var logs = state["recentLogs"]!["entries"]!.AsArray();
        Assert.Contains(logs, entry => entry!["message"]!.GetValue<string>() == "Failure while saving with token=[redacted]");
        Assert.Equal(3, state["providers"]!["good"]!["step"]!.GetValue<int>());
        Assert.Equal(BugReportRedactor.Redacted, state["providers"]!["good"]!["apiKey"]!.GetValue<string>());
        Assert.Contains("InvalidOperationException", state["providers"]!["broken"]!["error"]!.GetValue<string>());
        Assert.Equal(BugReportForwardState.NotConfigured, stored.Forwarding.State);
    }

    [Fact]
    public async Task AReportWithoutScreenshot_IsStoredWithoutOne()
    {
        await StartAsync();
        var ct = TestContext.Current.CancellationToken;
        var id = Guid.NewGuid();

        Assert.Equal(HttpStatusCode.Created, (await SendAsync(Submit("User", id))).StatusCode);

        var stored = await _app!.Services.GetRequiredService<IBugReportStore>().GetAsync(id, ct);
        Assert.NotNull(stored);
        Assert.False(stored.HasScreenshot);
        Assert.Null(await _app.Services.GetRequiredService<IBugReportStore>().ReadScreenshotAsync(id, ct));
    }

    [Fact]
    public async Task TheSameReportTwice_IsStoredOnce_AndAnswered200()
    {
        await StartAsync();
        var id = Guid.NewGuid();

        Assert.Equal(HttpStatusCode.Created, (await SendAsync(Submit("User", id))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(Submit("User", id, "changed"))).StatusCode);

        var stored = await _app!.Services.GetRequiredService<IBugReportStore>().GetAsync(id, TestContext.Current.CancellationToken);
        Assert.Equal("It broke", stored!.Report.Description);
    }

    [Fact]
    public async Task AReportOnlyDictated_IsDescribedByItsTranscript()
    {
        await StartAsync();
        var id = Guid.NewGuid();

        Assert.Equal(HttpStatusCode.Created, (await SendAsync(Submit("User", id, description: " ", transcript: " the grid is empty "))).StatusCode);

        var stored = await _app!.Services.GetRequiredService<IBugReportStore>().GetAsync(id, TestContext.Current.CancellationToken);
        Assert.Equal("the grid is empty", stored!.Report.Description);
        Assert.Equal("the grid is empty", stored.Report.VoiceTranscript);
    }

    [Fact]
    public async Task InvalidSubmissions_AreRefused()
    {
        await StartAsync();

        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(Submit(null, Guid.NewGuid()))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(Submit("User", Guid.NewGuid(), marker: false))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(Submit("User", Guid.NewGuid(), description: " "))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(Submit("User", Guid.Empty))).StatusCode);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await SendAsync(Submit("User", Guid.NewGuid(), png: [1, 2, 3, 4, 5, 6, 7, 8, 9]))).StatusCode);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await SendAsync(Submit("User", Guid.NewGuid(), png: BugReportSamples.Png(2048)))).StatusCode);
        using var notMultipart = new HttpRequestMessage(HttpMethod.Post, "/bugs/reports") { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        notMultipart.Headers.Add(TestAuth.Header, "User");
        notMultipart.Headers.Add("X-Lyra-Bug-Report", "1");
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await SendAsync(notMultipart)).StatusCode);
        Assert.Empty(await _app!.Services.GetRequiredService<IBugReportStore>().ListAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AnOversizedChunkedBody_IsRefusedWith413_AndNothingIsStored()
    {
        await StartAsync();
        // Past the body limit (report 1 MiB + screenshot 1 KiB here + 64 KiB of headroom), sent without a Content-Length.
        using var request = Submit("User", Guid.NewGuid(), png: BugReportSamples.Png(2 * 1024 * 1024));
        request.Content = new Chunked(request.Content!);

        var response = await SendAsync(request);

        Assert.Null(request.Content.Headers.ContentLength);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Empty(await _app!.Services.GetRequiredService<IBugReportStore>().ListAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AChunkedBodyWithinTheLimit_IsAccepted()
    {
        await StartAsync();
        using var request = Submit("User", Guid.NewGuid(), png: BugReportSamples.Png());
        request.Content = new Chunked(request.Content!);

        Assert.Equal(HttpStatusCode.Created, (await SendAsync(request)).StatusCode);
    }

    [Fact]
    public async Task TheBodyLimit_CountsEveryRead_AndIsReadOnly()
    {
        var ct = TestContext.Current.CancellationToken;
        using var limited = new BugReportBodyLimit(new MemoryStream(new byte[10]), 8);
        var buffer = new byte[4];

        Assert.Equal(4, limited.Read(buffer, 0, 4));
        Assert.Equal(4, await limited.ReadAsync(buffer, 0, 4, ct));
        var tooLarge = await Assert.ThrowsAsync<BugReportBodyTooLargeException>(() => limited.ReadAsync(buffer, 0, 4, ct));
        Assert.Contains("8 bytes", tooLarge.Message);
        Assert.True(limited.CanRead);
        Assert.False(limited.CanSeek);
        Assert.False(limited.CanWrite);
        limited.Flush();
        Assert.Throws<NotSupportedException>(() => limited.Length);
        Assert.Throws<NotSupportedException>(() => limited.Position);
        Assert.Throws<NotSupportedException>(() => limited.Position = 0);
        Assert.Throws<NotSupportedException>(() => limited.Seek(0, SeekOrigin.Begin));
        Assert.Throws<NotSupportedException>(() => limited.SetLength(0));
        Assert.Throws<NotSupportedException>(() => limited.Write(buffer, 0, 1));
    }

    [Fact]
    public async Task TheBugsPages_AreForTheAdminPolicyOnly()
    {
        await StartAsync();
        var id = Guid.NewGuid();
        await SendAsync(Submit("User", id, png: BugReportSamples.Png()));

        foreach (var url in new[] { "/bugs", $"/bugs/{id}", $"/bugs/{id}/screenshot" })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await Get(url, null)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await Get(url, "User")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await Get(url, "Admin")).StatusCode);
        }
        using var status = new HttpRequestMessage(HttpMethod.Post, $"/bugs/{id}/status") { Content = new FormUrlEncodedContent([KeyValuePair.Create("status", "closed")]) };
        status.Headers.Add(TestAuth.Header, "User");
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(status)).StatusCode);
    }

    [Fact]
    public async Task TheAdmin_ListsReadsAndClosesAReport()
    {
        await StartAsync();
        var ct = TestContext.Current.CancellationToken;
        var id = Guid.NewGuid();
        await SendAsync(Submit("User", id, "Grid is empty", BugReportSamples.Png()));

        var list = await Html("/bugs");
        Assert.Contains("Grid is empty", list);
        Assert.Contains($"/bugs/{id:D}", list);
        var screenshot = await Get($"/bugs/{id}/screenshot", "Admin");
        Assert.Equal("image/png", screenshot.Content.Headers.ContentType!.MediaType);
        Assert.True(screenshot.Headers.CacheControl!.NoStore);
        Assert.Equal("nosniff", Assert.Single(screenshot.Headers.GetValues("X-Content-Type-Options")));

        var page = await Get($"/bugs/{id}", "Admin");
        var html = await page.Content.ReadAsStringAsync(ct);
        Assert.Contains("Name User", WebUtility.HtmlDecode(html));
        Assert.Contains("État du serveur", WebUtility.HtmlDecode(html));
        var token = Regex.Match(html, "name=\"__RequestVerificationToken\" value=\"([^\"]+)\"").Groups[1].Value;
        var cookie = page.Headers.GetValues("Set-Cookie").First().Split(';')[0];

        using var refused = new HttpRequestMessage(HttpMethod.Post, $"/bugs/{id}/status") { Content = new FormUrlEncodedContent([KeyValuePair.Create("status", "closed")]) };
        refused.Headers.Add(TestAuth.Header, "Admin");
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(refused)).StatusCode);

        using var post = new HttpRequestMessage(HttpMethod.Post, $"/bugs/{id}/status")
        {
            Content = new FormUrlEncodedContent([KeyValuePair.Create("status", "closed"), KeyValuePair.Create("__RequestVerificationToken", token)]),
        };
        post.Headers.Add(TestAuth.Header, "Admin");
        post.Headers.Add("Cookie", cookie);
        var saved = await SendAsync(post);
        Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        Assert.Equal($"/bugs/{id:D}?done=status", saved.Headers.Location!.ToString());

        Assert.DoesNotContain("Grid is empty", await Html("/bugs"));
        Assert.Contains("Grid is empty", await Html("/bugs?status=closed"));
        Assert.Contains("Grid is empty", await Html("/bugs?status=all"));
        Assert.Equal(HttpStatusCode.NotFound, (await Get($"/bugs/{Guid.NewGuid()}", "Admin")).StatusCode);
    }

    [Fact]
    public void Mapping_WithoutTheServices_FailsAtStartup()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        using var app = builder.Build();

        Assert.Throws<InvalidOperationException>(() => app.MapLyraBugReports("Admin"));
        Assert.Throws<ArgumentException>(() => app.MapLyraBugReports(" "));
    }

    [Fact]
    public void TraceIds_AreReadFromTheFailedCalls()
    {
        var state = JsonNode.Parse("""{"failedCalls":[{"traceparent":"00-abc-def-01","correlationId":"c1"},{"traceparent":"bad"},{}]}""")!.AsObject();

        Assert.Equal(["abc", "c1"], BugReportServerState.TraceIds(state).Order());
        Assert.Empty(BugReportServerState.TraceIds([]));
    }

    private async Task<HttpResponseMessage> Get(string url, string? user)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (user is not null)
            request.Headers.Add(TestAuth.Header, user);
        return await SendAsync(request);
    }

    private async Task<string> Html(string url)
    {
        var response = await Get(url, "Admin");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    public async ValueTask DisposeAsync()
    {
        _client?.Dispose();
        if (_app is not null)
            await _app.DisposeAsync();
        _folder.Dispose();
    }

    /// <summary>A signed-out user's 401 goes through the host's authentication challenge, so a scheme that announces
    /// itself (Negotiate, a bearer scheme) adds its <c>WWW-Authenticate</c> header; nothing is stored. With a policy
    /// that names its scheme, that scheme signs the user in and challenges.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData(SchemePolicy)]
    public async Task ASignedOutUser_Gets401_WithTheSchemesChallengeHeader(string? submitPolicy)
    {
        await StartAsync(submitPolicy);
        var id = Guid.NewGuid();
        Assert.Equal(HttpStatusCode.Created, (await SendAsync(Submit("User", id))).StatusCode);

        var response = await SendAsync(Submit(null, Guid.NewGuid()));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(TestAuth.Challenge, Assert.Single(response.Headers.WwwAuthenticate).ToString());
        Assert.Single(await _app!.Services.GetRequiredService<IBugReportStore>().ListAsync(TestContext.Current.CancellationToken));
    }
    /// <summary>A host with several schemes and no default one has nothing to challenge: a signed-out user still gets a
    /// plain 401, without a header, a redirect or a body, and nothing is stored.</summary>
    [Fact]
    public async Task WithoutADefaultChallengeScheme_ASignedOutUser_GetsAPlain401()
    {
        await StartAsync(noDefaultScheme: true);

        var response = await SendAsync(Submit(null, Guid.NewGuid()));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(response.Headers.WwwAuthenticate);
        Assert.Null(response.Headers.Location);
        Assert.Empty(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Empty(await _app!.Services.GetRequiredService<IBugReportStore>().ListAsync(TestContext.Current.CancellationToken));
    }

    private sealed class State(string name, JsonNode? state) : IBugReportStateProvider
    {
        public string Name => name;

        public ValueTask<JsonNode?> GetStateAsync(BugReportContext context, CancellationToken cancellationToken) =>
            state is null ? throw new InvalidOperationException("no state") : ValueTask.FromResult<JsonNode?>(state.DeepClone());
    }
}

/// <summary>Sends its inner content without a Content-Length, as a chunked body.</summary>
internal sealed class Chunked : HttpContent
{
    private readonly HttpContent _inner;

    public Chunked(HttpContent inner)
    {
        _inner = inner;
        foreach (var header in inner.Headers.Where(header => header.Key != "Content-Length"))
            Headers.TryAddWithoutValidation(header.Key, header.Value);
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => _inner.CopyToAsync(stream);

    protected override bool TryComputeLength(out long length)
    {
        length = 0;
        return false;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _inner.Dispose();
        base.Dispose(disposing);
    }
}

/// <summary>Signs the request in with the role named by the <see cref="Header"/> header; no header, no user.</summary>
internal sealed class TestAuth(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "Test";
    public const string Header = "X-Test-Role";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue(Header, out var role))
            return Task.FromResult(AuthenticateResult.NoResult());
        var identity = new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, "id-" + role), new Claim(ClaimTypes.Name, "Name " + role), new Claim(ClaimTypes.Role, role.ToString())], SchemeName);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
    }

    /// <summary>Answers 401 with the scheme's own <c>WWW-Authenticate</c> header, as Negotiate or a bearer scheme
    /// does.</summary>
    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers.Append("WWW-Authenticate", Challenge);
        return Task.CompletedTask;
    }

    public const string Challenge = "Test realm=\"bugs\"";
}
