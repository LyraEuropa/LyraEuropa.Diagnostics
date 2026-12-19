// SPDX-License-Identifier: EUPL-1.2
namespace LyraEuropa.Diagnostics.BugReports;

/// <summary>
/// Opens the bug report dialog from anywhere in the application: the menu item
/// (<see cref="Components.LyraBugReportMenuItem"/>), or the host's own button in its user menu
/// (<c>&lt;LyraButton OnClick="@BugReports.OpenAsync"&gt;</c>). Registered as a scoped service: one per Blazor Server
/// circuit, one per WebAssembly application. The dialog (<see cref="Components.LyraBugReportDialog"/>), placed once in the
/// layout, subscribes to it; the dialog then captures the page and opens.
/// </summary>
public sealed class BugReportLauncher
{
    private Func<Task>? _open;

    /// <summary>Whether a dialog is in the layout to open.</summary>
    public bool IsAvailable => _open is not null;

    /// <summary>Captures the current page and opens the bug report dialog.</summary>
    /// <exception cref="InvalidOperationException">No <see cref="Components.LyraBugReportDialog"/> is rendered: the host
    /// must place one in its layout.</exception>
    public Task OpenAsync() =>
        _open is { } open
            ? open()
            : throw new InvalidOperationException("No LyraBugReportDialog is rendered: place one in the application's layout.");

    /// <summary>Called by the dialog when it renders; returns what removes the registration.</summary>
    internal IDisposable Register(Func<Task> open)
    {
        _open = open;
        return new Registration(this, open);
    }

    private sealed class Registration(BugReportLauncher launcher, Func<Task> open) : IDisposable
    {
        public void Dispose()
        {
            if (launcher._open == open)
                launcher._open = null;
        }
    }
}
