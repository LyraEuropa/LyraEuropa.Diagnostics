// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using LyraEuropa.Diagnostics.Logs;

namespace LyraEuropa.Diagnostics.Api;

/// <summary>How a column filter compares.</summary>
internal enum LogsApiOperator
{
    Contains,
    DoesNotContain,
    Equals,
    NotEquals,
    StartsWith,
    EndsWith,
    GreaterThan,
    GreaterThanOrEqual,
    LessThan,
    LessThanOrEqual,
    IsNull,
    IsNotNull,
    IsEmpty,
    IsNotEmpty,
    In,
    NotIn,
}

/// <summary>How the second condition of a column filter joins the first.</summary>
internal enum LogsApiLogic
{
    And,
    Or,
}

/// <summary>
/// The column filters of a server-side grid, sent as <c>filters[i].field</c>, <c>.operator</c>, <c>.value</c> and,
/// for a second condition on the same column, <c>.secondOperator</c>, <c>.secondValue</c> and <c>.logic</c>. Every
/// filter must hold. Texts compare without case; levels by name, and by severity for the ordered operators.
/// </summary>
internal static class LogsApiColumnFilters
{
    /// <summary>The most filters one request carries.</summary>
    public const int MaxFilters = 20;

    /// <summary>The longest value, and the longest candidate of a list.</summary>
    public const int MaxValueLength = 200;

    /// <summary>The most candidates of an <see cref="LogsApiOperator.In"/> list.</summary>
    public const int MaxListCount = 50;

    /// <summary>Joins the candidates of a list value: the ASCII unit separator, which no typed value holds.</summary>
    public const char ListSeparator = (char)0x1F;

    private const int MaxEncodedLength = 4000;

    /// <summary>What the query name of every column filter starts with.</summary>
    public const string Prefix = "filters[";

    private static readonly string[] Parts = ["field", "operator", "value", "secondOperator", "secondValue", "logic"];

    private static readonly LogsApiOperator[] ValueFree =
        [LogsApiOperator.IsNull, LogsApiOperator.IsNotNull, LogsApiOperator.IsEmpty, LogsApiOperator.IsNotEmpty];

    private static readonly LogsApiOperator[] Ordered =
        [LogsApiOperator.GreaterThan, LogsApiOperator.GreaterThanOrEqual, LogsApiOperator.LessThan, LogsApiOperator.LessThanOrEqual];

    private static readonly LogsApiOperator[] Exact = [LogsApiOperator.Equals, LogsApiOperator.NotEquals];

    private static readonly LogsApiOperator[] TextOperators = Enum.GetValues<LogsApiOperator>().Except(Ordered).ToArray();

    private static readonly LogsApiOperator[] LevelOperators = [.. Exact, LogsApiOperator.In, LogsApiOperator.NotIn, .. Ordered];

    private static readonly LogsApiOperator[] DateOperators = [.. Exact, .. Ordered];

    private sealed record Column(
        LogsApiOperator[] Operators, Func<LogsApiOperator, string, Func<LogEntry, bool>?> Condition);

    private static readonly Dictionary<string, Column> Columns = new(StringComparer.OrdinalIgnoreCase)
    {
        ["timestamp"] = new(DateOperators, Date),
        ["level"] = new(LevelOperators, Level),
        ["category"] = TextColumn(entry => entry.Category),
        ["message"] = TextColumn(entry => entry.Message),
        ["correlationId"] = TextColumn(entry => entry.CorrelationId),
        ["exception"] = TextColumn(entry => entry.Exception),
    };

    /// <summary>The columns and the operators each accepts, as the capabilities list them.</summary>
    public static IReadOnlyList<LogsApiColumnCapability> Capabilities => Columns
        .Select(column => new LogsApiColumnCapability(column.Key, column.Value.Operators.Select(Camel).ToList()))
        .ToList();

    /// <summary>The predicates of the request's column filters, all of which an entry must pass; a filter that cannot
    /// be read refuses the request.</summary>
    public static IReadOnlyList<Func<LogEntry, bool>> Read(ApiParameters parameters)
    {
        var predicates = new List<Func<LogEntry, bool>>();
        foreach (var index in Indexes(parameters))
        {
            if (Filter(parameters, index) is { } predicate)
                predicates.Add(predicate);
        }
        return predicates;
    }

