// SPDX-License-Identifier: EUPL-1.2
using Microsoft.Extensions.Options;

namespace LyraEuropa.Diagnostics.RemoteAssistance;

/// <summary>Refuses, when the host starts, the <see cref="RemoteAssistanceOptions"/> that would weaken the codes or
/// leave nothing usable.</summary>
internal sealed class RemoteAssistanceOptionsValidator : IValidateOptions<RemoteAssistanceOptions>
{
    private const string Section = RemoteAssistanceDefaults.ConfigurationSection;

    /// <inheritdoc />
    public ValidateOptionsResult Validate(string? name, RemoteAssistanceOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var failures = new List<string>();
        Between(failures, nameof(options.CodeLifetime), options.CodeLifetime, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(30));
        Between(failures, nameof(options.SessionLifetime), options.SessionLifetime, TimeSpan.FromMinutes(1), TimeSpan.FromHours(8));
        Between(failures, nameof(options.UserAbsenceTimeout), options.UserAbsenceTimeout, TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(30));
        Between(failures, nameof(options.AttemptWindow), options.AttemptWindow, TimeSpan.FromMinutes(1), TimeSpan.FromDays(1));
        Between(failures, nameof(options.MaxFailedAttemptsPerViewer), options.MaxFailedAttemptsPerViewer, 1, 20);
        Between(failures, nameof(options.MaxFailedAttemptsTotal), options.MaxFailedAttemptsTotal, 1, 1000);
        Between(failures, nameof(options.MaxCodesPerUser), options.MaxCodesPerUser, 1, 100);
        Between(failures, nameof(options.MaxPendingCodes), options.MaxPendingCodes, 1, 10_000);
        Between(failures, nameof(options.MaxSnapshotBytes), options.MaxSnapshotBytes, 16 * 1024, 32 * 1024 * 1024);
        Between(failures, nameof(options.MaxSnapshotNodes), options.MaxSnapshotNodes, 100, 1_000_000);
        Between(failures, nameof(options.MaxSnapshotsPerMinute), options.MaxSnapshotsPerMinute, 10, 6000);
        if (options.ViewerRoles.Any(string.IsNullOrWhiteSpace))
            failures.Add($"{Section}:ViewerRoles must not name an empty role (left empty, the default roles apply).");
        if (string.IsNullOrWhiteSpace(options.UserIdClaimType))
            failures.Add($"{Section}:UserIdClaimType is required: the claim that identifies a user.");
        if (options.TenantClaimType is { } tenant && string.IsNullOrWhiteSpace(tenant))
            failures.Add($"{Section}:TenantClaimType must be left out or name a claim, never be blank.");
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    private static void Between<T>(List<string> failures, string setting, T value, T min, T max)
        where T : IComparable<T>
    {
        if (value.CompareTo(min) < 0 || value.CompareTo(max) > 0)
            failures.Add($"{Section}:{setting} {value} must be between {min} and {max}.");
    }
}
