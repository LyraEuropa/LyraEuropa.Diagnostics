// SPDX-License-Identifier: EUPL-1.2
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;

namespace LyraEuropa.Diagnostics.BugReports;

/// <summary>
/// Who may send a report, checked by the submit endpoint itself (the authorization middleware lets it through, see
/// <c>MapLyraBugReports</c>): the host's policy still applies, only its challenge is answered differently.
/// <list type="bullet">
/// <item>The policy is <see cref="BugReportOptions.SubmitPolicy"/> when set, else the one the host put on the route
/// group (or the endpoint), else the host's fallback policy, else any signed-in user.</item>
/// <item>A user the policy's authentication does not sign in gets 401 through the host's authentication challenge, so
/// that a scheme that announces itself (Negotiate, a bearer scheme) adds its <c>WWW-Authenticate</c> header; a
/// redirect the scheme answers with (a cookie scheme's sign-in page, OpenID Connect) is not kept, nor any body it
/// writes: the browser's fetch would follow it into a 200 page for a report never stored.</item>
/// <item>A signed-in user the policy refuses gets 403, without the scheme's access denied page.</item>
/// <item>A host with no scheme to challenge (several schemes and no default challenge scheme, and a policy that names
/// none) gets a plain 401, without a header.</item>
/// </list>
/// </summary>
internal static class BugReportSubmitAuthorization
{
    private static readonly AuthorizationPolicy AnySignedInUser = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build();

    /// <summary>Null when the user may send a report, else the answer: 401 or 403.</summary>
    /// <exception cref="InvalidOperationException"><paramref name="submitPolicy"/> names no registered policy.</exception>
    public static async Task<IResult?> RefusalAsync(HttpContext context, string? submitPolicy)
    {
        var services = context.RequestServices;
        var policy = await PolicyAsync(context, services.GetRequiredService<IAuthorizationPolicyProvider>(), submitPolicy);
        var authentication = await services.GetRequiredService<IPolicyEvaluator>().AuthenticateAsync(policy, context);
        if (!authentication.Succeeded)
        {
            await ChallengeAsync(context, policy);
            return TypedResults.Unauthorized();
        }
        var authorization = await services.GetRequiredService<IAuthorizationService>().AuthorizeAsync(context.User, context, policy);
        return authorization.Succeeded ? null : TypedResults.StatusCode(StatusCodes.Status403Forbidden);
    }

    private static async Task<AuthorizationPolicy> PolicyAsync(HttpContext context, IAuthorizationPolicyProvider provider, string? submitPolicy)
    {
        if (!string.IsNullOrWhiteSpace(submitPolicy))
        {
            return await provider.GetPolicyAsync(submitPolicy)
                ?? throw new InvalidOperationException($"The bug reports' SubmitPolicy '{submitPolicy}' is not a registered authorization policy.");
        }
        var metadata = context.GetEndpoint()?.Metadata ?? EndpointMetadataCollection.Empty;
        var host = await AuthorizationPolicy.CombineAsync(provider, metadata.GetOrderedMetadata<IAuthorizeData>(), metadata.GetOrderedMetadata<AuthorizationPolicy>());
        return host ?? await provider.GetFallbackPolicyAsync() ?? AnySignedInUser;
    }

    /// <summary>Runs the challenge of the policy's schemes (the default one when it names none) for its headers only:
    /// whatever body it writes is dropped, and the answer stays a 401 without a redirect. A host without a scheme to
    /// challenge (several schemes and no default one, or no authentication at all) gets a plain 401.</summary>
    private static async Task ChallengeAsync(HttpContext context, AuthorizationPolicy policy)
    {
        var schemes = context.RequestServices.GetService<IAuthenticationSchemeProvider>();
        if (policy.AuthenticationSchemes.Count == 0 && (schemes is null || await schemes.GetDefaultChallengeSchemeAsync() is null))
            return;
        var body = context.Features.GetRequiredFeature<IHttpResponseBodyFeature>();
        context.Response.Body = Stream.Null;
        try
        {
            if (policy.AuthenticationSchemes.Count == 0)
                await context.ChallengeAsync();
            foreach (var scheme in policy.AuthenticationSchemes)
                await context.ChallengeAsync(scheme);
        }
        finally
        {
            context.Features.Set(body);
        }
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        context.Response.Headers.Location = default;
        context.Response.Headers.ContentType = default;
        context.Response.ContentLength = null;
    }
}
