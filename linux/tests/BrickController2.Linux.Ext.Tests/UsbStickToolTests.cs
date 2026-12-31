// Tests of the usb_stick_* MCP tools in the composed host (no stick plugged in: the host has no ttyACM device with the stick identity).
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using BrickController2.Linux.Ext.UsbStick;
using BrickController2.McpServer.Control.Settings;
using BrickController2.McpServer.Hosting;
using BrickController2.McpServer.Protocol;
using FluentAssertions;
using Xunit;

namespace BrickController2.Linux.Ext.Tests;

[Collection("process-environment")]
public sealed class UsbStickToolTests
{
    // the largest image the tool accepts (8 MB)
    private const int StickWorldMax = 8 * 1024 * 1024;

    private static readonly string[] ExpectedNames =
    [
        "usb_stick_status", "usb_stick_set_mode", "usb_stick_get_params", "usb_stick_set_params", "usb_stick_stats", "usb_stick_test_advertise",
        "usb_stick_reset", "usb_stick_flash", "usb_stick_flash_status", "usb_stick_get_firmware_tuning", "usb_stick_set_firmware_tuning",
        "usb_stick_firmware", "usb_stick_set_preferred",
    ];

    private static async Task<JsonObject> Run(ExtensionHost host, string tool, string arguments = "{}")
    {
        var instance = host.Container.Resolve<IEnumerable<IMcpTool>>().Single(t => t.Name == tool);
        return await instance.ExecuteAsync(new ToolArguments(JsonNode.Parse(arguments)!.AsObject()), CancellationToken.None);
    }

    private static async Task<string> Failure(ExtensionHost host, string tool, string arguments = "{}")
    {
        try
        {
            await Run(host, tool, arguments);
        }
        catch (System.Exception ex)
        {
            return ex.Message;
        }

        return "no error";
    }

    private static void Allow(ExtensionHost host, bool raw = false)
    {
        var settings = host.Container.Resolve<IMcpControlSettings>();
        settings.AllowControl = true;
        settings.AllowRaw = raw;
    }

    [Fact]
    public void All_tools_are_registered_in_the_documented_order_with_unique_names()
    {
        using var host = new ExtensionHost();

        var names = host.Container.Resolve<IEnumerable<IMcpTool>>().Select(t => t.Name).Where(n => n.StartsWith("usb_stick_", System.StringComparison.Ordinal)).ToList();

        names.Should().Equal(ExpectedNames);
        host.Container.Resolve<UsbStickToolSet>().All.Select(t => t.Name).Should().Equal(ExpectedNames);
        foreach (var tool in host.Container.Resolve<IEnumerable<IMcpTool>>().Where(t => t.Name.StartsWith("usb_stick_", System.StringComparison.Ordinal)))
        {
            tool.CreateInputSchema()["type"]!.GetValue<string>().Should().Be("object");
            tool.Description.Should().NotBeEmpty();
        }
    }

    [Fact]
    public async Task Status_reports_the_default_mode_off_and_no_stick()
    {
        using var host = new ExtensionHost();

        var status = await Run(host, "usb_stick_status");

        status["mode"]!.GetValue<string>().Should().Be("off");
        status["state"]!.GetValue<string>().Should().Be("not_found");
        status["port"].Should().BeNull();
        status["sets"]!.AsArray().Should().BeEmpty();
        status["candidates"]!.AsArray().Should().BeEmpty();
    }

    [Fact]
    public async Task Status_counts_the_advertisers_on_the_kernel_live()
    {
        using var host = new ExtensionHost();
        var stick = host.Container.Resolve<BrickController2.Linux.UsbStick.LinuxStickService>();

        var first = stick.TrackKernelAdvertiser();
        var second = stick.TrackKernelAdvertiser();
        (await Run(host, "usb_stick_status"))["devicesOnKernel"]!.GetValue<int>().Should().Be(2);

        first.Dispose();
        first.Dispose();
        (await Run(host, "usb_stick_status"))["devicesOnKernel"]!.GetValue<int>().Should().Be(1, "a second dispose counts nothing");

        second.Dispose();
        (await Run(host, "usb_stick_status"))["devicesOnKernel"]!.GetValue<int>().Should().Be(0);
    }

