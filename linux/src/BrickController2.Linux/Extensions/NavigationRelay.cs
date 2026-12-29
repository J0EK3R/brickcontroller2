// NavigationRelay: lets host side code move the browser of the user to another page of the web UI.
using System;

namespace BrickController2.Linux.Extensions;

/// <summary>
/// The server cannot navigate a browser by itself. The layout of the web UI registers a handler (the navigation manager of
/// the circuit that was opened last); host side code, for example the "Repository browser" row of the git storage settings,
/// only calls <see cref="NavigateTo"/>. Without a handler the call fails with a clear message.
/// </summary>
public sealed class NavigationRelay
{
    private Action<string>? _handler;

    /// <summary>
    /// Sets the handler of the most recently opened browser session.
    /// </summary>
    /// <param name="handler">Navigates the browser to a route relative to the base address of the UI.</param>
    public void SetHandler(Action<string> handler) => _handler = handler;

    /// <summary>
    /// Removes the handler, but only if it is still the given one (a newer session may have replaced it already).
    /// </summary>
    /// <param name="handler">The handler a session registered earlier.</param>
    public void ClearHandler(Action<string> handler)
    {
        if (_handler == handler)
        {
            _handler = null;
        }
    }

    /// <summary>
    /// Opens a page in the current browser session.
    /// </summary>
    /// <param name="route">Route without a leading slash, for example <c>repository</c>.</param>
    public void NavigateTo(string route)
    {
        var handler = _handler ?? throw new InvalidOperationException("No browser session is available to open a page.");
        handler(route);
    }
}
