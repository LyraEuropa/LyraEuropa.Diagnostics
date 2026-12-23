// SPDX-License-Identifier: EUPL-1.2
//
// Guard test: continuous integration lists the scripts each package may ship ("Package content" in ci.yml) and fails on
// any other. That step needs the packed packages, so it only runs there: this test compares its list with the wwwroot
// folders, and a script added or renamed without its line fails on the developer's machine.
using System.Text.RegularExpressions;

namespace LyraEuropa.Diagnostics.Tests;

public sealed partial class PackageAssetsAuditTests
{
    private static readonly string[] Patterns = ["*.js", "*.mjs", "*.css"];

    [Fact]
    public void ContinuousIntegration_ListsTheScriptsEachPackageShips()
    {
        var workflow = File.ReadAllText(Path.Combine(RepositoryScan.Root, ".github", "workflows", "ci.yml"));
        var packages = ExpectedPackage().Matches(workflow);
        Assert.Equal(["LyraEuropa.Diagnostics", "LyraEuropa.Diagnostics.Core"], packages.Select(package => package.Groups["id"].Value).Order(StringComparer.Ordinal));

        foreach (var package in packages.AsEnumerable())
        {
            var folder = Path.Combine(RepositoryScan.Root, "src", package.Groups["id"].Value, "wwwroot");
            var shipped = Patterns
                .SelectMany(pattern => RepositoryScan.EnumerateOptional(folder, pattern))
                .Select(file => "staticwebassets/" + Path.GetRelativePath(folder, file).Replace('\\', '/'));
            var listed = Quoted().Matches(package.Groups["scripts"].Value).Select(script => script.Groups[1].Value);

            Assert.Equal(shipped.Order(StringComparer.Ordinal), listed.Order(StringComparer.Ordinal));
        }
    }

    [GeneratedRegex(@"@\{ Id = '(?<id>[^']+)';.*? Scripts = @\((?<scripts>[^)]*)\)")]
    private static partial Regex ExpectedPackage();

    [GeneratedRegex("'([^']+)'")]
    private static partial Regex Quoted();
}
