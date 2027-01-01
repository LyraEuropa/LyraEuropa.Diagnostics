// SPDX-License-Identifier: EUPL-1.2
using LyraEuropa.Diagnostics.Logs;

namespace LyraEuropa.Diagnostics.Tests;

/// <summary>The column filters and the two orders a host's own grid asks the journal for, without the JSON API.</summary>
public sealed class LogColumnFilterTests : LogJournalTestBase
{
    private static readonly DateTime Day = new(2026, 11, 8, 0, 0, 0, DateTimeKind.Utc);

    private void WriteFile() => Folder.Write("app.json", [
        Clef.Line(Clef.Noon, "Beta order failed", "Error", "Shop.Orders"),
        Clef.Line(Clef.Noon.AddMinutes(1), "alpha order placed", "Information", "Shop.Orders"),
        Clef.Line(Clef.Noon.AddMinutes(2), "Gamma synced", "Warning", "Shop.Sync"),
    ], Day);

    private async Task<string[]> FoundAsync(LogSearch search)
    {
        WriteFile();
        var result = await Journal(_ => { }).SearchAsync(search, Ct);
        return [.. result.Entries.Select(row => row.Entry.Message.Split(' ')[0])];
    }

    [Theory]
    [InlineData(LogFilterField.Message, LogFilterOperator.Contains, "ORDER", "alpha,Beta")]
    [InlineData(LogFilterField.Category, LogFilterOperator.EndsWith, "sync", "Gamma")]
    [InlineData(LogFilterField.Level, LogFilterOperator.In, "Error\u001fWarning", "Gamma,Beta")]
    [InlineData(LogFilterField.Level, LogFilterOperator.GreaterThan, "Information", "Gamma,Beta")]
    [InlineData(LogFilterField.Timestamp, LogFilterOperator.LessThan, "2026-11-08T12:01:00Z", "Beta")]
    [InlineData(LogFilterField.CorrelationId, LogFilterOperator.IsNotNull, null, "")]
    [InlineData(LogFilterField.Exception, LogFilterOperator.IsNull, null, "Gamma,alpha,Beta")]
    public async Task AColumnFilter_KeepsTheEntriesThatPass(LogFilterField field, LogFilterOperator op, string? value, string expected) =>
        Assert.Equal(expected, string.Join(',', await FoundAsync(new LogSearch { Filters = [new LogColumnFilter(field, op, value)] })));

    [Theory]
    [InlineData(true, "Gamma,Beta")]
    [InlineData(false, "")]
    public async Task TwoConditions_AreJoinedAsAsked(bool or, string expected)
    {
        var filter = new LogColumnFilter(LogFilterField.Message, LogFilterOperator.StartsWith, "beta")
        {
            SecondOperator = LogFilterOperator.StartsWith, SecondValue = "gamma", Or = or,
        };

        Assert.Equal(expected, string.Join(',', await FoundAsync(new LogSearch { Filters = [filter] })));
    }

    [Theory]
    [InlineData(LogFilterField.Timestamp, LogFilterOperator.Contains, "2026")]
    [InlineData(LogFilterField.Timestamp, LogFilterOperator.Equals, "yesterday")]
    [InlineData(LogFilterField.Level, LogFilterOperator.Equals, "Loud")]
    public async Task AFilterItsColumnCannotApply_FailsTheSearch(LogFilterField field, LogFilterOperator op, string value) =>
        await Assert.ThrowsAsync<ArgumentException>(() => FoundAsync(new LogSearch { Filters = [new LogColumnFilter(field, op, value)] }));

    [Theory]
    [InlineData(LogSortField.Message, false, "alpha,Beta,Gamma")]
    [InlineData(LogSortField.Message, true, "Gamma,Beta,alpha")]
    [InlineData(LogSortField.CorrelationId, false, "Gamma,alpha,Beta")] // all without one: newest first
    public async Task TheMessageAndTheCorrelationId_OrderTheEntries(LogSortField sort, bool descending, string expected) =>
        Assert.Equal(expected, string.Join(',', await FoundAsync(new LogSearch { SortBy = sort, Descending = descending })));
}
