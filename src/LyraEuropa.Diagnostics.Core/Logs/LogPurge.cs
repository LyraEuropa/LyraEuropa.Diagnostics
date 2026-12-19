// SPDX-License-Identifier: EUPL-1.2
namespace LyraEuropa.Diagnostics.Logs;

/// <summary>The limits of the purge of old log files, shared by the pages and the view.</summary>
internal static class LogPurge
{
    /// <summary>The days the purge starts from.</summary>
    public const int DefaultDays = 30;

    /// <summary>The most days a purge accepts: a hundred years.</summary>
    public const int MaxDays = 36500;
}
