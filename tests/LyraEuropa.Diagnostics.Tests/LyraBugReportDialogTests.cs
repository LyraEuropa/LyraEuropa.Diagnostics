// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using LyraEuropa.Diagnostics.BugReports;
using LyraEuropa.Diagnostics.Components;

namespace LyraEuropa.Diagnostics.Tests;

/// <summary>
/// The dialog and the menu item, rendered by bUnit with the script module's calls answered by the test: these prove the
/// component's flow (capture before showing, preview, removal, dictation only where the browser has it, the draft
/// sent). The script itself (capture, speech, posting) is proved by the browser run of the sample, not here.
/// </summary>
public sealed class LyraBugReportDialogTests : IDisposable
{
    private readonly BunitContext _context = new();
    private readonly CultureInfo _culture = CultureInfo.CurrentUICulture;
    private readonly BunitJSModuleInterop _module;

    public LyraBugReportDialogTests()
    {
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
        _context.Services.AddLyraBugReportDialog();
        _module = _context.JSInterop.SetupModule(LyraBugReportDialog.ModulePath);
        _module.SetupVoid("install").SetVoidResult();
        _module.SetupVoid("showDialog", _ => true).SetVoidResult();
        _module.SetupVoid("closeDialog", _ => true).SetVoidResult();
        _module.SetupVoid("discardScreenshot", _ => true).SetVoidResult();
        _module.SetupVoid("stopDictation").SetVoidResult();
        _module.SetupVoid("cancelSubmit", _ => true).SetVoidResult();
    }

    private BugReportLauncher Launcher => _context.Services.GetRequiredService<BugReportLauncher>();

    /// <summary>The draft on screen, as the dialog named it to the script.</summary>
    private string DraftId => (string)_module.Invocations["capture"].Last().Arguments[0]!;

    private IRenderedComponent<LyraBugReportDialog> Render(bool speech, bool captureOk = true)
    {
        _module.Setup<bool>("isSpeechSupported").SetResult(speech);
        _module.Setup<LyraBugReportDialog.CaptureResult>("capture", _ => true).SetResult(captureOk
            ? new LyraBugReportDialog.CaptureResult(true, "blob:shot", 800, 600, 40_960, null)
            : new LyraBugReportDialog.CaptureResult(false, null, 0, 0, 0, "SecurityError: tainted canvas"));
        return _context.Render<LyraBugReportDialog>(parameters => parameters.Add(dialog => dialog.Endpoint, "api/bugs"));
    }

    [Fact]
    public async Task Opening_CapturesThePageFirst_ThenShowsTheDialogWithThePreview()
    {
        var cut = Render(speech: true);
        Assert.Empty(cut.FindAll("textarea"));

        await cut.InvokeAsync(Launcher.OpenAsync);

        var calls = _module.Invocations.Select(invocation => invocation.Identifier).ToList();
        Assert.True(calls.IndexOf("capture") < calls.IndexOf("showDialog"));
        Assert.Equal(".lyra-bug-report", _module.Invocations["capture"].Single().Arguments[1]);
        Assert.Equal("blob:shot", cut.Find("img").GetAttribute("src"));
        Assert.Contains("800 × 600 px, 40 KB", cut.Markup);
        Assert.NotNull(cut.Find("textarea"));
    }

    [Fact]
    public async Task WithoutSpeechRecognition_NoDictationButton_AndASentenceSaysSo()
    {
        var cut = Render(speech: false);
        await cut.InvokeAsync(Launcher.OpenAsync);

        Assert.Empty(cut.FindAll(".lyra-bug-report__dictate"));
        Assert.Contains("Voice dictation is not available in this browser", cut.Find(".lyra-bug-report__no-voice").TextContent);
    }

    [Fact]
    public async Task WithSpeechRecognition_DictationFillsTheDescriptionAndTheTranscript()
    {
        var cut = Render(speech: true);
        _module.Setup<bool>("startDictation", _ => true).SetResult(true);
        await cut.InvokeAsync(Launcher.OpenAsync);

        await cut.Find(".lyra-bug-report__dictate").ClickAsync(new());
        Assert.Equal("true", cut.Find(".lyra-bug-report__dictate").GetAttribute("aria-pressed"));
        await cut.InvokeAsync(() => cut.Instance.OnDictation(DraftId, "the grid is empty", "and"));
        await cut.InvokeAsync(() => cut.Instance.OnDictationEnded(DraftId));

        Assert.Equal("the grid is empty", cut.Find("textarea").GetAttribute("value"));
        Assert.Equal("the grid is empty", cut.Find("#lyra-bug-report-transcript").GetAttribute("value"));
        await cut.InvokeAsync(() => cut.Instance.OnDictationError(DraftId, "not-allowed"));
        Assert.Contains("Dictation stopped: not-allowed", cut.Markup);
    }

