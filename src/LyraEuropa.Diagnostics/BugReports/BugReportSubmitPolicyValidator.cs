// SPDX-License-Identifier: EUPL-1.2
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace LyraEuropa.Diagnostics.BugReports;

/// <summary>
/// Checks, when the host starts, that <see cref="BugReportOptions.SubmitPolicy"/> names an authorization policy the
/// host registered: a wrong name stops the start with a message naming the setting, instead of failing at the first
/// report. Without a <see cref="BugReportOptions.SubmitPolicy"/> there is nothing to check.
/// </summary>
internal sealed class BugReportSubmitPolicyValidator(IServiceProvider services) : IValidateOptions<BugReportOptions>
{
    /// <inheritdoc />
    public ValidateOptionsResult Validate(string? name, BugReportOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.SubmitPolicy))
            return ValidateOptionsResult.Success;
        // Once, at startup, before any request, in a scope of its own: a host may register a scoped provider, which the
        // root provider refuses to give under scope validation. The default provider completes at once.
        using var scope = services.CreateScope();
        var policy = scope.ServiceProvider.GetService<IAuthorizationPolicyProvider>()?.GetPolicyAsync(options.SubmitPolicy).GetAwaiter().GetResult();
        return policy is not null
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail($"{BugReportOptions.ConfigurationSection}:SubmitPolicy '{options.SubmitPolicy}' is not a registered authorization policy (AddAuthorization, AddPolicy).");
    }
}