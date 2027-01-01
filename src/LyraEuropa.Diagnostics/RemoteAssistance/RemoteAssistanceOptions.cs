// SPDX-License-Identifier: EUPL-1.2
using System.Security.Claims;

namespace LyraEuropa.Diagnostics.RemoteAssistance;

/// <summary>
/// The settings of remote assistance, read from the <c>LyraRemoteAssistance</c> configuration section then
/// <c>AddLyraRemoteAssistance(o =&gt; ...)</c>, which has the last word. Every limit is checked when the host starts.
/// </summary>
public sealed class RemoteAssistanceOptions
{
    /// <summary>How long a code the user generated can be entered: 5 minutes by default, 1 to 30 minutes.</summary>
    public TimeSpan CodeLifetime { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>How long a session lasts at most once the code was entered: 30 minutes by default, 1 minute to
    /// 8 hours. The user or the assistant can stop it at any time before.</summary>
    public TimeSpan SessionLifetime { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>How long a running session goes on without a sign of life from its user's browser, signed in as that user:
    /// 60 seconds by default, 30 seconds to 30 minutes. A closed tab or a sign-out ends the session after that time, and
    /// the assistant no longer sees the last page. It is counted from the last sign of life, up to a quarter of that time (25
    /// seconds at most) before the user left or the network was cut, and connecting again takes the browser a few seconds, ten or
    /// more after several failures: a page load does not end the session, a network cut of about half that time does not
    /// either, one that comes close to it may.</summary>
    public TimeSpan UserAbsenceTimeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>The window the failed attempts and the generated codes are counted over: 15 minutes by default.</summary>
    public TimeSpan AttemptWindow { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>Wrong codes one assistant may enter within <see cref="AttemptWindow"/> before every further attempt of
    /// theirs is refused until the window moves on: 5 by default.</summary>
    public int MaxFailedAttemptsPerViewer { get; set; } = 5;

    /// <summary>Wrong codes all assistants together may enter within <see cref="AttemptWindow"/> before every attempt
    /// is refused, so many accounts cannot share a guessing campaign: 50 by default.</summary>
    public int MaxFailedAttemptsTotal { get; set; } = 50;

    /// <summary>Codes one user may generate within <see cref="AttemptWindow"/>: 10 by default.</summary>
    public int MaxCodesPerUser { get; set; } = 10;

    /// <summary>Codes waiting to be entered at the same time, all users together: 1 000 by default, so a guess
    /// among the million possible codes stays a one in a thousand chance at worst.</summary>
    public int MaxPendingCodes { get; set; } = 1000;

    /// <summary>The largest page snapshot the user's browser may send, in bytes: 2 MiB by default.</summary>
    public int MaxSnapshotBytes { get; set; } = 2 * 1024 * 1024;

    /// <summary>The largest number of nodes in one snapshot: 50 000 by default.</summary>
    public int MaxSnapshotNodes { get; set; } = 50_000;

    /// <summary>Pages one session's browser may send per minute, beyond which a page is refused (429) without being
    /// read: 300 by default (the browser's script sends at most one every 300 ms), 10 to 6 000.</summary>
    public int MaxSnapshotsPerMinute { get; set; } = 300;

    /// <summary>The roles the default <see cref="RemoteAssistanceDefaults.ViewerPolicy"/> accepts, any one of them.
    /// Left empty (the default), <see cref="RemoteAssistanceDefaults.AdminRole"/> and
    /// <see cref="RemoteAssistanceDefaults.AssistantRole"/> apply; the roles given here (configuration section or code)
    /// replace those two, they never add to them. A host that registers its own policy under that name replaces this
    /// check.</summary>
    public IList<string> ViewerRoles { get; } = [];

    /// <summary>The roles the default policy accepts: <see cref="ViewerRoles"/>, or the two default roles when it is
    /// empty.</summary>
    internal IReadOnlyList<string> EffectiveViewerRoles =>
        ViewerRoles.Count == 0 ? [RemoteAssistanceDefaults.AdminRole, RemoteAssistanceDefaults.AssistantRole] : [.. ViewerRoles];

    /// <summary>The claim that identifies a user and an assistant: <see cref="ClaimTypes.NameIdentifier"/> by
    /// default. A principal without it can neither generate nor enter a code.</summary>
    public string UserIdClaimType { get; set; } = ClaimTypes.NameIdentifier;

    /// <summary>The claim naming the tenant (organization) of a multi-tenant application, none by default. When set,
    /// a code is only accepted from an assistant whose claim has the same value as the user's, and a principal
    /// without the claim can neither generate nor enter a code.</summary>
    public string? TenantClaimType { get; set; }
}

/// <summary>The names remote assistance uses by default.</summary>
public static class RemoteAssistanceDefaults
{
    /// <summary>The address the endpoints answer under when the host names none.</summary>
    public const string Pattern = "/remote-assistance";

    /// <summary>The configuration section <see cref="RemoteAssistanceOptions"/> is read from.</summary>
    public const string ConfigurationSection = "LyraRemoteAssistance";

    /// <summary>The authorization policy an assistant must satisfy to enter a code and watch a page.</summary>
    public const string ViewerPolicy = "LyraRemoteAssistanceViewer";

    /// <summary>The dedicated role of the people who assist users without being administrators.</summary>
    public const string AssistantRole = "RemoteAssistant";

    /// <summary>The administrators' role, accepted by the default policy as well.</summary>
    public const string AdminRole = "Admin";

    /// <summary>The header every <c>POST</c> of remote assistance must carry (any value): a cross-site page cannot
    /// send it without the host's consent (CORS), so no other site can act for the user or the assistant.</summary>
    public const string RequestHeader = "X-Lyra-Remote-Assistance";

    /// <summary>The attribute that marks an element and everything inside it as sensitive: its texts and values are
    /// never sent, a mask takes their place; its elements keep only presentation attributes (no label, address, data
    /// value, checked or selected state), and their inline style no declaration that may carry an address. Their
    /// <c>class</c> and <c>id</c> are kept: they may tell a validity state or a card brand. Outside it, texts, images
    /// (a <c>data:</c> QR code) and the query strings of links are sent: mark two-factor setup pages, recovery codes,
    /// <c>contenteditable</c> secrets and signed links with it.</summary>
    public const string SensitiveAttribute = "data-lyra-sensitive";
}