    [Fact]
    public async Task Sending_PostsTheDraft_WithoutTheScreenshotOnceRemoved()
    {
        var cut = Render(speech: false);
        _module.Setup<LyraBugReportDialog.SubmitResult>("submit", _ => true).SetResult(new LyraBugReportDialog.SubmitResult(201, "x", null));
        await cut.InvokeAsync(Launcher.OpenAsync);

        await cut.Find(".lyra-bug-report__send").ClickAsync(new());
        Assert.Contains("Describe the bug in writing or by voice.", cut.Find("[role=alert]").TextContent);
        Assert.Empty(_module.Invocations["submit"]);

        await cut.Find(".lyra-bug-report__remove").ClickAsync(new());
        Assert.Contains("The screenshot will not be sent.", cut.Markup);
        await cut.Find("textarea").InputAsync(new() { Value = "  The export is empty  " });
        await cut.Find(".lyra-bug-report__send").ClickAsync(new());

        var submit = _module.Invocations["submit"].Single();
        Assert.Equal("api/bugs", submit.Arguments[0]);
        var draft = Assert.IsType<LyraBugReportDialog.Draft>(submit.Arguments[2]);
        Assert.Equal("The export is empty", draft.Description);
        Assert.False(draft.IncludeScreenshot);
        Assert.Null(draft.VoiceTranscript);
        Assert.Contains("Thank you, the report is saved.", cut.Find("[role=status]").TextContent);
    }

    [Fact]
    public async Task AFailedSend_SaysSo_AndKeepsTheDraft()
    {
        var cut = Render(speech: false, captureOk: false);
        _module.Setup<LyraBugReportDialog.SubmitResult>("submit", _ => true).SetResult(new LyraBugReportDialog.SubmitResult(500, null, "HTTP 500"));
        await cut.InvokeAsync(Launcher.OpenAsync);
        Assert.Contains("Screenshot unavailable: SecurityError: tainted canvas", cut.Markup);

        await cut.Find("textarea").InputAsync(new() { Value = "Broken" });
        await cut.Find(".lyra-bug-report__send").ClickAsync(new());

        Assert.Contains("Sending failed (HTTP 500). Try again.", cut.Find(".lyra-bug-report__message").TextContent);
        Assert.Equal("Broken", cut.Find("textarea").GetAttribute("value"));
        Assert.True(_module.Invocations["submit"].Single().Arguments[2] is LyraBugReportDialog.Draft { IncludeScreenshot: false });
    }

    [Fact]
    public async Task AScreenshotTooLargeForTheServer_IsDropped_AndTheReportStillGoes()
    {
        var cut = Render(speech: false);
        _module.Setup<LyraBugReportDialog.SubmitResult>("submit", _ => true).SetResult(new LyraBugReportDialog.SubmitResult(201, "x", null, ScreenshotDropped: true));
        await cut.InvokeAsync(Launcher.OpenAsync);

        await cut.Find("textarea").InputAsync(new() { Value = "Broken" });
        await cut.Find(".lyra-bug-report__send").ClickAsync(new());

        Assert.Contains("Thank you, the report is saved, without the screenshot", cut.Find("[role=status]").TextContent);
        Assert.Empty(cut.FindAll(".lyra-bug-report__send"));
    }

    [Fact]
    public async Task ASignedOutUser_IsToldToSignIn()
    {
        var cut = Render(speech: false);
        _module.Setup<LyraBugReportDialog.SubmitResult>("submit", _ => true).SetResult(new LyraBugReportDialog.SubmitResult(401, null, "HTTP 401"));
        await cut.InvokeAsync(Launcher.OpenAsync);

        await cut.Find("textarea").InputAsync(new() { Value = "Broken" });
        await cut.Find(".lyra-bug-report__send").ClickAsync(new());

        Assert.Contains("Sign in to report a bug", cut.Find(".lyra-bug-report__message").TextContent);
        Assert.Equal("Broken", cut.Find("textarea").GetAttribute("value"));
    }

