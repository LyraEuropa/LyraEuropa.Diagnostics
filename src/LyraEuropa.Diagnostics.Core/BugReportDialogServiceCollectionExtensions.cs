// SPDX-License-Identifier: EUPL-1.2
using Microsoft.Extensions.DependencyInjection.Extensions;
using LyraEuropa.Diagnostics.BugReports;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers the browser side of the bug reports (the dialog and the menu item).</summary>
public static class BugReportDialogServiceCollectionExtensions
{
    /// <summary>
    /// Registers what <see cref="LyraEuropa.Diagnostics.Components.LyraBugReportDialog"/> and
    /// <see cref="LyraEuropa.Diagnostics.Components.LyraBugReportMenuItem"/> need: the scoped
    /// <see cref="BugReportLauncher"/> and localization. Call it in a Blazor WebAssembly client; an ASP.NET Core host
    /// gets it from <c>AddLyraBugReports()</c>. Safe to call more than once.
    /// </summary>
    /// <param name="services">The application's services.</param>
    public static IServiceCollection AddLyraBugReportDialog(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddLocalization();
        services.TryAddScoped<BugReportLauncher>();
        return services;
    }
}
