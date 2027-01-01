// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using LyraEuropa.Diagnostics.BugReports;

namespace LyraEuropa.Diagnostics.Components;

/// <summary>
/// The bug report dialog. Place it once in the application's layout (an interactive render mode: Server, WebAssembly
/// or Auto); open it with <see cref="BugReportLauncher.OpenAsync"/> or <see cref="LyraBugReportMenuItem"/>. On opening
/// it captures the current page (before the dialog shows, so the dialog is not on it), then lets the user describe the
/// bug in writing or, where the browser has speech recognition, by voice (the transcript can be edited or cleared, and
/// a dictated sentence removed from the description leaves it, unless the user edited it), preview and remove the
/// screenshot, and send it to the application's server (<c>MapLyraBugReports</c>), which adds its own state and stores
/// the report.
/// Where the browser has no speech recognition, no dictation button is shown and a sentence says so.
/// When the script does not load, a warning is logged (for a call that was cancelled, only once the user asked for the
/// dialog: they may simply have left the page), and opening the dialog tries again, then shows a plain dialog that
/// says the bug cannot be reported.
/// </summary>
public partial class LyraBugReportDialog
{
    /// <summary>The script module's path, a static web asset of this package.</summary>
    internal const string ModulePath = "./_content/LyraEuropa.Diagnostics.Core/lyra-bug-report.js";

    /// <summary>The longest description, and the longest transcript, accepted.</summary>
    internal const int MaxDescription = 10_000;

    private ElementReference _dialog;
    private ElementReference _closeUnavailable;
    private bool _focusClose;
    private BugReportScript? _script;
    private Task? _loading;
    private bool _asked;
    private DotNetObjectReference<LyraBugReportDialog>? _self;
    private IDisposable? _registration;
    private Phase _phase = Phase.Closed;
    private string _draftId = "";
    private Guid _reportId;
    private CaptureResult? _shot;
    private bool _includeScreenshot;
    private string _description = "";
    private string _editedTranscript = "";
    private readonly List<string> _phrases = [];
    private readonly List<Draft> _unanswered = [];
    private bool _dictated;
    private string _interim = "";
    private bool _speechSupported;
    private bool _dictating;
    private string? _dictationError;
    private string? _message;
    private bool _messageIsError;

    [Inject] private IJSRuntime JS { get; set; } = default!;

    [Inject] private BugReportLauncher Launcher { get; set; } = default!;

    [Inject] private IStringLocalizer<BugReportStrings> L { get; set; } = default!;

    [Inject] private ILogger<LyraBugReportDialog> Logger { get; set; } = default!;

    /// <summary>The address the report is posted to, relative to the document's base or absolute:
    /// <c>bugs/reports</c> by default, the submit endpoint of <c>MapLyraBugReports()</c> on its default pattern.</summary>
    [Parameter] public string Endpoint { get; set; } = "bugs/reports";

    /// <summary>Extra classes on the <c>&lt;dialog&gt;</c> element.</summary>
    [Parameter] public string? Class { get; set; }

    private bool IsBusy => _phase is Phase.Capturing or Phase.Sending;

    // The transcript is its dictated phrases; once the user edits it, what it holds is their text, and only the phrases
    // dictated after that follow it.
    private string Transcript
    {
        get => _phrases.Aggregate(_editedTranscript, Join);
        set
        {
            _editedTranscript = value;
            _phrases.Clear();
        }
    }

    /// <inheritdoc />
    protected override void OnInitialized() => _registration = Launcher.Register(OpenAsync);