    /// <summary>A 200 without the report's id (an HTML page reached through a redirect) is not a success.</summary>
    [Fact]
    public async Task AnAnswerWithoutTheReportsId_IsAFailure_NotSent()
    {
        var cut = Render(speech: false);
        _module.Setup<LyraBugReportDialog.SubmitResult>("submit", _ => true).SetResult(new LyraBugReportDialog.SubmitResult(200, null, "no report id in the answer, HTTP 200"));
        await cut.InvokeAsync(Launcher.OpenAsync);

        await cut.Find("textarea").InputAsync(new() { Value = "Broken" });
        await cut.Find(".lyra-bug-report__send").ClickAsync(new());

        Assert.Contains("Sending failed (no report id in the answer, HTTP 200). Try again.", cut.Find(".lyra-bug-report__message").TextContent);
        Assert.DoesNotContain("Thank you", cut.Markup);
        Assert.Single(cut.FindAll(".lyra-bug-report__send"));
        Assert.Equal("Broken", cut.Find("textarea").GetAttribute("value"));
    }

    [Fact]
    public async Task ClosingTheNativeDialog_ResetsTheComponent()
    {
        var cut = Render(speech: false);
        await cut.InvokeAsync(Launcher.OpenAsync);

        await cut.InvokeAsync(cut.Instance.OnDialogClosed);

        Assert.Empty(cut.FindAll("textarea"));
        Assert.NotEmpty(_module.Invocations["discardScreenshot"]);
    }

    [Fact]
    public async Task TheMenuItem_RaisesOnOpening_ThenOpensTheDialog()
    {
        var dialog = Render(speech: false);
        var order = new List<string>();
        var item = _context.Render<LyraBugReportMenuItem>(parameters => parameters.Add(menu => menu.OnOpening, () => order.Add("opening")));

        Assert.Equal("Report a bug", item.Find("button").TextContent.Trim());
        await item.Find("button").ClickAsync(new());

        Assert.Equal(["opening"], order);
        Assert.NotEmpty(_module.Invocations["capture"]);
        Assert.NotNull(dialog.Find("textarea"));
    }

    [Fact]
    public async Task ScriptFailures_AreShown_NeverHidden()
    {
        _module.Setup<bool>("isSpeechSupported").SetResult(true);
        _module.Setup<LyraBugReportDialog.CaptureResult>("capture", _ => true).SetException(new Microsoft.JSInterop.JSException("capture blew up"));
        _module.Setup<bool>("startDictation", _ => true).SetException(new Microsoft.JSInterop.JSException("no microphone"));
        _module.Setup<LyraBugReportDialog.SubmitResult>("submit", _ => true).SetException(new Microsoft.JSInterop.JSException("network down"));
        var cut = _context.Render<LyraBugReportDialog>();
        await cut.InvokeAsync(Launcher.OpenAsync);

        Assert.Contains("Screenshot unavailable: capture blew up", cut.Markup);
        await cut.Find(".lyra-bug-report__dictate").ClickAsync(new());
        Assert.Contains("Dictation stopped: no microphone", cut.Markup);
        await cut.Find("textarea").InputAsync(new() { Value = "x" });
        await cut.Find(".lyra-bug-report__send").ClickAsync(new());
        Assert.Contains("Sending failed (network down). Try again.", cut.Find(".lyra-bug-report__message").TextContent);
    }

    [Fact]
    public async Task DictationStops_AndTheCloseButtonClosesTheNativeDialog()
    {
        var cut = Render(speech: true);
        _module.Setup<bool>("startDictation", _ => true).SetResult(true);
        _module.Setup<LyraBugReportDialog.SubmitResult>("submit", _ => true).SetResult(new LyraBugReportDialog.SubmitResult(200, "x", null));
        await cut.InvokeAsync(Launcher.OpenAsync);

        await cut.Find(".lyra-bug-report__dictate").ClickAsync(new());
        await cut.Find(".lyra-bug-report__dictate").ClickAsync(new());
        Assert.Equal("false", cut.Find(".lyra-bug-report__dictate").GetAttribute("aria-pressed"));
        await cut.Find(".lyra-bug-report__dictate").ClickAsync(new());
        await cut.InvokeAsync(() => cut.Instance.OnDictation(DraftId, "spoken", ""));
        await cut.Find(".lyra-bug-report__send").ClickAsync(new());
        var draft = Assert.IsType<LyraBugReportDialog.Draft>(_module.Invocations["submit"].Single().Arguments[2]);
        Assert.Equal("spoken", draft.VoiceTranscript);
        Assert.True(draft.IncludeScreenshot);
        Assert.True(_module.Invocations["stopDictation"].Count >= 2);

        await cut.FindAll("button").Single(button => button.TextContent == "Close").ClickAsync(new());

        Assert.Single(_module.Invocations["closeDialog"]);
    }

