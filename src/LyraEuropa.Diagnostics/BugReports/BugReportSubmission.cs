// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;

namespace LyraEuropa.Diagnostics.BugReports;

/// <summary>
/// Receives a report from the dialog: <c>multipart/form-data</c> with a <c>report</c> part (JSON: <c>reportId</c>,
/// <c>description</c>, <c>voiceTranscript</c>, <c>page</c>, <c>jsState</c>) and an optional <c>screenshot</c> part (PNG),
/// plus the <c>X-Lyra-Bug-Report</c> header (a request a cross-site form cannot send), from a signed-in user the host's
/// policy accepts (see <see cref="BugReportSubmitAuthorization"/>: 401 signed out, never a redirect; 403 refused). The
/// server adds its own state,
/// redacts everything, stores the report and wakes the outbox. Answers 201 <c>{id}</c>, 200 <c>{id}</c> for a report id
/// already stored, 400 for an invalid report, 413 above the size limits (announced or found while reading a chunked body), 415 for a body that is not multipart or a
/// screenshot that is not a PNG.
/// </summary>
internal sealed class BugReportSubmission(
    IBugReportStore store,
    BugReportServerState serverState,
    BugReportForwarder forwarder,
    IOptions<BugReportOptions> options,
    TimeProvider time)
{
    /// <summary>The header the dialog sends with every report.</summary>
    public const string MarkerHeader = "X-Lyra-Bug-Report";

    private const int MaxDescription = 10_000;
    private const int MaxTitle = 500;
    private const int MaxUrl = 4_000;
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>Handles one POST.</summary>
    public async Task<IResult> HandleAsync(HttpContext context)
    {
        var limits = options.Value;
        var maxBody = limits.MaxReportBytes + limits.MaxScreenshotBytes + 65_536;
        if (await BugReportSubmitAuthorization.RefusalAsync(context, limits.SubmitPolicy) is { } refused)
            return refused;
        if (Refusal(context, maxBody) is { } refusal)
            return refusal;

        var content = await ReadContentAsync(context, limits, maxBody);
        return content.IsRefused ? content.Refusal : await StoreAsync(context, content.Value);
    }

    /// <summary>The body of a request: the browser's part of the report and its screenshot, or the answer that refuses
    /// them.</summary>
    private static async Task<Reading<Content>> ReadContentAsync(HttpContext context, BugReportOptions limits, long maxBody)
    {
        var form = await ReadFormAsync(context, maxBody);
        if (form.IsRefused)
            return Refused<Content>(form.Refusal);
        var reportBytes = await ReportBytesAsync(form.Value, context.RequestAborted);
        if (reportBytes is null)
            return Refused<Content>(TypedResults.BadRequest());
        if (reportBytes.LongLength > limits.MaxReportBytes)
            return Refused<Content>(TypedResults.StatusCode(StatusCodes.Status413PayloadTooLarge));
        if (Parse(reportBytes) is not { } draft)
            return Refused<Content>(TypedResults.BadRequest());
        if (form.Value.Files.GetFile("screenshot") is not { } file)
            return new(new Content(draft, null), null);
        if (file.Length > limits.MaxScreenshotBytes)
            return Refused<Content>(TypedResults.StatusCode(StatusCodes.Status413PayloadTooLarge));
        var screenshot = await ReadAsync(file, context.RequestAborted);
        return screenshot.AsSpan().StartsWith(PngSignature)
            ? new(new Content(draft, screenshot), null)
            : Refused<Content>(TypedResults.StatusCode(StatusCodes.Status415UnsupportedMediaType));
    }

    /// <summary>The multipart form of the request, or the answer to a body too large or malformed.</summary>
    private static async Task<Reading<IFormCollection>> ReadFormAsync(HttpContext context, long maxBody)
    {
        try
        {
            // A body without a Content-Length (chunked) is counted as it is read and refused with 413 past the limit.
            context.Request.Body = new BugReportBodyLimit(context.Request.Body, maxBody);
            var form = await context.Request.ReadFormAsync(new FormOptions { MultipartBodyLengthLimit = maxBody }, context.RequestAborted);
            return new(form, null);
        }
        catch (BugReportBodyTooLargeException)
        {
            return Refused<IFormCollection>(TypedResults.StatusCode(StatusCodes.Status413PayloadTooLarge));
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException && !context.RequestAborted.IsCancellationRequested)
        {
            // A malformed multipart body.
            return Refused<IFormCollection>(TypedResults.BadRequest());
        }
    }

    /// <summary>Stores a report not stored yet and wakes the outbox.</summary>
    private async Task<IResult> StoreAsync(HttpContext context, Content content)
    {
        var (draft, screenshot) = content;
        if (await store.GetAsync(draft.ReportId, context.RequestAborted) is not null)
            return TypedResults.Ok(new { id = draft.ReportId });

        var report = await AssembleAsync(context, draft);
        var forwarding = new BugReportForwarding
        {
            State = forwarder.IsConfigured ? BugReportForwardState.Pending : BugReportForwardState.NotConfigured,
        };
        // Never a plain conversion: a null byte[] (and even a null literal) converts to an empty, non-null
        // ReadOnlyMemory<byte>?, which would store an empty image for a report sent without a screenshot.
        ReadOnlyMemory<byte>? image = null;
        if (screenshot is not null)
            image = screenshot;
        if (!await store.AddAsync(report, image, forwarding, context.RequestAborted))
            return TypedResults.Ok(new { id = draft.ReportId });
        forwarder.Notify();
        return TypedResults.Created((string?)null, new { id = draft.ReportId });
    }

    /// <summary>The whole report, redacted: the browser's part and what the server adds.</summary>
    private async Task<BugReport> AssembleAsync(HttpContext context, Draft draft)
    {
        var pageUrl = BugReportRedactor.RedactText(draft.Url);
        return BugReportRedactor.Redact(new BugReport
        {
            ReportId = draft.ReportId,
            CreatedAt = time.GetUtcNow(),
            AppName = serverState.AppName,
            AppVersion = serverState.AppVersion,
            Environment = serverState.Environment,
            User = BugReportServerState.UserOf(context.User),
            Page = new BugReportPage(draft.Url, draft.Title),
            Description = draft.Description,
            VoiceTranscript = draft.VoiceTranscript,
            JsState = draft.JsState,
            DotnetState = await serverState.CollectAsync(context, draft.ReportId, pageUrl, draft.JsState),
        });
    }

    /// <summary>The answer to a signed-in request refused before its body is read, or null: 400 without the marker
    /// header, 415 for a body that is not a form, 413 for an announced length above <paramref name="maxBody"/>.</summary>
    private static IResult? Refusal(HttpContext context, long maxBody)
    {
        if (!context.Request.Headers.ContainsKey(MarkerHeader))
            return TypedResults.BadRequest();
        if (!context.Request.HasFormContentType)
            return TypedResults.StatusCode(StatusCodes.Status415UnsupportedMediaType);
        return context.Request.ContentLength > maxBody ? TypedResults.StatusCode(StatusCodes.Status413PayloadTooLarge) : null;
    }

    private static async Task<byte[]?> ReportBytesAsync(IFormCollection form, CancellationToken cancellationToken)
    {
        if (form.Files.GetFile("report") is { } file)
            return await ReadAsync(file, cancellationToken);
        return form.TryGetValue("report", out var text) && !string.IsNullOrEmpty(text) ? System.Text.Encoding.UTF8.GetBytes(text.ToString()) : null;
    }

    private static async Task<byte[]> ReadAsync(IFormFile file, CancellationToken cancellationToken)
    {
        await using var stream = file.OpenReadStream();
        using var memory = new MemoryStream((int)Math.Min(file.Length, int.MaxValue));
        await stream.CopyToAsync(memory, cancellationToken);
        return memory.ToArray();
    }

    /// <summary>The browser's part of the report, or null when it is not valid.</summary>
    internal static Draft? Parse(byte[] json)
    {
        JsonObject? root;
        try
        {
            root = JsonNode.Parse(json) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
        if (root is null || !Guid.TryParse(Text(root["reportId"]), out var id) || id == Guid.Empty)
            return null;
        var description = Text(root["description"]) ?? "";
        var transcript = Text(root["voiceTranscript"]);
        if (!AreValid(description, transcript))
            return null;
        // A report always has a description, as the collector's contract asks: one only dictated is described by it.
        if (string.IsNullOrWhiteSpace(description))
            description = transcript!;
        var page = root["page"] as JsonObject;
        var url = Cut(Text(page?["url"]) ?? "", MaxUrl);
        var title = Cut(Text(page?["title"]) ?? "", MaxTitle);
        var jsState = root["jsState"] as JsonObject ?? [];
        root.Remove("jsState");
        return new Draft(id, description.Trim(), string.IsNullOrWhiteSpace(transcript) ? null : transcript.Trim(), url, title, jsState);
    }

    /// <summary>Whether the texts are within their limit and at least one says something.</summary>
    private static bool AreValid(string description, string? transcript) =>
        description.Length <= MaxDescription
        && (transcript is null || transcript.Length <= MaxDescription)
        && !(string.IsNullOrWhiteSpace(description) && string.IsNullOrWhiteSpace(transcript));

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static string Cut(string text, int max) => text.Length <= max ? text : text[..max];

    private static Reading<T> Refused<T>(IResult refusal) where T : class => new(null, refusal);

    /// <summary>What reading a part of the request gave: its value, or the answer that refuses it.</summary>
    private readonly record struct Reading<T>(T? Value, IResult? Refusal) where T : class
    {
        [MemberNotNullWhen(true, nameof(Refusal))]
        [MemberNotNullWhen(false, nameof(Value))]
        public bool IsRefused => Refusal is not null;
    }

    private sealed record Content(Draft Draft, byte[]? Screenshot);

    /// <summary>The browser's part of a report.</summary>
    internal sealed record Draft(Guid ReportId, string Description, string? VoiceTranscript, string Url, string Title, JsonObject JsState);
}