    [Fact]
    public void The_status_description_says_what_the_two_counters_mean()
    {
        using var host = new ExtensionHost();

        var description = host.Container.Resolve<UsbStickToolSet>().All.Single(t => t.Name == "usb_stick_status").Description;

        description.Should().Contain("devicesOnKernel = advertisers that run on the kernel advertiser right now").And.Contain("a device that retries counts every time");
    }

    [Fact]
    public void The_host_gives_connect_device_the_stick_explainer()
    {
        using var host = new ExtensionHost();

        var explainer = host.Container.Resolve<BrickController2.McpServer.Control.IConnectFailureExplainer>();

        explainer.Should().BeOfType<BrickController2.Linux.Ext.Mcp.LinuxConnectFailureExplainer>();
        using var watch = explainer.Watch();
        watch.Explain().Should().BeNull("nothing was refused in this attempt");
    }

    [Fact]
    public async Task Status_reports_the_set_counts_and_that_the_stick_is_not_full()
    {
        using var host = new ExtensionHost();

        var status = await Run(host, "usb_stick_status");

        status["setsInUse"]!.GetValue<int>().Should().Be(0);
        status["setsTotal"]!.GetValue<int>().Should().Be(0);
        status["full"]!.GetValue<bool>().Should().BeFalse();
        status["devicesWithoutSlot"]!.GetValue<int>().Should().Be(0);
        status["devicesOnKernel"]!.GetValue<int>().Should().Be(0);
    }

    [Fact]
    public async Task SetMode_needs_allow_control_and_stores_the_mode()
    {
        using var host = new ExtensionHost();

        (await Failure(host, "usb_stick_set_mode", """{"mode":"auto"}""")).Should().StartWith("control_disabled");
        Allow(host);
        var status = await Run(host, "usb_stick_set_mode", """{"mode":"auto"}""");
        var again = await Run(host, "usb_stick_status");

        status["mode"]!.GetValue<string>().Should().Be("auto");
        again["mode"]!.GetValue<string>().Should().Be("auto");
        (await Failure(host, "usb_stick_set_mode", """{"mode":"sometimes"}""")).Should().Contain("mode");
        (await Run(host, "usb_stick_set_mode", """{"mode":"off"}"""))["mode"]!.GetValue<string>().Should().Be("off");
    }

    [Fact]
    public async Task SetParams_validates_applies_and_clears_the_host_overrides()
    {
        using var host = new ExtensionHost();
        Allow(host);

        var set = await Run(host, "usb_stick_set_params", """{"intervalUnits":48,"txPowerDbm":3}""");
        var read = await Run(host, "usb_stick_get_params");
        var cleared = await Run(host, "usb_stick_set_params", """{"clear":true}""");

        set["host"]!["intervalUnits"]!.GetValue<int>().Should().Be(48);
        set["restartedSets"]!.GetValue<int>().Should().Be(0);
        read["host"]!["txPowerDbm"]!.GetValue<int>().Should().Be(3);
        read["firmware"].Should().BeNull();
        cleared["host"]!["intervalUnits"].Should().BeNull();
        (await Failure(host, "usb_stick_set_params", """{"intervalUnits":10}""")).Should().Contain("intervalUnits");
        (await Failure(host, "usb_stick_set_params", """{"bogus":1}""")).Should().Contain("bogus");
    }

    [Fact]
    public async Task Stats_reads_host_counters_and_reset_needs_control()
    {
        using var host = new ExtensionHost();

        var stats = await Run(host, "usb_stick_stats");
        (await Failure(host, "usb_stick_stats", """{"reset":true}""")).Should().StartWith("control_disabled");

        stats["host"]!["startCalls"]!.GetValue<long>().Should().Be(0);
        stats["host"]!["roundTripMs"]!["count"]!.GetValue<long>().Should().Be(0);
        (await Failure(host, "usb_stick_stats", """{"firmware":true}""")).Should().StartWith("no_stick");
    }