    [Fact]
    public void TheMenuItem_TakesTheHostsContentAndAttributes()
    {
        Render(speech: false);
        var item = _context.Render<LyraBugReportMenuItem>(parameters => parameters
            .Add(menu => menu.Class, "menu-row")
            .AddUnmatched("data-test", "bug")
            .AddChildContent("<span>Bug!</span>"));

        var button = item.Find("button");
        Assert.Equal("Bug!", button.TextContent.Trim());
        Assert.Contains("menu-row", button.GetAttribute("class"));
        Assert.Equal("bug", button.GetAttribute("data-test"));
    }

    /// <summary>Cancel and Escape stay active while the report is sent: the send is cancelled, its late answer is
    /// ignored and the dialog opens again.</summary>
    [Theory]
    [InlineData(201, "x")]
    [InlineData(500, null)]
    public async Task ClosingWhileSending_CancelsTheSend_AndTheDialogOpensAgain(int status, string? id)
    {
        var cut = Render(speech: false);
        var submit = _module.Setup<LyraBugReportDialog.SubmitResult>("submit", _ => true);
        await cut.InvokeAsync(Launcher.OpenAsync);
        await cut.Find("textarea").InputAsync(new() { Value = "Broken" });
        var sending = cut.Find(".lyra-bug-report__send").ClickAsync(new());

        await cut.InvokeAsync(cut.Instance.OnDialogClosed);
        submit.SetResult(new LyraBugReportDialog.SubmitResult(status, id, null));
        await sending;
        Assert.Empty(cut.FindAll("textarea"));
        await cut.InvokeAsync(Launcher.OpenAsync);

        Assert.Equal(2, _module.Invocations["capture"].Count);
        Assert.Equal("", cut.Find("textarea").GetAttribute("value"));
        Assert.Empty(cut.FindAll(".lyra-bug-report__message"));
        Assert.Equal(_module.Invocations["submit"].Single().Arguments[1], _module.Invocations["cancelSubmit"].Single().Arguments[0]);
    }

