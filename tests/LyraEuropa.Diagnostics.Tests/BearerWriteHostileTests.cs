// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LyraEuropa.Diagnostics.Tests;

/// <summary>
/// Hosts whose own authentication takes its user from something a browser sends by itself, while the request also carries
/// a bearer token that is valid: the write still needs its antiforgery token. Over real HTTP, on a temporary <c>zz-</c>
/// folder.
/// </summary>
public sealed class BearerWriteHostileTests : IDisposable
{
    private const string Source = "Source";
    private const string Chosen = "Chosen";
    private const string UserCookie = "zz-user";
    private const string AnyCookie = "zz-any";
    private const string CurrentRequest = "zz-current-request";
    private const string Secret = "zz-secret";
    private const string Tenant = "zz-tenant";
    private const string TenantHeader = "X-Tenant";
    private const string SignedInByCookie = "signed in by a cookie";

    private static readonly AsyncLocal<string?> FlowTenant = new();

    private readonly TempLogFolder _folder = new("zz-hostile-");

    public void Dispose() => _folder.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Where the host takes its user from.</summary>
    public enum Host
    {
        /// <summary>A handler that reads the cookie of the current request, not of the one it is given.</summary>
        CookieOfTheCurrentRequest,

        /// <summary>The same handler, reached through a scheme that forwards to it when the header is there.</summary>
        CookieOfTheCurrentRequestChosenByTheHeader,

        /// <summary>A handler that throws when the request comes from no address, with the token in its message.</summary>
        Throws,

        /// <summary>A scheme that forwards to the cookie when there is one, to the token otherwise.</summary>
        CookiePreferred,

        /// <summary>One handler that reads the cookie, then the header.</summary>
        CookieThenHeader,

        /// <summary>One handler that reads the session, then the header.</summary>
        SessionThenHeader,

        /// <summary>One handler that reads what a middleware kept of the cookie, then the header.</summary>
        ItemsThenHeader,

        /// <summary>One handler that reads the client certificate, then the header.</summary>
        CertificateThenHeader,

        /// <summary>The token gives the user, a middleware adds the rights a cookie names.</summary>
        RightsOfACookie,

        /// <summary>The token gives the user, a claims transformation adds the rights a cookie of the current request names.</summary>
        RightsOfACookieByTransformation,

        /// <summary>The same, the transformation asking the cookie scheme for its user.</summary>
        RightsOfTheCookieSchemeByTransformation,

        /// <summary>The same, the rights being those of the client certificate.</summary>
        RightsOfTheCertificateByTransformation,

        /// <summary>A transformation that adds another value each time it runs.</summary>
        AnotherClaimEachTime,

        /// <summary>A handler that reads the token only for the tenant a middleware chose before it, kept in the flow.</summary>
        TenantOfTheFlow,

        /// <summary>A handler that reads the token only for the tenant a header of the current request names.</summary>
        TenantOfAHeader,

        /// <summary>A transformation that reads the session of the current request.</summary>
        SessionReadByTransformation,

        /// <summary>A transformation that reads the address of the current request.</summary>
        AddressReadByTransformation,

        /// <summary>A handler that needs the header, and takes the role from a cookie of the current request.</summary>
        RoleOfACookieBesideTheHeader,

        /// <summary>One handler that reads the cookie, then the header, or the header only when the connection has no address.</summary>
        CookieThenHeaderWithAnAddress,

        /// <summary>A handler that, when the request comes from no address, waits for the caller to leave.</summary>
        Waits,

        /// <summary>The same, which then throws with the token in its message.</summary>
        WaitsThenThrows,
    }

    private sealed class SourceOptions : AuthenticationSchemeOptions
    {
        public Func<HttpContext, string?> User { get; set; } = FromHeader;
    }

