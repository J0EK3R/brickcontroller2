// Shared test helpers of the MCP server tests: fake clock, test device, fake token store, buffers.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.CreationManagement;
using BrickController2.DeviceManagement;
using BrickController2.Helpers;
using BrickController2.McpServer.Ble;
using BrickController2.McpServer.Diagnostics;
using BrickController2.McpServer.Security;
using BrickController2.McpServer.Tools;
using Moq;

namespace BrickController2.Tests.Mcp;

/// <summary>
/// Manually advanced clock (wall clock and monotonic timestamp move together).
/// </summary>
public sealed class FakeTime : TimeProvider
{
    private DateTimeOffset _now = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
    private long _timestamp = 1000;

    /// <inheritdoc />
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    /// <inheritdoc />
    public override DateTimeOffset GetUtcNow() => _now;

    /// <inheritdoc />
    public override long GetTimestamp() => _timestamp;

    /// <summary>
    /// Moves the clock forward.
    /// </summary>
    public void Advance(TimeSpan span)
    {
        _now += span;
        _timestamp += span.Ticks;
    }
}

/// <summary>
/// Device used by the tool tests. Output values are recorded; a channel can be made to fail.
/// </summary>
public sealed class TestDevice : Device
{
    private readonly int _channels;

    public TestDevice(string address, int channels = 2, string name = "Test", DeviceType type = DeviceType.SBrick)
        : base(name, address, new Mock<IDeviceRepository>().Object)
    {
        _channels = channels;
        TypeOverride = type;
    }

    public DeviceType TypeOverride { get; }

    public List<(int Channel, float Value)> Outputs { get; } = [];

    public int? FailingChannel { get; set; }

    public override DeviceType DeviceType => TypeOverride;

    public override int NumberOfChannels => _channels;

    public override Task<DeviceConnectionResult> ConnectAsync(bool reconnect, Action<Device> onDeviceDisconnected, IEnumerable<ChannelConfiguration> channelConfigurations,
        bool startOutputProcessing, bool requestDeviceInformation, CancellationToken token) => throw new NotSupportedException();

    public override Task DisconnectAsync() => Task.CompletedTask;

    public override void SetOutput(int channel, float value)
    {
        if (channel == FailingChannel)
        {
            throw new InvalidOperationException("channel failure");
        }

        Outputs.Add((channel, value));
    }

    /// <summary>
    /// Sets the state. The base class raises PropertyChanged through the MAUI main thread dispatcher, which does not
    /// exist in unit tests and throws after the field was assigned; the exception is irrelevant here.
    /// </summary>
    public void ForceState(DeviceState state)
    {
        try
        {
            DeviceState = state;
        }
        catch (Exception)
        {
            // field already assigned
        }
    }

    /// <summary>
    /// Raises PropertyChanged directly (bypassing the main thread dispatcher) by invoking the event backing field.
    /// </summary>
    public void RaiseChanged(string propertyName)
    {
        var field = typeof(NotifyPropertyChangedSource).GetField("PropertyChanged", BindingFlags.Instance | BindingFlags.NonPublic)!;
        ((PropertyChangedEventHandler?)field.GetValue(this))?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}

/// <summary>
/// Secret store kept in memory.
/// </summary>
public sealed class MemorySecretStore : ISecretStore
{
    public string? Secret { get; set; }

    public string? Read() => Secret;

    public void Write(string secret) => Secret = secret;
}

/// <summary>
/// Token store with a fixed, changeable token.
/// </summary>
public sealed class FixedTokenStore(string token) : IMcpTokenStore
{
    public string Token { get; set; } = token;

    public string GetToken() => Token;

    public string Regenerate() => Token = Guid.NewGuid().ToString("N");
}

/// <summary>
/// Static environment for the app_info tool.
/// </summary>
public sealed class FakeEnvironment : IAppEnvironment
{
    public string Version => "1.2.3";
    public string Build => "42";
    public string Platform => "windows";
    public string OsVersion => "11";
    public string DeviceModel => "PC";
    public TimeSpan Uptime => TimeSpan.FromSeconds(90);
}

/// <summary>
/// Buffers and runtime state wired together with capture switched on.
/// </summary>
public sealed class McpBuffers
{
    public McpBuffers(FakeTime? time = null, bool capture = true)
    {
        Time = time ?? new FakeTime();
        State = new McpRuntimeState(Time) { CaptureEnabled = capture };
        Trace = new TraceBuffer(State, Time, 100);
        Ble = new BleTrafficBuffer(State, Time, 100);
    }

    public FakeTime Time { get; }
    public McpRuntimeState State { get; }
    public TraceBuffer Trace { get; }
    public BleTrafficBuffer Ble { get; }
}
