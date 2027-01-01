// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace LyraEuropa.Diagnostics.Tests;

/// <summary>
/// Reads the redaction samples shared with <c>tests/redaction-cases.mjs</c>. The files write the header and footer lines
/// of their made-up private keys as <c>&lt;&lt;BEGIN ...&gt;&gt;</c> and <c>&lt;&lt;END ...&gt;&gt;</c>, so that no secret
/// scanner takes a sample for a key; both readers put the five dashes back on each side before any test sees the text.
/// </summary>
internal static partial class RedactionSamples
{
    /// <summary>The samples of <paramref name="file"/>, their key lines as a real key writes them.</summary>
    public static JsonArray Read(string file) =>
        JsonNode.Parse(KeyLine().Replace(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, file)), "-----$1-----"))!.AsArray();

    [GeneratedRegex("<<((?:BEGIN|END) [A-Z ]*)>>", RegexOptions.CultureInvariant)]
    private static partial Regex KeyLine();
}
