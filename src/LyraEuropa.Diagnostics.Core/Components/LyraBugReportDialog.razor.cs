// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Localization;
using Microsoft.JSInterop;
using LyraEuropa.Diagnostics.BugReports;

namespace LyraEuropa.Diagnostics.Components;

/// <summary>
/// The bug report dialog. Place it once in the application's layout (an interactive render mode: Server, WebAssembly
/// or Auto); open it with <see cref="BugReportLauncher.OpenAsync"/> or <see cref="LyraBugReportMenuItem"/>. On opening
/// it captures the current page (before the dialog shows, so the dialog is not on it), then lets the user describe the
/// bug in writing or, where the browser has speech recognition, by voice, preview and remove the screenshot, and send
/// it to the application's server (<c>MapLyraBugReports</c>), which adds its own state and stores the report.
/// Where the browser has no speech recognition, no dictation button is shown and a sentence says so.
/// </summary>
public partial class LyraBugReportDialog
{
    /// <summary>The script module's path, a static web asset of this package.</summary>
    internal const string ModulePath = "./_content/LyraEuropa.Diagnostics.Core/lyra-bug-report.js";

    /// <summary>The longest description accepted.</summary>
    internal const int MaxDescription = 10_000;

    private ElementReference _dialog;
    private BugReportScript? _script;
    private DotNetObjectReference<LyraBugReportDialog>? _self;
    private IDisposable? _registration;
    private Phase _phase = Phase.Closed;
    private string _draftId = "";
    private Guid _reportId;
    private CaptureResult? _shot;
    private bool _includeScreenshot;
    private string _description = "";
    private string _transcript = "";
    private string _interim = "";
    private bool _speechSupported;
    private bool _dictating;
    private string? _dictationError;
    private string? _message;
    private bool _messageIsError;

    [Inject] private IJSRuntime JS { get; set; } = default!;

    [Inject] private BugReportLauncher Launcher { get; set; } = default!;

    [Inject] private IStringLocalizer<BugReportStrings> L { get; set; } = default!;

    /// <summary>The address the report is posted to, relative to the document's base or absolute:
    /// <c>bugs/reports</c> by default, the submit endpoint of <c>MapLyraBugReports()</c> on its default pattern.</summary>
    [Parameter] public string Endpoint { get; set; } = "bugs/reports";

    /// <summary>Extra classes on the <c>&lt;dialog&gt;</c> element.</summary>
    [Parameter] public string? Class { get; set; }

    private bool IsBusy => _phase is Phase.Capturing or Phase.Sending;

    /// <inheritdoc />
    protected override void OnInitialized() => _registration = Launcher.Register(OpenAsync);

