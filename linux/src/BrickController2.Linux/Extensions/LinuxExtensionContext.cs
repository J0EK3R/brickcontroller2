// LinuxExtensionContext: what the host hands to an extension when it creates its modules.
using System;
using System.Threading;
using System.Threading.Tasks;

namespace BrickController2.Linux.Extensions;

/// <summary>
/// Facts about the host and replacements for the MAUI Essentials calls that do not work on a headless host.
/// </summary>
public sealed class LinuxExtensionContext
{
    /// <summary>
    /// Creates the context.
    /// </summary>
    /// <param name="dataDirectory">The data folder of the host.</param>
    /// <param name="simulate">True when the Bluetooth stack is simulated.</param>
    /// <param name="clipboard">The clipboard relay of the web UI.</param>
    /// <param name="qr">The QR code relay of the web UI (optional; a context without one cannot show codes).</param>
    public LinuxExtensionContext(string dataDirectory, bool simulate, ClipboardRelay clipboard, QrRelay? qr = null)
    {
        DataDirectory = dataDirectory;
        Simulate = simulate;
        CopyText = clipboard.CopyAsync;
        var relay = qr ?? new QrRelay();
        ShowQr = relay.ShowAsync;
    }

    /// <summary>
    /// The data folder (databases, preferences, token, secrets).
    /// </summary>
    public string DataDirectory { get; }

    /// <summary>
    /// True when the Bluetooth stack is simulated.
    /// </summary>
    public bool Simulate { get; }

    /// <summary>
    /// Runs an action "on the UI thread". A headless host has none; the web components marshal to their own
    /// synchronization context, so the action simply runs inline.
    /// </summary>
    public Action<Action> Dispatch { get; } = action => action();

    /// <summary>
    /// Puts text on the clipboard of the browser that is currently connected.
    /// </summary>
    public Func<string, Task> CopyText { get; }

    /// <summary>
    /// Shows a QR code in the browser that is currently connected; completes when it was closed or the token fired.
    /// </summary>
    public Func<QrDialogRequest, CancellationToken, Task> ShowQr { get; }
}
