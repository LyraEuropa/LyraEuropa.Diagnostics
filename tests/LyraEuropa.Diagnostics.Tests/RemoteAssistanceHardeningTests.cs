// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using LyraEuropa.Diagnostics.RemoteAssistance;

namespace LyraEuropa.Diagnostics.Tests;

/// <summary>
/// The hardening of remote assistance on the real code paths: configured roles replace the defaults, a page is refused
/// before its body is read when the caller has no running session, the pages a session sends are rate limited, and a
/// journal that throws outside a request never brings the process down.
/// </summary>
public sealed class RemoteAssistanceHardeningTests
{
    private const string Settings = RemoteAssistanceDefaults.ConfigurationSection;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ConfiguredViewerRoles_ReplaceTheDefaults_InsteadOfAddingToThem()
    {
        await using var host = await AssistanceHost.StartAsync(settings: new Dictionary<string, string> { [$"{Settings}:ViewerRoles:0"] = "Support" });
        using var alice = host.Client("alice");
        var issued = await alice.IssueAsync();

        Assert.Equal(HttpStatusCode.Forbidden, (await host.Client("root", roles: RemoteAssistanceDefaults.AdminRole).RedeemAsync(issued.Code)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await host.Client("helper", roles: RemoteAssistanceDefaults.AssistantRole).RedeemAsync(issued.Code)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await host.Client("desk", roles: "Support").RedeemAsync(issued.Code)).StatusCode);
    }

    [Fact]
    public async Task WithoutConfiguredRoles_TheDefaultRolesApply()
    {
        await using var host = await AssistanceHost.StartAsync();
        using var alice = host.Client("alice");

        Assert.Equal(HttpStatusCode.OK, (await host.Client("root", roles: RemoteAssistanceDefaults.AdminRole).RedeemAsync((await alice.IssueAsync()).Code)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await host.Client("helper", roles: RemoteAssistanceDefaults.AssistantRole).RedeemAsync((await alice.IssueAsync()).Code)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await host.Client("desk", roles: "Support").RedeemAsync((await alice.IssueAsync()).Code)).StatusCode);
    }

    [Fact]
    public async Task APage_IsRefused_BeforeItsBodyIsRead_WhenTheCallerHasNoRunningSession()
    {
        await using var provider = NewServices().AddLogging().AddLyraRemoteAssistance().BuildServiceProvider();
        var service = provider.GetRequiredService<RemoteAssistanceService>();
        var (_, pending, _) = service.Issue(Principals.Participant("alice"));
        var (_, others, _) = service.Issue(Principals.Participant("carol"));
        var handlers = new RemoteAssistanceHandlers(RemoteAssistanceDefaults.Pattern);

        var (unknown, unknownBody) = await SendAsync(handlers, provider, "alice", "no-such-session");
        var (notYours, notYoursBody) = await SendAsync(handlers, provider, "alice", others!.Id);
        var (notStarted, notStartedBody) = await SendAsync(handlers, provider, "alice", pending!.Id);

        Assert.Equal(StatusCodes.Status404NotFound, unknown);
        Assert.Equal(StatusCodes.Status404NotFound, notYours);
        Assert.Equal(StatusCodes.Status409Conflict, notStarted);
        Assert.Equal(0, unknownBody.Reads + notYoursBody.Reads + notStartedBody.Reads);
    }

