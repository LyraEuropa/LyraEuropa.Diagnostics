// SPDX-License-Identifier: EUPL-1.2
namespace LyraEuropa.Diagnostics.Api;

/// <summary>The query string of a request, however it came. Names compare without case.</summary>
internal sealed class ApiQuery(IEnumerable<KeyValuePair<string, string[]>> parameters)
{
    private readonly Dictionary<string, string[]> _parameters = new(parameters, StringComparer.OrdinalIgnoreCase);

    /// <summary>The names given.</summary>
    public IEnumerable<string> Names => _parameters.Keys;

    /// <summary>The value of <paramref name="name"/>, empty when absent.</summary>
    public string this[string name] => _parameters.TryGetValue(name, out var values) ? values.FirstOrDefault() ?? "" : "";

    /// <summary>Why the query is not one of a route that takes <paramref name="taken"/>, or null: a name it does not take,
    /// or a name given more than once. A name ending with <c>[</c> stands for every name starting with it, which the route
    /// then checks itself.</summary>
    public ApiAnswer? Refusal(IReadOnlyList<string> taken)
    {
        foreach (var (name, values) in _parameters)
        {
            if (!taken.Any(known => Takes(known, name)))
                return ApiAnswer.Refused("parameter", $"Unknown query parameter '{name}'.");
            if (values.Length > 1)
                return ApiAnswer.Refused("parameter", $"'{name}' is given more than once.");
        }
        return null;
    }

    private static bool Takes(string taken, string name) => taken.EndsWith('[')
        ? name.StartsWith(taken, StringComparison.OrdinalIgnoreCase)
        : name.Equals(taken, StringComparison.OrdinalIgnoreCase);
}