    /// <inheritdoc />
    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (firstRender)
            await LoadScriptAsync();
        if (_focusClose)
        {
            // Not a modal dialog, which needs the script: the focus brings it into view and tells it to a screen reader.
            _focusClose = false;
            await BugReportScript.FocusAsync(_closeUnavailable);
        }
    }

    // One load at a time: a click while the script is loading waits for it.
    private async Task LoadScriptAsync()
    {
        _loading ??= LoadAsync();
        try
        {
            await _loading;
        }
        finally
        {
            _loading = null;
        }
    }

    private async Task LoadAsync()
    {
        var script = new BugReportScript(JS);
        if (!await script.LoadAsync(ModulePath) || !await script.RunAsync("install"))
        {
            // No reason: the circuit is gone, and nobody is left to report anything. A cancelled call is most often a user who
            // left the page while the script was loading: it only matters to one who asked for the dialog, and is tried again then.
            if (script.Failure is { } reason && (_asked || !script.IsCancelled))
                ScriptUnavailable(Logger, ModulePath, reason, null);
            await script.DisposeAsync();
            return;
        }
        _speechSupported = await script.CallAsync("isSpeechSupported", false);
        _self = DotNetObjectReference.Create(this);
        _script = script;
    }

    /// <summary>Captures the page, then shows the dialog with a new draft.</summary>
    internal async Task OpenAsync()
    {
        _asked = true;
        if (_script is null)
            await LoadScriptAsync();
        if (_script is null || _self is null)
        {
            _phase = Phase.Unavailable;
            _focusClose = true;
            StateHasChanged();
            return;
        }
        if (_phase == Phase.Unavailable)
        {
            // Rendered at once: the script shows a modal dialog only when it is not open already.
            CloseUnavailable();
            StateHasChanged();
        }
        if (_phase != Phase.Closed)
            return;
        _reportId = Guid.NewGuid();
        _draftId = _reportId.ToString("N");
        _description = _interim = _editedTranscript = "";
        _phrases.Clear();
        _unanswered.Clear();
        _dictated = false;
        _dictationError = _message = null;
        _phase = Phase.Capturing;
        var shown = false;
        try
        {
            _shot = await _script.CallAsync("capture", new CaptureResult(false, null, 0, 0, 0, null), _draftId, ".lyra-bug-report");
            if (!_shot.Ok && _shot.Error is null)
                _shot = _shot with { Error = _script.Failure };
            _includeScreenshot = _shot.Ok;
            _phase = Phase.Editing;
            StateHasChanged();
            shown = await _script.RunAsync("showDialog", _dialog, _self, _draftId);
        }
        finally
        {
            // A dialog that is not on screen cannot be closed by the user: it must be openable again.
            if (!shown)
                await AbandonAsync();
        }
    }

    private void CloseUnavailable() => _phase = Phase.Closed;

    private async Task AbandonAsync()
    {
        _phase = Phase.Closed;
        // A browser that answers late may still show it: close it behind the failed call.
        await _script!.RunAsync("closeDialog", _dialog);
        await _script.RunAsync("discardScreenshot", _draftId);
        StateHasChanged();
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
            _dictating = false;
            await _script.RunAsync("stopDictation");
            return;
        }
        var draftId = _draftId;
        _dictationError = null;
        var started = await _script.CallAsync("startDictation", false, _self, CultureInfo.CurrentUICulture.Name, draftId);
        if (_draftId != draftId || _phase != Phase.Editing)
        {
            // Sent or closed while the microphone was starting: nobody is dictating any more.
            await _script.RunAsync("stopDictation");
            return;
        }
        _dictating = started;
        _dictationError = started ? null : _script.Failure;
    }

    /// <summary>Called by the speech recognition with the draft it was started for, the newly final text and the text
    /// still being heard. Words of another draft (cancelled since), or of one already sent, are dropped.</summary>
    [JSInvokable]
    public async Task OnDictation(string draftId, string final, string interim)
    {
        if (!IsDictated(draftId))
            return;
        _interim = interim ?? "";
        var full = !string.IsNullOrWhiteSpace(final) && !TryAddPhrase(final.Trim());
        var stop = full && _dictating;
        if (full)
        {
            _interim = "";
            _dictationError = L["DictationFull", MaxDescription];
            _dictating = false;
        }
        await InvokeAsync(StateHasChanged);
        if (stop && _script is not null)
            await _script.RunAsync("stopDictation");
    }

    // The last words come while the report waits for them, in Sending.
    private bool IsDictated(string draftId) => draftId == _draftId && _phase is Phase.Editing or Phase.Sending;

    // Dictation is bounded as typing is: a sentence that does not fit is not added, and the dictation stops and says so.
    private bool TryAddPhrase(string phrase)
    {
        var description = Join(_description, phrase);
        if (description.Length > MaxDescription || Join(Transcript, phrase).Length > MaxDescription)
            return false;
        _description = description;
        _phrases.Add(phrase);
        _dictated = true;
        return true;
    }

    // What the user takes out of the description is not sent behind their back: a dictated phrase that is no longer in
    // it leaves the transcript. What the user wrote in the transcript is theirs, and stays.
    private void PruneTranscript() =>
        _phrases.RemoveAll(phrase => !_description.Contains(phrase, StringComparison.Ordinal));

    /// <summary>Called when the speech recognition fails (no microphone, permission refused, no network...).</summary>
    [JSInvokable]
    public Task OnDictationError(string draftId, string error)
    {
        if (!IsDictated(draftId))
            return Task.CompletedTask;
        _dictationError = error;
        _dictating = false;
        return InvokeAsync(StateHasChanged);
    }

    /// <summary>Called when the speech recognition stops.</summary>
    [JSInvokable]
    public Task OnDictationEnded(string draftId)
    {
        if (!IsDictated(draftId))
            return Task.CompletedTask;
        _dictating = false;
        _interim = "";
        return InvokeAsync(StateHasChanged);
    }

    /// <summary>Called when the native dialog closes (Escape, Cancel, Close). The script has already cancelled the send
    /// on its side; it is asked again here for a send that was on its way to the browser at that moment.</summary>
    [JSInvokable]
    public async Task OnDialogClosed()
    {
        // Closed first: a send still running reads it and leaves the dialog alone.
        var draftId = _draftId;
        _phase = Phase.Closed;
        _dictating = false;
        if (_script is not null)
        {
            await _script.RunAsync("cancelSubmit", draftId);
            await _script.RunAsync("discardScreenshot", draftId);
            await _script.RunAsync("stopDictation");
        }
        await InvokeAsync(StateHasChanged);
    }

    private async Task SendAsync()
    {
        if (_script is null || _phase != Phase.Editing)
            return;
        var reportId = _reportId;
        _phase = Phase.Sending;
        Say(L["Sending"], error: false);
        // Even when it is no longer shown as running, the recognition may still owe its last words: the call returns once
        // they are here, or after two seconds.
        _dictating = false;
        await _script.RunAsync("stopDictation");
        if (!IsSending(reportId))
            return;
        var transcript = Transcript.Trim();
        if (string.IsNullOrWhiteSpace(_description) && transcript.Length == 0)
        {
            _phase = Phase.Editing;
            Say(L["DescriptionRequired"], error: true);
            return;
        }
        var draft = new Draft(reportId, _description.Trim(), transcript.Length == 0 ? null : transcript, _includeScreenshot);
        var result = await _script.CallAsync("submit", new SubmitResult(0, null, null), Endpoint, _draftId, draft);
        // The user closed the dialog meanwhile (and may have opened it again): this answer is about nothing on screen.
        if (!IsSending(reportId))
            return;
        Show(result, isCorrection: _unanswered.Exists(earlier => earlier != draft));
        // The server may have stored it all the same: it keeps the first version it receives.
        if (result.Status is 0 or >= 500)
            _unanswered.Add(draft);
    }

    private bool IsSending(Guid reportId) => _phase == Phase.Sending && _reportId == reportId;

    private void Show(SubmitResult result, bool isCorrection)
    {
        if (result.Status == 0 && result.Error is null)
            result = result with { Error = _script!.Failure };
        // Only an answer carrying the report's id says it is stored: a 200 page without one (a sign-in page reached
        // through a redirect) is a failure, never "Sent".
        if (result.Status is 200 or 201 && !string.IsNullOrEmpty(result.Id))
        {
            _phase = Phase.Sent;
            // 200: an earlier attempt, whose answer was lost, had stored the report.
            if (result.Status == 200 && isCorrection)
                Say(L["AlreadySaved"], error: true);
            else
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

    private static readonly Action<ILogger, string, string, Exception?> ScriptUnavailable = LoggerMessage.Define<string, string>(
        LogLevel.Warning, new EventId(1, nameof(ScriptUnavailable)),
        "The bug report script {Path} did not load or start, bugs cannot be reported from this page: {Reason}");

    private enum Phase
    {
        Closed,
        Unavailable,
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
