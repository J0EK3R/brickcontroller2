// QrPresenterTests: the MCP QR code of the Linux host goes through the web UI relay as an SVG.
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using BrickController2.Linux.Ext.Mcp;
using BrickController2.Linux.Extensions;
using BrickController2.McpServer.Access;
using FluentAssertions;
using Xunit;

namespace BrickController2.Linux.Ext.Tests;

/// <summary>
/// The Linux seam of <see cref="IMcpQrPresenter"/>.
/// </summary>
[Collection("process-environment")]
public class QrPresenterTests
{
    [Fact]
    public void Composition_ReplacesTheMauiPresenterByTheLinuxOne()
    {
        using var host = new ExtensionHost();

        host.Container.Resolve<IMcpQrPresenter>().Should().BeOfType<LinuxQrPresenter>();
    }

    [Fact]
    public async Task ShowAsync_SendsTextsAndSvgToTheBrowserRelay_AndPassesTheToken()
    {
        using var host = new ExtensionHost();
        var shown = new List<QrDialogRequest>();
        CancellationToken seen = default;
        host.Qr.SetHandler((request, token) => { shown.Add(request); seen = token; return Task.CompletedTask; });
        var matrix = QrMatrix.Encode("dummy text");
        using var cts = new CancellationTokenSource();

        await host.Container.Resolve<IMcpQrPresenter>().ShowAsync(new McpQrContent("Title", "Warning", "Address: http://1.2.3.4:8765/mcp", matrix, "Close"), cts.Token);

        var request = shown.Should().ContainSingle().Subject;
        (request.Title, request.Warning, request.Caption, request.CloseText).Should().Be(("Title", "Warning", "Address: http://1.2.3.4:8765/mcp", "Close"));
        request.Svg.Should().Be(QrMatrix.ToSvg(matrix)).And.NotContain("<text");
        seen.CanBeCanceled.Should().BeTrue();
    }

    [Fact]
    public async Task ShowAsync_WithoutBrowserSession_FailsWithAClearMessage()
    {
        using var host = new ExtensionHost();
        var content = new McpQrContent("T", "W", "C", QrMatrix.Encode("x"), "Close");

        var show = () => host.Container.Resolve<IMcpQrPresenter>().ShowAsync(content, CancellationToken.None);

        await show.Should().ThrowAsync<System.InvalidOperationException>().WithMessage("*browser*");
    }
}