    /// <inheritdoc />
    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!firstRender)
            return;
        var script = new BugReportScript(JS);
        if (!await script.LoadAsync(ModulePath) || !await script.RunAsync("install"))
            return;
        _speechSupported = await script.CallAsync("isSpeechSupported", false);
        _self = DotNetObjectReference.Create(this);
        _script = script;
    }

    /// <summary>Captures the page, then shows the dialog with a new draft.</summary>
    internal async Task OpenAsync()
    {
        if (_script is null || _self is null || _phase != Phase.Closed)
            return;
        _reportId = Guid.NewGuid();
        _draftId = _reportId.ToString("N");
        _description = _transcript = _interim = "";
        _dictationError = _message = null;
        _phase = Phase.Capturing;
        _shot = await _script.CallAsync("capture", new CaptureResult(false, null, 0, 0, 0, null), _draftId, ".lyra-bug-report");
        if (!_shot.Ok && _shot.Error is null)
            _shot = _shot with { Error = _script.Failure };
        _includeScreenshot = _shot.Ok;
        _phase = Phase.Editing;
        StateHasChanged();
        await _script.RunAsync("showDialog", _dialog, _self);
    }

    private async Task RemoveScreenshot()
    {
        _includeScreenshot = false;
        if (_script is not null)
            await _script.RunAsync("discardScreenshot", _draftId);
    }

    private async Task ToggleDictationAsync()
    {
        if (_script is null)
            return;
        if (_dictating)
        {
            await _script.RunAsync("stopDictation");
            _dictating = false;
            return;
        }
        _dictationError = null;
        _dictating = await _script.CallAsync("startDictation", false, _self, CultureInfo.CurrentUICulture.Name);
        _dictationError = _dictating ? null : _script.Failure;
    }

    /// <summary>Called by the speech recognition with the newly final text and the text still being heard.</summary>
    [JSInvokable]
    public Task OnDictation(string final, string interim)
    {
        if (!string.IsNullOrWhiteSpace(final))
        {
            _transcript = Join(_transcript, final.Trim());
            _description = Join(_description, final.Trim());
        }
        _interim = interim ?? "";
        return InvokeAsync(StateHasChanged);
    }

    /// <summary>Called when the speech recognition fails (no microphone, permission refused, no network...).</summary>
    [JSInvokable]
    public Task OnDictationError(string error)
    {
        _dictationError = error;
        _dictating = false;
        return InvokeAsync(StateHasChanged);
    }

    /// <summary>Called when the speech recognition stops.</summary>
    [JSInvokable]
    public Task OnDictationEnded()
    {
        _dictating = false;
        _interim = "";
        return InvokeAsync(StateHasChanged);
    }

    /// <summary>Called when the native dialog closes (Escape, Cancel, Close).</summary>
    [JSInvokable]
    public async Task OnDialogClosed()
    {
        if (_script is not null)
        {
            await _script.RunAsync("stopDictation");
            await _script.RunAsync("discardScreenshot", _draftId);
        }
        _dictating = false;
        _phase = Phase.Closed;
        await InvokeAsync(StateHasChanged);
    }

    private async Task SendAsync()
    {
        if (_script is null)
            return;
        if (string.IsNullOrWhiteSpace(_description) && string.IsNullOrWhiteSpace(_transcript))
        {
            Say(L["DescriptionRequired"], error: true);
            return;
        }
        if (_dictating)
        {
            await _script.RunAsync("stopDictation");
            _dictating = false;
        }
        _phase = Phase.Sending;
        Say(L["Sending"], error: false);
        var draft = new Draft(_reportId, _description.Trim(), string.IsNullOrWhiteSpace(_transcript) ? null : _transcript.Trim(), _includeScreenshot);
        var result = await _script.CallAsync("submit", new SubmitResult(0, null, null), Endpoint, _draftId, draft);
        if (result.Status == 0 && result.Error is null)
            result = result with { Error = _script.Failure };
        // Only an answer carrying the report's id says it is stored: a 200 page without one (a sign-in page reached
        // through a redirect) is a failure, never "Sent".
        if (result.Status is 200 or 201 && !string.IsNullOrEmpty(result.Id))
        {
            _phase = Phase.Sent;
            Say(result.ScreenshotDropped ? L["SentWithoutScreenshot"] : L["Sent"], error: false);
        }
        else if (result.Status == 401)
        {
            _phase = Phase.Editing;
            Say(L["SignInRequired"], error: true);
        }
        else
        {
            _phase = Phase.Editing;
            Say(L["SendFailed", result.Error ?? result.Status.ToString(CultureInfo.InvariantCulture)], error: true);
        }
    }

    private async Task CloseAsync()
    {
        if (_script is not null)
            await _script.RunAsync("closeDialog", _dialog);
    }

    private void Say(string text, bool error)
    {
        _message = text;
        _messageIsError = error;
    }

    private static string Join(string text, string addition) => string.IsNullOrWhiteSpace(text) ? addition : text.TrimEnd() + " " + addition;

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        _registration?.Dispose();
        _self?.Dispose();
        if (_script is not null)
            await _script.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    private enum Phase
    {
        Closed,
        Capturing,
        Editing,
        Sending,
        Sent,
    }

    /// <summary>What the script's capture returns.</summary>
    internal sealed record CaptureResult(bool Ok, string? Url, int Width, int Height, long Bytes, string? Error);

    /// <summary>What the script's submit returns: <paramref name="Id"/> only when the server stored the report (a
    /// redirect reads as <paramref name="Status"/> 401); <paramref name="ScreenshotDropped"/> when the server refused the
    /// screenshot as too large and the report went without it.</summary>
    internal sealed record SubmitResult(int Status, string? Id, string? Error, bool ScreenshotDropped = false);

    /// <summary>What the script's submit sends.</summary>
    internal sealed record Draft(Guid ReportId, string Description, string? VoiceTranscript, bool IncludeScreenshot);
}
