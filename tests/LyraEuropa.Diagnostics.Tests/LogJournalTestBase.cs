// SPDX-License-Identifier: EUPL-1.2
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using LyraEuropa.Diagnostics.Logs;

namespace LyraEuropa.Diagnostics.Tests;

/// <summary>A real log folder and the journal a host resolves over it; the containers the test built are disposed with it.</summary>
public abstract class LogJournalTestBase : IDisposable
{
    private readonly List<ServiceProvider> _providers = [];

    /// <summary>The folder the journal reads, deleted with the test.</summary>
    protected TempLogFolder Folder { get; } = new();

    /// <summary>The container the test built last.</summary>
    protected ServiceProvider LatestProvider => _providers[^1];

    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        foreach (var provider in _providers)
            provider.Dispose();
        Folder.Dispose();
    }

    /// <summary>Keeps a container the test built itself, so it is disposed with the test.</summary>
    protected void Track(ServiceProvider provider) => _providers.Add(provider);

    /// <summary>The journal of a host that reads <see cref="Folder"/>, resolved from a scope of its container.</summary>
    protected ILogJournal Journal(Action<LogsOptions>? configure = null, Action<IServiceCollection>? services = null, TimeProvider? time = null)
    {
        var builder = WebApplication.CreateBuilder();
        // A failure a test provokes is logged on purpose: the console of the test run stays clean.
        builder.Logging.ClearProviders();
        builder.Services.AddLyraLogs(options =>
        {
            options.Directory = Folder.Path;
            configure?.Invoke(options);
        });
        if (time is not null)
            builder.Services.AddSingleton(time);
        services?.Invoke(builder.Services);
        var provider = builder.Services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        Track(provider);
        return provider.CreateScope().ServiceProvider.GetRequiredService<ILogJournal>();
    }
}
