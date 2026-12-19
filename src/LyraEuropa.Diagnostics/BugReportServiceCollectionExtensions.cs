// SPDX-License-Identifier: EUPL-1.2
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using LyraEuropa.Diagnostics.BugReports;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers the bug reports of LyraEuropa.Diagnostics in an ASP.NET Core host.</summary>
public static class BugReportServiceCollectionExtensions
{
    /// <summary>The configuration section <see cref="BugReportOptions"/> is read from.</summary>
    public const string ConfigurationSection = BugReportOptions.ConfigurationSection;

    /// <summary>
    /// Registers the bug reports: <see cref="BugReportOptions"/> bound to <see cref="ConfigurationSection"/>, the store
    /// (<see cref="FileSystemBugReportStore"/> unless the host registered its own <see cref="IBugReportStore"/>), the
    /// in-memory ring of recent warnings and errors (a logger provider), the outbox to the central collector (a hosted
    /// service that does nothing without <c>LyraBugReports:Collector:BaseUrl</c> and <c>Key</c>), the dialog's services
    /// for a Blazor Server host, Razor components and antiforgery for the administrators' pages. Safe to call more than
    /// once. Pair it with <see cref="Microsoft.AspNetCore.Builder.BugReportEndpointRouteBuilderExtensions.MapLyraBugReports"/>;
    /// register the application's own state with <see cref="IBugReportStateProvider"/>.
    /// </summary>
    /// <param name="services">The host's services.</param>
    /// <param name="configure">Optional: applied after the configuration section, so it has the last word.</param>
    public static IServiceCollection AddLyraBugReports(this IServiceCollection services, Action<BugReportOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        var options = services.AddOptions<BugReportOptions>().BindConfiguration(ConfigurationSection);
        if (configure is not null)
            options.Configure(configure);
        if (services.Any(descriptor => descriptor.ServiceType == typeof(BugReportSubmission)))
            return services;

        // A wrong collector address or delay stops the start with a message naming the setting.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<BugReportOptions>, BugReportOptionsValidator>());
        // So does a SubmitPolicy the host never registered, instead of failing at the first report.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<BugReportOptions>, BugReportSubmitPolicyValidator>());
        options.ValidateOnStart();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IBugReportStore>(provider => new FileSystemBugReportStore(
            provider.GetRequiredService<IOptions<BugReportOptions>>(),
            provider.GetRequiredService<ILogger<FileSystemBugReportStore>>(),
            provider.GetService<IHostEnvironment>()));
        services.AddSingleton<BugReportLogRing>();
        services.AddSingleton<ILoggerProvider>(provider => provider.GetRequiredService<BugReportLogRing>());
        services.AddSingleton(provider => new BugReportForwarder(
            provider.GetRequiredService<IBugReportStore>(),
            provider.GetRequiredService<IOptions<BugReportOptions>>(),
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<ILogger<BugReportForwarder>>()));
        services.AddHostedService(provider => provider.GetRequiredService<BugReportForwarder>());
        services.AddSingleton<BugReportServerState>();
        services.AddSingleton<BugReportSubmission>();
        services.AddLyraBugReportDialog();
        services.AddRazorComponents();
        services.AddAntiforgery();
        return services;
    }
}
