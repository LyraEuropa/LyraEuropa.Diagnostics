// SPDX-License-Identifier: EUPL-1.2
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Localization;
using LyraEuropa.Diagnostics.BugReports;

namespace LyraEuropa.Diagnostics.Components;

/// <summary>
/// The "Report a bug" entry of the user menu: a click raises <see cref="OnOpening"/> (the host closes its menu there),
/// then opens <see cref="LyraBugReportDialog"/> through <see cref="BugReportLauncher"/>, which captures the page first.
/// Show it to signed-in users: the server only accepts reports from them.
/// </summary>
public partial class LyraBugReportMenuItem
{
    [Inject] private BugReportLauncher Launcher { get; set; } = default!;

    [Inject] private IStringLocalizer<BugReportStrings> L { get; set; } = default!;

    /// <summary>Replaces the localized "Report a bug" text (an icon and a text, say).</summary>
    [Parameter] public RenderFragment? ChildContent { get; set; }

    /// <summary>Extra classes on the button.</summary>
    [Parameter] public string? Class { get; set; }

    /// <summary>Raised before the capture: the host closes its menu here so the menu is not on the screenshot.</summary>
    [Parameter] public EventCallback OnOpening { get; set; }

    /// <summary>Any other attribute of the button (<c>id</c>, <c>aria-*</c>, <c>data-*</c>).</summary>
    [Parameter(CaptureUnmatchedValues = true)] public IReadOnlyDictionary<string, object>? AdditionalAttributes { get; set; }

    private async Task OpenAsync()
    {
        await OnOpening.InvokeAsync();
        await Launcher.OpenAsync();
    }
}
