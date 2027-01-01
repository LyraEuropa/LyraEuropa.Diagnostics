// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using LyraEuropa.Diagnostics.Api;

namespace LyraEuropa.Diagnostics.Tests;

/// <summary>
/// The JSON APIs inside the process, over the Core package alone: no web host, no route, no socket. What each call
/// answers is held by <see cref="LogFormatTests"/>.
/// </summary>
public sealed class InProcessApiTests : IDisposable
{
    private readonly TempLogFolder _folder = new("zz-in-process-");

    public void Dispose() => _folder.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ServiceProvider Journal(Action<IServiceCollection>? more = null)
    {
        var services = new ServiceCollection().AddLogging().AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddLyraLogJournal(options => options.Directory = _folder.Path);
        more?.Invoke(services);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    [Fact]
    public void WithoutLogsNorFigures_ItSaysWhatIsMissing()
    {
        using var services = new ServiceCollection().BuildServiceProvider();

        var refusal = Assert.Throws<InvalidOperationException>(() => LyraInProcessApi.CreateClient(services));

        Assert.Contains("AddLyraLogJournal()", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OnlyWhatIsRegistered_Answers()
    {
        await using var services = Journal();
        using var client = LyraInProcessApi.CreateClient(services);

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("logs/files", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("performance", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("logs/zz-none", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("elsewhere", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync("logs/rules/zz", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync("logs/files", content: null, Ct)).StatusCode);
    }

    [Fact]
    public async Task TheHostTurnsAnActionOff()
    {
        _folder.Write("app-old.json", [Clef.Line(Clef.Noon, "Old")], DateTime.UtcNow.AddDays(-10));
        await using var services = Journal();
        using var client = LyraInProcessApi.CreateClient(services, options => options.Purge = false);

        var purge = await client.PostAsync("logs/purge", new StringContent("""{"days":1,"confirmed":true}"""), Ct);

        Assert.Equal(HttpStatusCode.NotFound, purge.StatusCode);
        Assert.True(File.Exists(_folder.File("app-old.json")));
        var offered = JsonDocument.Parse(await client.GetStringAsync("logs/capabilities", Ct)).RootElement;
        Assert.False(offered.GetProperty("purge").GetBoolean());
        Assert.Throws<ArgumentOutOfRangeException>(() => LyraInProcessApi.CreateClient(services, options => options.MaxPageSize = 0));
    }

    [Fact]
    public async Task AQueryOrABodyItDoesNotKnow_IsRefused_AsOverHttp()
    {
        await using var services = Journal();
        using var client = LyraInProcessApi.CreateClient(services);

        foreach (var response in new[]
        {
            await client.GetAsync("logs/entries?zz=1", Ct),
            await client.GetAsync("logs/entries?page=1&page=2", Ct),
            await client.GetAsync("logs/files?name=a", Ct),
        })
            Assert.Equal("parameter", await CodeAsync(response));
        Assert.Equal("body", await CodeAsync(await client.PostAsync("logs/rules", new StringContent("zz"), Ct)));
        Assert.Equal("body", await CodeAsync(await client.PostAsync("logs/rules", content: null, Ct)));
    }

    [Fact]
    public async Task CallsOverlap_EachOnServicesOfItsOwn()
    {
        _folder.Write("app-new.json", [Clef.Line(Clef.Noon, "One")]);
        await using var services = Journal();
        await using var scope = services.CreateAsyncScope();
        using var client = LyraInProcessApi.CreateClient(scope.ServiceProvider);

        var answers = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => client.GetStringAsync("logs/entries", Ct)));

        Assert.All(answers, answer => Assert.Equal(1, JsonDocument.Parse(answer).RootElement.GetProperty("totalCount").GetInt32()));
    }

    [Fact]
    public async Task AFileThatGrowsWhileItIsRead_IsGivenAsItWasWhenOpened()
    {
        var path = _folder.Write("app-new.json", [Clef.Line(Clef.Noon, "One")]);
        var before = await File.ReadAllTextAsync(path, Ct);
        await using var services = Journal();
        using var client = LyraInProcessApi.CreateClient(services);

        using var response = await client.GetAsync("logs/download?file=app-new.json", HttpCompletionOption.ResponseHeadersRead, Ct);
        await File.AppendAllTextAsync(path, Clef.Line(Clef.Noon, "Two") + "\n", Ct);

        Assert.Equal(before, await response.Content.ReadAsStringAsync(Ct));
        response.Dispose();
        // Released: the file can be deleted.
        File.Delete(path);
    }

    [Fact]
    public async Task ACallGivenUp_Ends()
    {
        await using var services = Journal();
        using var client = LyraInProcessApi.CreateClient(services);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetAsync("logs/files", new CancellationToken(canceled: true)));
    }

    [Fact]
    public async Task TheFiguresOfAnApplicationWithoutAWebServer()
    {
        await using var services = Journal(more => more.AddLyraPerformanceCollector());
        services.GetRequiredService<RequestPerformanceRecorder>().RecordOperation("Import file", TimeSpan.FromMilliseconds(30));
        using var client = LyraInProcessApi.CreateClient(services);

        var figures = JsonDocument.Parse(await client.GetStringAsync("performance", Ct)).RootElement;

        Assert.Equal("Import file", figures.GetProperty("routes")[0].GetProperty("route").GetString());
        Assert.Equal(30, figures.GetProperty("slowest")[0].GetProperty("durationMs").GetDouble());
    }

    // The first two requests may come at the same moment: options that still have to settle would then race.
    [Fact]
    public void TheJsonOptions_AreReadOnly_BeforeTheFirstRequest() =>
        Assert.All(
            typeof(ApiJson).GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                .Select(field => field.GetValue(null)).OfType<JsonSerializerOptions>().ToList() is { Count: > 0 } found ? found : throw new InvalidOperationException("No options."),
            options => Assert.True(options.IsReadOnly));

    private static async Task<string?> CodeAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement.GetProperty("code").GetString();
    }
}
