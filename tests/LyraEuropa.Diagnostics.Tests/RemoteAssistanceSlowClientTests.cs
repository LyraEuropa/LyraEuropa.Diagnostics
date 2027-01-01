// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using LyraEuropa.Diagnostics.RemoteAssistance;

namespace LyraEuropa.Diagnostics.Tests;

/// <summary>
/// A user's browser that goes away or is too slow while it sends the page: a normal event, answered with its own status and
/// logged neither as a warning nor as an error. On a real port, since only Kestrel sees a connection cut or a slow body.
/// </summary>
public sealed class RemoteAssistanceSlowClientTests
{
    private const string Page = """{"url":"https://app.example/","title":"Page","width":800,"height":600,"nodes":[{"p":-1,"t":"body","a":{}},{"p":0,"x":"text"}]}""";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)] // the browser closed the connection
    [InlineData(true)] // the network reset it
    public async Task ABrowserThatGoesAway_WhileItSendsThePage_IsNoFailure(bool reset)
    {
        using var capture = new WarningCapture();
        var requests = new RequestWatch();
        await using var host = await StartAsync(capture, requests);
        var session = await WatchedAsync(host);

        using (var socket = await SendHalfAPageAsync(host, session.Id))
        {
            if (reset)
                socket.Client.LingerState = new LingerOption(true, 0);
        }

        var (status, failure) = await requests.Snapshot.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct);
        Assert.Null(failure);
        Assert.InRange(status, 400, 499);
        Assert.Null(session.Page);
        Assert.False(session.PageRefused);
        await AssertTheNextPageIsShownAsync(host, session);
        Assert.Equal("", capture.Describe());
    }

    [Fact]
    public async Task ABrowserThatIsTooSlow_IsAnswered408_AndTheAssistantIsToldUntilTheNextPage()
    {
        using var capture = new WarningCapture();
        var requests = new RequestWatch();
        await using var host = await StartAsync(capture, requests);
        var session = await WatchedAsync(host);

        using var socket = await SendHalfAPageAsync(host, session.Id); // and nothing more
        using var reader = new StreamReader(socket.GetStream());
        var answer = await reader.ReadLineAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(20), Ct);

        Assert.StartsWith("HTTP/1.1 408", answer, StringComparison.Ordinal);
        Assert.Null((await requests.Snapshot.Task).Failure);
        Assert.True(session.PageRefused);
        await AssertTheNextPageIsShownAsync(host, session);
        Assert.Equal("", capture.Describe());
    }

    private static Task<AssistanceHost> StartAsync(WarningCapture capture, RequestWatch requests) =>
        AssistanceHost.StartAsync(services: services => services.AddSingleton<IStartupFilter>(requests), logs: capture,
            kestrel: options => options.Limits.MinRequestBodyDataRate = new MinDataRate(240, TimeSpan.FromSeconds(1.5)));

    /// <summary>A session of alice, watched by bob.</summary>
    private static async Task<RemoteAssistanceSession> WatchedAsync(AssistanceHost host)
    {
        using var alice = host.Client("alice");
        using var bob = host.Client("bob", roles: RemoteAssistanceDefaults.AssistantRole);
        var issued = await alice.IssueAsync();
        (await bob.RedeemAsync(issued.Code)).EnsureSuccessStatusCode();
        return host.App.Services.GetRequiredService<RemoteAssistanceService>().FindForUser(issued.SessionId, Principals.Participant("alice"))!;
    }

    private static async Task<TcpClient> SendHalfAPageAsync(AssistanceHost host, string session)
    {
        var address = new Uri(host.App.Urls.Single());
        var socket = new TcpClient();
        await socket.ConnectAsync(address.Host, address.Port, Ct);
        var head = $"POST /remote-assistance/sessions/{session}/snapshot HTTP/1.1\r\nHost: {address.Authority}\r\nX-Test-User: alice\r\n"
            + $"{RemoteAssistanceDefaults.RequestHeader}: 1\r\nContent-Type: application/json\r\nContent-Length: {Page.Length}\r\n\r\n";
        await socket.GetStream().WriteAsync(Encoding.ASCII.GetBytes(head + Page[..(Page.Length / 2)]), Ct);
        await Task.Delay(300, Ct); // the server is reading
        return socket;
    }

    private static async Task AssertTheNextPageIsShownAsync(AssistanceHost host, RemoteAssistanceSession session)
    {
        using var alice = host.Client("alice");
        using var body = new StringContent(Page, Encoding.UTF8, "application/json");
        Assert.Equal(HttpStatusCode.NoContent, (await alice.PostAsync($"/remote-assistance/sessions/{session.Id}/snapshot", body, Ct)).StatusCode);
        Assert.NotNull(session.Page);
        Assert.False(session.PageRefused);
    }

    /// <summary>How the first page sent ended: its status, and the failure that left the application, none normally.</summary>
    private sealed class RequestWatch : IStartupFilter
    {
        public TaskCompletionSource<(int Status, Exception? Failure)> Snapshot { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, following) =>
            {
                try
                {
                    await following(context);
                    if (IsSnapshot(context))
                        Snapshot.TrySetResult((context.Response.StatusCode, null));
                }
                catch (Exception exception) when (IsSnapshot(context))
                {
                    Snapshot.TrySetResult((context.Response.StatusCode, exception));
                    throw;
                }
            });
            next(app);
        };

        private static bool IsSnapshot(HttpContext context) => context.Request.Path.Value!.EndsWith("/snapshot", StringComparison.Ordinal);
    }
}
