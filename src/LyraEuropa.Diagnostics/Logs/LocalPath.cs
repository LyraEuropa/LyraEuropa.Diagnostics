// SPDX-License-Identifier: EUPL-1.2
namespace LyraEuropa.Diagnostics.Logs;

/// <summary>Tells whether an address stays on this site, so a redirect can never leave it.</summary>
internal static class LocalPath
{
    /// <summary>
    /// True for a path that starts with a single <c>/</c> (<c>/logs/rules?done=added</c>); false for an absolute address
    /// (<c>https://host</c>), a protocol-relative one (<c>//host</c>), a backslash form (<c>/\host</c>, which browsers read
    /// as <c>//host</c>) and anything holding a control character.
    /// </summary>
    public static bool IsLocal(string? url)
    {
        if (string.IsNullOrEmpty(url) || url[0] != '/')
            return false;
        if (url.Length > 1 && url[1] is '/' or '\\')
            return false;
        return !url.Any(char.IsControl);
    }
}
