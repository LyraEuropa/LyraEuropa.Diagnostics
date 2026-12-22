// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json.Serialization;

namespace LyraEuropa.Diagnostics.Logs;

/// <summary>
/// A rule store that also creates a rule as described (disabled, or matching its category as "contained in") and
/// answers it with its id, and edits a rule in place. The default store of <c>AddLyraLogs()</c> implements it. A
/// host's own <see cref="ILogRuleStore"/> may implement it too; without it, a rule is only added enabled with an exact
/// category, switched and deleted, and the JSON API says so in its capabilities.
/// </summary>
public interface ILogRuleEditor : ILogRuleStore
{
    /// <summary>Adds the rule <paramref name="rule"/> describes, numbered with an id never used before. The default
    /// store throws an <see cref="ArgumentException"/> for a blank pattern or a pattern or category longer than
    /// <see cref="LogRule.MaxLength"/>.</summary>
    /// <param name="rule">What the new rule is.</param>
    /// <param name="cancellationToken">Cancels the change.</param>
    Task<LogRuleChange> CreateAsync(LogRuleDefinition rule, CancellationToken cancellationToken = default);

    /// <summary>Replaces the text, category, matching and state of the rule <paramref name="id"/>, which keeps its
    /// id. The default store throws as <see cref="CreateAsync"/> does.</summary>
    /// <param name="id">The rule's id.</param>
    /// <param name="rule">What the rule becomes.</param>
    /// <param name="cancellationToken">Cancels the change.</param>
    Task<LogRuleChange> UpdateAsync(int id, LogRuleDefinition rule, CancellationToken cancellationToken = default);
}

/// <summary>How the category of a rule is compared with the category of an entry, always ignoring case.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<LogCategoryMatch>))]
public enum LogCategoryMatch
{
    /// <summary>The entry's category is the rule's.</summary>
    Exact,

    /// <summary>The entry's category contains the rule's: <c>Orders</c> covers <c>Shop.Orders</c>.</summary>
    Contains,
}

/// <summary>What a rule is, without its id.</summary>
/// <param name="Pattern">The text the message contains.</param>
/// <param name="Category">The category it applies to, or null for every category.</param>
/// <param name="Enabled">Whether it excludes anything.</param>
/// <param name="CategoryMatch">How <paramref name="Category"/> is compared; without a category, a stored rule reads
/// <see cref="LogCategoryMatch.Exact"/>.</param>
public sealed record LogRuleDefinition(
    string Pattern, string? Category = null, bool Enabled = true, LogCategoryMatch CategoryMatch = LogCategoryMatch.Exact);

/// <summary>What creating or editing a rule came to.</summary>
/// <param name="Update">Whether it was saved, and why not.</param>
/// <param name="Rule">The rule as saved, or null when nothing was.</param>
public sealed record LogRuleChange(LogRuleUpdate Update, LogRule? Rule);
