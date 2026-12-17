// Facts about the running app and device, abstracted so tools can be tested without MAUI.
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Devices;

namespace BrickController2.McpServer.Tools;

/// <summary>
/// Information about the app, the OS and the hardware.
/// </summary>
public interface IAppEnvironment
{
    /// <summary>
    /// Marketing version of the app.
    /// </summary>
    string Version { get; }

    /// <summary>
    /// Build number of the app.
    /// </summary>
    string Build { get; }

    /// <summary>
    /// Platform name: android, ios, windows (or the OS description when unknown).
    /// </summary>
    string Platform { get; }

    /// <summary>
    /// OS version text.
    /// </summary>
    string OsVersion { get; }

    /// <summary>
    /// Hardware model.
    /// </summary>
    string DeviceModel { get; }

    /// <summary>
    /// Time since the app process started.
    /// </summary>
    TimeSpan Uptime { get; }
}

/// <summary>
/// <see cref="IAppEnvironment"/> backed by MAUI Essentials. Every query is guarded: where Essentials is not
/// available (e.g. unit tests on plain .NET) a neutral fallback is returned instead of an exception.
/// </summary>
public sealed class MauiAppEnvironment : IAppEnvironment
{
    // Fallback for the uptime when the process start time cannot be read.
    private static readonly DateTime LoadedAt = DateTime.UtcNow;

    /// <inheritdoc />
    public string Version => Guard(() => AppInfo.Current.VersionString, "unknown");

    /// <inheritdoc />
    public string Build => Guard(() => AppInfo.Current.BuildString, "unknown");

    /// <inheritdoc />
    public string Platform => Guard(() => DeviceInfo.Platform.ToString().ToLowerInvariant(), RuntimeInformation.OSDescription);

    /// <inheritdoc />
    public string OsVersion => Guard(() => DeviceInfo.VersionString, Environment.OSVersion.VersionString);

    /// <inheritdoc />
    public string DeviceModel => Guard(() => $"{DeviceInfo.Manufacturer} {DeviceInfo.Model}".Trim(), "unknown");

    /// <inheritdoc />
    public TimeSpan Uptime => Guard(() => DateTime.Now - Process.GetCurrentProcess().StartTime, DateTime.UtcNow - LoadedAt);

    private static T Guard<T>(Func<T> read, T fallback)
    {
        try
        {
            return read();
        }
        catch (Exception)
        {
            return fallback;
        }
    }
}
