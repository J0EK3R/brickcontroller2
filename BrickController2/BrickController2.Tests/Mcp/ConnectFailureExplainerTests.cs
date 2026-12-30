// ConnectFailureExplainerTests: connect_device asks the optional platform seam why a connect failed, per attempt.
using System;
using System.Threading.Tasks;
using BrickController2.DeviceManagement;
using BrickController2.McpServer.Control;
using BrickController2.McpServer.Control.Tools;
using FluentAssertions;
using Xunit;

namespace BrickController2.Tests.Mcp;

/// <summary>
/// The reason a platform names (for example a full USB stick) is appended to the connect error of THIS attempt only.
/// </summary>
public sealed class ConnectFailureExplainerTests : IDisposable
{
    private readonly ControlHarness _h = new();

    /// <summary>
    /// Explainer whose watches know a reason only when the test armed it for the next attempt.
    /// </summary>
    private sealed class FakeExplainer : IConnectFailureExplainer
    {
        public string? NextReason { get; set; }

        public int Watches { get; private set; }

        public int Disposed { get; private set; }

        public IConnectWatch Watch()
        {
            Watches++;
            var reason = NextReason;
            NextReason = null;
            return new FakeWatch(this, reason);
        }

        private sealed class FakeWatch(FakeExplainer owner, string? reason) : IConnectWatch
        {
            public string? Explain() => reason;

            public void Dispose() => owner.Disposed++;
        }
    }

    public void Dispose() => _h.Dispose();

    private ConnectDeviceTool ToolWith(IConnectFailureExplainer? explainer)
        => new(_h.Gate, _h.DeviceManager.Object, _h.Session, _h.Registry, _h.Audit, _h.Clock, explainer);

    [Fact]
    public async Task AFailedConnectCarriesTheReasonOfThePlatform()
    {
        var device = _h.AddDevice();
        device.Result = DeviceConnectionResult.Error;
        var explainer = new FakeExplainer { NextReason = "All sets are in use." };

        var error = await ControlHarness.Fail(ToolWith(explainer), $$"""{"deviceId":"{{device.Id}}"}""");

        error.Should().StartWith("connect_failed").And.Contain("(deviceState Disconnected). All sets are in use.");
        explainer.Disposed.Should().Be(1, "the watch ends with the attempt");
    }

    [Fact]
    public async Task TheReasonBelongsToTheAttemptNotToAnEarlierOne()
    {
        var device = _h.AddDevice();
        device.Result = DeviceConnectionResult.Error;
        var explainer = new FakeExplainer { NextReason = "All sets are in use." };
        var tool = ToolWith(explainer);
        await ControlHarness.Fail(tool, $$"""{"deviceId":"{{device.Id}}"}""");

        var second = await ControlHarness.Fail(tool, $$"""{"deviceId":"{{device.Id}}"}""");

        second.Should().EndWith("(deviceState Disconnected).").And.NotContain("All sets are in use.");
        explainer.Watches.Should().Be(2);
    }

    [Fact]
    public async Task WithoutAPlatformReasonTheErrorStaysGeneric()
    {
        var device = _h.AddDevice();
        device.Result = DeviceConnectionResult.Error;

        var error = await ControlHarness.Fail(ToolWith(null), $$"""{"deviceId":"{{device.Id}}"}""");

        error.Should().EndWith("(deviceState Disconnected).");
    }

    [Fact]
    public async Task ASuccessfulConnectIgnoresTheReason()
    {
        var device = _h.AddDevice();
        var explainer = new FakeExplainer { NextReason = "stale" };

        var result = await ControlHarness.Run(ToolWith(explainer), $$"""{"deviceId":"{{device.Id}}"}""");

        result["deviceState"]!.ToString().Should().Be("Connected");
    }
}
