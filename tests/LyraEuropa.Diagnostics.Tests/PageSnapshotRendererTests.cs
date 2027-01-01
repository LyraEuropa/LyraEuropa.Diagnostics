// SPDX-License-Identifier: EUPL-1.2
using LyraEuropa.Diagnostics.RemoteAssistance;

namespace LyraEuropa.Diagnostics.Tests;

/// <summary>
/// The document the assistant sees, rendered by the server from what the user's browser sent: the secrets are masked
/// even when the browser sent them in clear (a modified script), nothing can run, and a malformed snapshot is refused.
/// </summary>
public sealed class PageSnapshotRendererTests
{
    private const int MaxNodes = 50_000;

    [Fact]
    public void APasswordField_ShowsAMask_NeverItsValue_NorItsLength()
    {
        var html = Render(
            Element(-1, "body"),
            Element(0, "input", ("type", "password"), ("value", "hunter2")),
            Element(0, "input", ("TYPE", "Password"), ("value", "a")),
            Element(0, "input", ("type", "password"), ("value", "")));

        Assert.DoesNotContain("hunter2", html, StringComparison.Ordinal);
        Assert.Equal(2, Count(html, $"value=\"{PageSnapshotRenderer.Mask}\""));
        Assert.Contains("value=\"\"", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("current-password")]
    [InlineData("new-password")]
    [InlineData("one-time-code")]
    [InlineData("cc-name")]
    [InlineData("cc-given-name")]
    [InlineData("cc-additional-name")]
    [InlineData("cc-family-name")]
    [InlineData("cc-number")]
    [InlineData("cc-exp")]
    [InlineData("cc-exp-month")]
    [InlineData("cc-exp-year")]
    [InlineData("cc-csc")]
    [InlineData("cc-type")]
    [InlineData("section-pay billing CC-CSC")]
    [InlineData("billing cc-given-name")]
    public void AFieldWhoseAutocompleteNamesASecret_IsMasked(string autocomplete)
    {
        var html = Render(Element(-1, "body"), Element(0, "input", ("type", "text"), ("autocomplete", autocomplete), ("value", "4111111111111111")));

        Assert.DoesNotContain("4111", html, StringComparison.Ordinal);
        Assert.Contains(PageSnapshotRenderer.Mask, html, StringComparison.Ordinal);
    }

    /// <summary>The browser splits <c>autocomplete</c> on every ASCII whitespace, not only the space.</summary>
    [Theory]
    [InlineData("billing\tcc-number")]
    [InlineData("billing\ncc-number")]
    [InlineData("billing\fcc-csc")]
    [InlineData("billing\rcc-given-name")]
    [InlineData("\t\n cc-family-name \r")]
    public void AnAutocompleteSplitOnAnyAsciiWhitespace_StillNamesTheSecret(string autocomplete)
    {
        var html = Render(Element(-1, "body"), Element(0, "input", ("type", "text"), ("autocomplete", autocomplete), ("value", "SECRET-tab")));

        Assert.DoesNotContain("SECRET-tab", html, StringComparison.Ordinal);
        Assert.Contains($"value=\"{PageSnapshotRenderer.Mask}\"", html, StringComparison.Ordinal);
    }

    /// <summary>An attribute sent twice under names differing only by case is written once, the first one kept, as a
    /// browser does when it reads the same attribute twice.</summary>
    [Fact]
    public void AnAttributeSentTwiceWithADifferentCase_IsWrittenOnce_TheFirstKept()
    {
        var html = Render(
            Element(-1, "body"),
            Element(0, "input", ("TYPE", "text"), ("type", "password"), ("Name", "first"), ("name", "second"), ("value", "typed")));

        Assert.Equal(1, Count(html, " type=\""));
        Assert.Equal(1, Count(html, " name=\""));
        Assert.Equal(1, Count(html, " value=\""));
        Assert.Contains("<input type=\"text\" name=\"first\" value=\"typed\">", html, StringComparison.Ordinal);
    }

    [Fact]
    public void AHiddenField_LosesItsValue_SoNoAntiforgeryTokenLeaks()
    {
        var html = Render(Element(-1, "body"), Element(0, "input", ("type", "hidden"), ("name", "__RequestVerificationToken"), ("value", "CfDJ8-secret")));

        Assert.DoesNotContain("CfDJ8", html, StringComparison.Ordinal);
        Assert.Contains("name=\"__RequestVerificationToken\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public void EverythingInsideASensitiveElement_IsMasked_TextsAndValues()
    {
        var html = Render(
            Element(-1, "body"),
            Element(0, "section", (RemoteAssistanceDefaults.SensitiveAttribute, "")),
            Element(1, "p"),
            Text(2, "IBAN FR76 3000 6000 0112 3456 7890 189"),
            Element(1, "input", ("type", "text"), ("value", "secret-token")),
            Element(1, "textarea"),
            Text(5, "private note"),
            Text(1, "   "),
            Element(0, "p"),
            Text(8, "Visible text"));

        Assert.DoesNotContain("FR76", html, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-token", html, StringComparison.Ordinal);
        Assert.DoesNotContain("private note", html, StringComparison.Ordinal);
        Assert.Equal(3, Count(html, PageSnapshotRenderer.Mask));
        Assert.Contains("<p>Visible text</p>", html, StringComparison.Ordinal);
    }

    [Fact]
    public void AnOrdinaryField_KeepsItsValue_SoTheAssistantSeesWhatTheUserTyped()
    {
        var html = Render(Element(-1, "body"), Element(0, "input", ("type", "text"), ("value", "Brussels")));

        Assert.Contains("<input type=\"text\" value=\"Brussels\">", html, StringComparison.Ordinal);
    }

    [Fact]
    public void Scripts_Frames_AndElementsThatRunOrEmbed_AreDroppedWithTheirContent()
    {
        var html = Render(
            Element(-1, "body"),
            Element(0, "script"),
            Text(1, "steal()"),
            Element(0, "iframe", ("src", "https://evil.example")),
            Element(0, "noscript"),
            Text(4, "noscript-content"),
            Element(0, "object"),
            Element(0, "embed"),
            Element(0, "base", ("href", "https://evil.example/")),
            Element(0, "img onerror=alert(1)"),
            Element(0, "div"),
            Text(10, "kept"));

        Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("steal()", html, StringComparison.Ordinal);
        Assert.DoesNotContain("iframe", html, StringComparison.Ordinal);
        Assert.DoesNotContain("evil", html, StringComparison.Ordinal);
        Assert.DoesNotContain("noscript", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<object", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<embed", html, StringComparison.Ordinal);
        Assert.DoesNotContain("alert", html, StringComparison.Ordinal);
        Assert.Contains("<div>kept</div>", html, StringComparison.Ordinal);
    }

    [Fact]
    public void EventHandlers_ScriptAddresses_AndBadAttributeNames_AreDropped()
    {
        var html = Render(
            Element(-1, "body", ("onload", "steal()")),
            Element(0, "a", ("href", " jav\tascript:steal()"), ("onclick", "steal()"), ("OnMouseOver", "steal()"), ("class", "link")),
            Element(0, "img", ("src", "data:image/png;base64,AAAA"), ("srcset", "/a.png 1x, javascript:steal() 2x")),
            Element(0, "img", ("src", "/logo.png"), ("srcset", "/a.png 1x, /b.png 2x")),
            Element(0, "a", ("href", "data:text/html,<script>steal()</script>")),
            Element(0, "a", ("href", "mailto:help@example.org")),
            Element(0, "form", ("action", "https://evil.example/collect")),
            Element(0, "div", ("x\" onclick=\"steal()", "1"), ("srcdoc", "<script>")));

        Assert.DoesNotContain("steal", html, StringComparison.Ordinal);
        Assert.DoesNotContain("evil", html, StringComparison.Ordinal);
        Assert.DoesNotContain("srcdoc", html, StringComparison.Ordinal);
        Assert.Contains("<a class=\"link\"></a>", html, StringComparison.Ordinal);
        Assert.Contains("src=\"data:image/png;base64,AAAA\">", html, StringComparison.Ordinal);
        Assert.Contains("<img src=\"/logo.png\" srcset=\"/a.png 1x, /b.png 2x\">", html, StringComparison.Ordinal);
        Assert.Contains("href=\"mailto:help@example.org\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public void TextsAndValues_AreEncoded_AndAStyleCannotCloseItsElement()
    {
        var snapshot = Snapshot(
            Element(-1, "body"),
            Text(0, "<img src=x onerror=steal()> & co"),
            Element(0, "input", ("value", "\"><script>steal()</script>")),
            Element(0, "style"),
            Text(3, "p::after { content: '</style><script>steal()</script>'; }"));
        snapshot.Styles = ["body { color: red } </style><script>steal()</script>"];
        snapshot.Title = "</title><script>steal()</script>";

        var html = PageSnapshotRenderer.Render(snapshot, MaxNodes)!.Html;

        Assert.DoesNotContain("<script", html, StringComparison.Ordinal);
        Assert.DoesNotContain("</style><script", html, StringComparison.Ordinal);
        Assert.Contains("&lt;img src=x onerror=steal()&gt; &amp; co", html, StringComparison.Ordinal);
        Assert.Contains("body { color: red } \\3C /style>", html, StringComparison.Ordinal);
    }

    [Fact]
    public void TheDocument_CarriesTheStyleSheets_TheBodyAttributes_AndTheWindow()
    {
        var snapshot = Snapshot(Element(-1, "body", ("class", "theme-dark")), Element(0, "main"), Text(1, "Hello"));
        snapshot.Url = "https://app.example/orders?id=7";
        snapshot.Title = "Orders";
        snapshot.Width = 1280;
        snapshot.Height = 720;
        snapshot.ScrollY = 300;
        snapshot.HtmlAttributes = new() { ["lang"] = "fr", ["onload"] = "steal()" };
        snapshot.Stylesheets = ["https://app.example/app.css", "/css/site.css", "//evil.example/x.css", "javascript:steal()"];

        var page = PageSnapshotRenderer.Render(snapshot, MaxNodes)!;

        Assert.StartsWith("<!DOCTYPE html><html lang=\"fr\"><head><meta charset=\"utf-8\"><title>Orders</title>", page.Html, StringComparison.Ordinal);
        Assert.Contains("<link rel=\"stylesheet\" href=\"https://app.example/app.css\"><link rel=\"stylesheet\" href=\"/css/site.css\">", page.Html, StringComparison.Ordinal);
        Assert.DoesNotContain("evil", page.Html, StringComparison.Ordinal);
        Assert.DoesNotContain("steal", page.Html, StringComparison.Ordinal);
        Assert.Contains("<body class=\"theme-dark\"><main>Hello</main></body></html>", page.Html, StringComparison.Ordinal);
        Assert.Equal(("https://app.example/orders", "Orders", 1280, 720, 0, 300), (page.Url, page.Title, page.Width, page.Height, page.ScrollX, page.ScrollY));
    }

    [Fact]
    public void AnAddressThatIsNotHttp_IsNotShown()
    {
        var snapshot = Snapshot(Element(-1, "body"));
        snapshot.Url = "javascript:steal()";

        Assert.Equal(string.Empty, PageSnapshotRenderer.Render(snapshot, MaxNodes)!.Url);
    }

    [Fact]
    public void AMalformedSnapshot_IsRefused()
    {
        Assert.Null(PageSnapshotRenderer.Render(new PageSnapshot(), MaxNodes));
        Assert.Null(PageSnapshotRenderer.Render(Snapshot(), MaxNodes));
        Assert.Null(PageSnapshotRenderer.Render(Snapshot(Element(-1, "body"), Element(1, "p")), MaxNodes)); // its own parent
        Assert.Null(PageSnapshotRenderer.Render(Snapshot(Element(-1, "body"), Element(5, "p")), MaxNodes)); // a later parent
        Assert.Null(PageSnapshotRenderer.Render(Snapshot(Element(-2, "body")), MaxNodes));
        Assert.Null(PageSnapshotRenderer.Render(Snapshot(Element(-1, "body"), Element(0, "p"), Element(0, "p")), maxNodes: 2));
    }

    [Fact]
    public void AVeryDeepPage_RendersWithoutExhaustingTheStack()
    {
        var nodes = new List<SnapshotNode> { Element(-1, "body") };
        for (var depth = 1; depth < MaxNodes; depth++)
            nodes.Add(Element(depth - 1, "div"));

        var html = PageSnapshotRenderer.Render(Snapshot([.. nodes]), MaxNodes)!.Html;

        Assert.Equal(MaxNodes - 1, Count(html, "<div>"));
        Assert.Equal(MaxNodes - 1, Count(html, "</div>"));
    }

    [Fact]
    public void ChildrenOfAVoidElementOrOfAText_AreIgnored_AndOtherRootsGoInTheBody()
    {
        var html = Render(
            Element(-1, "body"),
            Element(0, "input", ("value", "a")),
            Text(1, "inside-input"),
            Text(0, "t"),
            Element(3, "b"),
            Element(-1, "aside"),
            Text(5, "second root"));

        Assert.DoesNotContain("inside-input", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<b>", html, StringComparison.Ordinal);
        Assert.Contains("<body><input value=\"a\">t<aside>second root</aside></body>", html, StringComparison.Ordinal);
    }

    [Fact]
    public void InsideASensitiveElement_OnlyPresentationAttributesRemain_NeitherLabelsAddressesNorState()
    {
        var html = Render(
            Element(-1, "body"),
            Element(0, "div", (RemoteAssistanceDefaults.SensitiveAttribute, ""), ("class", "card"), ("title", "title-FR76"), ("aria-label", "label-FR76")),
            Element(1, "img", ("src", "https://app.example/avatar?token=tok-123"), ("alt", "alt-secret"), ("class", "pic")),
            Element(1, "a", ("href", "/reset?token=tok-456"), ("data-account", "acct-789"), ("id", "link"), ("role", "button")),
            Element(1, "input", ("type", "checkbox"), ("checked", ""), ("aria-valuetext", "valuetext-secret")),
            Element(1, "input", ("type", "text"), ("placeholder", "placeholder-secret"), ("value", "")),
            Element(1, "select", ("style", "width:10em")),
            Element(6, "option", ("value", "opt-secret"), ("selected", "")),
            Text(7, "Option label"),
            Element(1, "input", ("type", "hidden"), ("value", "hidden-secret")),
            Element(0, "input", ("type", "checkbox"), ("checked", "")));

        foreach (var secret in new[] { "FR76", "tok-123", "alt-secret", "tok-456", "acct-789", "valuetext-secret", "placeholder-secret", "opt-secret", "Option label", "hidden-secret", " selected" })
            Assert.DoesNotContain(secret, html, StringComparison.Ordinal);
        Assert.Equal(1, Count(html, " checked")); // only the box outside the sensitive element says it is checked
        Assert.Contains("<div data-lyra-sensitive=\"\" class=\"card\">", html, StringComparison.Ordinal);
        Assert.Contains("<img class=\"pic\">", html, StringComparison.Ordinal);
        Assert.Contains("<a id=\"link\" role=\"button\">", html, StringComparison.Ordinal);
        Assert.Contains("<input type=\"checkbox\">", html, StringComparison.Ordinal);
        Assert.Contains($"<input type=\"text\" value=\"{PageSnapshotRenderer.Mask}\">", html, StringComparison.Ordinal); // even empty: emptiness is not told
        Assert.Contains("<select style=\"width:10em\"><option>", html, StringComparison.Ordinal);
        Assert.Contains("<input type=\"hidden\">", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("cc-exp-month")]
    [InlineData("cc-exp-year")]
    [InlineData("billing CC-TYPE")]
    public void ACardChoice_TellsNeitherTheSelectedOptionNorTheOptionTexts(string autocomplete)
    {
        var html = Render(
            Element(-1, "body"),
            Element(0, "select", ("autocomplete", autocomplete), ("name", "card-choice"), ("class", "pick")),
            Element(1, "option", ("value", "01"), ("label", "label-01")),
            Text(2, "exp-01"),
            Element(1, "option", ("value", "07"), ("selected", "")),
            Text(4, "exp-07"),
            Element(1, "optgroup", ("label", "group-label")),
            Element(6, "option", ("value", "09")),
            Text(7, "exp-09"),
            Element(0, "select", ("name", "country")),
            Element(9, "option", ("selected", "")),
            Text(10, "Belgium"));

        foreach (var secret in new[] { "exp-01", "exp-07", "exp-09", "label-01", "group-label", "card-choice", "\"01\"", "\"07\"" })
            Assert.DoesNotContain(secret, html, StringComparison.Ordinal);
        Assert.Equal(1, Count(html, " selected")); // only the ordinary select tells its choice
        Assert.Equal(3, Count(html, PageSnapshotRenderer.Mask));
        Assert.Contains("<select class=\"pick\">", html, StringComparison.Ordinal);
        Assert.Contains("<option selected=\"\">Belgium</option>", html, StringComparison.Ordinal);
    }

    [Fact]
    public void ACardRadioOrCheckbox_OrAnOptionNamingACard_TellsNoCheckedOrSelectedState()
    {
        var html = Render(
            Element(-1, "body"),
            Element(0, "input", ("type", "radio"), ("autocomplete", "cc-type"), ("aria-label", "radio-visa"), ("checked", "")),
            Element(0, "input", ("type", "checkbox"), ("autocomplete", "cc-name"), ("checked", "")),
            Element(0, "select"),
            Element(3, "option", ("autocomplete", "cc-type"), ("label", "label-visa"), ("selected", "")),
            Text(4, "option-visa"),
            Element(0, "input", ("type", "radio"), ("name", "delivery"), ("checked", "")));

        foreach (var secret in new[] { "radio-visa", "label-visa", "option-visa" })
            Assert.DoesNotContain(secret, html, StringComparison.Ordinal);
        Assert.DoesNotContain(" selected", html, StringComparison.Ordinal);
        Assert.Equal(1, Count(html, " checked")); // only the ordinary radio tells it is checked
        Assert.Contains("<input type=\"radio\">", html, StringComparison.Ordinal);
        Assert.Contains("<input type=\"checkbox\">", html, StringComparison.Ordinal);
        Assert.Contains("<input type=\"radio\" name=\"delivery\" checked=\"\">", html, StringComparison.Ordinal);
    }

    [Fact]
    public void ATextareaWhoseAutocompleteNamesASecret_IsMaskedByTheServerToo()
    {
        var html = Render(
            Element(-1, "body"),
            Element(0, "textarea", ("autocomplete", "one-time-code"), ("name", "otp")),
            Text(1, "424242"),
            Element(0, "textarea", ("autocomplete", "cc-number")),
            Text(3, "  "),
            Element(0, "textarea", ("name", "note")),
            Text(5, "Visible note"));

        Assert.DoesNotContain("424242", html, StringComparison.Ordinal);
        Assert.Contains($"<textarea autocomplete=\"one-time-code\" name=\"otp\">{PageSnapshotRenderer.Mask}</textarea>", html, StringComparison.Ordinal);
        Assert.Contains("<textarea autocomplete=\"cc-number\">  </textarea>", html, StringComparison.Ordinal);
        Assert.Contains("<textarea name=\"note\">Visible note</textarea>", html, StringComparison.Ordinal);
    }

    [Fact]
    public void InsideASensitiveElement_TheInlineStyleKeepsNoAddress()
    {
        var html = Render(
            Element(-1, "body"),
            Element(0, "div", (RemoteAssistanceDefaults.SensitiveAttribute, ""),
                ("style", "color:red;background:URL(https://app.example/a?t=tok-1);background-image:image-set('tok-2.png' 1x);--x:\\75rl(tok-3);width:2em")),
            Element(0, "div", ("style", "background:url(/public.png)")));

        foreach (var secret in new[] { "tok-1", "tok-2", "tok-3", "image-set", "75rl" })
            Assert.DoesNotContain(secret, html, StringComparison.Ordinal);
        Assert.Contains("<div data-lyra-sensitive=\"\" style=\"color:red;width:2em\">", html, StringComparison.Ordinal);
        Assert.Contains("<div style=\"background:url(/public.png)\">", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://app.example/reset/confirm?token=tok-123#access_token=at-456", "https://app.example/reset/confirm")]
    [InlineData("https://user:pass@app.example:8443/a/b?x=1", "https://app.example:8443/a/b")]
    [InlineData("http://app.example#state=s-1", "http://app.example/")]
    public void ThePageAddress_LosesItsQueryFragmentAndCredentials(string sent, string shown)
    {
        var snapshot = Snapshot(Element(-1, "body"));
        snapshot.Url = sent;

        Assert.Equal(shown, PageSnapshotRenderer.Render(snapshot, MaxNodes)!.Url);
    }

    [Fact]
    public void SvgAnimations_AreDropped_SoNoneCanSetAnAddressOrAValue()
    {
        var html = Render(
            Element(-1, "body"),
            Element(0, "svg"),
            Element(1, "a", ("href", "#top")),
            Element(2, "animate", ("attributeName", "href"), ("values", "javascript:alert(1)")),
            Element(2, "set", ("attributeName", "href"), ("to", "javascript:alert(2)")),
            Element(2, "animateMotion", ("from", "javascript:alert(3)")),
            Element(2, "animateTransform", ("to", "javascript:alert(4)")),
            Element(2, "discard"),
            Text(2, "kept"));

        Assert.DoesNotContain("javascript", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<animate", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<set", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<discard", html, StringComparison.Ordinal);
        Assert.Contains("<svg><a href=\"#top\">kept</a></svg>", html, StringComparison.Ordinal);
    }

    /// <summary>A name ending with a line feed is not a name: a browser would read it as the name without it.</summary>
    [Theory]
    [InlineData("script")]
    [InlineData("iframe")]
    [InlineData("base")]
    [InlineData("meta")]
    [InlineData("p")]
    public void AnElementNameEndingWithALineFeed_IsDropped_WithWhatItHolds(string tag)
    {
        var html = Render(Element(-1, "body"), Element(0, $"{tag}\n", ("id", "forged")), Text(1, "forged-text"), Element(0, "p"));

        Assert.DoesNotContain("forged", html, StringComparison.Ordinal);
        Assert.DoesNotContain($"<{tag}\n", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("href", "javascript:forged()")]
    [InlineData("srcdoc", "forged")]
    [InlineData("http-equiv", "forged")]
    [InlineData("onclick", "forged()")]
    [InlineData("value", "forged-password")]
    public void AnAttributeNameEndingWithALineFeed_IsDropped(string name, string value)
    {
        var html = Render(Element(-1, "body"), Element(0, "input", ("type", "password"), ($"{name}\n", value)));

        Assert.DoesNotContain("forged", html, StringComparison.Ordinal);
        Assert.Contains("<input type=\"password\">", html, StringComparison.Ordinal);
    }

    /// <summary><c>&lt;html&gt;</c> marked sensitive: everything inside it is, the title and its own attributes included.</summary>
    [Fact]
    public void AnHtmlElementMarkedSensitive_MasksTheWholePage()
    {
        var snapshot = Snapshot(Element(-1, "body"), Element(0, "p", ("title", "secret-label")), Text(1, "secret-text"),
            Element(0, "input", ("type", "text"), ("value", "secret-value")));
        snapshot.Title = "secret-title";
        snapshot.HtmlAttributes = new Dictionary<string, string> { [RemoteAssistanceDefaults.SensitiveAttribute] = "", ["class"] = "dark", ["data-account"] = "secret-account" };

        var page = PageSnapshotRenderer.Render(snapshot, MaxNodes)!;

        Assert.DoesNotContain("secret-", page.Html, StringComparison.Ordinal);
        Assert.Equal(PageSnapshotRenderer.Mask, page.Title);
        Assert.Contains("class=\"dark\"", page.Html, StringComparison.Ordinal);
    }

    private static string Render(params SnapshotNode[] nodes) => PageSnapshotRenderer.Render(Snapshot(nodes), MaxNodes)!.Html;

    private static PageSnapshot Snapshot(params SnapshotNode[] nodes) => new() { Nodes = [.. nodes] };

    private static SnapshotNode Element(int parent, string tag, params (string Name, string Value)[] attributes) => new()
    {
        Parent = parent,
        Tag = tag,
        Attributes = attributes.ToDictionary(attribute => attribute.Name, attribute => attribute.Value),
    };

    private static SnapshotNode Text(int parent, string text) => new() { Parent = parent, Text = text };

    private static int Count(string text, string part)
    {
        var count = 0;
        for (var index = text.IndexOf(part, StringComparison.Ordinal); index >= 0; index = text.IndexOf(part, index + part.Length, StringComparison.Ordinal))
            count++;
        return count;
    }
}
