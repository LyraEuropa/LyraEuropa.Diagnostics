// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using LyraEuropa.Diagnostics.BugReports;

namespace LyraEuropa.Diagnostics.Tests;

/// <summary>
/// A host that also reads its log files and measures its requests: the report carries their warning lines and the
/// performance figures; and the edges of the submission and of the admin pages.
/// </summary>
public sealed class BugReportHostStateTests : IAsyncDisposable
{
    private readonly TempLogFolder _reports = new();
    private readonly TempLogFolder _logs = new();
    private WebApplication? _app;
    private HttpClient? _client;

    private async Task StartAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthentication(TestAuth.SchemeName).AddScheme<AuthenticationSchemeOptions, TestAuth>(TestAuth.SchemeName, null);
        builder.Services.AddAuthorizationBuilder().AddPolicy("Admin", policy => policy.RequireRole("Admin"));
        builder.Services.AddLyraLogs(options => options.Directory = _logs.Path);
        builder.Services.AddLyraPerformance();
        builder.Services.AddLyraBugReports(options =>
        {
            options.Directory = _reports.Path;
            options.MaxReportBytes = 4096;
            options.MaxScreenshotBytes = 1024;
        });
        _app = builder.Build();
        _app.Use((context, next) =>
        {
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo("fr-FR");
            return next(context);
        });
        _app.UseAuthentication();
        _app.UseAuthorization();
        _app.MapLyraBugReports("Admin", "/admin/bugs");
        _app.MapGet("/ping", () => "pong");
        await _app.StartAsync(TestContext.Current.CancellationToken);
        _client = _app.GetTestClient();
    }

    private Task<HttpResponseMessage> SendAsync(HttpRequestMessage request) => _client!.SendAsync(request, TestContext.Current.CancellationToken);

    private static HttpRequestMessage Post(HttpContent content, string role = "User")
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/admin/bugs/reports") { Content = content };
        request.Headers.Add(TestAuth.Header, role);
        request.Headers.Add("X-Lyra-Bug-Report", "1");
        return request;
    }

    [Fact]
    public async Task TheReport_CarriesTheLogFileWarnings_AndThePerformanceFigures_AndAcceptsTheReportAsAFormField()
    {
        _logs.Write("app.json", [
            Clef.Line(DateTimeOffset.UtcNow.AddMinutes(-1), "Disk almost full", level: "Warning", category: "Storage"),
            Clef.Line(DateTimeOffset.UtcNow.AddMinutes(-1), "Routine", category: "Storage"),
        ]);
        await StartAsync();
        var ct = TestContext.Current.CancellationToken;
        await _client!.GetAsync("/ping", ct);
        var id = Guid.NewGuid();
        var form = new MultipartFormDataContent
        {
            { new StringContent($"{{\"reportId\":\"{id}\",\"description\":\"Slow\",\"page\":{{\"url\":\"/x\",\"title\":\"X\"}}}}"), "report" },
        };

        var response = await SendAsync(Post(form));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var state = (await _app!.Services.GetRequiredService<IBugReportStore>().GetAsync(id, ct))!.Report.DotnetState;
        var lines = state["logFiles"]!["entries"]!.AsArray();
        Assert.Equal("Disk almost full", Assert.Single(lines)!["message"]!.GetValue<string>());
        Assert.NotNull(state["performance"]!["routes"]);
        Assert.Null(state["providers"]);
    }

    [Fact]
    public async Task TheSubmission_RefusesTooLargeBodiesAndMissingReports()
    {
        await StartAsync();

        var tooLarge = new ByteArrayContent(new byte[80_000]);
        tooLarge.Headers.ContentType = MediaTypeHeaderValue.Parse("multipart/form-data; boundary=x");
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await SendAsync(Post(tooLarge))).StatusCode);

        var bigReport = new MultipartFormDataContent { { new StringContent(new string('a', 4500)), "report" } };
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await SendAsync(Post(bigReport))).StatusCode);

        var noReport = new MultipartFormDataContent { { new StringContent("x"), "other" } };
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(Post(noReport))).StatusCode);

        var notJson = new MultipartFormDataContent { { new StringContent("{ nope"), "report" } };
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(Post(notJson))).StatusCode);

        var malformed = new ByteArrayContent(Encoding.ASCII.GetBytes("--x\r\nbroken"));
        malformed.Headers.ContentType = MediaTypeHeaderValue.Parse("multipart/form-data; boundary=x");
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(Post(malformed))).StatusCode);
    }

    [Fact]
    public async Task TheReportPage_ShowsTheOutboxState_AndTheStatusPostRefusesAnUnknownValueOrReport()
    {
        await StartAsync();
        var ct = TestContext.Current.CancellationToken;
        var store = _app!.Services.GetRequiredService<IBugReportStore>();
        var report = BugReportSamples.Report() with { VoiceTranscript = "spoken words" };
        await store.AddAsync(report, null, new BugReportForwarding
        {
            State = BugReportForwardState.Pending, Attempts = 2, NextAttemptAt = BugReportSamples.Noon, LastError = "The collector answered 503",
        }, ct);
        var sent = BugReportSamples.Report();
        await store.AddAsync(sent, null, new BugReportForwarding { State = BugReportForwardState.Sent, Attempts = 1, RemoteId = "c-77" }, ct);
        var failed = BugReportSamples.Report();
        await store.AddAsync(failed, null, new BugReportForwarding { State = BugReportForwardState.Failed, Attempts = 1, LastError = "401" }, ct);

        var page = await Html($"/admin/bugs/{report.ReportId}");
        Assert.Contains("The collector answered 503", page);
        Assert.Contains("spoken words", page);
        Assert.Contains("En attente", page);
        Assert.Contains("c-77", await Html($"/admin/bugs/{sent.ReportId}"));
        Assert.Contains("Refusé", await Html($"/admin/bugs/{failed.ReportId}"));
        Assert.Contains("Aucune capture.", page);

        var form = await Get($"/admin/bugs/{report.ReportId}");
        var html = await form.Content.ReadAsStringAsync(ct);
        var token = System.Text.RegularExpressions.Regex.Match(html, "name=\"__RequestVerificationToken\" value=\"([^\"]+)\"").Groups[1].Value;
        var cookie = form.Headers.GetValues("Set-Cookie").First().Split(';')[0];
        Assert.Equal(HttpStatusCode.BadRequest, (await PostStatus(report.ReportId, "maybe", token, cookie)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await PostStatus(Guid.NewGuid(), "closed", token, cookie)).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await PostStatus(report.ReportId, "open", token, cookie)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Get($"/admin/bugs/{report.ReportId}/screenshot")).StatusCode);
    }

    private async Task<HttpResponseMessage> PostStatus(Guid id, string status, string token, string cookie)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/admin/bugs/{id}/status")
        {
            Content = new FormUrlEncodedContent([KeyValuePair.Create("status", status), KeyValuePair.Create("__RequestVerificationToken", token)]),
        };
        request.Headers.Add(TestAuth.Header, "Admin");
        request.Headers.Add("Cookie", cookie);
        return await SendAsync(request);
    }

    private async Task<HttpResponseMessage> Get(string url)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add(TestAuth.Header, "Admin");
        return await SendAsync(request);
    }

    private async Task<string> Html(string url)
    {
        var response = await Get(url);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    public async ValueTask DisposeAsync()
    {
        _client?.Dispose();
        if (_app is not null)
            await _app.DisposeAsync();
        _reports.Dispose();
        _logs.Dispose();
    }
}
