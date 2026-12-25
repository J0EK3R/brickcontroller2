// QrRelay: lets host side code show a QR code in the browser of the user.
using System;
using System.Threading;
using System.Threading.Tasks;

namespace BrickController2.Linux.Extensions;

/// <summary>
/// Everything the browser dialog of a QR code shows. The SVG comes from the caller's own renderer (only shapes, no text from
/// the user), the texts contain no secret: the token is only inside the drawn code.
/// </summary>
/// <param name="Title">Header text.</param>
/// <param name="Warning">Warning that the code gives access.</param>
/// <param name="Caption">Readable address(es) below the code; lines are separated by <c>\n</c>.</param>
/// <param name="Svg">The code as SVG markup (black modules on white, quiet zone included).</param>
/// <param name="CloseText">Text of the close button.</param>
public sealed record QrDialogRequest(string Title, string Warning, string Caption, string Svg, string CloseText);

/// <summary>
/// The server cannot show anything itself. The web layer registers a handler (the dialog host of the active circuit);
/// extensions only call <see cref="ShowAsync"/>. Without a handler the call fails with a clear message.
/// </summary>
public sealed class QrRelay
{
    private Func<QrDialogRequest, CancellationToken, Task>? _handler;

    /// <summary>
    /// Sets the handler of the most recently active browser session.
    /// </summary>
    /// <param name="handler">Shows the code and completes when it was closed.</param>
    public void SetHandler(Func<QrDialogRequest, CancellationToken, Task> handler) => _handler = handler;

    /// <summary>
    /// Removes the handler, but only if it is still the given one (a newer session may have replaced it already).
    /// </summary>
    /// <param name="handler">The handler a session registered earlier.</param>
    public void ClearHandler(Func<QrDialogRequest, CancellationToken, Task> handler)
    {
        if (_handler == handler)
        {
            _handler = null;
        }
    }

    /// <summary>
    /// Shows the code through the current handler and waits until it is closed.
    /// </summary>
    /// <param name="request">The code and its texts.</param>
    /// <param name="token">Closes the dialog when cancelled.</param>
    public Task ShowAsync(QrDialogRequest request, CancellationToken token)
    {
        var handler = _handler ?? throw new InvalidOperationException("No browser session is available to show the code.");
        return handler(request, token);
    }
}
