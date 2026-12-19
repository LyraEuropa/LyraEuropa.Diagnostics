// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Net.Http.Json;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using LyraEuropa.Diagnostics.RemoteAssistance;

namespace LyraEuropa.Diagnostics.Tests;

/// <summary>
/// Remote assistance end to end in a real ASP.NET Core host: the user generates a code, an assistant with the role
/// enters it, the user's browser sends its page, the assistant receives it masked over server-sent events, either side
/// stops, and every step is journaled. Authorization, the request header and the snapshot limits on the real endpoints.
/// </summary>
public sealed class RemoteAssistanceEndpointTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheWholeSession_CodeConsentLiveMaskedPageStopAndJournal()
    {
        await using var host = await AssistanceHost.StartAsync();
        using var alice = host.Client("alice");
        using var bob = host.Client("bob", roles: RemoteAssistanceDefaults.AssistantRole);

        var issued = await alice.IssueAsync();
        await using var userEvents = await EventReader.OpenAsync(alice, $"/remote-assistance/sessions/{issued.SessionId}/user-events");
        Assert.Equal("pending", (await userEvents.NextAsync<StatusEvent>("status")).State);

        var redeem = await bob.RedeemAsync(issued.Code);
        Assert.Equal(HttpStatusCode.OK, redeem.StatusCode);
        var started = (await redeem.Content.ReadFromJsonAsync<StartedSession>(Ct))!;
        Assert.Equal((issued.SessionId, "Name alice"), (started.SessionId, started.UserName));
        var watched = await userEvents.NextAsync<StatusEvent>("status");
        Assert.Equal(("active", "Name bob"), (watched.State, watched.ViewerName)); // the user's banner names the assistant

        await using var viewerEvents = await EventReader.OpenAsync(bob, $"/remote-assistance/sessions/{issued.SessionId}/viewer-events");
        Assert.Equal("active", (await viewerEvents.NextAsync<StatusEvent>("status")).State);
        var sent = await alice.PostAsync($"/remote-assistance/sessions/{issued.SessionId}/snapshot", SnapshotBody("hunter2"), Ct);
        Assert.Equal(HttpStatusCode.NoContent, sent.StatusCode);
        var page = await viewerEvents.NextAsync<PageEvent>("page");
        Assert.Contains("<h1>Checkout</h1>", page.Html, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", page.Html, StringComparison.Ordinal);
        Assert.Contains($"value=\"{PageSnapshotRenderer.Mask}\"", page.Html, StringComparison.Ordinal);
        Assert.Equal(("https://app.example/checkout", 1024, 768), (page.Url, page.Width, page.Height));
        Assert.Equal("active", (await viewerEvents.NextAsync<StatusEvent>("status")).State); // sent with the page

        var stop = await alice.PostAsync($"/remote-assistance/sessions/{issued.SessionId}/stop", null, Ct);
        Assert.Equal(HttpStatusCode.NoContent, stop.StatusCode);
        var ended = await viewerEvents.NextAsync<StatusEvent>("status");
        Assert.Equal(("ended", RemoteAssistanceJournalEntry.ReasonStoppedByUser), (ended.State, ended.Reason));
        Assert.Null(await viewerEvents.NextAsync()); // the stream closes once over
        Assert.Equal(HttpStatusCode.NotFound,
            (await alice.PostAsync($"/remote-assistance/sessions/{issued.SessionId}/snapshot", SnapshotBody("x"), Ct)).StatusCode);

        Assert.Equal(
            [RemoteAssistanceEvent.CodeIssued, RemoteAssistanceEvent.SessionStarted, RemoteAssistanceEvent.SessionEnded],
            host.Journal.Entries.Select(entry => entry.Event));
        Assert.All(host.Journal.Entries, entry => Assert.Equal(("alice", issued.SessionId), (entry.UserId, entry.SessionId)));
        Assert.Equal("bob", host.Journal.Of(RemoteAssistanceEvent.SessionEnded)[0].ViewerId);
    }

    [Fact]
    public async Task TheAssistant_StopsFromTheirSide_AndTheUsersBannerHearsIt()
    {
        await using var host = await AssistanceHost.StartAsync();
        using var alice = host.Client("alice");
        using var admin = host.Client("root", roles: RemoteAssistanceDefaults.AdminRole); // administrators are accepted too
        var issued = await alice.IssueAsync();
        Assert.Equal(HttpStatusCode.OK, (await admin.RedeemAsync(issued.Code)).StatusCode);
        await using var userEvents = await EventReader.OpenAsync(alice, $"/remote-assistance/sessions/{issued.SessionId}/user-events");
        Assert.Equal("active", (await userEvents.NextAsync<StatusEvent>("status")).State);

        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsync($"/remote-assistance/sessions/{issued.SessionId}/stop", null, Ct)).StatusCode);

        var ended = await userEvents.NextAsync<StatusEvent>("status");
        Assert.Equal(("ended", RemoteAssistanceJournalEntry.ReasonStoppedByViewer), (ended.State, ended.Reason));
    }

    [Fact]
    public async Task OnlyTheRole_EntersACode_OrOpensTheAssistantsPage()
    {
        await using var host = await AssistanceHost.StartAsync();
        using var alice = host.Client("alice");
        using var plain = host.Client("mallory", roles: "User");
        using var anonymous = host.Client(user: null);
        var issued = await alice.IssueAsync();

        Assert.Equal(HttpStatusCode.Forbidden, (await plain.RedeemAsync(issued.Code)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await plain.GetAsync("/remote-assistance/view", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.RedeemAsync(issued.Code)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsync("/remote-assistance/codes", null, Ct)).StatusCode);
        Assert.Empty(host.Journal.Of(RemoteAssistanceEvent.CodeRejected)); // refused before the code was even read
        Assert.Equal(HttpStatusCode.OK, (await host.Client("bob", roles: RemoteAssistanceDefaults.AssistantRole).RedeemAsync(issued.Code)).StatusCode);
    }

    [Fact]
    public async Task AHostPolicy_ReplacesTheDefaultRoles()
    {
        await using var host = await AssistanceHost.StartAsync(services: services => services.AddAuthorizationBuilder()
            .AddPolicy(RemoteAssistanceDefaults.ViewerPolicy, policy => policy.RequireRole("Helpdesk")));
        using var alice = host.Client("alice");
        var issued = await alice.IssueAsync();

        Assert.Equal(HttpStatusCode.Forbidden, (await host.Client("root", roles: RemoteAssistanceDefaults.AdminRole).RedeemAsync(issued.Code)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await host.Client("desk", roles: "Helpdesk").RedeemAsync(issued.Code)).StatusCode);
    }

    [Fact]
    public async Task ConfiguredRoles_AndTenants_AreEnforced()
    {
        await using var host = await AssistanceHost.StartAsync(options =>
        {
            options.ViewerRoles.Clear();
            options.ViewerRoles.Add("Support");
            options.TenantClaimType = "tenant";
        });
        using var alice = host.Client("alice", tenant: "acme");
        var issued = await alice.IssueAsync();

        Assert.Equal(HttpStatusCode.Forbidden, (await host.Client("root", roles: RemoteAssistanceDefaults.AdminRole, tenant: "acme").RedeemAsync(issued.Code)).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await host.Client("other", roles: "Support", tenant: "globex").RedeemAsync(issued.Code)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await host.Client("none", roles: "Support").RedeemAsync(issued.Code)).StatusCode); // no tenant
        Assert.Equal(HttpStatusCode.Forbidden, (await host.Client("bob").PostAsync("/remote-assistance/codes", null, Ct)).StatusCode); // no tenant
        Assert.Equal(HttpStatusCode.OK, (await host.Client("same", roles: "Support", tenant: "acme").RedeemAsync(issued.Code)).StatusCode);
    }

    [Fact]
    public async Task WrongCodes_AreLimited_OnTheEndpoint()
    {
        await using var host = await AssistanceHost.StartAsync(options => options.MaxFailedAttemptsPerViewer = 2);
        var issued = await host.Client("alice").IssueAsync();
        using var bob = host.Client("bob", roles: RemoteAssistanceDefaults.AssistantRole);
        var wrong = issued.Code == "000000" ? "000001" : "000000";

        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await bob.RedeemAsync(wrong)).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await bob.RedeemAsync("abc")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await bob.RedeemAsync(issued.Code)).StatusCode);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType,
            (await bob.PostAsync("/remote-assistance/redeem", new StringContent("code=1", Encoding.UTF8, "text/plain"), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await bob.PostAsync("/remote-assistance/redeem", new StringContent("{", Encoding.UTF8, "application/json"), Ct)).StatusCode);
    }

    [Fact]
    public async Task AUser_GeneratesALimitedNumberOfCodes_OnTheEndpoint()
    {
        await using var host = await AssistanceHost.StartAsync(options => { options.MaxCodesPerUser = 1; options.MaxPendingCodes = 1; });
        using var alice = host.Client("alice");

        await alice.IssueAsync();

        Assert.Equal(HttpStatusCode.TooManyRequests, (await alice.PostAsync("/remote-assistance/codes", null, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await host.Client("bob").PostAsync("/remote-assistance/codes", null, Ct)).StatusCode);
    }

    [Fact]
    public async Task EveryPost_NeedsTheRemoteAssistanceHeader()
    {
        await using var host = await AssistanceHost.StartAsync();
        using var alice = host.Client("alice", header: false);
        using var bob = host.Client("bob", roles: RemoteAssistanceDefaults.AssistantRole, header: false);

        Assert.Equal(HttpStatusCode.BadRequest, (await alice.PostAsync("/remote-assistance/codes", null, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await bob.RedeemAsync("123456")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await alice.PostAsync("/remote-assistance/sessions/x/stop", null, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await alice.PostAsync("/remote-assistance/sessions/x/snapshot", SnapshotBody("x"), Ct)).StatusCode);
        Assert.Empty(host.Journal.Entries);
    }

    [Fact]
    public async Task AnotherPerson_CannotHearStreamOrStopASession()
    {
        await using var host = await AssistanceHost.StartAsync();
        using var alice = host.Client("alice");
        using var bob = host.Client("bob", roles: RemoteAssistanceDefaults.AssistantRole);
        using var carol = host.Client("carol", roles: RemoteAssistanceDefaults.AssistantRole);
        var issued = await alice.IssueAsync();
        await bob.RedeemAsync(issued.Code);
        var session = $"/remote-assistance/sessions/{issued.SessionId}";

        Assert.Equal(HttpStatusCode.NotFound, (await carol.GetAsync($"{session}/viewer-events", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await carol.GetAsync($"{session}/user-events", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await carol.PostAsync($"{session}/snapshot", SnapshotBody("x"), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await carol.PostAsync($"{session}/stop", null, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await bob.PostAsync($"{session}/snapshot", SnapshotBody("x"), Ct)).StatusCode); // the assistant sends nothing
        Assert.Equal(HttpStatusCode.Forbidden, (await alice.GetAsync($"{session}/viewer-events", Ct)).StatusCode); // the user is no assistant
        Assert.Empty(host.Journal.Of(RemoteAssistanceEvent.SessionEnded));
    }

    [Fact]
    public async Task ThePage_IsRefusedBeforeTheCodeIsEntered_TooLarge_OrMalformed()
    {
        await using var host = await AssistanceHost.StartAsync(options => options.MaxSnapshotBytes = 16 * 1024);
        using var alice = host.Client("alice");
        var issued = await alice.IssueAsync();
        var snapshot = $"/remote-assistance/sessions/{issued.SessionId}/snapshot";

        Assert.Equal(HttpStatusCode.Conflict, (await alice.PostAsync(snapshot, SnapshotBody("x"), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await host.Client("root", roles: RemoteAssistanceDefaults.AdminRole).RedeemAsync(issued.Code)).StatusCode);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await alice.PostAsync(snapshot, SnapshotBody(new string('x', 20_000)), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await alice.PostAsync(snapshot, new StringContent("{\"nodes\":", Encoding.UTF8, "application/json"), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await alice.PostAsync(snapshot, new StringContent("{\"nodes\":[{\"p\":3,\"t\":\"p\"}]}", Encoding.UTF8, "application/json"), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await alice.PostAsync(snapshot, new StringContent("null", Encoding.UTF8, "application/json"), Ct)).StatusCode);
    }

    [Fact]
    public async Task ABodyWithoutLength_BeyondTheLimit_IsRefusedWhileRead()
    {
        await using var host = await AssistanceHost.StartAsync(options => options.MaxSnapshotBytes = 16 * 1024);
        using var alice = host.Client("alice");
        var issued = await alice.IssueAsync();
        Assert.Equal(HttpStatusCode.OK, (await host.Client("root", roles: RemoteAssistanceDefaults.AdminRole).RedeemAsync(issued.Code)).StatusCode);
        var body = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes(new string(' ', 40_000))));
        body.Headers.ContentLength = null;

        var response = await alice.PostAsync($"/remote-assistance/sessions/{issued.SessionId}/snapshot", body, Ct);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    [Theory]
    [InlineData("fr", "<title>Assistance à distance</title>")]
    [InlineData("en", "<title>Remote assistance</title>")]
    public async Task TheAssistantsPage_IsLockedDown_AndItsFrameHasNoPermission(string culture, string title)
    {
        await using var host = await AssistanceHost.StartAsync(pattern: "/support/assist", culture: culture);
        using var bob = host.Client("bob", roles: RemoteAssistanceDefaults.AssistantRole);

        var response = await bob.GetAsync("/support/assist/view", Ct);
        var html = await response.Content.ReadAsStringAsync(Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(RemoteAssistanceViewerPage.ContentSecurityPolicy, response.Headers.GetValues("Content-Security-Policy").Single());
        Assert.True(response.Headers.CacheControl is { NoStore: true });
        Assert.Contains("<iframe id=\"lyra-ra-frame\"", html, StringComparison.Ordinal);
        Assert.Contains("sandbox=\"\"", html, StringComparison.Ordinal);
        Assert.Contains("<script src=\"/support/assist/viewer.js\" defer></script>", html, StringComparison.Ordinal);
        Assert.Contains("pattern=\"[0-9]{6}\"", html, StringComparison.Ordinal);
        Assert.Contains($"<html lang=\"{culture}\">", html, StringComparison.Ordinal);
        Assert.Contains(title, html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheScripts_AreServedToEveryone_RevalidatedAndNeverStale()
    {
        await using var host = await AssistanceHost.StartAsync();
        using var anonymous = host.Client(user: null);

        var client = await anonymous.GetAsync("/remote-assistance/client.js", Ct);
        var viewer = await anonymous.GetAsync("/remote-assistance/viewer.js", Ct);
        var script = await client.Content.ReadAsStringAsync(Ct);

        Assert.Equal(HttpStatusCode.OK, client.StatusCode);
        Assert.Equal("text/javascript", client.Content.Headers.ContentType?.MediaType);
        Assert.True(client.Headers.CacheControl is { NoCache: true, NoStore: false });
        Assert.Contains("window.LyraRemoteAssistance", script, StringComparison.Ordinal);
        Assert.Contains("EventSource", await viewer.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.NotEqual(client.Headers.ETag, viewer.Headers.ETag);

        using var revalidate = new HttpRequestMessage(HttpMethod.Get, "/remote-assistance/client.js");
        revalidate.Headers.TryAddWithoutValidation("If-None-Match", $"\"other\", {client.Headers.ETag}");
        Assert.Equal(HttpStatusCode.NotModified, (await anonymous.SendAsync(revalidate, Ct)).StatusCode);
    }

    [Fact]
    public async Task WeakSettings_StopTheHostAtStartup()
    {
        var error = await Assert.ThrowsAsync<OptionsValidationException>(() => AssistanceHost.StartAsync(options => options.CodeLifetime = TimeSpan.FromDays(1)));

        Assert.Contains("CodeLifetime", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheConfigurationSection_IsRead_AndTheCodeHasTheLastWord()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration["LyraRemoteAssistance:MaxCodesPerUser"] = "3";
        builder.Configuration["LyraRemoteAssistance:MaxPendingCodes"] = "7";
        builder.Services.AddLyraRemoteAssistance(options => options.MaxPendingCodes = 9);
        builder.Services.AddLyraRemoteAssistance();
        await using var app = builder.Build();

        var options = app.Services.GetRequiredService<IOptions<RemoteAssistanceOptions>>().Value;

        Assert.Equal((3, 9), (options.MaxCodesPerUser, options.MaxPendingCodes));
        Assert.Single(builder.Services, descriptor => descriptor.ServiceType == typeof(RemoteAssistanceService));
    }

    [Fact]
    public void MappingWithoutTheServices_FailsAtStartup()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        var app = builder.Build();

        Assert.Throws<InvalidOperationException>(() => app.MapLyraRemoteAssistance());
    }

    /// <summary>A checkout page as the browser's script would send it, the password typed in clear as a modified
    /// script would: the server must mask it anyway.</summary>
    private static StringContent SnapshotBody(string password)
    {
        var snapshot = new
        {
            url = "https://app.example/checkout",
            title = "Checkout",
            width = 1024,
            height = 768,
            nodes = new object[]
            {
                new { p = -1, t = "body", a = new Dictionary<string, string>() },
                new { p = 0, t = "h1", a = new Dictionary<string, string>() },
                new { p = 1, x = "Checkout" },
                new { p = 0, t = "input", a = new Dictionary<string, string> { ["type"] = "password", ["value"] = password } },
            },
        };
        return new StringContent(System.Text.Json.JsonSerializer.Serialize(snapshot), Encoding.UTF8, "application/json");
    }
}
