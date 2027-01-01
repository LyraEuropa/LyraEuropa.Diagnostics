// SPDX-License-Identifier: EUPL-1.2
namespace LyraEuropa.Diagnostics;

/// <summary>
/// What the JSON API of the logs (<c>MapLyraLogsApi</c>) offers and how much one request may ask for. What is turned
/// off has no route, and <c>GET {pattern}/capabilities</c> says so, so a screen hides it. Read once, when the API is
/// mapped.
/// </summary>
public sealed class LyraLogsApiOptions
{
    /// <summary>The default <see cref="MaxPageSize"/>.</summary>
    public const int DefaultMaxPageSize = 200;

    /// <summary>The default <see cref="MaxPeriodDays"/>: a hundred years.</summary>
    public const int DefaultMaxPeriodDays = 36500;

    /// <summary>True (the default) to offer the exclusion rules: list, preview count, add, edit, enable and delete. The
    /// rules apply to the excluded tab whether or not they can be managed here.</summary>
    public bool Rules { get; set; } = true;

    /// <summary>True (the default) to offer the purge of old log files.</summary>
    public bool Purge { get; set; } = true;

    /// <summary>True (the default) to offer the download of a log file.</summary>
    public bool Download { get; set; } = true;

    /// <summary>The most entries one request returns, from 1 to <see cref="LogsOptions.MaxPageSize"/>;
    /// <see cref="DefaultMaxPageSize"/> by default.</summary>
    public int MaxPageSize { get; set; } = DefaultMaxPageSize;

    /// <summary>The longest period one request covers, in days, from 1 to <see cref="DefaultMaxPeriodDays"/> (the
    /// default). A request without a start date starts that long before its end (now without one), and one asking
    /// for more is refused.</summary>
    public int MaxPeriodDays { get; set; } = DefaultMaxPeriodDays;

    /// <summary>
    /// The days of log files the host keeps, which a purge starts from when the request names none, from 1 to 36500.
    /// Null (the default) takes the file logger's <see cref="FileLoggingOptions.RetentionDays"/> when the host writes
    /// its files with <c>AddLyraFileLogging</c>. A host that writes them otherwise (Serilog, say) gives its own
    /// retention here; without any, the request must name the days.
    /// </summary>
    public int? RetentionDays { get; set; }
}
