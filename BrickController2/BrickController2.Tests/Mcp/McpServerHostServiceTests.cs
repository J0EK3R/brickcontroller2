using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.DeviceManagement;
using BrickController2.Helpers;
using BrickController2.McpServer.Diagnostics;
using BrickController2.McpServer.Hosting;
using BrickController2.McpServer.Protocol;
using BrickController2.McpServer.Security;
using BrickController2.McpServer.Settings;
using FluentAssertions;
using Moq;
using Xunit;

namespace BrickController2.Tests.Mcp;

public class McpServerHostServiceTests
{
    private sealed class MemorySettings : IMcpSettings
    {
        public bool Enabled { get; set; }
        public int Port { get; set; } = McpSettings.DefaultPort;
        public int TraceCapacity { get; set; } = 2000;
    }

    private sealed class FakeHost : IMcpHttpHost
    {
        public int? Port { get; private set; }
        public int StartCount { get; private set; }
        public int StopCount { get; private set; }
        public Exception? FailWith { get; set; }
        public McpHttpHandler? Handler { get; private set; }

        public Task StartAsync(int port, McpHttpHandler handler)
        {
            StartCount++;
            if (FailWith is not null)
            {
                throw FailWith;
            }

            Port = port;
            Handler = handler;
            return Task.CompletedTask;
        }

        public Task StopAsync()
        {
            StopCount++;
            Port = null;
            return Task.CompletedTask;
        }

        public void Dispose()
        {
        }
    }

    private readonly McpBuffers _buffers = new();
    private readonly MemorySettings _settings = new();
    private readonly FakeHost _host = new();
    private readonly FixedTokenStore _tokens = new("tok");
    private readonly McpServerHostService _service;

    public McpServerHostServiceTests()
    {
        var manager = new Mock<IDeviceManager>();
        manager.SetupGet(m => m.Devices).Returns(new ObservableCollection<Device>());
        var endpoint = new McpHttpEndpoint(
            new McpProtocolHandler(new McpToolRegistry([]), _buffers.Trace),
            new McpAuthenticator(_tokens, _buffers.Time),
            _buffers.State,
            _buffers.Trace);
        _buffers.State.CaptureEnabled = false;

        _service = new McpServerHostService(
            _settings,
            _tokens,
            _host,
            new Lazy<McpHttpEndpoint>(endpoint),
            _buffers.State,
            _buffers.Trace,
            _buffers.Ble,
            new Lazy<DeviceEventsObserver>(() => new DeviceEventsObserver(manager.Object, _buffers.Trace)),
            new UnhandledExceptionObserver(_buffers.Trace),
            new McpLogSink(_buffers.Trace),
            new DebugTraceListener(_buffers.Trace));
    }

    [Fact]
    public void Start_WhenDisabled_DoesNothing()
    {
        _service.Start();

        _host.StartCount.Should().Be(0);
        _service.Status.State.Should().Be(McpServerState.Stopped);
        _buffers.State.CaptureEnabled.Should().BeFalse();
    }

    [Fact]
    public async Task Start_WhenEnabledInSettings_StartsTheHostInTheBackground()
    {
        _settings.Enabled = true;

        _service.Start();

        SpinWait.SpinUntil(() => _service.Status.State == McpServerState.Running, TimeSpan.FromSeconds(5)).Should().BeTrue();
        _host.Port.Should().Be(McpSettings.DefaultPort);
        await _service.SetEnabledAsync(false);
    }

    [Fact]
    public async Task SetEnabled_True_StartsHostCaptureAndPublishesUrl()
    {
        var changes = 0;
        _service.StatusChanged += (_, _) => changes++;

        await _service.SetEnabledAsync(true);

        _settings.Enabled.Should().BeTrue();
        _host.Port.Should().Be(8765);
        _buffers.State.CaptureEnabled.Should().BeTrue();
        _service.Status.State.Should().Be(McpServerState.Running);
        _service.Status.Url.Should().EndWith(":8765/mcp").And.StartWith("http://");
        changes.Should().BeGreaterThanOrEqualTo(2); // Starting, Running
        await _service.SetEnabledAsync(false);
    }

    [Fact]
    public async Task SetEnabled_False_StopsHostAndCapture()
    {
        await _service.SetEnabledAsync(true);

        await _service.SetEnabledAsync(false);

        _host.Port.Should().BeNull();
        _buffers.State.CaptureEnabled.Should().BeFalse();
        _service.Status.Should().Be(new McpServerStatus(McpServerState.Stopped, null, null));
    }

