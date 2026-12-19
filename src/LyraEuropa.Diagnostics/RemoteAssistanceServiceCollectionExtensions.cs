// SPDX-License-Identifier: EUPL-1.2
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using LyraEuropa.Diagnostics.RemoteAssistance;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers remote assistance in an ASP.NET Core host.</summary>
public static class RemoteAssistanceServiceCollectionExtensions
{
    /// <summary>
    /// Registers remote assistance: <see cref="RemoteAssistanceOptions"/> bound to
    /// <see cref="RemoteAssistanceDefaults.ConfigurationSection"/> and checked when the host starts, the sessions (in
    /// memory, for this application instance), the journal (<see cref="IRemoteAssistanceJournal"/>, structured log
    /// events unless the host registered its own), and the <see cref="RemoteAssistanceDefaults.ViewerPolicy"/>
    /// authorization policy (any role of <see cref="RemoteAssistanceOptions.ViewerRoles"/>, which replace the default
    /// <c>Admin</c> and <c>RemoteAssistant</c> when given) unless the host defines a
    /// policy of that name itself. Safe to call more than once: the services are registered once and every
    /// <paramref name="configure"/> is applied. Pair it with
    /// <see cref="Microsoft.AspNetCore.Builder.RemoteAssistanceEndpointRouteBuilderExtensions.MapLyraRemoteAssistance"/>.
    /// </summary>
    /// <param name="services">The host's services.</param>
    /// <param name="configure">Optional: the lifetimes, the limits, the roles and the claims; applied after the
    /// configuration section, so it has the last word.</param>
    public static IServiceCollection AddLyraRemoteAssistance(this IServiceCollection services, Action<RemoteAssistanceOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        var first = !services.Any(descriptor => descriptor.ServiceType == typeof(RemoteAssistanceService));
        if (first)
            services.AddOptions<RemoteAssistanceOptions>().BindConfiguration(RemoteAssistanceDefaults.ConfigurationSection).ValidateOnStart();
        if (configure is not null)
            services.Configure(configure);
        if (!first)
            return services;

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<RemoteAssistanceOptions>, RemoteAssistanceOptionsValidator>());
        services.AddLogging();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IRemoteAssistanceJournal, LoggerRemoteAssistanceJournal>();
        services.AddSingleton<RemoteAssistanceService>();
        services.AddAuthorization();
        services.AddOptions<AuthorizationOptions>().Configure<IOptions<RemoteAssistanceOptions>>((authorization, assistance) =>
        {
            if (authorization.GetPolicy(RemoteAssistanceDefaults.ViewerPolicy) is null)
                authorization.AddPolicy(RemoteAssistanceDefaults.ViewerPolicy, policy => policy.RequireRole(assistance.Value.EffectiveViewerRoles));
        });
        return services;
    }
}
