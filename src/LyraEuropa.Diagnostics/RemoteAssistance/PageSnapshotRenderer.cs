// SPDX-License-Identifier: EUPL-1.2
using System.Text;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;
using System.Text.Unicode;

namespace LyraEuropa.Diagnostics.RemoteAssistance;

/// <summary>
/// Turns a <see cref="PageSnapshot"/> into the document the assistant sees, and nothing else: no script, no frame, no
/// event handler, no script address, every text and attribute encoded, and the sensitive values masked whatever the
/// browser sent: the value of a password field, of an <c>input</c> or <c>textarea</c> whose <c>autocomplete</c> names a
/// password, a one-time code or a card (every such WHATWG token, separated by any ASCII whitespace); the value of a hidden field (antiforgery tokens) dropped; every text and value
/// inside an element marked <see cref="RemoteAssistanceDefaults.SensitiveAttribute"/> masked, its attributes reduced to
/// presentation ones (no label, address, data or state), its inline style without any declaration that may carry an
/// address, its field values shown as a mask whether filled or not. A choice whose <c>autocomplete</c> names one of
/// those secrets (a <c>select</c> with its options, an <c>option</c>, a radio button, a checkbox, any element other
/// than a typed field) is masked the same way: no selected or checked state, no option text. An attribute sent twice
/// under names differing only by case is written once, the first kept. The page's address loses its query, fragment
/// and credentials (reset tokens, <c>#access_token</c>).
/// </summary>
internal static partial class PageSnapshotRenderer
{
    /// <summary>What a masked value or text shows: never its length.</summary>
    public const string Mask = "••••••";

    private const int MaxUrlLength = 2048;
    private const int MaxTitleLength = 500;
    private const int MaxDimension = 100_000;

    private static readonly HtmlEncoder Encoder = HtmlEncoder.Create(UnicodeRanges.All);

    /// <summary>Elements dropped with everything inside: they run code, embed other documents or change how the
    /// document is read. <c>noscript</c> too: without scripts its content would show. The SVG animation elements
    /// too: they set another element's attribute (an address, a value) after every filter ran.</summary>
    private static readonly HashSet<string> DroppedElements = new(StringComparer.Ordinal)
    {
        "script", "noscript", "iframe", "frame", "frameset", "object", "embed", "applet", "base", "meta", "link",
        "template", "portal", "fencedframe", "animate", "set", "animatemotion", "animatetransform", "animatecolor",
        "discard",
    };

    /// <summary>The only attributes an element inside <see cref="RemoteAssistanceDefaults.SensitiveAttribute"/> keeps:
    /// presentation, never a label (<c>title</c>, <c>aria-label</c>, <c>alt</c>, <c>placeholder</c>), an address, a
    /// <c>data-*</c> value nor a state (<c>value</c>, <c>checked</c>, <c>selected</c>).</summary>
    private static readonly HashSet<string> SensitivePresentationAttributes = new(StringComparer.Ordinal)
    {
        "class", "style", "id", "role", "type", "dir", "hidden", "disabled", "readonly", "width", "height", "colspan",
        "rowspan", "span", "size", "cols", "rows", "multiple", "aria-hidden", RemoteAssistanceDefaults.SensitiveAttribute,
    };

    /// <summary>The <c>input</c> types that are a choice: their state (<c>checked</c>) is what a secret would tell.</summary>
    private static readonly HashSet<string> ChoiceInputTypes = new(StringComparer.Ordinal) { "checkbox", "radio" };

    /// <summary>The <c>input</c> types that show no typed value.</summary>
    private static readonly HashSet<string> ValuelessInputTypes = new(StringComparer.Ordinal)
    {
        "hidden", "checkbox", "radio", "file", "image",
    };

    private static readonly HashSet<string> VoidElements = new(StringComparer.Ordinal)
    {
        "area", "br", "col", "hr", "img", "input", "source", "track", "wbr",
    };

    private static readonly HashSet<string> DroppedAttributes = new(StringComparer.Ordinal)
    {
        "srcdoc", "action", "formaction", "ping", "http-equiv", "nonce", "autofocus",
    };

