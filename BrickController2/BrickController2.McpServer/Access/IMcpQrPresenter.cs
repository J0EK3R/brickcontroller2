// Seam: shows a QR code to the user, each host (MAUI app, Linux web host) draws it with its own UI.
using System.Threading;
using System.Threading.Tasks;

namespace BrickController2.McpServer.Access;

/// <summary>
/// Everything a presenter shows. Contains no token: the code itself is in <see cref="Matrix"/>, all texts are
/// safe to display or log.
/// </summary>
/// <param name="Title">Header text.</param>
/// <param name="Warning">Warning that the code contains the token.</param>
/// <param name="Caption">Readable address(es) below the code.</param>
/// <param name="Matrix">QR modules including the quiet zone (<c>true</c> = dark).</param>
/// <param name="CloseText">Text of the close button.</param>
public sealed record McpQrContent(string Title, string Warning, string Caption, bool[,] Matrix, string CloseText);

/// <summary>
/// Shows a QR code until the user closes it or the token is cancelled.
/// </summary>
public interface IMcpQrPresenter
{
    /// <summary>
    /// Shows the code and completes when it was closed (by the user or by <paramref name="token"/>).
    /// </summary>
    /// <param name="content">The code and its texts.</param>
    /// <param name="token">Closes the code when cancelled.</param>
    Task ShowAsync(McpQrContent content, CancellationToken token);
}
