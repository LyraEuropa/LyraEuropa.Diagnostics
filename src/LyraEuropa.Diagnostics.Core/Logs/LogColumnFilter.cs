// SPDX-License-Identifier: EUPL-1.2
namespace LyraEuropa.Diagnostics.Logs;

/// <summary>
/// The filter of one column of a grid (<see cref="LogSearch.Filters"/>): one condition, or two joined by
/// <see cref="Or"/>. The JSON API reads the same filters from its query string. Texts compare without case; a level is
/// written by its <see cref="LogSeverity"/> name and an instant in ISO 8601, UTC when it names no offset.
/// </summary>
/// <param name="Field">The column.</param>
/// <param name="Operator">How it is compared.</param>
/// <param name="Value">What it is compared with; the values of <see cref="LogFilterOperator.In"/> and
/// <see cref="LogFilterOperator.NotIn"/> are joined by <see cref="ListSeparator"/>. Null or empty for an operator that
/// reads no value.</param>
public sealed record LogColumnFilter(LogFilterField Field, LogFilterOperator Operator, string? Value = null)
{
    /// <summary>Joins the values of a list: the ASCII unit separator, which no typed value holds.</summary>
    public const char ListSeparator = (char)0x1F;

    /// <summary>The second condition on the same column, or null.</summary>
    public LogFilterOperator? SecondOperator { get; init; }

    /// <summary>What the second condition compares with.</summary>
    public string? SecondValue { get; init; }

    /// <summary>True when either condition is enough, false (the default) when both must hold.</summary>
    public bool Or { get; init; }
}

/// <summary>The columns <see cref="LogColumnFilter"/> filters.</summary>
public enum LogFilterField
{
    /// <summary>When the event happened.</summary>
    Timestamp,

    /// <summary>The level.</summary>
    Level,

    /// <summary>The category.</summary>
    Category,

    /// <summary>The rendered message.</summary>
    Message,

    /// <summary>The correlation id.</summary>
    CorrelationId,

    /// <summary>The exception.</summary>
    Exception,
}

/// <summary>How <see cref="LogColumnFilter"/> compares. An instant is compared by equality and order, a level by those
/// and by list, a text by everything but order.</summary>
public enum LogFilterOperator
{
    /// <summary>The text contains the value.</summary>
    Contains,

    /// <summary>The text does not contain the value.</summary>
    DoesNotContain,

    /// <summary>The same value.</summary>
    Equals,

    /// <summary>Another value.</summary>
    NotEquals,

    /// <summary>The text starts with the value.</summary>
    StartsWith,

    /// <summary>The text ends with the value.</summary>
    EndsWith,

    /// <summary>Later, or more severe.</summary>
    GreaterThan,

    /// <summary>The same, later or more severe.</summary>
    GreaterThanOrEqual,

    /// <summary>Earlier, or less severe.</summary>
    LessThan,

    /// <summary>The same, earlier or less severe.</summary>
    LessThanOrEqual,

    /// <summary>The entry has no such text.</summary>
    IsNull,

    /// <summary>The entry has such a text, even empty.</summary>
    IsNotNull,

    /// <summary>The entry has no such text, or an empty one.</summary>
    IsEmpty,

    /// <summary>The entry has such a text, not empty.</summary>
    IsNotEmpty,

    /// <summary>One of the values of the list.</summary>
    In,

    /// <summary>None of the values of the list.</summary>
    NotIn,
}
