// SPDX-License-Identifier: EUPL-1.2
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Net.ServerSentEvents;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using LyraEuropa.Diagnostics.RemoteAssistance;

namespace LyraEuropa.Diagnostics.Tests;

/// <summary>A journal that keeps every entry, to assert who, whom, when and how it ended.</summary>
internal sealed class RecordingJournal : IRemoteAssistanceJournal
{
    public ConcurrentQueue<RemoteAssistanceJournalEntry> Entries { get; } = new();

    public void Record(RemoteAssistanceJournalEntry entry) => Entries.Enqueue(entry);

    public RemoteAssistanceJournalEntry[] Of(RemoteAssistanceEvent kind) => [.. Entries.Where(entry => entry.Event == kind)];
}

/// <summary>Builds principals the way an application's authentication would.</summary>
internal static class Principals
{
    public static ClaimsPrincipal Of(string id, string? tenant = null, params string[] roles)
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, id), new(ClaimTypes.Name, $"Name {id}") };
        if (tenant is not null)
            claims.Add(new Claim("tenant", tenant));
        claims.AddRange(roles.Select(role => new Claim(ClaimTypes.Role, role)));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "Test"));
    }

    public static RemoteAssistanceParticipant Participant(string id, string? tenant = null) =>
        new(id, $"Name {id}", tenant);
}

/// <summary>
/// The test host's authentication: the request names its user in <c>X-Test-User</c>, its roles in <c>X-Test-Roles</c>
/// (comma separated) and its tenant in <c>X-Test-Tenant</c>; without <c>X-Test-User</c> it is anonymous.
/// </summary>
internal sealed class HeaderAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "Test";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var user = Request.Headers["X-Test-User"].ToString();
        if (user.Length == 0)
            return Task.FromResult(AuthenticateResult.NoResult());
        var roles = Request.Headers["X-Test-Roles"].ToString().Split(',', StringSplitOptions.RemoveEmptyEntries);
        var tenant = Request.Headers["X-Test-Tenant"].ToString();
        var principal = Principals.Of(user, tenant.Length == 0 ? null : tenant, roles);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, SchemeName)));
    }
}

/// <summary>A real ASP.NET Core host with remote assistance mapped, its journal recorded.</summary>
internal sealed class AssistanceHost : IAsyncDisposable
{
    private AssistanceHost(WebApplication app, RecordingJournal journal)
    {
        App = app;
        Journal = journal;
    }

    public WebApplication App { get; }

    public RecordingJournal Journal { get; }

    public static async Task<AssistanceHost> StartAsync(Action<RemoteAssistanceOptions>? configure = null,
        Action<IServiceCollection>? services = null, string pattern = RemoteAssistanceDefaults.Pattern, string? culture = null,
        IReadOnlyDictionary<string, string>? settings = null, string? pathBase = null, ILoggerProvider? logs = null,
        Action<KestrelServerOptions>? kestrel = null)
    {
        var builder = WebApplication.CreateBuilder();
        if (kestrel is null)
            builder.WebHost.UseTestServer();
        else
            builder.WebHost.UseKestrel(kestrel).UseUrls("http://127.0.0.1:0"); // a real port, for what a test server does not do
        foreach (var (key, value) in settings ?? new Dictionary<string, string>())
            builder.Configuration[key] = value;
        builder.Logging.ClearProviders();
        if (logs is not null)
            builder.Logging.AddProvider(logs);
        var journal = new RecordingJournal();
        builder.Services.AddSingleton<IRemoteAssistanceJournal>(journal);
        builder.Services.AddAuthentication(HeaderAuthentication.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, HeaderAuthentication>(HeaderAuthentication.SchemeName, null);
        services?.Invoke(builder.Services);
        builder.Services.AddLyraRemoteAssistance(configure);
        var app = builder.Build();
        if (pathBase is not null)
        {
            app.UsePathBase(pathBase);
            app.UseRouting();
        }

        if (culture is not null)
            app.UseRequestLocalization(culture);
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapLyraRemoteAssistance(pattern);
        await app.StartAsync(TestContext.Current.CancellationToken);
        return new AssistanceHost(app, journal);
    }

    /// <summary>A client acting as <paramref name="user"/> (anonymous when <see langword="null"/>), sending the
    /// remote assistance header unless told not to.</summary>
    public HttpClient Client(string? user, string? roles = null, string? tenant = null, bool header = true)
    {
        var client = App.Services.GetRequiredService<IServer>() is TestServer server
            ? server.CreateClient()
            : new HttpClient { BaseAddress = new Uri(App.Urls.Single()) };
        if (user is not null)
            client.DefaultRequestHeaders.Add("X-Test-User", user);
        if (roles is not null)
            client.DefaultRequestHeaders.Add("X-Test-Roles", roles);
        if (tenant is not null)
            client.DefaultRequestHeaders.Add("X-Test-Tenant", tenant);
        if (header)
            client.DefaultRequestHeaders.Add(RemoteAssistanceDefaults.RequestHeader, "1");
        return client;
    }

    public ValueTask DisposeAsync() => App.DisposeAsync();
}

/// <summary>Reads a server-sent event stream event by event.</summary>
internal sealed class EventReader : IAsyncDisposable
{
    private readonly HttpResponseMessage _response;
    private readonly IAsyncEnumerator<SseItem<string>> _events;

