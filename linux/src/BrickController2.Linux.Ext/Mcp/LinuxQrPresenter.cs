// LinuxQrPresenter: shows the QR code of the MCP access in the web UI instead of a MAUI modal page.
using System;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.Linux.Extensions;
using BrickController2.McpServer.Access;

namespace BrickController2.Linux.Ext.Mcp;

/// <summary>
/// <see cref="IMcpQrPresenter"/> of the Linux host: renders the matrix as SVG (shapes only) and hands it to the web UI through
/// the host's QR relay. The browser dialog closes when the token fires; the SVG is not kept anywhere.
/// </summary>
public sealed class LinuxQrPresenter : IMcpQrPresenter
{
    private readonly Func<QrDialogRequest, CancellationToken, Task> _show;

    /// <summary>
    /// Creates the presenter.
    /// </summary>
    /// <param name="show">Shows a QR dialog in the browser (<see cref="LinuxExtensionContext.ShowQr"/>).</param>
    public LinuxQrPresenter(Func<QrDialogRequest, CancellationToken, Task> show)
    {
        _show = show;
    }

    /// <inheritdoc />
    public Task ShowAsync(McpQrContent content, CancellationToken token) =>
        _show(new QrDialogRequest(content.Title, content.Warning, content.Caption, QrMatrix.ToSvg(content.Matrix), content.CloseText), token);
}
