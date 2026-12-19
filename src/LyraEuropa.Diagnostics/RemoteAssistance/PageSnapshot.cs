// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json.Serialization;

namespace LyraEuropa.Diagnostics.RemoteAssistance;

/// <summary>
/// The user's page as their browser sends it: the window, the style sheets, and the elements of <c>&lt;body&gt;</c> as
/// a flat list where each node names its parent by index (an earlier node, or -1 for a root), so a deep page never
/// nests the JSON. The browser masks the sensitive values before sending; the server masks them again
/// (<see cref="PageSnapshotRenderer"/>), so a modified script still leaks nothing the server can recognize.
/// </summary>
internal sealed class PageSnapshot
{
    /// <summary>The page's address.</summary>
    [JsonPropertyName("url")]
    public string? Url { get; set; }

    /// <summary>The page's title.</summary>
    [JsonPropertyName("title")]
    public string? Title { get; set; }

    /// <summary>The window's width, in CSS pixels.</summary>
    [JsonPropertyName("width")]
    public int Width { get; set; }

    /// <summary>The window's height, in CSS pixels.</summary>
    [JsonPropertyName("height")]
    public int Height { get; set; }

    /// <summary>The horizontal scroll, in CSS pixels.</summary>
    [JsonPropertyName("scrollX")]
    public int ScrollX { get; set; }

    /// <summary>The vertical scroll, in CSS pixels.</summary>
    [JsonPropertyName("scrollY")]
    public int ScrollY { get; set; }

    /// <summary>The attributes of <c>&lt;html&gt;</c> (a theme class, the language).</summary>
    [JsonPropertyName("htmlAttributes")]
    public Dictionary<string, string>? HtmlAttributes { get; set; }

    /// <summary>The addresses of the page's linked style sheets.</summary>
    [JsonPropertyName("stylesheets")]
    public List<string>? Stylesheets { get; set; }

    /// <summary>The texts of the page's <c>&lt;style&gt;</c> elements of <c>&lt;head&gt;</c>.</summary>
    [JsonPropertyName("styles")]
    public List<string>? Styles { get; set; }

    /// <summary>The nodes, a parent always before its children.</summary>
    [JsonPropertyName("nodes")]
    public List<SnapshotNode>? Nodes { get; set; }
}

/// <summary>One node of a <see cref="PageSnapshot"/>: an element (<see cref="Tag"/> set) or a text.</summary>
internal sealed class SnapshotNode
{
    /// <summary>The index of the parent node, -1 for a root.</summary>
    [JsonPropertyName("p")]
    public int Parent { get; set; } = -1;

    /// <summary>The element's tag name, <see langword="null"/> for a text node.</summary>
    [JsonPropertyName("t")]
    public string? Tag { get; set; }

    /// <summary>The text of a text node.</summary>
    [JsonPropertyName("x")]
    public string? Text { get; set; }

    /// <summary>The element's attributes, the current value and checked state of a field included.</summary>
    [JsonPropertyName("a")]
    public Dictionary<string, string>? Attributes { get; set; }
}