    private EventReader(HttpResponseMessage response, Stream stream)
    {
        _response = response;
        _events = SseParser.Create(stream).EnumerateAsync(TestContext.Current.CancellationToken).GetAsyncEnumerator(TestContext.Current.CancellationToken);
    }

    public static async Task<EventReader> OpenAsync(HttpClient client, string url)
    {
        var ct = TestContext.Current.CancellationToken;
        var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        return new EventReader(response, await response.Content.ReadAsStreamAsync(ct));
    }

    /// <summary>The next event, or <see langword="null"/> when the stream ended; keep-alives are skipped unless asked for.</summary>
    public async Task<SseItem<string>?> NextAsync(bool withKeepAlives = false)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (await _events.MoveNextAsync().AsTask().WaitAsync(timeout.Token))
        {
            if (withKeepAlives || _events.Current.EventType != "ping")
                return _events.Current;
        }

        return null;
    }

    /// <summary>The next event of type <paramref name="type"/>, skipping the others.</summary>
    public async Task<T> NextAsync<T>(string type)
    {
        while (await NextAsync() is { } item)
        {
            if (item.EventType == type)
                return System.Text.Json.JsonSerializer.Deserialize<T>(item.Data, System.Text.Json.JsonSerializerOptions.Web)!;
        }

        throw new InvalidOperationException($"The stream ended before a '{type}' event.");
    }

    public async ValueTask DisposeAsync()
    {
        await _events.DisposeAsync();
        _response.Dispose();
    }
}

/// <summary>The JSON shapes the endpoints answer with.</summary>
internal sealed record IssuedCode(string SessionId, string Code, DateTimeOffset ExpiresAt, double UserAbsenceSeconds);

internal sealed record StartedSession(string SessionId, string UserName, DateTimeOffset ExpiresAt);

internal sealed record StatusEvent(string State, string UserName, string? ViewerName, DateTimeOffset? ExpiresAt, string? Reason, bool? PageRefused = null);

internal sealed record PageEvent(string Html, string Url, string Title, int Width, int Height, int ScrollX, int ScrollY);

/// <summary>What the assistant's browser is answered when it asks for the page.</summary>
internal sealed record PagePart(HttpStatusCode Status, long Number, int Total, byte[] Bytes);

internal static class AssistanceClientExtensions
{
    /// <summary>Asks for what follows the first <paramref name="from"/> bytes of the page <paramref name="number"/>.</summary>
    public static async Task<PagePart> PartAsync(this HttpClient viewer, string session, long number, int from, int size)
    {
        using var response = await viewer.GetAsync($"/remote-assistance/sessions/{session}/viewer-page?number={number}&from={from}&size={size}", TestContext.Current.CancellationToken);
        var page = response.Headers.TryGetValues(RemoteAssistanceHandlers.PageHeader, out var values) ? values.Single().Split(' ') : ["0", "0"];
        return new PagePart(response.StatusCode, long.Parse(page[0], CultureInfo.InvariantCulture), int.Parse(page[1], CultureInfo.InvariantCulture),
            await response.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken));
    }

    /// <summary>The rest of the page that starts with <paramref name="start"/>, or of the newest one, part by part.</summary>
    public static async Task<(PagePart Last, PageEvent Page)> WholePageAsync(this HttpClient viewer, string session, PagePart? start = null)
    {
        var part = start ?? await viewer.PartAsync(session, 0, 0, 1000);
        List<byte> bytes = [.. part.Bytes];
        while (bytes.Count < part.Total)
        {
            var next = await viewer.PartAsync(session, part.Number, bytes.Count, 1000);
            Assert.Equal((HttpStatusCode.OK, part.Number, part.Total), (next.Status, next.Number, next.Total));
            bytes.AddRange(next.Bytes);
        }

        return (part, System.Text.Json.JsonSerializer.Deserialize<PageEvent>(bytes.ToArray(), System.Text.Json.JsonSerializerOptions.Web)!);
    }

    public static async Task<IssuedCode> IssueAsync(this HttpClient user)
    {
        var response = await user.PostAsync("/remote-assistance/codes", null, TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<IssuedCode>(TestContext.Current.CancellationToken))!;
    }

    public static Task<HttpResponseMessage> RedeemAsync(this HttpClient viewer, string code) =>
        viewer.PostAsJsonAsync("/remote-assistance/redeem", new { code }, TestContext.Current.CancellationToken);
}