    /// <summary>Authenticates "name:role" wherever the host finds it.</summary>
    private sealed class SourceHandler(IOptionsMonitor<SourceOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<SourceOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (Options.User(Context)?.Split(':') is not { } parts)
                return Task.FromResult(AuthenticateResult.NoResult());
            var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, parts[0])], Scheme.Name);
            if (parts.Length > 1)
                identity.AddClaim(new Claim(ClaimTypes.Role, parts[1]));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
        }
    }

    /// <summary>Adds claims to the user, from the current request: a transformation is not given any.</summary>
    private sealed class AddedClaims(IHttpContextAccessor accessor, Host kind) : IClaimsTransformation
    {
        public async Task<ClaimsPrincipal> TransformAsync(ClaimsPrincipal principal)
        {
            // The user of the cookie scheme is what this transformation reads itself.
            if (principal.Identity?.AuthenticationType == CookieAuthenticationDefaults.AuthenticationScheme)
                return principal;
            var current = accessor.HttpContext!;
            IEnumerable<Claim> added = kind switch
            {
                Host.RightsOfACookieByTransformation when FromCookie(current) is { } role => [new Claim(ClaimTypes.Role, role)],
                Host.RightsOfTheCookieSchemeByTransformation => (await current.AuthenticateAsync(CookieAuthenticationDefaults.AuthenticationScheme)).Principal?.Claims ?? [],
                Host.RightsOfTheCertificateByTransformation when current.Connection.ClientCertificate is not null => [new Claim(ClaimTypes.Role, "Admin")],
                // Both throw where there is none.
                Host.SessionReadByTransformation => [new Claim("known", (current.Session.GetString(UserCookie) is not null).ToString())],
                Host.AddressReadByTransformation => [new Claim("address", current.Connection.RemoteIpAddress!.ToString())],
                Host.AnotherClaimEachTime => [new Claim("call", Guid.NewGuid().ToString())],
                _ => [],
            };
            var changed = principal.Clone();
            changed.AddIdentity(new ClaimsIdentity(added));
            return changed;
        }
    }

    /// <summary>What happens on the copy a <see cref="Host.Waits"/> handler is given.</summary>
    private sealed class CopySignals
    {
        public TaskCompletionSource Asked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>The API is done with the request: what it threw, or null.</summary>
        public TaskCompletionSource<Exception?> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>A service of the copy: released with it.</summary>
    private sealed class CopyService(CopySignals signals) : IDisposable
    {
        public void WaitForTheCallerToLeave(CancellationToken aborted)
        {
            signals.Asked.SetResult();
            Assert.True(aborted.WaitHandle.WaitOne(TimeSpan.FromSeconds(30)));
        }

        public void Dispose() => signals.Released.SetResult();
    }

    private static string? WaitOnTheCopy(HttpContext context, Host kind)
    {
        if (context.Connection.RemoteIpAddress is not null)
            return FromHeader(context);
        context.RequestServices.GetRequiredService<CopyService>().WaitForTheCallerToLeave(context.RequestAborted);
        throw kind == Host.Waits
            ? new OperationCanceledException(context.RequestAborted)
            : new InvalidOperationException($"Nobody left for {context.Request.Headers.Authorization}");
    }

    private static string? FromHeader(HttpContext context) =>
        context.Request.Headers.Authorization.ToString() is ['B', 'e', 'a', 'r', 'e', 'r', ' ', .. var token] ? token : null;

    private static string? FromCookie(HttpContext context) => context.Request.Cookies[UserCookie];

    private static HttpContext CurrentRequestOf(HttpContext context) =>
        context.RequestServices.GetRequiredService<IHttpContextAccessor>().HttpContext!;

    private static string? FromCookieOfTheCurrentRequest(HttpContext context) => FromCookie(CurrentRequestOf(context));

    private static Func<HttpContext, string?> UserOf(Host kind) => kind switch
    {
        Host.CookieOfTheCurrentRequest or Host.CookieOfTheCurrentRequestChosenByTheHeader => FromCookieOfTheCurrentRequest,
        Host.RoleOfACookieBesideTheHeader => context => FromHeader(context) is { } token && FromCookieOfTheCurrentRequest(context) is { } role
            ? $"{token.Split(':')[0]}:{role}" : FromHeader(context),
        Host.CookieThenHeaderWithAnAddress => context =>
            context.Connection is { RemoteIpAddress: not null, RemotePort: > 0, LocalIpAddress: not null, LocalPort: > 0 }
                ? FromCookie(context) ?? FromHeader(context) : FromHeader(context),
        Host.TenantOfTheFlow => context => FlowTenant.Value == Tenant ? FromHeader(context) : null,
        Host.TenantOfAHeader => context => CurrentRequestOf(context).Request.Headers[TenantHeader] == Tenant ? FromHeader(context) : null,
        Host.Waits or Host.WaitsThenThrows => context => WaitOnTheCopy(context, kind),
        Host.Throws => context => context.Connection.RemoteIpAddress is null
            ? throw new InvalidOperationException($"No address for {context.Request.Headers.Authorization}")
            : FromHeader(context),
        Host.CookieThenHeader => context => FromCookie(context) ?? FromHeader(context),
        Host.SessionThenHeader => context => context.Features.Get<ISessionFeature>()?.Session.GetString(UserCookie) ?? FromHeader(context),
        Host.ItemsThenHeader => context => context.Items[UserCookie] as string ?? FromHeader(context),
        Host.CertificateThenHeader => context => context.Connection.ClientCertificate is null ? FromHeader(context) : "Ada:Admin",
        _ => FromHeader,
    };

    private async Task<ApiHost> StartAsync(Host kind, X509Certificate2? certificate = null)
    {
        _folder.Write("app-old.json", [Clef.Line(Clef.Noon, "Old noise")], DateTime.UtcNow.AddDays(-10));
        return await ApiHost.StartAsync(
            _folder.Path,
            configure: builder =>
            {
                builder.Services.AddHttpContextAccessor().AddDistributedMemoryCache().AddSession();
                builder.Services.AddSingleton<CopySignals>().AddScoped<CopyService>();
                if (kind is Host.RightsOfACookieByTransformation or Host.RightsOfTheCookieSchemeByTransformation
                    or Host.RightsOfTheCertificateByTransformation or Host.AnotherClaimEachTime
                    or Host.SessionReadByTransformation or Host.AddressReadByTransformation)
                    builder.Services.AddScoped<IClaimsTransformation>(services =>
                        new AddedClaims(services.GetRequiredService<IHttpContextAccessor>(), kind));
                builder.Services.AddAuthentication()
                    .AddScheme<SourceOptions, SourceHandler>(Source, options => options.User = UserOf(kind))
                    .AddPolicyScheme(Chosen, null, options => options.ForwardDefaultSelector = context => kind switch
                    {
                        Host.CookiePreferred when !context.Request.Cookies.ContainsKey(".AspNetCore.Cookies") => Source,
                        Host.CookieOfTheCurrentRequestChosenByTheHeader when context.Request.Headers.Authorization.Count > 0 => Source,
                        _ => CookieAuthenticationDefaults.AuthenticationScheme,
                    });
                if (kind == Host.RightsOfACookie)
                    builder.Services.PostConfigure<AuthenticationOptions>(options => options.DefaultScheme = Source);
                else
                    builder.Services.AddAuthorizationBuilder().AddPolicy(ApiHost.Policy, policy => policy.RequireRole("Admin")
                        .AddAuthenticationSchemes(kind is Host.CookiePreferred or Host.CookieOfTheCurrentRequestChosenByTheHeader ? Chosen : Source));
            },
            pipeline: app =>
            {
                app.UseSession();
                app.MapPost("/session", (HttpContext context) => context.Session.SetString(UserCookie, "Ada:Admin"));
                app.Use(async (context, next) =>
                {
                    // Said by the answer, once the API has judged the caller: is the current request still this one?
                    var accessor = context.RequestServices.GetRequiredService<IHttpContextAccessor>();
                    context.Response.OnStarting(() =>
                    {
                        context.Response.Headers[CurrentRequest] = ReferenceEquals(accessor.HttpContext, context) ? "kept" : "lost";
                        return Task.CompletedTask;
                    });
                    context.Items[UserCookie] = FromCookie(context);
                    // Before the authorization, which authenticates with the schemes its policy names.
                    FlowTenant.Value = context.Request.Headers[TenantHeader];
                    context.Connection.ClientCertificate = certificate;
                    if (kind == Host.RightsOfACookie && context.User.Identity is { IsAuthenticated: true })
                        context.User.AddIdentity(new ClaimsIdentity(FromCookie(context) is { } role
                            ? [new Claim("tenant", "zz"), new Claim(ClaimTypes.Role, role)]
                            : [new Claim("tenant", "zz")]));
                    var signals = context.RequestServices.GetRequiredService<CopySignals>();
                    try
                    {
                        await next(context);
                        signals.Done.TrySetResult(null);
                    }
                    catch (Exception exception)
                    {
                        signals.Done.TrySetResult(exception);
                        throw;
                    }
                });
            });
    }

    private static async Task<HttpResponseMessage> WriteAsync(
        ApiHost host, string? bearer, string? cookie = null, string url = "/api/logs/rules", CancellationTokenSource? leaves = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(url.EndsWith("purge", StringComparison.Ordinal)
                ? """{"days":1,"confirmed":true}""" : """{"pattern":"noise"}""", Encoding.UTF8, "application/json"),
        };
        if (bearer is not null)
            request.Headers.Add("Authorization", $"Bearer {bearer}");
        if (cookie is not null)
            request.Headers.Add("Cookie", $"{UserCookie}={cookie}");
        using var either = CancellationTokenSource.CreateLinkedTokenSource(Ct, leaves?.Token ?? Ct);
        return await host.Client.SendAsync(request, either.Token);
    }

    private async Task AssertRefusedAsync(ApiHost host, string? bearer, string? cookie = null)
    {
        foreach (var url in new[] { "/api/logs/rules", "/api/logs/purge" })
            await host.AssertRefusalAsync(await WriteAsync(host, bearer, cookie, url), HttpStatusCode.BadRequest, "antiforgery", url);
        Assert.False(File.Exists(_folder.File(LogsOptions.DefaultRulesFile)));
        Assert.True(File.Exists(_folder.File("app-old.json")));
    }

    /// <summary>What the package logged: ASP.NET Core also says, on its own, that a refused write had no antiforgery cookie.</summary>
    private static List<string> OfThePackage(ApiHost host) =>
        host.Warnings.Events.Where(line => line.Contains(" LyraEuropa.Diagnostics.", StringComparison.Ordinal)).ToList();

    [Theory]
    [InlineData(Host.CookieOfTheCurrentRequest, "Ada:Admin", "Ada:Admin")]
    [InlineData(Host.CookieOfTheCurrentRequestChosenByTheHeader, "Ada:Admin", "Ada:Admin")]
    [InlineData(Host.CookiePreferred, "Ada:Admin", SignedInByCookie)]
    // The token names the same user without the right to write: that right comes from the cookie.
    [InlineData(Host.CookiePreferred, "Ada", SignedInByCookie)]
    [InlineData(Host.CookieThenHeader, "Ada:Admin", "Ada:Admin")]
    [InlineData(Host.CookieThenHeader, "Ada", "Ada:Admin")]
    [InlineData(Host.ItemsThenHeader, "Ada:Admin", "Ada:Admin")]
    [InlineData(Host.RightsOfACookie, "Ada", "Admin")]
    [InlineData(Host.RightsOfACookieByTransformation, "Ada", "Admin")]
    [InlineData(Host.RightsOfTheCookieSchemeByTransformation, "Ada", SignedInByCookie)]
    [InlineData(Host.RoleOfACookieBesideTheHeader, "Ada", "Admin")]
    [InlineData(Host.CookieThenHeaderWithAnAddress, "Ada:Admin", "Ada:Admin")]
    public async Task AValidTokenBesideTheCookieThatGivesTheUser_StillNeedsAntiforgery(Host kind, string bearer, string cookie)
    {
        await using var host = await StartAsync(kind);
        if (cookie == SignedInByCookie)
            await host.SignInAsync();

        await AssertRefusedAsync(host, bearer, cookie == SignedInByCookie ? null : cookie);

        Assert.Empty(OfThePackage(host));
    }

    [Fact]
    public async Task AValidTokenBesideTheSessionThatGivesTheUser_StillNeedsAntiforgery()
    {
        await using var host = await StartAsync(Host.SessionThenHeader);
        Assert.Equal(HttpStatusCode.OK, (await host.Client.PostAsync("/session", content: null, Ct)).StatusCode);

        await AssertRefusedAsync(host, "Ada:Admin");
    }

    [Theory]
    [InlineData(Host.CertificateThenHeader, "Ada:Admin")]
    [InlineData(Host.RightsOfTheCertificateByTransformation, "Ada")]
    public async Task AValidTokenBesideTheCertificateThatGivesTheUser_StillNeedsAntiforgery(Host kind, string bearer)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var certificate = new CertificateRequest("CN=zz", key, HashAlgorithmName.SHA256)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        await using var host = await StartAsync(kind, certificate);

        await AssertRefusedAsync(host, bearer);
    }

    [Fact]
    public async Task AHandlerThatThrowsOnTheHeaderAlone_NeedsAntiforgeryBesideACookie_AndTheLogSaysWhyWithoutTheToken()
    {
        await using var host = await StartAsync(Host.Throws);

        await AssertRefusedAsync(host, $"Ada:Admin:{Secret}", AnyCookie);

        Assert.Equal(2, OfThePackage(host).Count);
        Assert.All(OfThePackage(host), line =>
        {
            Assert.StartsWith("Warning ", line, StringComparison.Ordinal);
            Assert.Contains($"\"{Source}\"", line, StringComparison.Ordinal);
            Assert.Contains(typeof(InvalidOperationException).FullName!, line, StringComparison.Ordinal);
        });
        Assert.DoesNotContain(Secret, host.Warnings.Describe(), StringComparison.Ordinal);
    }

    // The same hosts, called by a front that sends its token and nothing else.
    [Theory]
    [InlineData(Host.CookiePreferred)]
    [InlineData(Host.CookieThenHeader)]
    [InlineData(Host.SessionThenHeader)]
    [InlineData(Host.ItemsThenHeader)]
    [InlineData(Host.CertificateThenHeader)]
    // Its middleware adds to the user a claim the token does not hold: no cookie travels, so none gave it.
    [InlineData(Host.RightsOfACookie)]
    [InlineData(Host.RightsOfACookieByTransformation)]
    [InlineData(Host.RightsOfTheCookieSchemeByTransformation)]
    [InlineData(Host.RightsOfTheCertificateByTransformation)]
    [InlineData(Host.RoleOfACookieBesideTheHeader)]
    [InlineData(Host.CookieThenHeaderWithAnAddress)]
    [InlineData(Host.AnotherClaimEachTime)]
    // They need more than the token to authenticate.
    [InlineData(Host.TenantOfTheFlow)]
    [InlineData(Host.TenantOfAHeader)]
    [InlineData(Host.SessionReadByTransformation)]
    [InlineData(Host.AddressReadByTransformation)]
    public async Task TheTokenAlone_StillWritesWithoutAntiforgery(Host kind)
    {
        await using var host = await StartAsync(kind);
        host.Client.DefaultRequestHeaders.Add(TenantHeader, Tenant);

        var response = await WriteAsync(host, "Ada:Admin");

        Assert.True(response.StatusCode == HttpStatusCode.Created, $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync(Ct)}");
        Assert.Empty(host.Warnings.Events);
    }

    [Theory]
    [InlineData(Host.RightsOfACookieByTransformation, null, HttpStatusCode.Created)]
    [InlineData(Host.RightsOfACookieByTransformation, "Editor", HttpStatusCode.BadRequest)]
    [InlineData(Host.Throws, AnyCookie, HttpStatusCode.BadRequest)]
    public async Task TheCurrentRequest_StaysTheOneOfTheCaller(Host kind, string? cookie, HttpStatusCode expected)
    {
        await using var host = await StartAsync(kind);

        var response = await WriteAsync(host, "Ada:Admin", cookie);

        Assert.Equal(expected, response.StatusCode);
        Assert.Equal("kept", Assert.Single(response.Headers.GetValues(CurrentRequest)));
    }

    [Fact]
    public async Task WritesAtTheSameTime_AreEachJudgedOnTheirOwnRequest()
    {
        await using var host = await StartAsync(Host.RightsOfACookieByTransformation);

        var answers = await Task.WhenAll(Enumerable.Range(0, 24).Select(async index =>
        {
            var byCookie = index % 2 == 0;
            var response = await WriteAsync(host, byCookie ? "Ada" : "Ada:Admin", byCookie ? "Admin" : null);
            return (Expected: byCookie ? HttpStatusCode.BadRequest : HttpStatusCode.Created, Actual: response.StatusCode);
        }));

        Assert.All(answers, answer => Assert.Equal(answer.Expected, answer.Actual));
    }

    [Theory]
    [InlineData(Host.Waits, 0)]
    [InlineData(Host.WaitsThenThrows, 1)]
    public async Task ACallerWhoLeavesDuringTheCheck_StopsIt_AndTheLogNeverHoldsTheToken(Host kind, int warnings)
    {
        await using var host = await StartAsync(kind);
        var signals = host.Services.GetRequiredService<CopySignals>();
        using var leaves = new CancellationTokenSource();
        // The cookie is what makes the API ask for the header alone, where this handler waits.
        var write = WriteAsync(host, $"Ada:Admin:{Secret}", AnyCookie, leaves: leaves);
        Assert.True(await Task.WhenAny(signals.Asked.Task, write) == signals.Asked.Task, "The write was answered without asking the handler that waits.");

        await leaves.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => write);
        await signals.Released.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        // The API logs after it released the copy: only its end says that everything is logged. What a handler threw never
        // escapes, since the host would log it with its message.
        var escaped = await signals.Done.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.True(escaped is null or OperationCanceledException, escaped?.GetType().FullName);
        Assert.Equal(warnings, OfThePackage(host).Count);
        Assert.DoesNotContain(Secret, host.Warnings.Describe(), StringComparison.Ordinal);
        Assert.False(File.Exists(_folder.File(LogsOptions.DefaultRulesFile)));
    }
}