    [Fact]
    public async Task TestAdvertise_needs_raw_send_and_a_stick()
    {
        using var host = new ExtensionHost();
        var start = """{"action":"start","manufacturerId":65520,"dataHex":"0102030405"}""";

        (await Failure(host, "usb_stick_test_advertise", start)).Should().StartWith("control_disabled");
        Allow(host);
        (await Failure(host, "usb_stick_test_advertise", start)).Should().StartWith("raw_disabled");
        Allow(host, raw: true);
        (await Failure(host, "usb_stick_test_advertise", start)).Should().StartWith("no_stick");
        (await Failure(host, "usb_stick_test_advertise", """{"action":"start","dataHex":"xyz"}""")).Should().Contain("dataHex");
        (await Failure(host, "usb_stick_test_advertise", """{"action":"update","dataHex":"01"}""")).Should().Contain("setId");
        (await Run(host, "usb_stick_test_advertise", """{"action":"stop_all"}"""))["stopped"]!.GetValue<int>().Should().Be(0);
    }

    [Fact]
    public async Task Flash_needs_control_and_an_explicit_confirmation_and_status_is_empty_without_a_job()
    {
        using var host = new ExtensionHost();

        (await Failure(host, "usb_stick_flash", """{"confirm":true,"path":"/tmp/x.bin"}""")).Should().StartWith("control_disabled");
        Allow(host);
        (await Failure(host, "usb_stick_flash", """{"confirm":false,"path":"/tmp/x.bin"}""")).Should().Contain("confirm");
        (await Failure(host, "usb_stick_flash", """{"confirm":true,"path":"/tmp/x.bin","source":"bundled"}""")).Should().Contain("cannot be combined");
        (await Failure(host, "usb_stick_flash", """{"confirm":true,"source":"path"}""")).Should().Contain("needs the argument 'path'");
        (await Failure(host, "usb_stick_flash", """{"confirm":true,"contentBase64":"not base64!"}""")).Should().Contain("base64");
        (await Run(host, "usb_stick_flash_status"))["job"].Should().BeNull();
    }

    [Theory]
    [InlineData("Bundled")]
    [InlineData("latest")]
    [InlineData("")]
    public async Task Flash_with_an_unknown_source_is_an_error_not_the_bundled_image(string source)
    {
        using var world = new StickWorld();
        world.Plug("ttyACM0", StickWorld.NewMac);
        using var host = new ExtensionHost();
        Allow(host);

        (await Failure(host, "usb_stick_flash", $$"""{"confirm":true,"overwriteUnknown":true,"source":"{{source}}"}""")).Should().Contain("Unknown source");
        (await Run(host, "usb_stick_flash_status"))["job"].Should().BeNull("nothing was started");
    }

    [Fact]
    public async Task Flash_refuses_an_unclear_target_before_anything_runs()
    {
        using var world = new StickWorld();
        using var host = new ExtensionHost();
        Allow(host);

        // no stick at all
        (await Failure(host, "usb_stick_flash", """{"confirm":true}""")).Should().StartWith("no_stick");
        world.Plug("ttyACM0", StickWorld.NewMac);
        world.Plug("ttyACM1", StickWorld.OldMac);
        // two sticks and no target, an unknown MAC, an unknown by-id name
        (await Failure(host, "usb_stick_flash", """{"confirm":true}""")).Should().StartWith("target_ambiguous");
        (await Failure(host, "usb_stick_flash", """{"confirm":true,"target":"11:22:33:44:55:66"}""")).Should().StartWith("target_not_found");
        (await Failure(host, "usb_stick_flash", """{"confirm":true,"target":"usb-nothing-if00"}""")).Should().StartWith("target_not_found");
        // a stick that does not answer is never overwritten without the explicit overwriteUnknown confirmation
        (await Failure(host, "usb_stick_flash", """{"confirm":true,"target":"70:af:09:df:54:68"}""")).Should().StartWith("needs_confirmation_overwrite");
        (await Run(host, "usb_stick_flash_status"))["job"].Should().BeNull("no job started for any of the refusals");
    }

