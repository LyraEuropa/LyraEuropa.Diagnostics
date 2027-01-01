// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using LyraEuropa.Diagnostics.Logs;

namespace LyraEuropa.Diagnostics.Api;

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

    /// <summary>The most candidates of an <see cref="LogFilterOperator.In"/> list.</summary>
    public const int MaxListCount = 50;

    private const int MaxEncodedLength = 4000;

    /// <summary>What the query name of every column filter starts with.</summary>
    public const string Prefix = "filters[";

    private static readonly string[] Parts = ["field", "operator", "value", "secondOperator", "secondValue", "logic"];

    private static readonly LogFilterOperator[] ValueFree =
        [LogFilterOperator.IsNull, LogFilterOperator.IsNotNull, LogFilterOperator.IsEmpty, LogFilterOperator.IsNotEmpty];

    /// <summary>The columns and the operators each accepts, as the capabilities list them.</summary>
    public static IReadOnlyList<LogsApiColumnCapability> Capabilities => Enum.GetValues<LogFilterField>()
        .Select(column => new LogsApiColumnCapability(Camel(column), LogColumns.OperatorsOf(column).Select(Camel).ToList()))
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
        foreach (var key in parameters.Query.Names.Where(key => key.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)))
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
        if (parameters.Text(name + "field", 64) is not { } field || LogValues.NameOf<LogFilterField>(field) is not { } column)
        {
            parameters.Refuse($"'{name}field' is one of {string.Join(", ", Enum.GetValues<LogFilterField>().Select(Camel))}.");
            return null;
        }
        if (parameters.Named<LogFilterOperator>(name + "operator") is not { } first)
        {
            parameters.Refuse($"'{name}operator' is required.");
            return null;
        }
        var condition = Condition(parameters, column, first, name + "value");
        if (parameters.Named<LogFilterOperator>(name + "secondOperator") is not { } second)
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
            if (parameters.Query[name + part].Length > 0)
                parameters.Refuse($"'{name}{part}' needs '{name}secondOperator'.");
        }
    }

    private static Func<LogEntry, bool>? Condition(ApiParameters parameters, LogFilterField column, LogFilterOperator op, string valueName)
    {
        if (!LogColumns.OperatorsOf(column).Contains(op))
        {
            parameters.Refuse($"'{valueName}': this column does not support '{Camel(op)}'.");
            return null;
        }
        // Not trimmed: a filter on " at " keeps its spaces.
        var value = parameters.Query[valueName];
        if (Refusal(op, value) is { } refusal)
        {
            parameters.Refuse($"'{valueName}' {refusal}");
            return null;
        }
        var condition = LogColumns.Condition(column, op, value);
        if (condition is null)
            parameters.Refuse($"'{valueName}' is not a value of this column.");
        return condition;
    }

    private static string? Refusal(LogFilterOperator op, string value)
    {
        if (ValueFree.Contains(op))
            return value.Length == 0 ? null : "is not read by this operator: leave it out.";
        if (value.Length == 0)
            return "needs a value.";
        if (op is not (LogFilterOperator.In or LogFilterOperator.NotIn))
            return value.Length > MaxValueLength ? $"is at most {MaxValueLength} characters." : null;
        var items = LogColumns.Split(value);
        if (items.Length == 0)
            return "needs a value.";
        return value.Length > MaxEncodedLength || items.Length > MaxListCount || items.Any(item => item.Length > MaxValueLength)
            ? $"is a list of at most {MaxListCount} values of {MaxValueLength} characters."
            : null;
    }

    private static string Camel<T>(T name)
        where T : struct, Enum => System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(name.ToString());
}
