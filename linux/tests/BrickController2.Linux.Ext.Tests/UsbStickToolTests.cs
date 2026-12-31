// Tests of the usb_stick_* MCP tools in the composed host (no stick plugged in: the host has no ttyACM device with the stick identity).
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using BrickController2.Linux.Ext.UsbStick;
using BrickController2.McpServer.Control.Settings;
using BrickController2.McpServer.Protocol;
using FluentAssertions;
using Xunit;

namespace BrickController2.Linux.Ext.Tests;

public sealed class UsbStickToolTests
{
    private static readonly string[] ExpectedNames =
    [
        "usb_stick_status", "usb_stick_set_mode", "usb_stick_get_params", "usb_stick_set_params", "usb_stick_stats", "usb_stick_test_advertise",
        "usb_stick_reset", "usb_stick_flash", "usb_stick_flash_status", "usb_stick_get_firmware_tuning", "usb_stick_set_firmware_tuning",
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
        (await Failure(host, "usb_stick_flash", """{"confirm":true}""")).Should().StartWith("invalid_argument");
        (await Run(host, "usb_stick_flash_status"))["job"].Should().BeNull();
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
