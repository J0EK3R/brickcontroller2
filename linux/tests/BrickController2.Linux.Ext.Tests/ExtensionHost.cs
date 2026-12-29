// ExtensionHost: a composed Linux host (simulated Bluetooth) with the MCP + MQTT extension, for the glue tests.
using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using Autofac;
using BrickController2.Linux.Composition;
using BrickController2.Linux.Extensions;
using BrickController2.CreationManagement;
using BrickController2.CreationManagement.Sharing;
using BrickController2.UI.Services.Dialog;

namespace BrickController2.Linux.Ext.Tests;

/// <summary>
/// Builds the container exactly like the host does (platform + core + extension modules) in a temporary data folder.
/// </summary>
public sealed class ExtensionHost : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "bc2-ext-" + Guid.NewGuid().ToString("N"));
    private readonly string? _oldXdg = Environment.GetEnvironmentVariable("XDG_DATA_HOME");

    /// <summary>
    /// Creates the host. XDG_DATA_HOME is pointed at the folder because the core derives its database paths from it.
    /// </summary>
    public ExtensionHost()
    {
        Directory.CreateDirectory(_dir);
        Environment.SetEnvironmentVariable("XDG_DATA_HOME", _dir);
        Extension = new LinuxExtension();
        Clipboard = new ClipboardRelay();
        Qr = new QrRelay();
        var context = new LinuxExtensionContext(_dir, true, Clipboard, Qr);
        var options = new LinuxHostOptions { DataDirectory = _dir, Simulate = true };
        Container = HostComposition.Build(options, null, [new TestWebSeams(), new ExtensionsModule([Extension], context, Clipboard, Qr)]);
    }

    /// <summary>
    /// The extension under test.
    /// </summary>
    public LinuxExtension Extension { get; }

    /// <summary>
    /// The clipboard relay of the host.
    /// </summary>
    public ClipboardRelay Clipboard { get; }

    /// <summary>
    /// The QR code relay of the host.
    /// </summary>
    public QrRelay Qr { get; }

    /// <summary>
    /// The composed container.
    /// </summary>
    public IContainer Container { get; }

    /// <summary>
    /// The data folder.
    /// </summary>
    public string DataDirectory => _dir;

    /// <summary>
    /// Asks the OS for a free loopback port.
    /// </summary>
    public static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Container.Dispose();
        Environment.SetEnvironmentVariable("XDG_DATA_HOME", _oldXdg);
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // best effort
        }
    }
}

/// <summary>
/// Stands in for the part of the web layer the extension modules depend on: the core dialog service and the sharing
/// managers (the web host registers them in its own module, which these tests deliberately do not reference).
/// </summary>
internal sealed class TestWebSeams : Module
{
    /// <inheritdoc />
    protected override void Load(ContainerBuilder builder)
    {
        builder.RegisterType<DialogService>().As<IDialogService>().As<IDialogServerHost>().SingleInstance();
        // the JSON side of the sharing managers, which the web layer registers (the git storage serializes items with them)
        builder.RegisterType<SharingManager<Creation>>().As<ISharingManager<Creation>>().SingleInstance();
        builder.RegisterType<SharingManager<Sequence>>().As<ISharingManager<Sequence>>().SingleInstance();
    }
}
