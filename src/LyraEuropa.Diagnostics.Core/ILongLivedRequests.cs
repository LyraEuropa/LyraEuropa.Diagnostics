// SPDX-License-Identifier: EUPL-1.2
namespace LyraEuropa.Diagnostics;

/// <summary>
/// Tells the recorder whether the request whose duration was just measured is a connection kept open that the status and
/// the method alone do not give away. Known by the ASP.NET Core package only: the collector sees no request.
/// </summary>
internal interface ILongLivedRequests
{
    /// <summary>Whether the request ending on this thread was such a connection.</summary>
    bool IsCurrent();
}
