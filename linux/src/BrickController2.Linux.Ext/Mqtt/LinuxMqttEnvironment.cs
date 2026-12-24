// LinuxMqttEnvironment: facts about the host for the MQTT client (topic prefix, version, platform).
using System;
using System.Reflection;
using BrickController2.Mqtt.Settings;

namespace BrickController2.Linux.Ext.Mqtt;

/// <summary>
/// <see cref="IMqttEnvironment"/> of the Linux host: the machine name is the default topic prefix, the version is the
/// version of the host assembly.
/// </summary>
public sealed class LinuxMqttEnvironment : IMqttEnvironment
{
    /// <inheritdoc />
    public string DeviceName => Environment.MachineName;

    /// <inheritdoc />
    public string Version => typeof(LinuxMqttEnvironment).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "unknown";

    /// <inheritdoc />
    public string Platform => "linux";
}
