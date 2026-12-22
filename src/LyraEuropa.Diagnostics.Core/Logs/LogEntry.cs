// SPDX-License-Identifier: EUPL-1.2
namespace LyraEuropa.Diagnostics.Logs;

/// <summary>Serilog's levels, from the most verbose to the most severe; a filter keeps a level and above.</summary>
public enum LogSeverity
{
    /// <summary>The most detailed tracing (Microsoft's <c>Trace</c>).</summary>
    Verbose,

    /// <summary>Diagnostic detail.</summary>
    Debug,

    /// <summary>The normal course of the application; an event without a level reads as this one.</summary>
    Information,

    /// <summary>Something unexpected that did not stop the work.</summary>
    Warning,

    /// <summary>A failure of the current operation.</summary>
    Error,

    /// <summary>A failure of the application (Microsoft's <c>Critical</c>).</summary>
    Fatal,
}

/// <summary>One log event read from a file: what the page lists, filters, details and exports.</summary>
/// <param name="Timestamp">When the event happened, in UTC.</param>
/// <param name="Level">Its level; an event without one is <see cref="LogSeverity.Information"/>.</param>
/// <param name="Message">The rendered message.</param>
/// <param name="Template">The message template, when the file carries one.</param>
/// <param name="Category">The <c>SourceContext</c> property, when present.</param>
/// <param name="Exception">The exception text, when present.</param>
/// <param name="CorrelationId">The first of <c>CorrelationId</c>, <c>RequestId</c>, <c>TraceId</c> and the trace id.</param>
/// <param name="Request">The request method and path, when present.</param>
/// <param name="Properties">The other properties, in file order, their values as text.</param>
public sealed record LogEntry(
    DateTimeOffset Timestamp,
    LogSeverity Level,
    string Message,
    string? Template,
    string? Category,
    string? Exception,
    string? CorrelationId,
    string? Request,
    IReadOnlyList<KeyValuePair<string, string>> Properties)
{
    /// <summary>The file the event was read from.</summary>
    public string File { get; init; } = "";

    /// <summary>Its line number in that file, unknown when the file was read from its end.</summary>
    public int? Line { get; init; }

    /// <summary>The order the event was read in, used to keep events of the same instant in file order.</summary>
    public long Sequence { get; init; }

    /// <summary>The byte of <see cref="File"/> at which the line that opens the event starts. With the file's name it
    /// identifies the event across reads: appending to the file, reading it from its end or adding other files leaves
    /// it unchanged.</summary>
    public long Offset { get; init; }
}

/// <summary>An entry as a tab lists it: the rule that excludes it on the excluded tab, none on the journal.</summary>
/// <param name="Entry">The entry.</param>
/// <param name="Rule">The first enabled rule that matches it, or null when none does (a journal entry).</param>
public sealed record LogRow(LogEntry Entry, LogRule? Rule);
