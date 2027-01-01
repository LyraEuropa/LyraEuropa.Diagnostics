// SPDX-License-Identifier: EUPL-1.2
using System.Text;
using LyraEuropa.Diagnostics.Logs;

namespace LyraEuropa.Diagnostics.Tests;

/// <summary>An export is named after the site, its content and the local time, the clock its dates are written on.</summary>
public sealed class LogExportNameTests
{
    [Theory]
    [InlineData("shop", "shop-logs-2026-11-08-1330.csv")]
    [InlineData("  Épicerie & Fils / 2 ", "epicerie-fils-2-logs-2026-11-08-1330.csv")]
    [InlineData("...", "logs-2026-11-08-1330.csv")]
    public void TheName_IsTheSiteTheContentAndTheLocalTime(string site, string expected) =>
        Assert.Equal(expected, LogExportName.Csv(new LogsOptions { SiteName = site }, "logs", new ParisNoon()));

    [Fact]
    public void WithoutASiteName_TheApplicationNamesItself() =>
        Assert.EndsWith("-logs-2026-11-08-1330.csv", LogExportName.Csv(new LogsOptions(), "logs", new ParisNoon()), StringComparison.Ordinal);

    [Fact]
    public async Task TheDatesInside_AreOnTheClockOfTheName()
    {
        var clock = new ParisNoon();
        var entry = new LogEntry(clock.GetUtcNow(), LogSeverity.Error, "m", null, null, null, null, null, []);
        using var content = new MemoryStream();

        await LogsCsv.WriteAsync([new LogRow(entry, null)], content, clock.LocalTimeZone, TestContext.Current.CancellationToken);

        Assert.Contains("\"2026-11-08T13:30:00.0000000+01:00\"", Encoding.UTF8.GetString(content.ToArray()), StringComparison.Ordinal);
    }

    /// <summary>12:30 UTC, in a zone an hour ahead.</summary>
    private sealed class ParisNoon : TimeProvider
    {
        public override TimeZoneInfo LocalTimeZone { get; } = TimeZoneInfo.CreateCustomTimeZone("zz", TimeSpan.FromHours(1), "zz", "zz");

        public override DateTimeOffset GetUtcNow() => new(2026, 11, 8, 12, 30, 0, TimeSpan.Zero);
    }
}
