// SPDX-License-Identifier: EUPL-1.2
using System.Text.RegularExpressions;

namespace LyraEuropa.Diagnostics.RemoteAssistance;

/// <summary>What an element of a <see cref="PageSnapshot"/> is, for <see cref="SnapshotTree"/> and
/// <see cref="PageSnapshotRenderer"/> alike: dropped, without content, marked sensitive, or holding a secret.</summary>
internal static partial class SnapshotRules
{
    /// <summary>Elements dropped with everything inside: they run code, embed other documents or change how the
    /// document is read. <c>noscript</c> too: without scripts its content would show. The SVG animation elements
    /// too: they set another element's attribute (an address, a value) after every filter ran.</summary>
    private static readonly HashSet<string> DroppedElements = new(StringComparer.Ordinal)
    {
        "script", "noscript", "iframe", "frame", "frameset", "object", "embed", "applet", "base", "meta", "link",
        "template", "portal", "fencedframe", "animate", "set", "animatemotion", "animatetransform", "animatecolor",
        "discard",
    };

    /// <summary>The <c>input</c> types that are a choice: their state (<c>checked</c>) is what a secret would tell.</summary>
    private static readonly HashSet<string> ChoiceInputTypes = new(StringComparer.Ordinal) { "checkbox", "radio" };

    /// <summary>The elements that never have content.</summary>
    public static readonly HashSet<string> VoidElements = new(StringComparer.Ordinal)
    {
        "area", "br", "col", "hr", "img", "input", "source", "track", "wbr",
    };

    /// <summary>The <c>autocomplete</c> tokens of the fields whose value is a secret: every password, one-time code and
    /// card token of the WHATWG autofill list.</summary>
    private static readonly HashSet<string> SensitiveAutocomplete = new(StringComparer.Ordinal)
    {
        "current-password", "new-password", "one-time-code", "cc-name", "cc-given-name", "cc-additional-name",
        "cc-family-name", "cc-number", "cc-exp", "cc-exp-month", "cc-exp-year", "cc-csc", "cc-type",
    };

    /// <summary>The ASCII whitespace that separates the <c>autocomplete</c> tokens, as the browser reads them.</summary>
    private static readonly char[] AsciiWhitespace = [' ', '\t', '\n', '\f', '\r'];

    /// <summary>Whether an element of this lower-case name is dropped with everything inside: a bad name, or one of
    /// the dropped elements.</summary>
    public static bool IsDroppedElement(string tag) => !TagName().IsMatch(tag) || DroppedElements.Contains(tag);

    /// <summary>Whether the element carries <see cref="RemoteAssistanceDefaults.SensitiveAttribute"/>, in any case.</summary>
    public static bool IsMarkedSensitive(Dictionary<string, string>? attributes) =>
        attributes?.Keys.Any(key => string.Equals(key, RemoteAssistanceDefaults.SensitiveAttribute, StringComparison.OrdinalIgnoreCase)) ?? false;

    /// <summary>A password field, or a field whose <c>autocomplete</c> names a password, a one-time code or a card.</summary>
    public static bool IsSecretField(Dictionary<string, string> attributes) =>
        string.Equals(Attribute(attributes, "type"), "password", StringComparison.OrdinalIgnoreCase)
        || (Attribute(attributes, "autocomplete") ?? string.Empty)
            .Split(AsciiWhitespace, StringSplitOptions.RemoveEmptyEntries)
            .Any(token => SensitiveAutocomplete.Contains(token.ToLowerInvariant()));

    /// <summary>A choice whose <c>autocomplete</c> names a secret: anything but a typed field (a <c>select</c>, an
    /// <c>option</c>), or a radio button or a checkbox. Masked like an element marked sensitive, so neither its state
    /// nor its option texts are shown.</summary>
    public static bool IsSecretChoice(string? tag, Dictionary<string, string>? attributes) =>
        tag is not null && attributes is not null && tag != "textarea"
        && (tag != "input" || ChoiceInputTypes.Contains((Attribute(attributes, "type") ?? string.Empty).ToLowerInvariant()))
        && IsSecretField(attributes);

    /// <summary>A <c>textarea</c> whose <c>autocomplete</c> names a secret: its text is the typed value.</summary>
    public static bool IsSecretTextarea(string? tag, Dictionary<string, string>? attributes) =>
        tag == "textarea" && attributes is not null && IsSecretField(attributes);

    /// <summary>The trimmed value of an attribute, its name read in any case, or <see langword="null"/>.</summary>
    public static string? Attribute(Dictionary<string, string> attributes, string name) =>
        attributes.FirstOrDefault(pair => string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase)).Value?.Trim();

    // Ends with \z, never $: $ also matches before a final line feed, and a browser reads "script\n" as script.
    [GeneratedRegex(@"^[a-z][a-z0-9-]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex TagName();
}