    private static IEnumerable<int> Indexes(ApiParameters parameters)
    {
        var indexes = new SortedSet<int>();
        foreach (var key in parameters.Query.Keys.Where(key => key.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)))
        {
            if (IndexOf(key) is { } index)
                indexes.Add(index);
            else
                parameters.Refuse($"Unknown filter parameter '{key}': filters[0..{MaxFilters - 1}].{string.Join('|', Parts)}.");
        }
        return indexes;
    }

    private static int? IndexOf(string key)
    {
        var close = key.IndexOf("].", StringComparison.Ordinal);
        if (close < 0 || !Parts.Contains(key[(close + 2)..], StringComparer.OrdinalIgnoreCase))
            return null;
        var digits = key.AsSpan(Prefix.Length, close - Prefix.Length);
        // Read back as "filters[1].", so "filters[01]." would name a filter nothing reads.
        return int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var index)
            && index < MaxFilters && digits.SequenceEqual(index.ToString(CultureInfo.InvariantCulture)) ? index : null;
    }

    private static Func<LogEntry, bool>? Filter(ApiParameters parameters, int index)
    {
        var name = string.Create(CultureInfo.InvariantCulture, $"{Prefix}{index}].");
        if (parameters.Text(name + "field", 64) is not { } field || !Columns.TryGetValue(field, out var column))
        {
            parameters.Refuse($"'{name}field' is one of {string.Join(", ", Columns.Keys)}.");
            return null;
        }
        if (parameters.Named<LogsApiOperator>(name + "operator") is not { } first)
        {
            parameters.Refuse($"'{name}operator' is required.");
            return null;
        }
        var condition = Condition(parameters, column, first, name + "value");
        if (parameters.Named<LogsApiOperator>(name + "secondOperator") is not { } second)
        {
            RefuseWithoutSecondOperator(parameters, name);
            return condition;
        }
        var other = Condition(parameters, column, second, name + "secondValue");
        if (condition is null || other is null)
            return null;
        return parameters.Named<LogsApiLogic>(name + "logic") == LogsApiLogic.Or
            ? entry => condition(entry) || other(entry)
            : entry => condition(entry) && other(entry);
    }

    // The second value and how it joins the first are read with the second operator only.
    private static void RefuseWithoutSecondOperator(ApiParameters parameters, string name)
    {
        foreach (var part in new[] { "secondValue", "logic" })
        {
            if (parameters.Query[name + part].ToString().Length > 0)
                parameters.Refuse($"'{name}{part}' needs '{name}secondOperator'.");
        }
    }

    private static Func<LogEntry, bool>? Condition(ApiParameters parameters, Column column, LogsApiOperator op, string valueName)
    {
        if (!column.Operators.Contains(op))
        {
            parameters.Refuse($"'{valueName}': this column does not support '{Camel(op)}'.");
            return null;
        }
        // Not trimmed: a filter on " at " keeps its spaces.
        var value = parameters.Query[valueName].ToString();
        if (Refusal(op, value) is { } refusal)
        {
            parameters.Refuse($"'{valueName}' {refusal}");
            return null;
        }
        var condition = column.Condition(op, value);
        if (condition is null)
            parameters.Refuse($"'{valueName}' is not a value of this column.");
        return condition;
    }

    private static string? Refusal(LogsApiOperator op, string value)
    {
        if (ValueFree.Contains(op))
            return value.Length == 0 ? null : "is not read by this operator: leave it out.";
        if (value.Length == 0)
            return "needs a value.";
        if (op is not (LogsApiOperator.In or LogsApiOperator.NotIn))
            return value.Length > MaxValueLength ? $"is at most {MaxValueLength} characters." : null;
        var items = Split(value);
        if (items.Length == 0)
            return "needs a value.";
        return value.Length > MaxEncodedLength || items.Length > MaxListCount || items.Any(item => item.Length > MaxValueLength)
            ? $"is a list of at most {MaxListCount} values of {MaxValueLength} characters."
            : null;
    }

    private static string[] Split(string value) => value.Split(ListSeparator, StringSplitOptions.RemoveEmptyEntries);

    private static string Camel(LogsApiOperator op) => System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(op.ToString());

    private static Column TextColumn(Func<LogEntry, string?> field) =>
        new(TextOperators, (op, value) =>
        {
            var test = Text(op, value);
            return entry => test(field(entry));
        });

    private static Func<string?, bool> Text(LogsApiOperator op, string value) => op switch
    {
        LogsApiOperator.Contains => field => Contains(field, value),
        LogsApiOperator.DoesNotContain => field => !Contains(field, value),
        LogsApiOperator.Equals => field => Same(field, value),
        LogsApiOperator.NotEquals => field => !Same(field, value),
        LogsApiOperator.StartsWith => field => field?.StartsWith(value, StringComparison.OrdinalIgnoreCase) == true,
        LogsApiOperator.EndsWith => field => field?.EndsWith(value, StringComparison.OrdinalIgnoreCase) == true,
        LogsApiOperator.IsNull => field => field is null,
        LogsApiOperator.IsNotNull => field => field is not null,
        LogsApiOperator.IsEmpty => string.IsNullOrEmpty,
        LogsApiOperator.IsNotEmpty => field => !string.IsNullOrEmpty(field),
        LogsApiOperator.In => In(value),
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

    private static Func<LogEntry, bool>? Level(LogsApiOperator op, string value)
    {
        var levels = Split(value).Select(ApiParameters.NameOf<LogSeverity>).ToList();
        var list = op is LogsApiOperator.In or LogsApiOperator.NotIn;
        if (levels.Count == 0 || (!list && levels.Count > 1) || levels.Any(level => level is null))
            return null;
        var wanted = levels[0]!.Value;
        return op switch
        {
            LogsApiOperator.Equals => entry => entry.Level == wanted,
            LogsApiOperator.NotEquals => entry => entry.Level != wanted,
            LogsApiOperator.In => entry => levels.Contains(entry.Level),
            LogsApiOperator.NotIn => entry => !levels.Contains(entry.Level),
            _ => Compare<LogEntry>(op, entry => entry.Level.CompareTo(wanted)),
        };
    }

    private static Func<LogEntry, bool>? Date(LogsApiOperator op, string value)
    {
        if (ApiParameters.ParseInstant(value) is not { } wanted)
            return null;
        return op switch
        {
            LogsApiOperator.Equals => entry => entry.Timestamp == wanted,
            LogsApiOperator.NotEquals => entry => entry.Timestamp != wanted,
            _ => Compare<LogEntry>(op, entry => entry.Timestamp.CompareTo(wanted)),
        };
    }

    private static Func<T, bool> Compare<T>(LogsApiOperator op, Func<T, int> compare) => op switch
    {
        LogsApiOperator.GreaterThan => item => compare(item) > 0,
        LogsApiOperator.GreaterThanOrEqual => item => compare(item) >= 0,
        LogsApiOperator.LessThan => item => compare(item) < 0,
        _ => item => compare(item) <= 0,
    };
}
