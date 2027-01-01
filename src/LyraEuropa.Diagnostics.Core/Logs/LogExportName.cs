// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using System.Reflection;
using System.Text;

namespace LyraEuropa.Diagnostics.Logs;

/// <summary>
/// The name of an exported file: the site, what it holds, and the local date and time of the export
/// (<c>shop-logs-2026-01-31-1405.csv</c>), on the clock the dates inside are written with.
/// </summary>
internal static class LogExportName
{
    /// <summary>The name of an export of <paramref name="content"/> (a localized word: <c>logs</c>).</summary>
    public static string Csv(LogsOptions options, string content, TimeProvider time)
    {
        var site = string.IsNullOrWhiteSpace(options.SiteName) ? Assembly.GetEntryAssembly()?.GetName().Name : options.SiteName;
        var parts = new[] { Slug(site), Slug(content), time.GetLocalNow().ToString("yyyy-MM-dd-HHmm", CultureInfo.InvariantCulture) };
        return string.Join('-', parts.Where(part => part.Length > 0)) + ".csv";
    }

    /// <summary>Lower-case letters and digits without accents, every other run of characters one hyphen: a name every
    /// file system accepts.</summary>
    internal static string Slug(string? text)
    {
        var slug = new StringBuilder();
        foreach (var character in (text ?? "").Normalize(NormalizationForm.FormD))
        {
            if (char.IsLetterOrDigit(character))
                slug.Append(char.ToLowerInvariant(character));
            else if (CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark && slug.Length > 0 && slug[^1] != '-')
                slug.Append('-');
        }
        return slug.ToString().Trim('-');
    }
}
