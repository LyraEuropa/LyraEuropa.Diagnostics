// SPDX-License-Identifier: EUPL-1.2
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;

namespace LyraEuropa.Diagnostics.Api;

/// <summary>
/// Tells whether the caller was authenticated by the bearer token of the <c>Authorization</c> header and by nothing else.
/// Such a request cannot be forged by another site: a browser never adds that header by itself, while it adds a cookie.
/// The header alone proves nothing, since it may stand beside a cookie that gives the user. So each scheme that did
/// authenticate the request is asked again, on copies of it: with everything but the header, it must not authenticate; when a
/// cookie or a client certificate came too, it must with the header alone, which must also give all that the user holds.
/// Whatever is in doubt is no bearer caller, and the write then needs its antiforgery token.
/// </summary>
internal static class BearerCaller
{
    private const string Prefix = "Bearer ";

    // Neither the exception nor its message: a handler may write the token there.
    private static readonly Action<ILogger, string, string, Exception?> CheckFailed = LoggerMessage.Define<string, string>(
        LogLevel.Warning, new EventId(1, "BearerCheckFailed"),
        "The authentication scheme \"{Scheme}\" threw {ExceptionType} when asked to authenticate a write by its bearer token alone: the write needs an antiforgery token.");

    public static async Task<bool> IsAsync(HttpContext context)
    {
        // Set by the authorization middleware, and cleared by whoever replaces the user afterwards.
        if (!context.Request.Headers.Authorization.ToString().StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)
            || context.Features.Get<IAuthenticateResultFeature>()?.AuthenticateResult is not { Succeeded: true } authenticated)
            return false;

