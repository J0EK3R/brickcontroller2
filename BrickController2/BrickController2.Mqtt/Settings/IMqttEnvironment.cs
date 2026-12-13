// Facts about the app and the device the client publishes (version, platform, device name).
using System;
using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Devices;

namespace BrickController2.Mqtt.Settings;

/// <summary>
/// Read-only environment values; an interface so tests do not need MAUI Essentials.
/// </summary>
public interface IMqttEnvironment
{
    /// <summary>
    /// Name of the phone or PC (used for the default topic prefix).
    /// </summary>
    string DeviceName { get; }

    /// <summary>
    /// App version text.
    /// </summary>
    string Version { get; }

    /// <summary>
    /// Platform name in lower case (windows, android, ios).
    /// </summary>
    string Platform { get; }
}

/// <summary>
/// <see cref="IMqttEnvironment"/> backed by MAUI Essentials. Every query is guarded: where Essentials is not
/// available a neutral fallback is returned instead of an exception.
/// </summary>
public sealed class MauiMqttEnvironment : IMqttEnvironment
{
    /// <inheritdoc />
    public string DeviceName => Guard(() => DeviceInfo.Current.Name, Environment.MachineName);

    /// <inheritdoc />
    public string Version => Guard(() => AppInfo.Current.VersionString, "unknown");

    /// <inheritdoc />
    public string Platform => Guard(() => DeviceInfo.Platform.ToString().ToLowerInvariant(), "unknown");

    private static string Guard(Func<string> read, string fallback)
    {
        try
        {
            return read() is { Length: > 0 } value ? value : fallback;
        }
        catch (Exception)
        {
            return fallback;
        }
    }
}