    [Fact]
    public async Task TheAnswerOfACancelledSend_DoesNotTouchTheNextDraft()
    {
        var cut = Render(speech: false);
        var submit = _module.Setup<LyraBugReportDialog.SubmitResult>("submit", _ => true);
        await cut.InvokeAsync(Launcher.OpenAsync);
        await cut.Find("textarea").InputAsync(new() { Value = "Broken" });
        var sending = cut.Find(".lyra-bug-report__send").ClickAsync(new());
        await cut.InvokeAsync(cut.Instance.OnDialogClosed);
        await cut.InvokeAsync(Launcher.OpenAsync);

        submit.SetResult(new LyraBugReportDialog.SubmitResult(201, "x", null));
        await sending;

        Assert.Single(cut.FindAll(".lyra-bug-report__send"));
        Assert.Empty(cut.FindAll(".lyra-bug-report__message"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADialogTheBrowserDidNotShow_CanBeOpenedAgain(bool timeout)
    {
        var cut = Render(speech: false);
        _module.SetupVoid("showDialog", _ => true).SetException(timeout
            ? new TaskCanceledException()
            : (Exception)new JSException("not connected"));

        await cut.InvokeAsync(Launcher.OpenAsync);
        await cut.InvokeAsync(Launcher.OpenAsync);

        Assert.Equal(2, _module.Invocations["capture"].Count);
        Assert.Empty(cut.FindAll("textarea"));
    }

    [Fact]
    public async Task ASendThatTimesOut_IsAFailure_AndKeepsTheText()
    {
        var cut = Render(speech: false);
        _module.Setup<LyraBugReportDialog.SubmitResult>("submit", _ => true).SetException(new TaskCanceledException("the browser did not answer"));
        await cut.InvokeAsync(Launcher.OpenAsync);

        await cut.Find("textarea").InputAsync(new() { Value = "Broken" });
        await cut.Find(".lyra-bug-report__send").ClickAsync(new());

        Assert.Contains("Sending failed (the browser did not answer). Try again.", cut.Find(".lyra-bug-report__message").TextContent);
        Assert.Equal("Broken", cut.Find("textarea").GetAttribute("value"));
    }

    [Fact]
    public async Task ACaptureThatTimesOut_StillOpensTheDialog()
    {
        var cut = Render(speech: false);
        _module.Setup<LyraBugReportDialog.CaptureResult>("capture", _ => true).SetException(new TaskCanceledException("too slow"));

        await cut.InvokeAsync(Launcher.OpenAsync);

        Assert.Contains("Screenshot unavailable: too slow", cut.Markup);
        Assert.Single(cut.FindAll("textarea"));
    }

    [Fact]
    public async Task AScriptCallThatTimesOut_IsAFailure_NotAnException()
    {
        var script = new BugReportScript(new TimingOutScript());
        Assert.False(await script.LoadAsync("module.js"));
        Assert.Equal("too slow", script.Failure);

        var loaded = new BugReportScript(new TimingOutScript(loads: true));
        Assert.True(await loaded.LoadAsync("module.js"));
        Assert.False(await loaded.RunAsync("install"));
        Assert.Equal("fallback", await loaded.CallAsync("isSpeechSupported", "fallback"));
        Assert.Equal("too slow", loaded.Failure);
        await loaded.DisposeAsync();
    }

    /// <summary>A script that does not load (a proxy, a lost network, an old page after a deployment) used to leave a menu
    /// entry that did nothing and said nothing.</summary>
    [Fact]
    public async Task AScriptThatDoesNotLoad_IsLogged_AndToldToTheUser_WhoCanTryAgain()
    {
        using var logs = new WarningCapture();
        var script = new Imports(failures: 2);
        _context.Services.AddLogging(logging => logging.AddProvider(logs));
        Miss(script);
        var cut = Render(speech: false);

        var warning = Assert.Single(logs.Events);
        Assert.Contains("The bug report script ./_content/LyraEuropa.Diagnostics.Core/lyra-bug-report.js did not load", warning, StringComparison.Ordinal);
        Assert.Contains("Failed to fetch dynamically imported module", warning, StringComparison.Ordinal);
        Assert.False(cut.Find("dialog").HasAttribute("open"));

        await cut.InvokeAsync(Launcher.OpenAsync);
        Assert.True(cut.Find("dialog").HasAttribute("open"));
        Assert.Contains("A bug cannot be reported from this page", cut.Find("[role=alert]").TextContent, StringComparison.Ordinal);
        Assert.Empty(cut.FindAll("textarea"));
        Assert.Equal(2, logs.Events.Count);
        Assert.Contains(script.Calls, call => call.EndsWith("focus", StringComparison.Ordinal)); // brought into view

        await cut.Find("button").ClickAsync(new());
        Assert.False(cut.Find("dialog").HasAttribute("open"));
        Assert.Empty(cut.FindAll("[role=alert]"));

        // The network is back.
        await cut.InvokeAsync(Launcher.OpenAsync);
        Assert.Single(cut.FindAll("textarea"));
        Assert.False(cut.Find("dialog").HasAttribute("open"));
        Assert.Single(_module.Invocations["showDialog"]);
        Assert.Equal(2, logs.Events.Count);
        Assert.Equal(2, script.Failed);
    }

    private void Miss(Imports imports) =>
        _context.Services.AddSingleton<IJSRuntime>(new MissingScript(_context.JSInterop.JSRuntime, imports));

    [Fact]
    public async Task TheMissingScript_LoadedWhileTheUserIsTold_OpensTheRealDialogInstead()
    {
        Miss(new Imports(failures: 2));
        var cut = Render(speech: false);

        await cut.InvokeAsync(Launcher.OpenAsync);
        await cut.InvokeAsync(Launcher.OpenAsync);

        Assert.False(cut.Find("dialog").HasAttribute("open"));
        Assert.Single(cut.FindAll("textarea"));
    }

    [Fact]
    public async Task AScriptThatLoadsButDoesNotStart_IsLogged_AndTold()
    {
        using var logs = new WarningCapture();
        _context.Services.AddLogging(logging => logging.AddProvider(logs));
        _module.SetupVoid("install").SetException(new JSException("no MutationObserver"));
        var cut = Render(speech: false);

        await cut.InvokeAsync(Launcher.OpenAsync);

        Assert.All(logs.Events, warning => Assert.Contains("no MutationObserver", warning, StringComparison.Ordinal));
        Assert.Equal(2, logs.Events.Count);
        Assert.True(cut.Find("dialog").HasAttribute("open"));
    }

    [Fact]
    public async Task AClickWhileTheScriptLoads_OpensTheDialogOnceItIsThere()
    {
        var script = new Imports(failures: 0) { Wait = new TaskCompletionSource() };
        Miss(script);
        var cut = Render(speech: false);

        var opening = cut.InvokeAsync(Launcher.OpenAsync);
        Assert.Empty(cut.FindAll("textarea"));
        script.Wait.SetResult();
        await opening;

        Assert.Single(cut.FindAll("textarea"));
        Assert.Single(script.Calls, "import");
    }

    [Fact]
    public async Task ACircuitThatIsGone_LogsNothing()
    {
        using var logs = new WarningCapture();
        _context.Services.AddLogging(logging => logging.AddProvider(logs));
        Miss(new Imports(failures: int.MaxValue) { Error = new JSDisconnectedException("gone") });
        var cut = Render(speech: false);

        await cut.InvokeAsync(Launcher.OpenAsync);

        Assert.Empty(logs.Events);
    }

    /// <summary>A user who leaves the page while the script loads cancels the call: nothing failed for anyone. Once they asked
    /// for the dialog, the same cancellation is a timeout they are told about, and it is logged.</summary>
    [Fact]
    public async Task ACancelledLoad_IsLoggedOnlyWhenTheUserAskedForTheDialog()
    {
        using var logs = new WarningCapture();
        _context.Services.AddLogging(logging => logging.AddProvider(logs));
        Miss(new Imports(failures: int.MaxValue) { Error = new TaskCanceledException("A task was canceled.") });
        var cut = Render(speech: false);
        Assert.Empty(logs.Events);

        await cut.InvokeAsync(Launcher.OpenAsync);

        Assert.Contains("A task was canceled.", Assert.Single(logs.Events), StringComparison.Ordinal);
        Assert.True(cut.Find("dialog").HasAttribute("open"));
    }

    [Fact]
    public async Task ACancelledLoad_TheUserIsWaitingFor_IsLogged()
    {
        using var logs = new WarningCapture();
        _context.Services.AddLogging(logging => logging.AddProvider(logs));
        var script = new Imports(failures: 1) { Wait = new TaskCompletionSource(), Error = new TaskCanceledException("A task was canceled.") };
        Miss(script);
        var cut = Render(speech: false);

        var opening = cut.InvokeAsync(Launcher.OpenAsync);
        script.Wait.SetResult();
        await opening;

        Assert.Single(logs.Events);
        Assert.Single(script.Calls, "import");
    }

    /// <summary>What the user takes out of the description leaves the transcript too, and is not sent.</summary>
    [Fact]
    public async Task WhatIsRemovedFromTheDescription_IsNotSentInTheTranscript()
    {
        var cut = await OpenAndDictate("the grid is empty", "my name is Sample Person", "call me at noon");

        await cut.Find("textarea").InputAsync(new() { Value = "the grid is empty call me " });
        Assert.Equal("the grid is empty", cut.Find("#lyra-bug-report-transcript").GetAttribute("value"));
        await cut.Find(".lyra-bug-report__send").ClickAsync(new());

        Assert.Equal("the grid is empty", SentDraft().VoiceTranscript);
    }

    [Fact]
    public async Task ADescriptionEmptiedAfterDictation_SendsNoTranscript()
    {
        var cut = await OpenAndDictate("my name is Sample Person");

        await cut.Find("textarea").InputAsync(new() { Value = "" });
        await cut.Find("textarea").InputAsync(new() { Value = "The export is empty" });
        await cut.Find(".lyra-bug-report__send").ClickAsync(new());

        Assert.Null(SentDraft().VoiceTranscript);
    }

    [Theory]
    [InlineData("the grid is", "the grid is")]
    [InlineData("", null)]
    public async Task TheTranscript_CanBeEditedOrCleared(string edited, string? sent)
    {
        var cut = await OpenAndDictate("the grid is empty");

        await cut.Find("#lyra-bug-report-transcript").InputAsync(new() { Value = edited });
        Assert.Equal(edited, cut.Find("#lyra-bug-report-transcript").GetAttribute("value"));
        await cut.Find(".lyra-bug-report__send").ClickAsync(new());

        Assert.Equal(sent, SentDraft().VoiceTranscript);
    }

    /// <summary>What the user typed in the transcript is theirs: a change of the description leaves it alone, and only
    /// what is dictated after that still follows the description.</summary>
    [Fact]
    public async Task AnEditedTranscript_IsKept_WhenTheDescriptionChanges()
    {
        var cut = await OpenAndDictate("the grid is empty");
        await cut.Find("#lyra-bug-report-transcript").InputAsync(new() { Value = "the grid is empty, said Sample Person" });

        await cut.Find("textarea").InputAsync(new() { Value = "the grid was empty" });
        Assert.Equal("the grid is empty, said Sample Person", cut.Find("#lyra-bug-report-transcript").GetAttribute("value"));

        await cut.InvokeAsync(() => cut.Instance.OnDictation(DraftId, "call me", ""));
        Assert.Equal("the grid is empty, said Sample Person call me", cut.Find("#lyra-bug-report-transcript").GetAttribute("value"));
        await cut.Find("textarea").InputAsync(new() { Value = "the grid was empty" });
        await cut.Find(".lyra-bug-report__send").ClickAsync(new());

        Assert.Equal("the grid is empty, said Sample Person", SentDraft().VoiceTranscript);
    }

    [Fact]
    public async Task AnEditedTranscript_DoesNotReachTheNextDraft()
    {
        var cut = await OpenAndDictate("the grid is empty");
        await cut.Find("#lyra-bug-report-transcript").InputAsync(new() { Value = "edited" });
        await cut.InvokeAsync(cut.Instance.OnDialogClosed);

        await cut.InvokeAsync(Launcher.OpenAsync);
        await cut.InvokeAsync(() => cut.Instance.OnDictation(DraftId, "another bug", ""));

        Assert.Equal("another bug", cut.Find("#lyra-bug-report-transcript").GetAttribute("value"));
    }

    /// <summary>The recognition gives its last words after it is asked to stop: the report waits for them.</summary>
    [Theory]
    [InlineData("the grid is empty since this morning", "the grid is empty")]
    [InlineData("since this morning")]
    public async Task TheLastDictatedWords_AreInTheReportSent(string sent, params string[] before)
    {
        var cut = await OpenAndDictate(before);
        var stop = _module.SetupVoid("stopDictation");
        var sending = cut.Find(".lyra-bug-report__send").ClickAsync(new());
        Assert.Empty(_module.Invocations["submit"]);

        await cut.InvokeAsync(() => cut.Instance.OnDictation(DraftId, "since this morning", ""));
        await cut.InvokeAsync(() => cut.Instance.OnDictationEnded(DraftId));
        stop.SetVoidResult();
        await sending;

        Assert.Equal(sent, SentDraft().Description);
        Assert.Equal(sent, SentDraft().VoiceTranscript);
    }

    [Fact]
    public async Task TheWordsOfACancelledReport_DoNotReachTheNextOne()
    {
        var cut = await OpenAndDictate("the grid is empty");
        var cancelled = DraftId;
        await cut.InvokeAsync(cut.Instance.OnDialogClosed);
        await cut.InvokeAsync(() => cut.Instance.OnDictation(cancelled, "too late", ""));
        await cut.InvokeAsync(Launcher.OpenAsync);
        await cut.Find(".lyra-bug-report__dictate").ClickAsync(new());

        await cut.InvokeAsync(() => cut.Instance.OnDictation(cancelled, "call me", "at"));
        await cut.InvokeAsync(() => cut.Instance.OnDictationError(cancelled, "aborted"));
        await cut.InvokeAsync(() => cut.Instance.OnDictationEnded(cancelled));

        Assert.Equal("", cut.Find("textarea").GetAttribute("value"));
        Assert.Empty(cut.FindAll("#lyra-bug-report-transcript"));
        Assert.DoesNotContain("aborted", cut.Markup);
        Assert.Equal("true", cut.Find(".lyra-bug-report__dictate").GetAttribute("aria-pressed"));
    }

    [Fact]
    public async Task ADictationStartedAsTheDialogCloses_IsStopped()
    {
        var cut = Render(speech: true);
        var start = _module.Setup<bool>("startDictation", _ => true);
        await cut.InvokeAsync(Launcher.OpenAsync);
        var starting = cut.Find(".lyra-bug-report__dictate").ClickAsync(new());
        await cut.InvokeAsync(cut.Instance.OnDialogClosed);

        start.SetResult(true);
        await starting;
        await cut.InvokeAsync(Launcher.OpenAsync);

        Assert.Equal(2, _module.Invocations["stopDictation"].Count);
        Assert.Equal("false", cut.Find(".lyra-bug-report__dictate").GetAttribute("aria-pressed"));
    }

    /// <summary>The server keeps the first version it stored: a correction sent after a lost answer is said not to be
    /// in it, the same text sent again is simply saved.</summary>
    [Theory]
    [InlineData("Broken again", 200, true)]
    [InlineData("Broken", 200, false)]
    [InlineData("Broken again", 201, false)]
    public async Task ACorrectionTheServerDidNotStore_IsSaid(string second, int status, bool said)
    {
        var cut = Render(speech: false);
        var submit = _module.Setup<LyraBugReportDialog.SubmitResult>("submit", _ => true);
        submit.SetException(new TaskCanceledException("the browser did not answer"));
        await cut.InvokeAsync(Launcher.OpenAsync);
        await cut.Find("textarea").InputAsync(new() { Value = "Broken" });
        await cut.Find(".lyra-bug-report__send").ClickAsync(new());

        _module.Setup<LyraBugReportDialog.SubmitResult>("submit", _ => true).SetResult(new LyraBugReportDialog.SubmitResult(status, "x", null));
        await cut.Find("textarea").InputAsync(new() { Value = second });
        await cut.Find(".lyra-bug-report__send").ClickAsync(new());

        var message = cut.Find(".lyra-bug-report__message");
        Assert.Equal(said, message.TextContent.Contains("had already saved this report. Your last changes may not be in it", StringComparison.Ordinal));
        Assert.Equal(!said, message.TextContent.Contains("Thank you", StringComparison.Ordinal));
        Assert.Equal(said ? "alert" : "status", message.GetAttribute("role"));
        Assert.Empty(cut.FindAll(".lyra-bug-report__send"));
    }

    [Fact]
    public async Task Dictation_StopsAtTheLongestDescription()
    {
        var longest = new string('a', LyraBugReportDialog.MaxDescription - 5);
        var cut = await OpenAndDictate(longest, "one more sentence");

        Assert.Equal(longest, cut.Find("textarea").GetAttribute("value"));
        Assert.Equal(longest, cut.Find("#lyra-bug-report-transcript").GetAttribute("value"));
        Assert.Contains("Dictation stopped: the description is full (10000 characters)", cut.Markup);
        Assert.Equal("false", cut.Find(".lyra-bug-report__dictate").GetAttribute("aria-pressed"));
        Assert.Single(_module.Invocations["stopDictation"]);
    }

    private async Task<IRenderedComponent<LyraBugReportDialog>> OpenAndDictate(params string[] phrases)
    {
        var cut = Render(speech: true);
        _module.Setup<bool>("startDictation", _ => true).SetResult(true);
        _module.Setup<LyraBugReportDialog.SubmitResult>("submit", _ => true).SetResult(new LyraBugReportDialog.SubmitResult(201, "x", null));
        await cut.InvokeAsync(Launcher.OpenAsync);
        await cut.Find(".lyra-bug-report__dictate").ClickAsync(new());
        foreach (var phrase in phrases)
            await cut.InvokeAsync(() => cut.Instance.OnDictation(DraftId, phrase, ""));
        return cut;
    }

    private LyraBugReportDialog.Draft SentDraft() =>
        Assert.IsType<LyraBugReportDialog.Draft>(_module.Invocations["submit"].Single().Arguments[2]);

    /// <summary>The script runtime of a page whose module cannot be imported the first times (<paramref name="imports"/>);
    /// every other call goes to <paramref name="inner"/>.</summary>
    private sealed class MissingScript(IJSRuntime inner, Imports imports) : IJSRuntime
    {
        public async ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
        {
            try
            {
                await imports.LetPass(identifier);
                return await inner.InvokeAsync<TValue>(identifier, args);
            }
            catch (JSException)
            {
                imports.Failed++;
                throw;
            }
        }

        public async ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            try
            {
                await imports.LetPass(identifier);
                return await inner.InvokeAsync<TValue>(identifier, cancellationToken, args);
            }
            catch (JSException)
            {
                imports.Failed++;
                throw;
            }
        }
    }

    /// <summary>The imports of a module, the first <paramref name="failures"/> of which fail, and the calls seen.</summary>
    private sealed class Imports(int failures)
    {
        private int _asked;

        public List<string> Calls { get; } = [];

        public int Failed { get; set; }

        public TaskCompletionSource? Wait { get; init; }

        public Exception Error { get; init; } = new JSException("Failed to fetch dynamically imported module");

        public async Task LetPass(string identifier)
        {
            Calls.Add(identifier);
            if (identifier != "import")
                return;
            if (Wait is not null)
                await Wait.Task;
            if (_asked++ < failures)
                throw Error;
        }
    }

    /// <summary>A script runtime whose calls time out; the module's import too unless <paramref name="loads"/>.</summary>
    private sealed class TimingOutScript(bool loads = false) : IJSRuntime, IJSObjectReference
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            loads && identifier == "import"
                ? ValueTask.FromResult((TValue)(object)this)
                : ValueTask.FromException<TValue>(new TaskCanceledException("too slow"));

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            ValueTask.FromException<TValue>(new TaskCanceledException("too slow"));

        public ValueTask DisposeAsync() => ValueTask.FromException(new TaskCanceledException("too slow"));
    }

    [Fact]
    public async Task TheLauncher_WithoutADialog_Fails()
    {
        var launcher = new BugReportLauncher();

        Assert.False(launcher.IsAvailable);
        await Assert.ThrowsAsync<InvalidOperationException>(launcher.OpenAsync);
    }

    public void Dispose()
    {
        CultureInfo.CurrentUICulture = _culture;
        _context.Dispose();
    }
}