        // What a browser adds by itself, and the user may come from.
        var ambient = context.Request.Headers.Cookie.Count > 0 || context.Connection.ClientCertificate is not null;
        var proved = new HashSet<(string, string)>();
        foreach (var scheme in await SchemesAsync(context, authenticated))
        {
            // The answer the scheme already gave to this request: a handler authenticates once.
            if (await context.AuthenticateAsync(scheme) is not { Succeeded: true } result)
                continue;
            if (await UserOfTheHeaderAsync(context, scheme, result.Ticket, ambient) is not { } user)
                return false;
            proved.UnionWith(ClaimsOf(user));
        }
        // The user may be someone else than the token says, or hold more: from the scheme, a claims transformation or a
        // middleware. Without a cookie nor a certificate, nothing the browser adds by itself can be the reason.
        return proved.Count > 0 && (!ambient || ClaimsOf(context.User).IsSubsetOf(proved));
    }

    /// <summary>The schemes the user of the request comes from: those the policies of the route name, all merged into one
    /// user, else the default one.</summary>
    private static async Task<IEnumerable<string>> SchemesAsync(HttpContext context, AuthenticateResult authenticated)
    {
        var metadata = context.GetEndpoint()!.Metadata;
        var policy = await AuthorizationPolicy.CombineAsync(
            context.RequestServices.GetRequiredService<IAuthorizationPolicyProvider>(),
            metadata.GetOrderedMetadata<IAuthorizeData>(), metadata.GetOrderedMetadata<AuthorizationPolicy>());
        if (policy is { AuthenticationSchemes.Count: > 0 })
            return policy.AuthenticationSchemes;
        if (await context.RequestServices.GetRequiredService<IAuthenticationSchemeProvider>().GetDefaultAuthenticateSchemeAsync() is not { } known)
            return [];
        // A middleware of the host may have set another user since: the ticket then does not come from this scheme.
        var result = await context.AuthenticateAsync(known.Name);
        return result.Ticket is { } own && own.AuthenticationScheme == authenticated.Ticket?.AuthenticationScheme ? [known.Name] : [];
    }

    /// <summary>The user the header gives under <paramref name="scheme"/>, or null when the header is not what made
    /// <paramref name="ticket"/>.</summary>
    private static async Task<ClaimsPrincipal?> UserOfTheHeaderAsync(HttpContext context, string scheme, AuthenticationTicket ticket, bool ambient)
    {
        var (user, answering) = (ticket.Principal, ticket.AuthenticationScheme);
        try
        {
            // Only beside a cookie or a certificate: without them the copy below is proof enough, and the host may need more
            // than the header to read a token (a tenant, the session, the address).
            if (ambient)
            {
                // Another scheme answers: this one forwards, and had preferred the cookie to the header.
                if (await AuthenticateCopyAsync(context, scheme, HeaderAlone) is not { } alone || alone.AuthenticationScheme != answering)
                    return null;
                user = alone.Principal;
            }
            // The scheme that made the ticket is asked too: one that forwards may only reach it when the header is there.
            foreach (var source in new[] { scheme, answering }.Distinct())
            {
                if ((await AuthenticateCopyAsync(context, source, AllButTheHeader))?.AuthenticationScheme == answering)
                    return null;
            }
            return user;
        }
        // A caller who left ends the check. Any other exception is said here, without its message, even once the caller left.
        catch (Exception exception) when (exception is not OperationCanceledException || !context.RequestAborted.IsCancellationRequested)
        {
            CheckFailed(context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(BearerCaller).FullName!),
                scheme, exception.GetType().FullName!, null);
            return null;
        }
    }

    private static HashSet<(string, string)> ClaimsOf(ClaimsPrincipal user) => [.. user.Claims.Select(claim => (claim.Type, claim.Value))];

    /// <summary>What <paramref name="scheme"/> finds in a copy of the request, or null. The copy is also the current request
    /// (<see cref="IHttpContextAccessor"/>) of whatever runs for it, hence a flow of its own: set in the flow of the caller,
    /// the accessor would lose the original request.</summary>
    private static async Task<AuthenticationTicket?> AuthenticateCopyAsync(HttpContext context, string scheme, Action<HttpContext, HttpContext> fill)
    {
        Task<AuthenticationTicket?> answer;
        using (ExecutionContext.SuppressFlow())
            answer = Task.Run(() => AuthenticateInItsOwnFlowAsync(context, scheme, fill), context.RequestAborted);
        return await answer;
    }

    private static async Task<AuthenticationTicket?> AuthenticateInItsOwnFlowAsync(HttpContext context, string scheme, Action<HttpContext, HttpContext> fill)
    {
        await using var scope = context.RequestServices.CreateAsyncScope();
        var copy = new DefaultHttpContext { RequestServices = scope.ServiceProvider, RequestAborted = context.RequestAborted };
        copy.Request.Method = context.Request.Method;
        copy.Request.Scheme = context.Request.Scheme;
        copy.Request.Host = context.Request.Host;
        copy.Request.PathBase = context.Request.PathBase;
        copy.Request.Path = context.Request.Path;
        fill(context, copy);
        // Before any other service of the copy is made: one may read the current request in its constructor.
        if (scope.ServiceProvider.GetService<IHttpContextAccessor>() is { } accessor)
            accessor.HttpContext = copy;
        // The scheme named by a ticket is not always one of the host.
        return await scope.ServiceProvider.GetRequiredService<IAuthenticationSchemeProvider>().GetSchemeAsync(scheme) is not null
            && await copy.AuthenticateAsync(scheme) is { Succeeded: true } result ? result.Ticket : null;
    }

    /// <summary>The token, without cookie, session, query, client certificate nor address.</summary>
    private static void HeaderAlone(HttpContext context, HttpContext copy) =>
        copy.Request.Headers[HeaderNames.Authorization] = context.Request.Headers.Authorization;

    /// <summary>What a browser adds by itself, what the host already drew from it, and where the request comes from.</summary>
    private static void AllButTheHeader(HttpContext context, HttpContext copy)
    {
        foreach (var header in context.Request.Headers.Where(header => !header.Key.Equals(HeaderNames.Authorization, StringComparison.OrdinalIgnoreCase)))
            copy.Request.Headers[header.Key] = header.Value;
        copy.Request.QueryString = context.Request.QueryString;
        copy.Connection.ClientCertificate = context.Connection.ClientCertificate;
        copy.Connection.RemoteIpAddress = context.Connection.RemoteIpAddress;
        copy.Connection.RemotePort = context.Connection.RemotePort;
        copy.Connection.LocalIpAddress = context.Connection.LocalIpAddress;
        copy.Connection.LocalPort = context.Connection.LocalPort;
        copy.Items = new Dictionary<object, object?>(context.Items);
        copy.Features.Set(context.Features.Get<ISessionFeature>());
    }
}
