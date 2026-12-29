// ExtensionTests: composition of the MCP + MQTT extension in the Linux host and both services end to end.
using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Autofac;
using BrickController2.CreationManagement;
using BrickController2.DeviceManagement;
using BrickController2.Linux.Extensions;
using BrickController2.McpServer.Ble;
using BrickController2.McpServer.Control.Ble;
using BrickController2.McpServer.Hosting;
using BrickController2.Mqtt.Connection;
using BrickController2.Mqtt.Settings;
using BrickController2.PlatformServices.BluetoothLE;
using BrickController2.UI.Services.Settings;
using FluentAssertions;
using MQTTnet;
using MQTTnet.Server;
using Xunit;

namespace BrickController2.Linux.Ext.Tests;

/// <summary>
/// Tests that process wide state (XDG_DATA_HOME) change run one after another.
/// </summary>
[CollectionDefinition("process-environment", DisableParallelization = true)]
public sealed class ProcessEnvironmentCollection
{
}

/// <summary>
/// The extension inside a composed host (simulated Bluetooth).
/// </summary>
[Collection("process-environment")]
public class ExtensionTests
{
    private static object? Inner(object decorator)
        => decorator.GetType().GetField("_inner", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(decorator);

    [Fact]
    public void BleDecoratorChain_IsGated_ThenTrafficCapture_ThenTheSimulatedService()
    {
        using var host = new ExtensionHost();

        var outer = host.Container.Resolve<IBluetoothLEService>();
        var middle = Inner(outer);
        var innermost = Inner(middle!);

        outer.Should().BeOfType<GatedBluetoothLEService>();
        middle.Should().BeOfType<TrafficCapturingBluetoothLEService>();
        innermost.Should().BeOfType<BrickController2.Linux.Simulation.SimulatedBluetoothLEService>();
    }

    [Fact]
    public void AllBlocksAreRegistered_AndOffByDefault()
    {
        using var host = new ExtensionHost();

        host.Container.Resolve<IMcpServerService>().Status.State.Should().Be(McpServerState.Stopped);
        host.Container.Resolve<IMqttClientService>().Status.State.Should().Be(MqttState.Stopped);
        host.Container.Resolve<IEnumerable<ISettingsItem>>().Select(i => i.GroupId).Distinct().Should().BeEquivalentTo("MCP", "MQTT", "Git storage");
        host.Container.Resolve<ExtensionRegistry>().StatusLines().Should().Equal("MCP: stopped", "MQTT: switched off", "Git storage: not connected");
    }

    [Fact]
    public void SeamsAreTheLinuxOnes_NotTheMauiOnes()
    {
        using var host = new ExtensionHost();

        host.Container.Resolve<BrickController2.McpServer.Security.ISecretStore>().Should().BeOfType<BrickController2.Linux.Ext.Secrets.McpFileSecretStore>();
        host.Container.Resolve<BrickController2.Mqtt.Settings.ISecretStore>().Should().BeOfType<BrickController2.Linux.Ext.Secrets.MqttFileSecretStore>();
        host.Container.Resolve<IMqttEnvironment>().Platform.Should().Be("linux");
        host.Container.Resolve<BrickController2.McpServer.Tools.IAppEnvironment>().Platform.Should().Be("linux");
    }

    [Fact]
    public async Task UsageProbe_ReportsTheItemsThatBrowserPagesHaveOpen()
    {
        using var host = new ExtensionHost();
        var probe = host.Container.Resolve<BrickController2.McpServer.Control.IUiUsageProbe>();
        var pages = host.Container.Resolve<BrickController2.Linux.Platform.OpenPageRegistry>();
        (await probe.GetOpenItemsAsync(default)).EditedCreationIds.Should().BeEmpty();

        // two browser sessions: one edits creation 3 and plays creation 4, the other edits sequence 5
        pages.Track("a", BrickController2.Linux.Platform.OpenPageKind.CreationEditor).Set(3);
        var player = pages.Track("a", BrickController2.Linux.Platform.OpenPageKind.Player);
        player.Set(4);
        pages.Track("b", BrickController2.Linux.Platform.OpenPageKind.SequenceEditor).Set(5);

        var open = await probe.GetOpenItemsAsync(default);
        open.EditedCreationIds.Should().BeEquivalentTo(new[] { 3 });
        open.PlayedCreationIds.Should().BeEquivalentTo(new[] { 4 });
        open.EditedSequenceIds.Should().BeEquivalentTo(new[] { 5 });

        // closing the circuit of the first session frees its items again
        pages.RemoveCircuit("a");
        (await probe.GetOpenItemsAsync(default)).EditedCreationIds.Should().BeEmpty();
    }

    [Fact]
    public async Task McpServer_AnswersOverHttp_WithItsOwnToken()
    {
        using var host = new ExtensionHost();
        var server = host.Container.Resolve<IMcpServerService>();
        var port = ExtensionHost.FreePort();
        await server.SetPortAsync(port);
        await server.SetEnabledAsync(true);
        using var http = new HttpClient();

        server.Status.State.Should().Be(McpServerState.Running);
        var anonymous = await http.PostAsync($"http://127.0.0.1:{port}/mcp", new StringContent("{}", Encoding.UTF8, "application/json"));
        var init = await Post(http, port, server.Token, """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18"}}""");
        var tools = await Post(http, port, server.Token, """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""");
        var info = await Post(http, port, server.Token, """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"app_info","arguments":{}}}""");
        var devices = await Post(http, port, server.Token, """{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"list_devices","arguments":{}}}""");

        anonymous.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        init["result"]!["serverInfo"]!["name"]!.GetValue<string>().Should().Be("brickcontroller2");
        tools["result"]!["tools"]!.AsArray().Select(t => t!["name"]!.GetValue<string>()).Should().Contain(["app_info", "list_devices", "set_output", "stop_all"]);
        info["result"]!.ToJsonString().Should().Contain("linux");
        devices["result"]!["isError"]?.GetValue<bool>().Should().NotBe(true);

        // the token was written to the 0600 file of the data folder, not to the preferences
        File.Exists(Path.Combine(host.DataDirectory, "secrets.json")).Should().BeTrue();
        host.Container.Resolve<ExtensionRegistry>().StatusLines()[0].Should().StartWith("MCP: listening on");
    }

    [Fact]
    public async Task McpControl_ConnectsSetsOutputsAndDisconnectsAnAdvertisingDevice_AndTheShaperToolAnswers()
    {
        using var host = new ExtensionHost();
        await host.Container.Resolve<BrickController2.DeviceManagement.IDeviceManager>().LoadDevicesAsync();
        // an advertising device ("Device1" is the instance name of an MK4)
        await host.Container.Resolve<BrickController2.DeviceManagement.IDeviceManager>()
            .CreateDeviceAsync(BrickController2.DeviceManagement.DeviceType.MK4, "MK4 bench", "Device1", []);
        host.Container.Resolve<BrickController2.McpServer.Control.Settings.IMcpControlSettings>().AllowControl = true;
        var server = host.Container.Resolve<IMcpServerService>();
        var port = ExtensionHost.FreePort();
        await server.SetPortAsync(port);
        await server.SetEnabledAsync(true);
        using var http = new HttpClient();

        async Task<JsonNode> Call(string tool, string arguments)
        {
            var body = """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"TOOL","arguments":ARGS}}""".Replace("TOOL", tool).Replace("ARGS", arguments);
            var reply = await Post(http, port, server.Token, body);
            reply["result"]!["isError"]?.GetValue<bool>().Should().NotBe(true, reply.ToJsonString());
            return JsonNode.Parse(reply["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
        }

        var connected = await Call("connect_device", """{"deviceId":"MK4#Device1"}""");
        var output = await Call("set_output", """{"deviceId":"MK4#Device1","channel":0,"value":0.5}""");
        var shaper = await Call("advertising_shaper", "{}");
        var disconnected = await Call("disconnect_device", """{"deviceId":"MK4#Device1"}""");
        var stopped = await Call("stop_all", "{}");

        connected["deviceState"]!.GetValue<string>().Should().Be("Connected");
        output.ToJsonString().Should().Contain("0.5");
        shaper["supported"]!.GetValue<bool>().Should().BeFalse("the simulated stack has no shaper");
        disconnected.ToJsonString().Should().Contain("Disconnected");
        stopped.Should().NotBeNull();
    }

    [Fact]
    public async Task MqttClient_PublishesTheStatusAndDevices_ToABroker()
    {
        var seen = new ConcurrentQueue<(string Topic, string Payload)>();
        var port = ExtensionHost.FreePort();
        var options = new MqttServerOptionsBuilder().WithDefaultEndpoint().WithDefaultEndpointBoundIPAddress(IPAddress.Loopback).WithDefaultEndpointPort(port).Build();
        using var broker = new MqttServerFactory().CreateMqttServer(options);
        broker.InterceptingPublishAsync += args =>
        {
            seen.Enqueue((args.ApplicationMessage.Topic, Encoding.UTF8.GetString(args.ApplicationMessage.Payload.ToArray())));
            return Task.CompletedTask;
        };
        await broker.StartAsync();
        try
        {
            using var host = new ExtensionHost();
            var settings = host.Container.Resolve<IMqttSettings>();
            settings.Broker = $"127.0.0.1:{port}";
            settings.TopicPrefix = "bc2/linux";
            settings.Enabled = true;
            await host.Container.Resolve<IMqttClientService>().RestartAsync();

            await Until(() => seen.Any(m => m.Topic == "bc2/linux/status" && m.Payload == "online"));
            await Until(() => seen.Any(m => m.Topic == "bc2/linux/devices"));

            host.Container.Resolve<IMqttClientService>().Status.State.Should().Be(MqttState.Connected);
            host.Container.Resolve<ExtensionRegistry>().StatusLines()[1].Should().Be("MQTT: connected");
        }
        finally
        {
            await broker.StopAsync();
        }
    }

    [Fact]
    public async Task ConnectSetOutputAndDisconnect_Work_WhileMcpAndMqttObserveTheDevices()
    {
        // MCP + MQTT subscribe to Device.PropertyChanged; the core used to post that to the MAUI main thread, which
        // throws on this host (every connect then ended in "Disconnecting...")
        var seen = new ConcurrentQueue<(string Topic, string Payload)>();
        var port = ExtensionHost.FreePort();
        var options = new MqttServerOptionsBuilder().WithDefaultEndpoint().WithDefaultEndpointBoundIPAddress(IPAddress.Loopback).WithDefaultEndpointPort(port).Build();
        using var broker = new MqttServerFactory().CreateMqttServer(options);
        broker.InterceptingPublishAsync += args =>
        {
            seen.Enqueue((args.ApplicationMessage.Topic, Encoding.UTF8.GetString(args.ApplicationMessage.Payload.ToArray())));
            return Task.CompletedTask;
        };
        await broker.StartAsync();
        try
        {
            using var host = new ExtensionHost();
            var settings = host.Container.Resolve<IMqttSettings>();
            settings.Broker = $"127.0.0.1:{port}";
            settings.TopicPrefix = "bc2/linux";
            settings.Enabled = true;
            await host.Container.Resolve<IMqttClientService>().RestartAsync();
            var server = host.Container.Resolve<IMcpServerService>();
            await server.SetPortAsync(ExtensionHost.FreePort());
            await server.SetEnabledAsync(true);
            await Until(() => seen.Any(m => m.Topic == "bc2/linux/status" && m.Payload == "online"));
            var manager = host.Container.Resolve<IDeviceManager>();
            await manager.CreateDeviceAsync(DeviceType.MK4, "MK4", "Device1", []);
            var device = manager.GetDeviceById("MK4#Device1")!;
            var channels = Enumerable.Range(0, device.NumberOfChannels)
                .Select(c => new ChannelConfiguration { Channel = c, ChannelOutputType = ChannelOutputType.NormalMotor })
                .ToArray();

            var result = await device.ConnectAsync(false, _ => { }, channels, true, true, default);
            device.SetOutput(0, 1f);
            await device.DisconnectAsync();

            result.Should().Be(DeviceConnectionResult.Ok);
            device.DeviceState.Should().Be(DeviceState.Disconnected);
            // the MQTT publisher saw the state changes (it is what subscribes to PropertyChanged)
            await Until(() => seen.Count(m => m.Topic == "bc2/linux/device/mk4_device1/state") >= 3, string.Join(";", seen.Select(m => m.Topic + "=" + m.Payload)));
        }
        finally
        {
            await broker.StopAsync();
        }
    }

    private static async Task Until(Func<bool> condition, string because = "")
    {
        for (var i = 0; i < 100 && !condition(); i++)
        {
            await Task.Delay(100);
        }

        condition().Should().BeTrue("the condition must become true within 10 s " + because);
    }

    private static async Task<JsonNode> Post(HttpClient http, int port, string token, string body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/mcp") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var response = await http.SendAsync(request);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
    }
}
