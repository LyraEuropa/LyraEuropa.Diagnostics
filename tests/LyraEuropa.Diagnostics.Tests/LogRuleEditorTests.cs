// SPDX-License-Identifier: EUPL-1.2
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using LyraEuropa.Diagnostics.Logs;

namespace LyraEuropa.Diagnostics.Tests;

/// <summary>The default rule store as <see cref="ILogRuleEditor"/>, on a real rules file in a temporary <c>zz-</c> folder.</summary>
public sealed class LogRuleEditorTests : IDisposable
{
    private readonly TempLogFolder _folder = new("zz-rules-");

    public void Dispose() => _folder.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ServiceProvider Services() => new ServiceCollection()
        .AddLogging()
        .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
        .AddLyraLogJournal(options => options.Directory = _folder.Path)
        .BuildServiceProvider();

    private static ILogRuleEditor Editor(ServiceProvider services) =>
        Assert.IsAssignableFrom<ILogRuleEditor>(services.GetRequiredService<ILogRuleStore>());

    private static LogEntry Entry(string message, string? category) =>
        new(Clef.Noon, LogSeverity.Information, message, null, category, null, null, null, []);

    [Fact]
    public async Task ARule_IsCreatedAndEdited_AndReadBackFromTheFile()
    {
        await using var services = Services();
        var editor = Editor(services);

        var created = await editor.CreateAsync(new LogRuleDefinition("noise", "Orders", Enabled: false, LogCategoryMatch.Contains), Ct);
        var other = await editor.CreateAsync(new LogRuleDefinition("other", CategoryMatch: LogCategoryMatch.Contains), Ct);
        var edited = await editor.UpdateAsync(created.Rule!.Id, new LogRuleDefinition("loud", "Shop", true, LogCategoryMatch.Contains), Ct);
        var missing = await editor.UpdateAsync(99, new LogRuleDefinition("loud"), Ct);

        Assert.Equal((LogRuleUpdate.Saved, 1, false), (created.Update, created.Rule.Id, created.Rule.Enabled));
        Assert.Equal((2, LogCategoryMatch.Exact), (other.Rule!.Id, other.Rule.CategoryMatch));
        Assert.Equal((LogRuleUpdate.NotFound, (LogRule?)null), (missing.Update, missing.Rule));
        var expected = new LogRule(1, "loud", "Shop", true) { CategoryMatch = LogCategoryMatch.Contains };
        Assert.Equal(expected, edited.Rule);
        await using var again = Services();
        var read = await again.GetRequiredService<ILogRuleStore>().LoadAsync(Ct);
        Assert.Equal(expected, read.Rules[0]);
        Assert.Contains("\"categoryMatch\": \"Contains\"", await File.ReadAllTextAsync(_folder.File(LogsOptions.DefaultRulesFile), Ct),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnUnusableDefinition_IsAnArgumentError_AndWritesNothing()
    {
        await using var services = Services();
        var editor = Editor(services);
        var tooLong = new string('a', LogRule.MaxLength + 1);

        await Assert.ThrowsAsync<ArgumentException>(() => editor.CreateAsync(new LogRuleDefinition("  "), Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => editor.CreateAsync(new LogRuleDefinition(tooLong), Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => editor.UpdateAsync(1, new LogRuleDefinition("a", tooLong), Ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => editor.CreateAsync(new LogRuleDefinition("a", "b", CategoryMatch: (LogCategoryMatch)7), Ct));

        Assert.False(File.Exists(_folder.File(LogsOptions.DefaultRulesFile)));
    }

    [Theory]
    [InlineData(LogCategoryMatch.Exact, "shop.orders", true)]
    [InlineData(LogCategoryMatch.Exact, "Shop.OrdersArchive", false)]
    [InlineData(LogCategoryMatch.Exact, null, false)]
    [InlineData(LogCategoryMatch.Contains, "Shop.OrdersArchive", true)]
    [InlineData(LogCategoryMatch.Contains, "Shop.Web", false)]
    [InlineData(LogCategoryMatch.Contains, null, false)]
    public void ARule_ComparesItsCategory_AsItSays(LogCategoryMatch match, string? category, bool excluded)
    {
        var rule = new LogRule(1, "noise", "Shop.Orders", true) { CategoryMatch = match };

        Assert.Equal(excluded, rule.Matches(Entry("Some NOISE", category)));
    }
}
