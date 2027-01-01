// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using LyraEuropa.Diagnostics.Logs;

namespace LyraEuropa.Diagnostics.Api;

/// <summary>Opens a listed log file to hand it over, for the page and the API alike.</summary>
internal static class LogDownload
{
    /// <summary>The file named <paramref name="name"/>, or the status that says why not: 400 for no name or a path, 404 for
    /// a file that is not listed, 503 for one that cannot be opened at this moment.</summary>
    public static async Task<(HttpStatusCode Status, ApiFile? File)> OpenAsync(ILogJournal journal, string? name, CancellationToken cancellationToken)
    {
        var (lookup, file) = LogDirectory.Find(name, await journal.ListFilesAsync(cancellationToken));
        if (lookup is LogFileLookup.None or LogFileLookup.Invalid)
            return (HttpStatusCode.BadRequest, null);
        if (file is null)
            return (HttpStatusCode.NotFound, null);
        try
        {
            // Null when deleted by the sink's retention between the listing and the opening.
            return await journal.OpenFileAsync(file.Name, cancellationToken) is { } source
                ? (HttpStatusCode.OK, new ApiFile(file.Name, source))
                : (HttpStatusCode.NotFound, null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // There, but held or not readable at this moment: neither missing nor a failure of the application.
            return (HttpStatusCode.ServiceUnavailable, null);
        }
    }
}