    /// <summary>
    /// Posts one tools/call to the running MCP server of the host and returns the status code and the parsed answer (null without a body).
    /// </summary>
    private static async Task<(HttpStatusCode Status, JsonNode? Answer)> CallOverHttp(int port, string? token, string tool, JsonObject arguments)
    {
        var body = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "tools/call",
            ["params"] = new JsonObject { ["name"] = tool, ["arguments"] = arguments },
        }.ToJsonString();
        using var http = new HttpClient { Timeout = System.TimeSpan.FromSeconds(60) };
        var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/mcp") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        var response = await http.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 ? null : JsonNode.Parse(text));
    }

    /// <summary>
    /// A host with the MCP server listening, two plugged (silent) sticks and control allowed.
    /// </summary>
    private static async Task<(ExtensionHost Host, int Port, string Token)> RunningHostAsync()
    {
        var host = new ExtensionHost();
        Allow(host);
        var server = host.Container.Resolve<IMcpServerService>();
        var port = ExtensionHost.FreePort();
        await server.SetPortAsync(port);
        await server.SetEnabledAsync(true);
        return (host, port, server.Token);
    }

    private static JsonObject FlashArguments(byte[] image) => new()
    {
        ["confirm"] = true,
        ["target"] = StickWorld.NewMac,
        ["overwriteUnknown"] = true,
        ["contentBase64"] = System.Convert.ToBase64String(image),
    };

    [Theory]
    [InlineData(0x11000)]
    [InlineData(512 * 1024)]
    [InlineData(StickWorldMax)]
    public async Task Flash_accepts_an_image_up_to_8_MB_as_contentBase64_over_the_real_http_endpoint(int size)
    {
        using var world = new StickWorld();
        world.Plug("ttyACM0", StickWorld.NewMac);
        var (host, port, token) = await RunningHostAsync();
        using var _ = host;

        var (status, answer) = await CallOverHttp(port, token, "usb_stick_flash", FlashArguments(StickWorld.Image(size)));

        status.Should().Be(HttpStatusCode.OK, "an image up to the size the tool names must pass the request limit");
        answer!["result"]!["isError"]?.GetValue<bool>().Should().NotBe(true, answer.ToJsonString());
        // the job exists: the tool accepted the image and handed it to the flasher (esptool itself is a fake that writes nothing)
        (await Run(host, "usb_stick_flash_status"))["target"]!.GetValue<string>().Should().Be(StickWorld.NewMac);
    }

    [Fact]
    public async Task Flash_refuses_an_image_over_8_MB_with_a_clear_tool_error_not_a_transport_error()
    {
        using var world = new StickWorld();
        world.Plug("ttyACM0", StickWorld.NewMac);
        var (host, port, token) = await RunningHostAsync();
        using var _ = host;

        var (status, answer) = await CallOverHttp(port, token, "usb_stick_flash", FlashArguments(StickWorld.Image(StickWorldMax + 1)));

        status.Should().Be(HttpStatusCode.OK);
        answer!["result"]!["isError"]!.GetValue<bool>().Should().BeTrue();
        answer.ToJsonString().Should().Contain("invalid_image").And.Contain("8 MB");
        (await Run(host, "usb_stick_flash_status"))["job"].Should().BeNull();
    }

    /// <summary>
    /// The status of an upload the server refuses without reading it all. The server closes the connection while the client is still
    /// sending a body of several MB, so the client may see a broken pipe instead of the answer; that counts as "no status" (null).
    /// </summary>
    private static async Task<HttpStatusCode?> StatusOrBrokenPipe(int port, string? token, JsonObject arguments)
    {
        try
        {
            return (await CallOverHttp(port, token, "usb_stick_flash", arguments)).Status;
        }
        catch (System.Exception ex) when (ex is HttpRequestException or System.IO.IOException)
        {
            return null;
        }
    }

    [Fact]
    public async Task A_body_beyond_the_upload_limit_is_413_for_an_authorized_client_and_401_without_a_token()
    {
        var (host, port, token) = await RunningHostAsync();
        using var _ = host;
        static JsonObject Huge() => new() { ["contentBase64"] = new string('A', 12 * 1024 * 1024) };

        var authorized = await StatusOrBrokenPipe(port, token, Huge());
        var anonymous = await StatusOrBrokenPipe(port, null, Huge());

        authorized.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        // without a token the body is never read: the answer is 401, or the connection is cut while the client still sends (null)
        (anonymous is null || anonymous == HttpStatusCode.Unauthorized).Should().BeTrue($"the answer was {anonymous}");
    }

    [Fact]
    public async Task Flash_with_a_missing_file_below_tmp_names_the_sandbox_and_a_folder_that_works()
    {
        using var world = new StickWorld();
        world.Plug("ttyACM0", StickWorld.NewMac);
        using var host = new ExtensionHost();
        Allow(host);

        var message = await Failure(host, "usb_stick_flash", $$"""{"confirm":true,"target":"{{StickWorld.NewMac}}","overwriteUnknown":true,"path":"/tmp/not-visible.bin"}""");

        message.Should().Contain("cannot see it").And.Contain("stick-firmware");
    }

    [Fact]
    public async Task Status_lists_every_stick_with_mac_state_and_the_choice()
    {
        using var world = new StickWorld();
        world.Plug("ttyACM0", StickWorld.NewMac);
        world.Plug("ttyACM1", StickWorld.OldMac);
        using var host = new ExtensionHost();

        var status = await Run(host, "usb_stick_status", """{"probeAll":true}""");

        var candidates = status["candidates"]!.AsArray();
        candidates.Select(c => c!["mac"]!.GetValue<string>()).Should().Equal(StickWorld.NewMac, StickWorld.OldMac);
        candidates.Select(c => c!["state"]!.GetValue<string>()).Should().OnlyContain(state => state == "busy" || state == "no_answer");
        candidates.Should().OnlyContain(c => !c!["inUse"]!.GetValue<bool>() && !c["preferred"]!.GetValue<bool>());
        status["preferredStick"].Should().BeNull();
        status["choice"]!.GetValue<string>().Should().Be("automaticmultiple");
        status["chosenStick"]!.GetValue<string>().Should().Be(StickWorld.NewMac); // lowest MAC
    }

    [Fact]
    public async Task SetPreferred_needs_control_stores_and_clears_the_choice()
    {
        using var world = new StickWorld();
        world.Plug("ttyACM0", StickWorld.NewMac);
        world.Plug("ttyACM1", StickWorld.OldMac);
        using var host = new ExtensionHost();

        (await Failure(host, "usb_stick_set_preferred", $$"""{"target":"{{StickWorld.OldMac}}"}""")).Should().StartWith("control_disabled");
        Allow(host);
        (await Failure(host, "usb_stick_set_preferred", "{}")).Should().Contain("exactly one");
        (await Failure(host, "usb_stick_set_preferred", $$"""{"target":"{{StickWorld.OldMac}}","clear":true}""")).Should().Contain("exactly one");
        (await Failure(host, "usb_stick_set_preferred", """{"target":"nonsense"}""")).Should().StartWith("target_not_found");

        var set = await Run(host, "usb_stick_set_preferred", $$"""{"target":"{{StickWorld.OldMac.ToLowerInvariant()}}"}""");
        var byId = await Run(host, "usb_stick_set_preferred", """{"target":"usb-fake-70:AF:09:DF:54:68-if00"}""");
        var cleared = await Run(host, "usb_stick_set_preferred", """{"clear":true}""");

        set["preferredStick"]!.GetValue<string>().Should().Be(StickWorld.OldMac);
        set["candidates"]!.AsArray().Single(c => c!["preferred"]!.GetValue<bool>())!["mac"]!.GetValue<string>().Should().Be(StickWorld.OldMac);
        set["choice"]!.GetValue<string>().Should().Be("pinned");
        byId["preferredStick"]!.GetValue<string>().Should().Be(StickWorld.NewMac);
        cleared["preferredStick"].Should().BeNull();
    }

    [Fact]
    public async Task SetPreferred_accepts_a_stick_that_is_not_plugged_in_and_says_so()
    {
        using var world = new StickWorld();
        world.Plug("ttyACM0", StickWorld.NewMac);
        using var host = new ExtensionHost();
        Allow(host);

        var status = await Run(host, "usb_stick_set_preferred", $$"""{"target":"{{StickWorld.OldMac}}"}""");

        status["choice"]!.GetValue<string>().Should().Be("pinnedmissing");
        status["state"]!.GetValue<string>().Should().Be("not_found");
    }

    [Fact]
    public async Task Firmware_tool_reports_the_bundled_image_and_the_sticks_without_asking_github()
    {
        using var world = new StickWorld();
        world.Plug("ttyACM0", StickWorld.NewMac);
        using var host = new ExtensionHost();

        var answer = await Run(host, "usb_stick_firmware");

        answer["bundled"]!["version"]!.GetValue<string>().Should().Be("0.4.0");
        answer["bundled"]!["sourceCommit"]!.GetValue<string>().Should().Be("4342d39");
        answer["release"].Should().BeNull("the release is only asked on request");
        answer["newest"]!.GetValue<string>().Should().Be("0.4.0");
        answer["newestSource"]!.GetValue<string>().Should().Be("bundled");
        var stick = answer["sticks"]!.AsArray().Single()!;
        stick["mac"]!.GetValue<string>().Should().Be(StickWorld.NewMac);
        stick["updateAvailable"]!.GetValue<bool>().Should().BeFalse("an unknown stick gets install, not update");
    }

    [Fact]
    public async Task Firmware_tuning_tools_report_a_missing_stick_and_validate_ranges()
    {
        using var host = new ExtensionHost();

        (await Failure(host, "usb_stick_get_firmware_tuning")).Should().StartWith("no_stick");
        (await Failure(host, "usb_stick_set_firmware_tuning", """{"chanMap":2}""")).Should().StartWith("control_disabled");
        Allow(host);
        (await Failure(host, "usb_stick_set_firmware_tuning", """{"chanMap":8}""")).Should().Contain("chanMap");
        (await Failure(host, "usb_stick_set_firmware_tuning", """{"chanMap":2}""")).Should().StartWith("no_stick");
    }

    [Fact]
    public async Task Set_firmware_tuning_offers_the_shaper_keys_but_not_the_read_only_state()
    {
        using var host = new ExtensionHost();
        var tool = host.Container.Resolve<IEnumerable<IMcpTool>>().Single(t => t.Name == "usb_stick_set_firmware_tuning");

        var properties = tool.CreateInputSchema()["properties"]!.AsObject().Select(p => p.Key).ToList();

        properties.Should().Contain(["chanMap", "intervalSpread", "updateMode", "shaperMode", "slotEvents", "minSends", "maxAgeMs"]);
        properties.Should().NotContain("shaperState");
        Allow(host);
        (await Failure(host, "usb_stick_set_firmware_tuning", """{"shaperMode":3}""")).Should().Contain("shaperMode");
        (await Failure(host, "usb_stick_set_firmware_tuning", """{"slotEvents":4}""")).Should().StartWith("no_stick");
    }

    [Fact]
    public async Task Status_without_a_stick_has_no_limits_and_no_shaper_flags()
    {
        using var host = new ExtensionHost();

        var status = await Run(host, "usb_stick_status");

        status["limits"].Should().BeNull();
        status["shaperFlags"].Should().BeNull();
    }

    [Fact]
    public async Task Reset_without_a_stick_answers_the_status()
    {
        using var host = new ExtensionHost();
        Allow(host);

        var status = await Run(host, "usb_stick_reset");

        status["state"]!.GetValue<string>().Should().Be("not_found");
    }
}
