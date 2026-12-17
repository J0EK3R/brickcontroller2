using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using BrickController2.DeviceManagement;
using BrickController2.Helpers;
using BrickController2.McpServer.Diagnostics;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace BrickController2.Tests.Mcp;

public class McpTraceCaptureTests
{
    private readonly McpBuffers _buffers = new();

    private TraceEntry[] Entries() => _buffers.Trace.Entries.ReadSince(0, 100).Entries.Select(e => e.Item).ToArray();

    [Fact]
    public void LoggerProvider_CapturesLevelCategoryAndMessage()
    {
        using var provider = new McpLoggerProvider(_buffers.Trace);
        var logger = provider.CreateLogger("My.Category");

        logger.LogWarning("value {Value}", 42);
        logger.LogError(new InvalidOperationException("bad"), "failed");

        var entries = Entries();
        entries[0].Should().Match<TraceEntry>(e => e.Level == LogLevel.Warning && e.Source == "My.Category" && e.Message == "value 42");
        entries[1].Level.Should().Be(LogLevel.Error);
        entries[1].Message.Should().Contain("failed").And.Contain("bad");
    }

    [Fact]
    public void LoggerProvider_WorksThroughLoggerFactory()
    {
        using var factory = LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(new McpLoggerProvider(_buffers.Trace)));

        factory.CreateLogger<McpTraceCaptureTests>().LogInformation("hello");

        Entries().Should().ContainSingle(e => e.Message == "hello" && e.Source.EndsWith(nameof(McpTraceCaptureTests)));
    }

    [Fact]
    public void LoggerProvider_FailingFormatter_DoesNotThrow()
    {
        var logger = new McpLoggerProvider(_buffers.Trace).CreateLogger("x");

        var act = () => logger.Log(LogLevel.Information, 0, "s", null, (_, _) => throw new InvalidOperationException("format"));

        act.Should().NotThrow();
        Entries().Single().Message.Should().Contain("format");
    }

    [Fact]
    public void LoggerProvider_CaptureDisabled_IsDisabledAndNeverRunsTheFormatter()
    {
        var disabled = new McpBuffers(capture: false);
        var logger = new McpLoggerProvider(disabled.Trace).CreateLogger("x");
        var formatted = false;

        logger.IsEnabled(LogLevel.Error).Should().BeFalse();
        logger.Log(LogLevel.Error, 0, "s", null, (_, _) => { formatted = true; return "m"; });

        formatted.Should().BeFalse();
        disabled.Trace.Entries.Count.Should().Be(0);
    }

    [Fact]
    public void TraceBuffer_CaptureDisabled_IgnoresEntries()
    {
        var disabled = new McpBuffers(capture: false);

        disabled.Trace.Add(LogLevel.Error, "x", "y");

        disabled.Trace.Entries.Count.Should().Be(0);
    }

    [Fact]
    public void TraceBuffer_UsesUtcTimestampOfTheClock()
    {
        _buffers.Trace.Add(LogLevel.Information, "x", "y");

        Entries().Single().Timestamp.Should().Be(_buffers.Time.GetUtcNow());
    }

    [Fact]
    public void LogSink_ForwardsLogMessages()
    {
        var sink = new McpLogSink(_buffers.Trace);
        using var registration = Log.AddSink(sink);

        Log.Error("marker-sink-error", new InvalidOperationException("inner"));

        Entries().Should().Contain(e => e.Source == "log" && e.Level == LogLevel.Error && e.Message.Contains("marker-sink-error") && e.Message.Contains("inner"));
    }

    [Fact]
    public void DebugListener_CapturesTraceWriteLine()
    {
        var listener = new DebugTraceListener(_buffers.Trace);
        System.Diagnostics.Trace.Listeners.Add(listener);
        try
        {
            System.Diagnostics.Trace.WriteLine("marker-trace-line");
        }
        finally
        {
            System.Diagnostics.Trace.Listeners.Remove(listener);
        }

        Entries().Should().Contain(e => e.Source == "debug" && e.Message == "marker-trace-line");
    }

    [Fact]
    public void DeviceEvents_TraceAddedRemovedAndChangedDevices()
    {
        var devices = new ObservableCollection<Device>();
        var manager = new Mock<IDeviceManager>();
        manager.SetupGet(m => m.Devices).Returns(devices);
        using var observer = new DeviceEventsObserver(manager.Object, _buffers.Trace);
        observer.Start();
        var device = new TestDevice("AA", 2, "Hub");

        devices.Add(device);
        device.ForceState(DeviceState.Connected);
        device.RaiseChanged(nameof(Device.DeviceState));
        device.RaiseChanged(nameof(Device.OutputLevel)); // not traced
        devices.Remove(device);
        device.RaiseChanged(nameof(Device.DeviceState)); // no longer observed

        var messages = Entries().Select(e => e.Message).ToArray();
        messages.Should().HaveCount(3);
        messages[0].Should().StartWith("added Hub");
        messages[1].Should().Contain("DeviceState = Connected");
        messages[2].Should().StartWith("removed Hub");
    }

    [Fact]
    public void DeviceEvents_AttachesToExistingDevices_AndStopsCleanly()
    {
        var device = new TestDevice("AA");
        var devices = new ObservableCollection<Device> { device };
        var manager = new Mock<IDeviceManager>();
        manager.SetupGet(m => m.Devices).Returns(devices);
        var observer = new DeviceEventsObserver(manager.Object, _buffers.Trace);

        observer.Start();
        observer.Start(); // idempotent
        device.RaiseChanged(nameof(Device.Name));
        observer.Stop();
        device.RaiseChanged(nameof(Device.Name));

        Entries().Should().ContainSingle();
    }

    [Fact]
    public void UnhandledExceptionObserver_TracesTheException_AndStartStopIsBalanced()
    {
        using var observer = new UnhandledExceptionObserver(_buffers.Trace);
        observer.Start();
        observer.Start(); // idempotent

        observer.OnUnhandled(this, new UnhandledExceptionEventArgs(new InvalidOperationException("fatal"), true));
        observer.Stop();
        observer.Stop();

        Entries().Should().ContainSingle(e => e.Level == LogLevel.Critical && e.Source == "exception" && e.Message.Contains("fatal"));
    }
}
