// SPDX-License-Identifier: EUPL-1.2
using System.Security.Claims;

namespace LyraEuropa.Diagnostics.RemoteAssistance;

/// <summary>A user or an assistant, as remote assistance knows them: an identifier, a name shown to the other
/// side, and the tenant when the application has several.</summary>
/// <param name="Id">The value of <see cref="RemoteAssistanceOptions.UserIdClaimType"/>.</param>
/// <param name="DisplayName">The principal's name (<see cref="ClaimsIdentity.Name"/>), else the identifier.</param>
/// <param name="Tenant">The value of <see cref="RemoteAssistanceOptions.TenantClaimType"/>, <see langword="null"/>
/// when the application has no tenants.</param>
internal sealed record RemoteAssistanceParticipant(string Id, string DisplayName, string? Tenant)
{
    /// <summary>
    /// Reads the participant from a principal, or <see langword="null"/> when it cannot take part: not
    /// authenticated, no identifier, or no tenant in a multi-tenant application.
    /// </summary>
    public static RemoteAssistanceParticipant? From(ClaimsPrincipal? principal, RemoteAssistanceOptions options)
    {
        if (principal?.Identity?.IsAuthenticated != true)
            return null;
        var id = principal.FindFirst(options.UserIdClaimType)?.Value;
        if (string.IsNullOrWhiteSpace(id))
            return null;
        string? tenant = null;
        if (options.TenantClaimType is { } tenantClaim)
        {
            tenant = principal.FindFirst(tenantClaim)?.Value;
            if (string.IsNullOrWhiteSpace(tenant))
                return null;
        }

        var name = principal.Identity.Name;
        return new RemoteAssistanceParticipant(id, string.IsNullOrWhiteSpace(name) ? id : name, tenant);
    }

    /// <summary>Whether this participant is the same person as <paramref name="other"/> (same identifier and tenant).</summary>
    public bool IsSamePerson(RemoteAssistanceParticipant other) =>
        string.Equals(Id, other.Id, StringComparison.Ordinal) && string.Equals(Tenant, other.Tenant, StringComparison.Ordinal);
}

/// <summary>Counts events per key over a sliding window: the wrong codes of an assistant, the codes of a user.</summary>
internal sealed class SlidingWindowCounter(TimeSpan window)
{
    private readonly Dictionary<string, Queue<DateTimeOffset>> _events = new(StringComparer.Ordinal);

    /// <summary>The events of <paramref name="key"/> still inside the window at <paramref name="now"/>.</summary>
    public int Count(string key, DateTimeOffset now)
    {
        if (!_events.TryGetValue(key, out var times))
            return 0;
        while (times.Count > 0 && times.Peek() <= now - window)
            times.Dequeue();
        if (times.Count == 0)
            _events.Remove(key);
        return times.Count;
    }

    /// <summary>Adds an event of <paramref name="key"/> at <paramref name="now"/>.</summary>
    public void Add(string key, DateTimeOffset now)
    {
        if (!_events.TryGetValue(key, out var times))
            _events[key] = times = new Queue<DateTimeOffset>();
        times.Enqueue(now);
    }

    /// <summary>Forgets the keys whose events all left the window, so the counter does not grow with the users.</summary>
    public void Prune(DateTimeOffset now)
    {
        foreach (var key in _events.Keys.ToList())
            Count(key, now);
    }
}
