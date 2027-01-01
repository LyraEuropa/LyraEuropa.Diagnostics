// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using LyraEuropa.Diagnostics.RemoteAssistance;

namespace LyraEuropa.Diagnostics.Tests;

/// <summary>
/// Remote assistance end to end in a real ASP.NET Core host: the user generates a code, an assistant with the role
/// enters it, the user's browser sends its page, the assistant's browser asks for it and receives it masked, either side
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
        Assert.Equal("active", (await viewerEvents.NextAsync<StatusEvent>("status")).State); // tells that there is a page to ask for
        var page = (await bob.WholePageAsync(issued.SessionId)).Page;
        Assert.Contains("<h1>Checkout</h1>", page.Html, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", page.Html, StringComparison.Ordinal);
        Assert.Contains($"value=\"{PageSnapshotRenderer.Mask}\"", page.Html, StringComparison.Ordinal);
        Assert.Equal(("https://app.example/checkout", 1024, 768), (page.Url, page.Width, page.Height));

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
        Assert.Equal(HttpStatusCode.BadRequest, (await alice.PostAsync("/remote-assistance/sessions/x/withheld", null, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await alice.PostAsync("/remote-assistance/sessions/x/present", null, Ct)).StatusCode);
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

    /// <summary>Under a base path, every address the assistant's page uses carries it, and answers.</summary>
    [Theory]
    [InlineData("/office", "/remote-assistance", "/office/remote-assistance")]
    [InlineData("/my office", "support/assist/", "/my%20office/support/assist")]
    public async Task TheAssistantsPage_UnderABasePath_NamesAddressesThatAnswer(string pathBase, string pattern, string expected)
    {
        await using var host = await AssistanceHost.StartAsync(pattern: pattern, pathBase: pathBase);
        using var alice = host.Client("alice");
        using var bob = host.Client("bob", roles: RemoteAssistanceDefaults.AssistantRole);

        var html = await bob.GetStringAsync($"{expected}/view", Ct);

        Assert.Contains($"<script src=\"{expected}/viewer.js\" defer></script>", html, StringComparison.Ordinal);
        Assert.Contains($"data-lyra-remote-assistance=\"{expected}\"", html, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await bob.GetAsync($"{expected}/viewer.js", Ct)).StatusCode);
        var issued = (await (await alice.PostAsync($"{expected}/codes", null, Ct)).Content.ReadFromJsonAsync<IssuedCode>(Ct))!;
        Assert.Equal(HttpStatusCode.OK, (await bob.PostAsJsonAsync($"{expected}/redeem", new { code = issued.Code }, Ct)).StatusCode);
        await using var events = await EventReader.OpenAsync(bob, $"{expected}/sessions/{issued.SessionId}/viewer-events");
        Assert.Equal("active", (await events.NextAsync<StatusEvent>("status")).State);
    }

    /// <summary>A page the server refuses is logged once and told to the assistant, until the next page is shown.</summary>
    [Fact]
    public async Task ARefusedPage_IsLoggedOnce_AndToldToTheAssistant_UntilTheNextOne()
    {
        using var capture = new WarningCapture();
        await using var host = await AssistanceHost.StartAsync(options => options.MaxSnapshotBytes = 16 * 1024, logs: capture);
        using var alice = host.Client("alice");
        using var bob = host.Client("bob", roles: RemoteAssistanceDefaults.AssistantRole);
        var issued = await alice.IssueAsync();
        (await bob.RedeemAsync(issued.Code)).EnsureSuccessStatusCode();
        var address = $"/remote-assistance/sessions/{issued.SessionId}/snapshot";
        await using var events = await EventReader.OpenAsync(bob, $"/remote-assistance/sessions/{issued.SessionId}/viewer-events?paged");
        Assert.Null((await events.NextAsync<StatusEvent>("status")).PageRefused);

        var tooLarge = await alice.PostAsync(address, SnapshotBody(new string('x', 20 * 1024)), Ct);
        var told = await events.NextAsync<StatusEvent>("status");
        var malformed = await alice.PostAsync(address, new StringContent("{\"nodes\":[]}", Encoding.UTF8, "application/json"), Ct);
        var shown = await alice.PostAsync(address, SnapshotBody("hunter2"), Ct);
        var after = await events.NextAsync<StatusEvent>("status");

        Assert.Equal((HttpStatusCode.RequestEntityTooLarge, HttpStatusCode.BadRequest, HttpStatusCode.NoContent), (tooLarge.StatusCode, malformed.StatusCode, shown.StatusCode));
        Assert.True(told.PageRefused);
        Assert.Null(after.PageRefused);
        var line = Assert.Single(capture.Events, text => text.Contains("could not show the page", StringComparison.Ordinal));
        Assert.Contains("413", line, StringComparison.Ordinal);
    }

    /// <summary>
    /// The page never goes with the events: nothing would tell how much of it is still on its way, and the end of the session would
    /// wait behind it. A page of an older version, which waits for it there, is told that it does not show the latest one.
    /// </summary>
    [Theory]
    [InlineData("?paged", null)]
    [InlineData("", true)]
    public async Task TheStream_NeverBringsThePage(string query, bool? outOfDate)
    {
        await using var host = await AssistanceHost.StartAsync();
        using var alice = host.Client("alice");
        using var bob = host.Client("bob", roles: RemoteAssistanceDefaults.AssistantRole);
        var issued = await alice.IssueAsync();
        var session = $"/remote-assistance/sessions/{issued.SessionId}";
        (await bob.RedeemAsync(issued.Code)).EnsureSuccessStatusCode();
        await using var events = await EventReader.OpenAsync(bob, $"{session}/viewer-events{query}");
        Assert.Null((await events.NextAsync<StatusEvent>("status")).PageRefused);

        (await alice.PostAsync($"{session}/snapshot", SnapshotBody("hunter2"), Ct)).EnsureSuccessStatusCode();
        var told = await events.NextAsync(withKeepAlives: true);
        (await alice.PostAsync($"{session}/stop", null, Ct)).EnsureSuccessStatusCode();
        var ended = await events.NextAsync(withKeepAlives: true);

        Assert.Equal(("status", "status"), (told?.EventType, ended?.EventType));
        Assert.Equal(outOfDate, JsonSerializer.Deserialize<StatusEvent>(told!.Value.Data, JsonSerializerOptions.Web)!.PageRefused);
        Assert.Null(await events.NextAsync());
    }

    /// <summary>A page comes in parts, whole whatever came after it; then the newest one, those in between never.</summary>
    [Fact]
    public async Task APage_ComesInParts_AndIsFollowedByTheNewestOne()
    {
        await using var host = await AssistanceHost.StartAsync();
        using var alice = host.Client("alice");
        using var bob = host.Client("bob", roles: RemoteAssistanceDefaults.AssistantRole);
        var issued = await alice.IssueAsync();
        (await bob.RedeemAsync(issued.Code)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.NoContent, (await bob.PartAsync(issued.SessionId, 0, 0, 100)).Status); // no page yet
        await SendAsync("first");

        var start = await bob.PartAsync(issued.SessionId, 0, 0, 100);
        await SendAsync("second");
        await SendAsync("third");
        var (first, page) = await bob.WholePageAsync(issued.SessionId, start);
        var next = await bob.PartAsync(issued.SessionId, first.Number, first.Total, 100);
        var (last, newest) = await bob.WholePageAsync(issued.SessionId, next);

        Assert.Equal((HttpStatusCode.OK, 1L, 100), (start.Status, start.Number, start.Bytes.Length));
        Assert.Contains("first", page.Html, StringComparison.Ordinal);
        Assert.Equal((HttpStatusCode.OK, 3L, 100), (next.Status, next.Number, next.Bytes.Length));
        Assert.Contains("third", newest.Html, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NoContent, (await bob.PartAsync(issued.SessionId, last.Number, last.Total, 100)).Status);
        // A browser that forgot its page, because it was signed out, starts again with the newest one.
        var again = await bob.PartAsync(issued.SessionId, 0, 0, 100);
        Assert.Equal((3L, 100), (again.Number, again.Bytes.Length));

        async Task SendAsync(string text) =>
            (await alice.PostAsync($"/remote-assistance/sessions/{issued.SessionId}/snapshot", TextBody(text), Ct)).EnsureSuccessStatusCode();
    }

    /// <summary>However much is asked for, a part has a limit, so that no more is ever on its way.</summary>
    [Fact]
    public async Task APart_HasALimit_AndAQuestionThatMakesNoSenseIsRefused()
    {
        await using var host = await AssistanceHost.StartAsync();
        using var alice = host.Client("alice");
        using var bob = host.Client("bob", roles: RemoteAssistanceDefaults.AssistantRole);
        var issued = await alice.IssueAsync();
        (await bob.RedeemAsync(issued.Code)).EnsureSuccessStatusCode();
        (await alice.PostAsync($"/remote-assistance/sessions/{issued.SessionId}/snapshot", TextBody(new string('x', 400_000)), Ct)).EnsureSuccessStatusCode();

        var part = await bob.PartAsync(issued.SessionId, 0, 0, int.MaxValue);

        Assert.Equal(RemoteAssistanceHandlers.LargestPart, part.Bytes.Length);
        Assert.True(part.Total > 400_000);
        Assert.Equal(HttpStatusCode.BadRequest, (await bob.PartAsync(issued.SessionId, 1, -1, 100)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await bob.PartAsync(issued.SessionId, 1, 0, 0)).Status);
    }

    /// <summary>Every part goes through the session and the assistant's rights: nothing of a page comes once either is gone, not even
    /// the rest of one that was on its way.</summary>
    [Fact]
    public async Task APartOfAPage_IsOnlyForTheAssistantOfARunningSession()
    {
        await using var host = await AssistanceHost.StartAsync();
        using var alice = host.Client("alice");
        using var bob = host.Client("bob", roles: RemoteAssistanceDefaults.AssistantRole);
        using var carol = host.Client("carol", roles: RemoteAssistanceDefaults.AssistantRole);
        using var withoutTheRole = host.Client("bob");
        using var signedOut = host.Client(user: null);
        var issued = await alice.IssueAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await bob.PartAsync(issued.SessionId, 0, 0, 100)).Status); // nobody entered the code
        (await bob.RedeemAsync(issued.Code)).EnsureSuccessStatusCode();
        (await alice.PostAsync($"/remote-assistance/sessions/{issued.SessionId}/snapshot", SnapshotBody("hunter2"), Ct)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.OK, (await bob.PartAsync(issued.SessionId, 0, 0, 100)).Status);

        Assert.Equal(HttpStatusCode.NotFound, (await carol.PartAsync(issued.SessionId, 1, 100, 100)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await withoutTheRole.PartAsync(issued.SessionId, 1, 100, 100)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await signedOut.PartAsync(issued.SessionId, 1, 100, 100)).Status);
        Assert.Equal(HttpStatusCode.OK, (await bob.PartAsync(issued.SessionId, 1, 100, 100)).Status);
        (await alice.PostAsync($"/remote-assistance/sessions/{issued.SessionId}/stop", null, Ct)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.NotFound, (await bob.PartAsync(issued.SessionId, 1, 200, 100)).Status);
    }

    /// <summary>A page the user's browser keeps back is told to the assistant until the next page; only the user of a
    /// running session can say it.</summary>
    [Fact]
    public async Task AWithheldPage_IsToldToTheAssistant_UntilTheNextOne()
    {
        await using var host = await AssistanceHost.StartAsync();
        using var alice = host.Client("alice");
        using var bob = host.Client("bob", roles: RemoteAssistanceDefaults.AssistantRole);
        var issued = await alice.IssueAsync();
        var session = $"/remote-assistance/sessions/{issued.SessionId}";
        Assert.Equal(HttpStatusCode.NotFound, (await alice.PostAsync($"{session}/withheld", null, Ct)).StatusCode); // nobody entered the code
        (await bob.RedeemAsync(issued.Code)).EnsureSuccessStatusCode();
        await using var events = await EventReader.OpenAsync(bob, $"{session}/viewer-events?paged");
        Assert.Null((await events.NextAsync<StatusEvent>("status")).PageRefused);

        Assert.Equal(HttpStatusCode.NotFound, (await bob.PostAsync($"{session}/withheld", null, Ct)).StatusCode); // the assistant is not the user
        Assert.Equal(HttpStatusCode.NoContent, (await alice.PostAsync($"{session}/withheld", null, Ct)).StatusCode);
        Assert.True((await events.NextAsync<StatusEvent>("status")).PageRefused);
        Assert.Equal(HttpStatusCode.NoContent, (await alice.PostAsync($"{session}/snapshot", SnapshotBody("hunter2"), Ct)).StatusCode);
        Assert.Null((await events.NextAsync<StatusEvent>("status")).PageRefused);
        Assert.Equal(HttpStatusCode.NoContent, (await alice.PostAsync($"{session}/stop", null, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await alice.PostAsync($"{session}/withheld", null, Ct)).StatusCode);
    }

    /// <summary>The user's browser is asked often enough whether it is still there, and only its answer, signed in as the user,
    /// keeps the session: an open stream does not.</summary>
    [Fact]
    public async Task ASession_LastsWhileTheUsersBrowserAnswers_AndNoLongerOnceItIsSignedOut()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 24, 10, 0, 0, TimeSpan.Zero));
        await using var host = await AssistanceHost.StartAsync(services: services => services.AddSingleton<TimeProvider>(clock));
        using var alice = host.Client("alice");
        using var signedOut = host.Client(user: null);
        using var bob = host.Client("bob", roles: RemoteAssistanceDefaults.AssistantRole);
        var issued = await alice.IssueAsync();
        Assert.Equal(60, issued.UserAbsenceSeconds); // what tells a signed-out browser that the session is over
        var session = $"/remote-assistance/sessions/{issued.SessionId}";
        (await bob.RedeemAsync(issued.Code)).EnsureSuccessStatusCode();
        await using var aliceEvents = await EventReader.OpenAsync(alice, $"{session}/user-events");
        await using var bobEvents = await EventReader.OpenAsync(bob, $"{session}/viewer-events");
        Assert.Equal("active", (await bobEvents.NextAsync<StatusEvent>("status")).State);

        for (var minutes = 0; minutes < 5; minutes++)
        {
            clock.Advance(TimeSpan.FromSeconds(59));
            Assert.Equal(HttpStatusCode.NoContent, (await alice.PostAsync($"{session}/present", null, Ct)).StatusCode);
        }

        clock.Advance(TimeSpan.FromSeconds(59));
        Assert.Equal(HttpStatusCode.Unauthorized, (await signedOut.PostAsync($"{session}/present", null, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await bob.PostAsync($"{session}/present", null, Ct)).StatusCode);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(HttpStatusCode.NotFound, (await alice.PostAsync($"{session}/present", null, Ct)).StatusCode);

        var ended = await bobEvents.NextAsync<StatusEvent>("status");
        Assert.Equal(("ended", RemoteAssistanceJournalEntry.ReasonUserLeft), (ended.State, ended.Reason));
    }

    /// <summary>The rights of an assistant are only checked when their stream opens: it ends after a minute, and the one they open
    /// next goes through the policy. A role taken away therefore shows them no page of the user after that minute.</summary>
    [Theory]
    [InlineData(null, null, HttpStatusCode.Forbidden)] // the role is gone
    [InlineData(RemoteAssistanceDefaults.AssistantRole, "globex", HttpStatusCode.NotFound)] // they changed organisation
    [InlineData(RemoteAssistanceDefaults.AssistantRole, "acme", HttpStatusCode.OK)]
    public async Task TheAssistantsStream_EndsAfterAMinute_AndOpensAgainOnlyWithTheirRights(string? role, string? tenant, HttpStatusCode expected)
    {
        var clock = new TimerClock(new DateTimeOffset(2026, 12, 31, 10, 0, 0, TimeSpan.Zero));
        await using var host = await AssistanceHost.StartAsync(options => options.TenantClaimType = "tenant", services => services.AddSingleton<TimeProvider>(clock));
        using var alice = host.Client("alice", tenant: "acme");
        using var bob = host.Client("bob", roles: RemoteAssistanceDefaults.AssistantRole, tenant: "acme");
        var issued = await alice.IssueAsync();
        var session = $"/remote-assistance/sessions/{issued.SessionId}";
        (await bob.RedeemAsync(issued.Code)).EnsureSuccessStatusCode();
        await using var events = await EventReader.OpenAsync(bob, $"{session}/viewer-events");
        var opened = clock.GetUtcNow();
        Assert.Equal("active", (await events.NextAsync<StatusEvent>("status")).State);
        using var after = host.Client("bob", roles: role, tenant: tenant); // as their next request will be
        var service = host.App.Services.GetRequiredService<RemoteAssistanceService>();

        // A page that changes all the time does not hold the stream open.
        var pages = 0;
        string? last = null;
        while (clock.GetUtcNow() - opened < TimeSpan.FromSeconds(90) && last != "renew")
        {
            clock.Advance(TimeSpan.FromSeconds(5));
            (await alice.PostAsync($"{session}/snapshot", SnapshotBody($"page {pages}"), Ct)).EnsureSuccessStatusCode();
            last = (await events.NextAsync())?.EventType;
            pages += last == "status" ? 1 : 0;
        }

        Assert.Equal("renew", last);
        Assert.Equal(RemoteAssistanceHandlers.ViewerStreamLifetime, clock.GetUtcNow() - opened);
        Assert.Null(await events.NextAsync());
        Assert.Equal(11, pages);
        using var again = await after.GetAsync($"{session}/viewer-events", HttpCompletionOption.ResponseHeadersRead, Ct);
        Assert.Equal(expected, again.StatusCode);
        // The check beside a stream goes through the same rights, and brings no page.
        using var check = await after.GetAsync($"{session}/viewer-events?check", Ct);
        Assert.Equal(expected == HttpStatusCode.OK ? HttpStatusCode.NoContent : expected, check.StatusCode);
        Assert.True(expected != HttpStatusCode.OK || check.Headers.CacheControl is { NoStore: true });
        service.Stop(issued.SessionId, Principals.Participant("alice", "acme"));
        Assert.Equal(role is null ? HttpStatusCode.Forbidden : HttpStatusCode.NotFound, (await after.GetAsync($"{session}/viewer-events?check", Ct)).StatusCode);
    }

    /// <summary>A stream where nothing happens ends on time as well, and one that opens over a link so slow that the minute is
    /// over before the state is told still tells it.</summary>
    [Fact]
    public async Task TheAssistantsStream_EndsOnTimeWhenNothingChanges_AndNeverBeforeTheState()
    {
        await using var host = await AssistanceHost.StartAsync();
        var (_, session, _) = host.App.Services.GetRequiredService<RemoteAssistanceService>().Issue(Principals.Participant("alice"));

        Assert.Equal(["status", "renew"], await TypesOfAsync(TimeSpan.FromMilliseconds(50)));
        Assert.Equal(["status", "renew"], await TypesOfAsync(TimeSpan.Zero));

        async Task<List<string>> TypesOfAsync(TimeSpan lifetime)
        {
            var types = new List<string>();
            await foreach (var item in RemoteAssistanceHandlers.Stream(session!, TimeProvider.System, tellsPages: true, TimeSpan.FromMinutes(1), lifetime, Ct))
            {
                if (item.EventType != "ping")
                    types.Add(item.EventType);
            }

            return types;
        }
    }

    [Theory]
    [InlineData(60, 15)]
    [InlineData(30, 7.5)]
    [InlineData(1800, 25)] // never less often than proxies need
    public async Task TheUsersStream_AsksForASignOfLife_SeveralTimesWithinTheAbsence(double absence, double ping)
    {
        Assert.Equal(TimeSpan.FromSeconds(ping), RemoteAssistanceHandlers.UserPing(new RemoteAssistanceOptions { UserAbsenceTimeout = TimeSpan.FromSeconds(absence) }));

        await using var host = await AssistanceHost.StartAsync();
        var (_, session, _) = host.App.Services.GetRequiredService<RemoteAssistanceService>().Issue(Principals.Participant("alice"));
        var types = new List<string>();
        await foreach (var item in RemoteAssistanceHandlers.Stream(session!, TimeProvider.System, tellsPages: true, TimeSpan.FromMilliseconds(20), Timeout.InfiniteTimeSpan, Ct))
        {
            types.Add(item.EventType);
            if (types.Count == 3)
                break;
        }

        Assert.Equal(["status", "ping", "ping"], types);
    }

    /// <summary>A page whose reading fails is told as well, and the failure still reaches the host.</summary>
    [Fact]
    public async Task APageWhoseReadingFails_IsToldToTheAssistant_AndTheFailureGoesOn()
    {
        await using var host = await AssistanceHost.StartAsync();
        var service = host.App.Services.GetRequiredService<RemoteAssistanceService>();
        var (_, session, code) = service.Issue(Principals.Participant("alice"));
        service.Redeem(Principals.Participant("bob"), code);
        await using var broken = new BrokenStream();
        var context = new DefaultHttpContext { RequestServices = host.App.Services, User = Principals.Of("alice") };
        context.Request.Body = broken;

        await Assert.ThrowsAsync<InvalidOperationException>(() => new RemoteAssistanceHandlers("/ra").Snapshot(context, session!.Id));

        Assert.True(session!.Status().PageRefused);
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
        Assert.Equal($"{{\n{Source("texts.js")}{Source("banner.js")}{Source("memory.js")}{Source("patience.js")}{Source("client.js")}}}\n", script); // as tests/remote-assistance-site.mjs puts it together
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

    /// <summary>A browser script as the assembly embeds it.</summary>
    private static string Source(string name)
    {
        using var stream = typeof(RemoteAssistanceDefaults).Assembly.GetManifestResourceStream($"LyraEuropa.Diagnostics.RemoteAssistance.{name}")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>A request body whose reading fails.</summary>
    private sealed class BrokenStream : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("The body cannot be read.");
    }

    private static StringContent TextBody(string text) =>
        new(JsonSerializer.Serialize(new
        {
            url = "https://app.example/",
            title = "Page",
            width = 800,
            height = 600,
            nodes = new object[] { new { p = -1, t = "body", a = new Dictionary<string, string>() }, new { p = 0, x = text } },
        }), Encoding.UTF8, "application/json");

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