    [Fact]
    public async Task Enabled_RegistersLogSink_Disabled_RemovesIt()
    {
        await _service.SetEnabledAsync(true);
        Log.Debug("marker-while-on");
        await _service.SetEnabledAsync(false);
        Log.Debug("marker-while-off");

        _buffers.Trace.Entries.ReadSince(0, 100).Entries.Select(e => e.Item.Message)
            .Should().Contain("marker-while-on").And.NotContain("marker-while-off");
    }

    [Fact]
    public async Task LogMessages_AreCapturedExactlyOnce_InDebugAndReleaseBuilds()
    {
        await _service.SetEnabledAsync(true);

        Log.Error("marker-once");
        await _service.SetEnabledAsync(false);

        // In DEBUG Log mirrors to Debug.WriteLine (listener); the sink must then stay unregistered, otherwise this would be 2.
        _buffers.Trace.Entries.ReadSince(0, 100).Entries.Count(e => e.Item.Message.Contains("marker-once")).Should().Be(1);
    }

    [Fact]
    public async Task SetPort_WhileRunning_RestartsOnTheNewPort()
    {
        await _service.SetEnabledAsync(true);

        await _service.SetPortAsync(9000);

        _settings.Port.Should().Be(9000);
        _host.Port.Should().Be(9000);
        _host.StartCount.Should().Be(2);
        _service.Status.Url.Should().EndWith(":9000/mcp");
        await _service.SetEnabledAsync(false);
    }

    [Fact]
    public async Task SetPort_WhileStopped_OnlyStoresIt()
    {
        await _service.SetPortAsync(9001);

        _settings.Port.Should().Be(9001);
        _host.StartCount.Should().Be(0);
    }

    [Fact]
    public async Task HostFailure_BecomesErrorStatus_NotAnException()
    {
        _host.FailWith = new InvalidOperationException("port in use");

        await _service.SetEnabledAsync(true);

        _service.Status.State.Should().Be(McpServerState.Error);
        _service.Status.Error.Should().Contain("port in use");
        _buffers.State.CaptureEnabled.Should().BeFalse();
    }

    [Fact]
    public async Task AfterFailure_NextEnableCanSucceed()
    {
        _host.FailWith = new InvalidOperationException("port in use");
        await _service.SetEnabledAsync(true);
        _host.FailWith = null;

        await _service.SetPortAsync(9002);

        _service.Status.State.Should().Be(McpServerState.Running);
        await _service.SetEnabledAsync(false);
    }

    [Fact]
    public async Task BuildClaudeCommand_ContainsUrlHeaderAndToken()
    {
        await _service.SetEnabledAsync(true);

        var command = _service.BuildClaudeCommand();

        command.Should().StartWith("claude mcp add --transport http bc2 http://");
        command.Should().Contain(":8765/mcp").And.EndWith("--header \"Authorization: Bearer tok\"");
        await _service.SetEnabledAsync(false);
    }

    [Fact]
    public void BuildClaudeCommand_WhileStopped_StillUsesConfiguredPort()
        => _service.BuildClaudeCommand().Should().Contain(":8765/mcp");

    [Fact]
    public void RegenerateToken_ChangesTheToken()
    {
        var old = _service.Token;

        _service.RegenerateToken().Should().NotBe(old);
        _service.Token.Should().NotBe(old);
    }

    [Fact]
    public async Task SetTraceCapacity_ResizesAndEmptiesBuffers()
    {
        await _service.SetEnabledAsync(true);
        _buffers.Trace.Add(Microsoft.Extensions.Logging.LogLevel.Information, "x", "y");

        _service.SetTraceCapacity(500);

        _settings.TraceCapacity.Should().Be(500);
        _buffers.Trace.Entries.Capacity.Should().Be(500);
        _buffers.Ble.Entries.Capacity.Should().Be(1000);
        _buffers.Trace.Entries.Count.Should().Be(0);
        await _service.SetEnabledAsync(false);
    }

    [Fact]
    public async Task EnabledServer_AnswersRequestsThroughTheHandler()
    {
        await _service.SetEnabledAsync(true);

        var response = await _host.Handler!(
            new McpHttpRequest("POST", "/mcp", "Bearer tok", null, null, "1.1.1.1", """{"jsonrpc":"2.0","id":1,"method":"ping"}"""),
            CancellationToken.None);

        response.StatusCode.Should().Be(200);
        await _service.SetEnabledAsync(false);
    }

    [Fact]
    public async Task Dispose_StopsTheHost()
    {
        await _service.SetEnabledAsync(true);

        _service.Dispose();

        _host.Port.Should().BeNull();
        _buffers.State.CaptureEnabled.Should().BeFalse();
    }
}
