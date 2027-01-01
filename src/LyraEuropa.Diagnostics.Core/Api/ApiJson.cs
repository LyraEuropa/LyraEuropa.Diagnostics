// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LyraEuropa.Diagnostics.Api;

/// <summary>How the JSON APIs write and read, never with the host's own options, so the shape is the same in every host.</summary>
internal static class ApiJson
{
    /// <summary>camelCase, names matched without case on the way in.</summary>
    public static readonly JsonSerializerOptions Answers = ReadOnly(new JsonSerializerOptions(JsonSerializerDefaults.Web));

    /// <summary>How the body of a write is read: a member the API does not know, or one given twice, is refused
    /// rather than ignored.</summary>
    public static readonly JsonSerializerOptions Body = ReadOnly(new JsonSerializerOptions(Answers)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
    });

    /// <summary>
    /// Makes options several requests share read-only, before the first of them. A JSON result given options that can
    /// still be changed sets their resolver itself, and fails (500) when another request has just started to serialize
    /// with them, which makes them read-only: one of the first two requests of the process could fail so.
    /// </summary>
    public static JsonSerializerOptions ReadOnly(JsonSerializerOptions options)
    {
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }
}
