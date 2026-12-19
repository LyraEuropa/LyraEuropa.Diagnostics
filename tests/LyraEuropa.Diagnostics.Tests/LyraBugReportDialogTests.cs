// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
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
    }

    private BugReportLauncher Launcher => _context.Services.GetRequiredService<BugReportLauncher>();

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
        await cut.InvokeAsync(() => cut.Instance.OnDictation("the grid is empty", "and"));
        await cut.InvokeAsync(() => cut.Instance.OnDictationEnded());

        Assert.Equal("the grid is empty", cut.Find("textarea").GetAttribute("value"));
        Assert.Contains("the grid is empty", cut.Find(".lyra-bug-report__transcript").TextContent);
        await cut.InvokeAsync(() => cut.Instance.OnDictationError("not-allowed"));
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
        await cut.InvokeAsync(() => cut.Instance.OnDictation("spoken", ""));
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
