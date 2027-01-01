// SPDX-License-Identifier: EUPL-1.2
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace LyraEuropa.Diagnostics.Components;

/// <summary>
/// The dialog's calls into <c>lyra-bug-report.js</c>. Every call is guarded: a script failure
/// (<see cref="JSException"/>) or a call the browser did not answer in time (<see cref="OperationCanceledException"/>,
/// the interop timeout) comes back as <see cref="Failure"/> for the dialog to show, and a circuit that is gone
/// (<see cref="JSDisconnectedException"/>) as the fallback value, since there is no browser left to show anything in.
/// </summary>
internal sealed class BugReportScript(IJSRuntime js)
{
    private IJSObjectReference? _module;

    /// <summary>Whether the module is loaded.</summary>
    public bool IsLoaded => _module is not null;

    /// <summary>The message of the last script failure, or null.</summary>
    public string? Failure { get; private set; }

    /// <summary>Whether that failure is a call that was cancelled: no answer in time, or a page the user left.</summary>
    public bool IsCancelled { get; private set; }

    /// <summary>Loads the module; false when the browser could not.</summary>
    public async Task<bool> LoadAsync(string path)
    {
        try
        {
            _module = await js.InvokeAsync<IJSObjectReference>("import", path);
            return true;
        }
        catch (Exception exception) when (IsExpected(exception))
        {
            Keep(exception);
            return false;
        }
    }

    /// <summary>Calls <paramref name="name"/> and returns its result, or <paramref name="fallback"/> when it failed.</summary>
    public async Task<T> CallAsync<T>(string name, T fallback, params object?[] args)
    {
        if (_module is null)
            return fallback;
        try
        {
            Failure = null;
            return await _module.InvokeAsync<T>(name, args);
        }
        catch (Exception exception) when (IsExpected(exception))
        {
            Keep(exception);
            return fallback;
        }
    }

    /// <summary>Calls <paramref name="name"/>; false when it failed.</summary>
    public async Task<bool> RunAsync(string name, params object?[] args)
    {
        if (_module is null)
            return false;
        try
        {
            Failure = null;
            await _module.InvokeVoidAsync(name, args);
            return true;
        }
        catch (Exception exception) when (IsExpected(exception))
        {
            Keep(exception);
            return false;
        }
    }

    /// <summary>Gives the focus to <paramref name="element"/>, which Blazor does without the module. Only a help: when the
    /// browser does not answer, the element stays where it is.</summary>
    /// <returns>Whether the browser did it.</returns>
    public static async Task<bool> FocusAsync(ElementReference element)
    {
        try
        {
            await element.FocusAsync();
            return true;
        }
        catch (Exception exception) when (IsExpected(exception))
        {
            return false;
        }
    }

    /// <summary>Whether a call failed in one of the ways the class remarks name; anything else is thrown.</summary>
    private static bool IsExpected(Exception exception) =>
        exception is JSException or OperationCanceledException or JSDisconnectedException;

    /// <summary>Keeps the reason of an expected failure as <see cref="Failure"/>, except for a circuit that is
    /// gone.</summary>
    private void Keep(Exception exception)
    {
        if (exception is not JSDisconnectedException)
            Failure = exception.Message;
        IsCancelled = exception is OperationCanceledException;
    }

    /// <summary>Releases the module.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_module is null)
            return;
        var module = _module;
        _module = null;
        try
        {
            await module.DisposeAsync();
        }
        catch (JSDisconnectedException exception)
        {
            // The circuit is gone with the browser's module: there is nothing left to release, only the reason to keep.
            Failure = exception.Message;
        }
        catch (OperationCanceledException exception)
        {
            // The browser did not answer: the module goes with its page, only the reason is left to keep.
            Failure = exception.Message;
        }
    }
}
