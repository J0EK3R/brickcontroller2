// LinuxMcpSeams: replacements for the MAUI bound seams of the MCP block.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.McpServer.Control;
using BrickController2.McpServer.Tools;

namespace BrickController2.Linux.Ext.Mcp;

/// <summary>
/// <see cref="IAppEnvironment"/> of the Linux host: version of the host assembly, OS and CPU from the runtime.
/// </summary>
public sealed class LinuxAppEnvironment : IAppEnvironment
{
    /// <inheritdoc />
    public string Version => typeof(LinuxAppEnvironment).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "unknown";

    /// <inheritdoc />
    public string Build => "linux";

    /// <inheritdoc />
    public string Platform => "linux";

    /// <inheritdoc />
    public string OsVersion => RuntimeInformation.OSDescription;

    /// <inheritdoc />
    public string DeviceModel => $"{Environment.MachineName} ({RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant()})";

    /// <inheritdoc />
    public TimeSpan Uptime => DateTime.Now - Process.GetCurrentProcess().StartTime;
}

/// <summary>
/// The web UI has no page stack the MCP tools could navigate: the usage probe reports "not available", so the
/// control block does not wait for a UI that does not exist.
/// </summary>
public sealed class LinuxUiUsageProbe : IUiUsageProbe
{
    /// <inheritdoc />
    public bool IsAvailable => false;

    /// <inheritdoc />
    public Task<IReadOnlySet<string>?> GetDeviceIdsInUseAsync(CancellationToken token) => Task.FromResult<IReadOnlySet<string>?>(null);
}

/// <summary>
/// <see cref="IUiNavigator"/> without pages: <c>get_ui_state</c> shows an empty stack, closing does nothing and
/// <c>navigate open</c> is answered with a clear "not supported" error.
/// </summary>
public sealed class LinuxUiNavigator : IUiNavigator
{
    /// <inheritdoc />
    public IReadOnlyList<UiPage> GetPages() => [];

    /// <inheritdoc />
    public Task CloseTopAsync(IList<UiPage> closed) => Task.CompletedTask;

    /// <inheritdoc />
    public Task CloseToRootAsync(IList<UiPage> closed) => Task.CompletedTask;

    /// <inheritdoc />
    public Task OpenAsync(OpenPageRequest request) => throw new NotSupportedException("navigate open is not supported on this host (the web UI has no page stack).");
}

/// <summary>
/// The thread pool is the "UI thread" of this host: the work simply runs inline on the calling thread.
/// </summary>
public sealed class LinuxUiDispatcher : IUiDispatcher
{
    /// <inheritdoc />
    public Task InvokeAsync(Func<Task> action, TimeSpan dispatchTimeout, CancellationToken token) => action();
}