    private static readonly HashSet<string> UrlAttributes = new(StringComparer.Ordinal)
    {
        "href", "src", "srcset", "poster", "background", "cite", "data", "xlink:href", "longdesc", "manifest", "icon",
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

    /// <summary>
    /// The document for the assistant, or <see langword="null"/> when the snapshot is malformed (no node, too many, a
    /// parent that is not an earlier node).
    /// </summary>
    public static RemotePageView? Render(PageSnapshot snapshot, int maxNodes)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var nodes = snapshot.Nodes;
        if (nodes is null || nodes.Count == 0 || nodes.Count > maxNodes)
            return null;
        for (var index = 0; index < nodes.Count; index++)
        {
            if (nodes[index] is null || nodes[index].Parent < -1 || nodes[index].Parent >= index)
                return null;
        }

        var tree = new SnapshotTree(nodes);
        var html = new StringBuilder();
        html.Append("<!DOCTYPE html><html");
        AppendAttributes(html, "html", snapshot.HtmlAttributes, masked: false);
        html.Append("><head><meta charset=\"utf-8\"><title>").Append(Encoder.Encode(Clip(snapshot.Title, MaxTitleLength))).Append("</title>");
        foreach (var sheet in snapshot.Stylesheets ?? [])
        {
            if (IsHttpOrRooted(sheet))
                html.Append("<link rel=\"stylesheet\" href=\"").Append(Encoder.Encode(sheet.Trim())).Append("\">");
        }

        foreach (var style in snapshot.Styles ?? [])
            html.Append("<style>").Append(EscapeCss(style)).Append("</style>");
        html.Append("</head>");
        WriteBody(html, tree);
        html.Append("</html>");

        var url = Clip(PageAddress(snapshot.Url), MaxUrlLength);
        return new RemotePageView(html.ToString(), url, Clip(snapshot.Title, MaxTitleLength),
            Math.Clamp(snapshot.Width, 0, MaxDimension), Math.Clamp(snapshot.Height, 0, MaxDimension),
            Math.Clamp(snapshot.ScrollX, 0, MaxDimension * 10), Math.Clamp(snapshot.ScrollY, 0, MaxDimension * 10));
    }

    /// <summary>Writes the roots: a <c>body</c> root lends its attributes to the document's body, its children go in.</summary>
    private static void WriteBody(StringBuilder html, SnapshotTree tree)
    {
        var bodyRoot = tree.Roots.FirstOrDefault(root => tree.Nodes[root].Tag == "body", -1);
        html.Append("<body");
        if (bodyRoot >= 0)
            AppendAttributes(html, "body", tree.Nodes[bodyRoot].Attributes, tree.Sensitive[bodyRoot]);
        html.Append('>');
        foreach (var root in tree.Roots)
        {
            if (root == bodyRoot)
                WriteChildren(html, tree, root);
            else if (tree.Nodes[root].Tag != "body")
                WriteNode(html, tree, root);
        }

        html.Append("</body>");
    }

    private static void WriteChildren(StringBuilder html, SnapshotTree tree, int parent)
    {
        foreach (var child in tree.Children[parent])
            WriteNode(html, tree, child);
    }

    /// <summary>Writes a node and its descendants without recursion: a deep page cannot exhaust the stack.</summary>
    private static void WriteNode(StringBuilder html, SnapshotTree tree, int start)
    {
        var stack = new Stack<(int Index, bool Close)>();
        stack.Push((start, false));
        while (stack.Count > 0)
        {
            var (index, close) = stack.Pop();
            var node = tree.Nodes[index];
            if (close)
            {
                html.Append("</").Append(node.Tag).Append('>');
                continue;
            }

            if (tree.Dropped[index])
                continue;
            if (node.Tag is null)
            {
                AppendText(html, tree, index);
                continue;
            }

            html.Append('<').Append(node.Tag);
            AppendAttributes(html, node.Tag, node.Attributes, tree.Sensitive[index]);
            html.Append('>');
            if (VoidElements.Contains(node.Tag))
                continue;
            stack.Push((index, true));
            var children = tree.Children[index];
            for (var child = children.Count - 1; child >= 0; child--)
                stack.Push((children[child], false));
        }
    }

    private static void AppendText(StringBuilder html, SnapshotTree tree, int index)
    {
        var text = tree.Nodes[index].Text ?? string.Empty;
        var parent = tree.Nodes[index].Parent;
        if (parent >= 0 && tree.MaskedText[parent])
            html.Append(string.IsNullOrWhiteSpace(text) ? Encoder.Encode(text) : Mask);
        else if (parent >= 0 && tree.Nodes[parent].Tag == "style")
            html.Append(EscapeCss(text));
        else
            html.Append(Encoder.Encode(text));
    }

