// SPDX-License-Identifier: EUPL-1.2
using Microsoft.Extensions.Logging;
using Microsoft.Maui.Hosting;

namespace LyraEuropa.Diagnostics.Sample;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp()
    {
        var builder = MauiApp.CreateBuilder();
        builder.UseMauiApp<App>();

        builder.Services.AddMauiBlazorWebView();

        // One call: file logs in AppDataDirectory\logs, the log journal, the performance recorder started at
        // application start, localization, and the save dialog export.
        builder.UseLyraDiagnostics();

#if DEBUG
        builder.Services.AddBlazorWebViewDeveloperTools();
        builder.Logging.AddDebug();
#endif

        return builder.Build();
    }
}
