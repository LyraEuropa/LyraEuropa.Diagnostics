// SPDX-License-Identifier: EUPL-1.2
namespace LyraEuropa.Diagnostics.Logs;

/// <summary>The filterable columns of the journal: the operators each accepts and the test of a condition or of a whole
/// <see cref="LogColumnFilter"/>, shared by the journal and the JSON API.</summary>
internal static class LogColumns
{
    private static readonly LogFilterOperator[] Ordered =
        [LogFilterOperator.GreaterThan, LogFilterOperator.GreaterThanOrEqual, LogFilterOperator.LessThan, LogFilterOperator.LessThanOrEqual];

    private static readonly LogFilterOperator[] Exact = [LogFilterOperator.Equals, LogFilterOperator.NotEquals];

    private static readonly LogFilterOperator[] TextOperators = Enum.GetValues<LogFilterOperator>().Except(Ordered).ToArray();

    private static readonly LogFilterOperator[] LevelOperators = [.. Exact, LogFilterOperator.In, LogFilterOperator.NotIn, .. Ordered];

    private static readonly LogFilterOperator[] DateOperators = [.. Exact, .. Ordered];

    /// <summary>The operators <paramref name="field"/> accepts.</summary>
    public static IReadOnlyList<LogFilterOperator> OperatorsOf(LogFilterField field) => field switch
    {
        LogFilterField.Timestamp => DateOperators,
        LogFilterField.Level => LevelOperators,
        _ => TextOperators,
    };

    /// <summary>The entries <paramref name="filter"/> keeps.</summary>
    /// <exception cref="ArgumentException">The column does not support the operator, or the value is not one of it.</exception>
    public static Func<LogEntry, bool> Predicate(LogColumnFilter filter)
    {
        var first = Required(filter.Field, filter.Operator, filter.Value);
        if (filter.SecondOperator is not { } second)
            return first;
        var other = Required(filter.Field, second, filter.SecondValue);
        return filter.Or ? entry => first(entry) || other(entry) : entry => first(entry) && other(entry);
    }

    private static Func<LogEntry, bool> Required(LogFilterField field, LogFilterOperator op, string? value) =>
        Condition(field, op, value ?? "")
        ?? throw new ArgumentException($"The column {field} cannot be filtered by {op} with this value.");

    /// <summary>The entries whose <paramref name="field"/> passes the condition; null when the column does not support
    /// the operator or <paramref name="value"/> is no value of it.</summary>
    public static Func<LogEntry, bool>? Condition(LogFilterField field, LogFilterOperator op, string value)
    {
        if (!OperatorsOf(field).Contains(op))
            return null;
        return field switch
        {
            LogFilterField.Timestamp => Date(op, value),
            LogFilterField.Level => Level(op, value),
            LogFilterField.Category => On(Text(op, value), entry => entry.Category),
            LogFilterField.Message => On(Text(op, value), entry => entry.Message),
            LogFilterField.CorrelationId => On(Text(op, value), entry => entry.CorrelationId),
            _ => On(Text(op, value), entry => entry.Exception),
        };
    }

    /// <summary>The values of a list.</summary>
    public static string[] Split(string value) => value.Split(LogColumnFilter.ListSeparator, StringSplitOptions.RemoveEmptyEntries);

    private static Func<LogEntry, bool> On(Func<string?, bool> test, Func<LogEntry, string?> field) => entry => test(field(entry));

    private static Func<string?, bool> Text(LogFilterOperator op, string value) => op switch
    {
        LogFilterOperator.Contains => field => Contains(field, value),
        LogFilterOperator.DoesNotContain => field => !Contains(field, value),
        LogFilterOperator.Equals => field => Same(field, value),
        LogFilterOperator.NotEquals => field => !Same(field, value),
        LogFilterOperator.StartsWith => field => field?.StartsWith(value, StringComparison.OrdinalIgnoreCase) == true,
        LogFilterOperator.EndsWith => field => field?.EndsWith(value, StringComparison.OrdinalIgnoreCase) == true,
        LogFilterOperator.IsNull => field => field is null,
        LogFilterOperator.IsNotNull => field => field is not null,
        LogFilterOperator.IsEmpty => string.IsNullOrEmpty,
        LogFilterOperator.IsNotEmpty => field => !string.IsNullOrEmpty(field),
        LogFilterOperator.In => In(value),
        _ => Not(In(value)),
    };

    private static Func<string?, bool> In(string value)
    {
        var items = Split(value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return field => field is not null && items.Contains(field);
    }

    private static Func<string?, bool> Not(Func<string?, bool> test) => field => !test(field);

    private static bool Contains(string? field, string value) => field?.Contains(value, StringComparison.OrdinalIgnoreCase) == true;

    private static bool Same(string? field, string value) => string.Equals(field, value, StringComparison.OrdinalIgnoreCase);

    private static Func<LogEntry, bool>? Level(LogFilterOperator op, string value)
    {
        var levels = Split(value).Select(LogValues.NameOf<LogSeverity>).ToList();
        var list = op is LogFilterOperator.In or LogFilterOperator.NotIn;
        if (levels.Count == 0 || (!list && levels.Count > 1) || levels.Any(level => level is null))
            return null;
        var wanted = levels[0]!.Value;
        return op switch
        {
            LogFilterOperator.Equals => entry => entry.Level == wanted,
            LogFilterOperator.NotEquals => entry => entry.Level != wanted,
            LogFilterOperator.In => entry => levels.Contains(entry.Level),
            LogFilterOperator.NotIn => entry => !levels.Contains(entry.Level),
            _ => Compare<LogEntry>(op, entry => entry.Level.CompareTo(wanted)),
        };
    }

    private static Func<LogEntry, bool>? Date(LogFilterOperator op, string value)
    {
        if (LogValues.ParseInstant(value) is not { } wanted)
            return null;
        return op switch
        {
            LogFilterOperator.Equals => entry => entry.Timestamp == wanted,
            LogFilterOperator.NotEquals => entry => entry.Timestamp != wanted,
            _ => Compare<LogEntry>(op, entry => entry.Timestamp.CompareTo(wanted)),
        };
    }

    private static Func<T, bool> Compare<T>(LogFilterOperator op, Func<T, int> compare) => op switch
    {
        LogFilterOperator.GreaterThan => item => compare(item) > 0,
        LogFilterOperator.GreaterThanOrEqual => item => compare(item) >= 0,
        LogFilterOperator.LessThan => item => compare(item) < 0,
        _ => item => compare(item) <= 0,
    };
}
