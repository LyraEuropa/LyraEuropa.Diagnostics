// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using Microsoft.AspNetCore.Http;

namespace LyraEuropa.Diagnostics.Api;

/// <summary>
/// Reads the query string of an API request strictly: unlike a page address a person edits, a value a program sends
/// wrong is refused, never ignored. The first refusal is kept in <see cref="Error"/>; a refused value reads as absent.
/// </summary>
internal sealed class ApiParameters(IQueryCollection query)
{
    private static readonly string[] DateFormats =
        ["yyyy-MM-dd", "yyyy-MM-ddTHH:mmK", "yyyy-MM-ddTHH:mm:ssK", "yyyy-MM-ddTHH:mm:ss.FFFFFFFK"];

    /// <summary>The query read.</summary>
    public IQueryCollection Query => query;

    /// <summary>Why the request is refused, or null.</summary>
    public string? Error { get; private set; }

    /// <summary>Refuses the request.</summary>
    public void Refuse(string error) => Error ??= error;

    /// <summary>The trimmed value of <paramref name="name"/>, or null when empty; refused beyond
    /// <paramref name="maxLength"/> characters.</summary>
    public string? Text(string name, int maxLength)
    {
        var value = query[name].ToString().Trim();
        if (value.Length == 0)
            return null;
        if (value.Length <= maxLength)
            return value;
        Refuse($"'{name}' is at most {maxLength} characters.");
        return null;
    }

    /// <summary>A whole number from <paramref name="min"/> to <paramref name="max"/>, or null when absent.</summary>
    public int? Number(string name, int min, int max)
    {
        if (Text(name, 12) is not { } text)
            return null;
        if (int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number >= min && number <= max)
            return number;
        Refuse($"'{name}' is a whole number from {min} to {max}.");
        return null;
    }

    /// <summary><c>true</c> or <c>false</c>, or null when absent.</summary>
    public bool? Flag(string name)
    {
        if (Text(name, 5) is not { } text)
            return null;
        if (bool.TryParse(text, out var flag))
            return flag;
        Refuse($"'{name}' is true or false.");
        return null;
    }

    /// <summary>A name of <typeparamref name="T"/> (case ignored, never its number), or null when absent.</summary>
    public T? Named<T>(string name)
        where T : struct, Enum
    {
        if (Text(name, 64) is not { } text)
            return null;
        if (NameOf<T>(text) is { } value)
            return value;
        Refuse($"'{name}' is one of {string.Join(", ", Enum.GetNames<T>())}.");
        return null;
    }

    /// <summary>An ISO 8601 date or instant, UTC when it names no offset, or null when absent.</summary>
    public DateTimeOffset? Instant(string name)
    {
        if (Text(name, 40) is not { } text)
            return null;
        if (ParseInstant(text) is { } instant)
            return instant;
        Refuse($"'{name}' is an ISO 8601 date, such as 2026-01-31 or 2026-01-31T13:45:00Z.");
        return null;
    }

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