    [Fact]
    public async Task ThePagesOfASession_AreRateLimited_AndTheLimitFreesUpAfterAMinute()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 19, 10, 0, 0, TimeSpan.Zero));
        await using var host = await AssistanceHost.StartAsync(
            services: services => services.AddSingleton<TimeProvider>(clock),
            settings: new Dictionary<string, string> { [$"{Settings}:MaxSnapshotsPerMinute"] = "10", [$"{Settings}:UserAbsenceTimeout"] = "00:05:00" });
        using var alice = host.Client("alice");
        var issued = await alice.IssueAsync();
        Assert.Equal(HttpStatusCode.OK, (await host.Client("root", roles: RemoteAssistanceDefaults.AdminRole).RedeemAsync(issued.Code)).StatusCode);
        var snapshot = $"/remote-assistance/sessions/{issued.SessionId}/snapshot";

        var accepted = new List<HttpStatusCode>();
        for (var index = 0; index < 10; index++)
            accepted.Add((await alice.PostAsync(snapshot, Page(), Ct)).StatusCode);
        var throttled = (await alice.PostAsync(snapshot, Page(), Ct)).StatusCode;
        clock.Advance(TimeSpan.FromSeconds(61));
        var later = (await alice.PostAsync(snapshot, Page(), Ct)).StatusCode;

        Assert.All(accepted, status => Assert.Equal(HttpStatusCode.NoContent, status));
        Assert.Equal(HttpStatusCode.TooManyRequests, throttled);
        Assert.Equal(HttpStatusCode.NoContent, later);
    }

    [Fact]
    public void AJournalThatThrows_DuringTheSweepOrAtShutdown_IsLogged_AndNeverEscapes()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 19, 10, 0, 0, TimeSpan.Zero));
        var journal = new ThrowingJournal();
        using var capture = new WarningCapture();
        var provider = NewServices()
            .AddLogging(logging => logging.AddProvider(capture))
            .AddSingleton<TimeProvider>(clock)
            .AddSingleton<IRemoteAssistanceJournal>(journal)
            .AddLyraRemoteAssistance()
            .BuildServiceProvider();
        var service = provider.GetRequiredService<RemoteAssistanceService>();
        service.Issue(Principals.Participant("alice"));
        service.Issue(Principals.Participant("bob"));

        journal.Throws = true;
        clock.Advance(TimeSpan.FromMinutes(6)); // both codes expired: the sweep journals two entries
        var sweep = Record.Exception(service.Sweep);
        journal.Throws = false;
        service.Issue(Principals.Participant("carol"));
        journal.Throws = true;
        var shutdown = Record.Exception(provider.Dispose); // the service ends carol's waiting code while disposed

        Assert.Null(sweep);
        Assert.Null(shutdown);
        Assert.Equal(3, journal.Failures); // every entry was offered to the journal, one failure did not skip the next
        Assert.Equal(3, capture.Events.Count(line => line.StartsWith("Error LyraEuropa.Diagnostics.RemoteAssistance", StringComparison.Ordinal)));
    }

    [Fact]
    public void AJournalThatThrows_DuringARequest_StillReachesThatRequest()
    {
        var journal = new ThrowingJournal { Throws = true };
        using var service = new RemoteAssistanceService(Options.Create(new RemoteAssistanceOptions()), journal, TimeProvider.System);

        Assert.Throws<InvalidOperationException>(() => service.Issue(Principals.Participant("alice")));
    }

    private static async Task<(int Status, CountingStream Body)> SendAsync(RemoteAssistanceHandlers handlers, IServiceProvider services, string user, string sessionId)
    {
        var body = new CountingStream(Encoding.UTF8.GetBytes("{\"nodes\":[{\"p\":-1,\"t\":\"body\"}]}"));
        var context = new DefaultHttpContext { RequestServices = services, User = Principals.Of(user) };
        context.Request.Method = HttpMethods.Post;
        context.Request.ContentType = "application/json";
        context.Request.ContentLength = body.Length;
        context.Request.Body = body;

        var result = await handlers.Snapshot(context, sessionId);

        return (Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode!.Value, body);
    }

    /// <summary>A service collection with an empty configuration, as a host provides one.</summary>
    private static IServiceCollection NewServices() =>
        new ServiceCollection().AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());

    private static StringContent Page() =>
        new("{\"url\":\"https://app.example/\",\"nodes\":[{\"p\":-1,\"t\":\"body\"}]}", Encoding.UTF8, "application/json");

    /// <summary>A journal that fails on demand, counting its failures.</summary>
    private sealed class ThrowingJournal : IRemoteAssistanceJournal
    {
        public bool Throws { get; set; }

        public int Failures { get; private set; }

        public void Record(RemoteAssistanceJournalEntry entry)
        {
            if (!Throws)
                return;
            Failures++;
            throw new InvalidOperationException("The audit table is unreachable.");
        }
    }

    /// <summary>A request body that counts how many times it was read.</summary>
    private sealed class CountingStream(byte[] bytes) : MemoryStream(bytes)
    {
        public int Reads { get; private set; }

        public override int Read(byte[] buffer, int offset, int count)
        {
            Reads++;
            return base.Read(buffer, offset, count);
        }

        public override int Read(Span<byte> buffer)
        {
            Reads++;
            return base.Read(buffer);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            Reads++;
            return base.ReadAsync(buffer, offset, count, cancellationToken);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Reads++;
            return base.ReadAsync(buffer, cancellationToken);
        }
    }
}