    /// <summary>Writes the attributes that cannot run code nor leak a secret, each name once: of names differing only
    /// by case the first is kept, as a browser does. Inside a sensitive element (<paramref name="masked"/>) only
    /// presentation attributes remain, and a field that shows a typed value shows the mask instead, filled or not.</summary>
    private static void AppendAttributes(StringBuilder html, string tag, Dictionary<string, string>? attributes, bool masked)
    {
        if (attributes is null)
            return;
        var secretValue = tag == "input" && IsSecretField(attributes);
        var inputType = (Attribute(attributes, "type") ?? string.Empty).ToLowerInvariant();
        var hidden = tag == "input" && inputType == "hidden";
        var written = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (rawName, rawValue) in attributes)
        {
            var name = rawName.ToLowerInvariant();
            if (written.Add(name) && AttributeValue(name, rawValue ?? string.Empty, masked, hidden, secretValue) is { } value)
                html.Append(' ').Append(name).Append("=\"").Append(Encoder.Encode(value)).Append('"');
        }

        if (masked && tag == "input" && !ValuelessInputTypes.Contains(inputType))
            html.Append(" value=\"").Append(Mask).Append('"');
    }

    /// <summary>The value written for the attribute <paramref name="name"/>, or <see langword="null"/> when the
    /// attribute is dropped: a bad name, an event handler, an unsafe address, a non-presentation attribute inside a
    /// sensitive element, a hidden field's value. A secret field's value becomes the mask; inside a sensitive element the
    /// inline style loses its declarations that may carry an address.</summary>
    private static string? AttributeValue(string name, string value, bool masked, bool hidden, bool secretValue)
    {
        if (!IsAllowedAttribute(name, masked) || (UrlAttributes.Contains(name) && !IsSafeUrlList(name, value)))
            return null;
        if (name != "value")
            return masked && name == "style" ? StyleWithoutAddresses(value) : value;
        if (hidden)
            return null;
        return secretValue && value.Length > 0 ? Mask : value;
    }

    /// <summary>An inline style without the declarations that may carry an address (a token can ride in it): those
    /// holding <c>url(</c>, a quoted string (<c>image-set('...')</c>) or an escape that could spell either.</summary>
    private static string StyleWithoutAddresses(string style) =>
        string.Join(';', style.Split(';').Where(declaration => !StyleAddress().IsMatch(declaration)));

    private static bool IsAllowedAttribute(string name, bool masked) =>
        AttributeName().IsMatch(name)
        && !name.StartsWith("on", StringComparison.Ordinal)
        && !DroppedAttributes.Contains(name)
        && (!masked || SensitivePresentationAttributes.Contains(name));

    /// <summary>A password field, or a field whose <c>autocomplete</c> names a password, a one-time code or a card.</summary>
    private static bool IsSecretField(Dictionary<string, string> attributes) =>
        string.Equals(Attribute(attributes, "type"), "password", StringComparison.OrdinalIgnoreCase)
        || (Attribute(attributes, "autocomplete") ?? string.Empty)
            .Split(AsciiWhitespace, StringSplitOptions.RemoveEmptyEntries)
            .Any(token => SensitiveAutocomplete.Contains(token.ToLowerInvariant()));

    /// <summary>A choice whose <c>autocomplete</c> names a secret: anything but a typed field (a <c>select</c>, an
    /// <c>option</c>), or a radio button or a checkbox. Masked like an element marked sensitive, so neither its state
    /// nor its option texts are shown.</summary>
    private static bool IsSecretChoice(string? tag, Dictionary<string, string>? attributes) =>
        tag is not null && attributes is not null && tag != "textarea"
        && (tag != "input" || ChoiceInputTypes.Contains((Attribute(attributes, "type") ?? string.Empty).ToLowerInvariant()))
        && IsSecretField(attributes);

    /// <summary>A <c>textarea</c> whose <c>autocomplete</c> names a secret: its text is the typed value.</summary>
    private static bool IsSecretTextarea(string? tag, Dictionary<string, string>? attributes) =>
        tag == "textarea" && attributes is not null && IsSecretField(attributes);

    private static string? Attribute(Dictionary<string, string> attributes, string name) =>
        attributes.FirstOrDefault(pair => string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase)).Value?.Trim();

    private static bool IsSafeUrlList(string name, string value) => name == "srcset"
        ? value.Split(',').All(candidate => IsSafeUrl(candidate.Trim().Split(' ')[0]))
        : IsSafeUrl(value);

    /// <summary>An address that loads nothing but a resource: http(s), a path, a fragment, an image in data, mail, phone.
    /// Never <c>javascript:</c>, <c>vbscript:</c>, a data document or an unknown scheme.</summary>
    private static bool IsSafeUrl(string value)
    {
        var url = new string(value.Where(character => !char.IsControl(character) && !char.IsWhiteSpace(character)).ToArray()).ToLowerInvariant();
        var colon = url.IndexOf(':', StringComparison.Ordinal);
        var firstPathCharacter = url.IndexOfAny(['/', '?', '#']);
        var hasScheme = colon >= 0 && (firstPathCharacter < 0 || colon < firstPathCharacter);
        return !hasScheme
            || url.StartsWith("http:", StringComparison.Ordinal)
            || url.StartsWith("https:", StringComparison.Ordinal)
            || url.StartsWith("data:image/", StringComparison.Ordinal)
            || url.StartsWith("mailto:", StringComparison.Ordinal)
            || url.StartsWith("tel:", StringComparison.Ordinal);
    }

    private static bool IsHttp(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var parsed) && (parsed.Scheme == Uri.UriSchemeHttp || parsed.Scheme == Uri.UriSchemeHttps);

    /// <summary>The page's http(s) address without its query, its fragment and its credentials, which may carry a
    /// token; empty for any other address.</summary>
    private static string PageAddress(string? url) =>
        IsHttp(url) ? new Uri(url!).GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped)
            : string.Empty;

    private static bool IsHttpOrRooted(string? url) =>
        IsHttp(url) || (url is not null && url.StartsWith('/') && !url.StartsWith("//", StringComparison.Ordinal) && IsSafeUrl(url));

    /// <summary>A style text cannot be entity-encoded: its <c>&lt;</c> becomes the CSS escape <c>\3C </c>, so it can
    /// never close the <c>&lt;style&gt;</c> element.</summary>
    private static string EscapeCss(string? css) => (css ?? string.Empty).Replace("<", "\\3C ", StringComparison.Ordinal);

    private static string Clip(string? text, int max) => text is null ? string.Empty : text.Length <= max ? text : text[..max];

    [GeneratedRegex("^[a-z_:][-a-z0-9_:.]*$", RegexOptions.CultureInvariant)]
    private static partial Regex AttributeName();

    [GeneratedRegex("^[a-z][a-z0-9-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex TagName();

    [GeneratedRegex(@"url\(|[""'\\]", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex StyleAddress();

    /// <summary>The snapshot's nodes as a tree: children, the nodes dropped, the nodes masked and the nodes whose texts
    /// are masked, each decided once.</summary>
    private sealed class SnapshotTree
    {
        public SnapshotTree(List<SnapshotNode> nodes)
        {
            Nodes = nodes;
            Children = new List<int>[nodes.Count];
            Dropped = new bool[nodes.Count];
            Sensitive = new bool[nodes.Count];
            MaskedText = new bool[nodes.Count];
            for (var index = 0; index < nodes.Count; index++)
            {
                Children[index] = [];
                var node = nodes[index];
                node.Tag = node.Tag?.ToLowerInvariant();
                var parent = node.Parent;
                // A parent always comes first, so its own decisions are already made.
                Dropped[index] = IsDropped(node, parent);
                Sensitive[index] = (parent >= 0 && Sensitive[parent]) || IsMarkedSensitive(node) || IsSecretChoice(node.Tag, node.Attributes);
                MaskedText[index] = Sensitive[index] || (parent >= 0 && MaskedText[parent]) || IsSecretTextarea(node.Tag, node.Attributes);
                if (parent >= 0)
                    Children[parent].Add(index);
                else
                    Roots.Add(index);
            }
        }

        public List<SnapshotNode> Nodes { get; }

        public List<int>[] Children { get; }

        public List<int> Roots { get; } = [];

        public bool[] Dropped { get; }

        public bool[] Sensitive { get; }

        /// <summary>The elements whose descendant texts show the mask: the sensitive ones and the secret textareas.</summary>
        public bool[] MaskedText { get; }

        private static bool IsMarkedSensitive(SnapshotNode node) =>
            node.Attributes?.Keys.Any(key => string.Equals(key, RemoteAssistanceDefaults.SensitiveAttribute, StringComparison.OrdinalIgnoreCase)) ?? false;

        /// <summary>A node under a dropped node, a text or a void element, or an element whose name is bad or dropped.</summary>
        private bool IsDropped(SnapshotNode node, int parent) =>
            (parent >= 0 && (Dropped[parent] || Nodes[parent].Tag is null || VoidElements.Contains(Nodes[parent].Tag!)))
            || (node.Tag is not null && (!TagName().IsMatch(node.Tag) || DroppedElements.Contains(node.Tag)));
    }
}
