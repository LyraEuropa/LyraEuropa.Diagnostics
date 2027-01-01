// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;

namespace LyraEuropa.Diagnostics.Logs;

/// <summary>Reads the names and instants a filter carries as text.</summary>
internal static class LogValues
{
    private static readonly string[] DateFormats =
        ["yyyy-MM-dd", "yyyy-MM-ddTHH:mmK", "yyyy-MM-ddTHH:mm:ssK", "yyyy-MM-ddTHH:mm:ss.FFFFFFFK"];

    /// <summary>The value of <typeparamref name="T"/> named <paramref name="text"/>, or null when it names none.</summary>
    public static T? NameOf<T>(string text)
        where T : struct, Enum =>
        Enum.GetNames<T>().FirstOrDefault(known => known.Equals(text, StringComparison.OrdinalIgnoreCase)) is { } name
            ? Enum.Parse<T>(name)
            : null;

    /// <summary>An ISO 8601 date or instant, or null when <paramref name="text"/> is not one.</summary>
    public static DateTimeOffset? ParseInstant(string text) =>
        DateTimeOffset.TryParseExact(text, DateFormats, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var instant) ? instant : null;
}
