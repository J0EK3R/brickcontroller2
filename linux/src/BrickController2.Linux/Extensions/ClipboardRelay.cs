// ClipboardRelay: lets host side code put text on the clipboard of a browser.
using System;
using System.Threading.Tasks;

namespace BrickController2.Linux.Extensions;

/// <summary>
/// The server cannot touch the clipboard of the user. The web layer registers a handler (JS interop of the active
/// circuit); extensions only call <see cref="CopyAsync"/>. Without a handler the call fails with a clear message.
/// </summary>
public sealed class ClipboardRelay
{
    private Func<string, Task>? _handler;

    /// <summary>
    /// Sets the handler of the most recently active browser session (null removes it).
    /// </summary>
    /// <param name="handler">Copies the text in the browser.</param>
    public void SetHandler(Func<string, Task>? handler) => _handler = handler;

    /// <summary>
    /// Copies the text through the current handler.
    /// </summary>
    /// <param name="text">Text to copy.</param>
    public Task CopyAsync(string text)
    {
        var handler = _handler ?? throw new InvalidOperationException("No browser session is available to copy text.");
        return handler(text);
    }
}
