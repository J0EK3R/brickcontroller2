// UsbStickToolSet: the MCP tools usb_stick_* for the optional USB advertiser stick of the Linux host.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.Linux.UsbStick;
using BrickController2.McpServer.Control;
using BrickController2.McpServer.Control.Tools;
using BrickController2.McpServer.Protocol;
using BrickController2.McpServer.Tools;

namespace BrickController2.Linux.Ext.UsbStick;

/// <summary>
/// Builds the stick tools on top of <see cref="LinuxStickService"/>, <see cref="StickFlasher"/> and <see cref="StickFirmwareFeatures"/>.
/// Reading tools work always; everything that changes the stick or the setting needs "allow control", sending test telegrams needs
/// "allow raw send" as well (arbitrary manufacturer data), and flashing additionally needs <c>confirm: true</c>.
/// </summary>
public sealed class UsbStickToolSet
{
    /// <summary>
    /// Largest image the tool accepts in bytes (the flash of the stick is 8 MB; the image of the package is about 0.5 MB).
    /// </summary>
    public const int MaxImageBytes = StickImageValidator.MaxBytes;

    /// <summary>
    /// Longest <c>contentBase64</c> text: the base64 form of the largest image (four characters per three bytes).
    /// </summary>
    public const int MaxContentBase64Chars = (MaxImageBytes + 2) / 3 * 4;

    /// <summary>
    /// Largest MCP request body of the Linux host: the longest <c>contentBase64</c> text plus 64 KB for the JSON around it. Only requests with a valid
    /// token may use it; the apps keep the default of 64 KB.
    /// </summary>
    public const int MaxRequestBodyBytes = MaxContentBase64Chars + 64 * 1024;

    private static readonly string[] Modes = ["off", "auto", "only"];
    private static readonly string[] Pdus = ["ind", "scan", "nonconn"];
    private static readonly string[] Sources = ["bundled", "release", "path", "url", "contentBase64"];
    private readonly LinuxStickService _stick;
    private readonly StickFlasher _flasher;
    private readonly StickFirmwareFeatures _firmware;
    private readonly ControlGate _gate;

    /// <summary>
    /// Creates the set.
    /// </summary>
    /// <param name="stick">The stick service.</param>
    /// <param name="flasher">The firmware flasher.</param>
    /// <param name="firmware">Statistics and tuning of protocol 1.2.</param>
    /// <param name="gate">Policy gate.</param>
    public UsbStickToolSet(LinuxStickService stick, StickFlasher flasher, StickFirmwareFeatures firmware, ControlGate gate)
    {
        _stick = stick;
        _flasher = flasher;
        _firmware = firmware;
        _gate = gate;
    }

    /// <summary>
    /// Number of tools in <see cref="All"/>.
    /// </summary>
    public const int ToolCount = 13;

    /// <summary>
    /// All tools of the set, in the order of the documentation. Built once.
    /// </summary>
    public IReadOnlyList<UsbStickTool> All => _all ??=
    [
        Status, SetMode, GetParams, SetParams, Stats, TestAdvertise, Reset, Flash, FlashStatus, GetFirmwareTuning, SetFirmwareTuning, Firmware, SetPreferred,
    ];

    private IReadOnlyList<UsbStickTool>? _all;

    /// <summary>

    /// usb_stick_status.

    /// </summary>
    public UsbStickTool Status => new(
        "usb_stick_status",
        "State of the optional USB advertiser stick of this Linux host: mode (off, auto, only), state (not_found, connected, idle, lost, incompatible), port, firmware and protocol version, limits (sets, intervals), the sets in use (setsInUse of setsTotal; full = every set is leased; devicesWithoutSlot = requests refused for lack of a set since a set was released last (a device that retries counts every time; mode auto: the device then runs on the kernel advertiser, mode only: it cannot connect), devicesOnKernel = advertisers that run on the kernel advertiser right now, whatever the reason; a live count that follows connect, disconnect, reconnect to the stick, mode changes and the loss of the stick, one advertiser per device type) and the serial devices that look like a stick. Every candidate carries mac, firmware, protocol, state (unknown, in_use, bc2_firmware, incompatible, no_answer, busy, flashing), inUse and preferred; preferredStick is the MAC chosen for advertising (null = none, then the lowest MAC that answers is used). 'probe' opens the port of the stick in use and asks it (also with mode off); 'probeAll' also asks every stick that is not in use (one at a time; never the stick in use, never one that is being flashed).",
        true,
        ControlSchema.Object(
            [],
            ("probe", ControlSchema.Boolean("Open the port and ask the stick before answering.", false)),
            ("probeAll", ControlSchema.Boolean("Also ask the sticks that are not in use who they are (HELLO), so mac / firmware / state of every candidate are current.", false))),
        ["probe", "probeAll"],
        async (args, ct) =>
        {
            if (args.GetBool("probe", false))
            {
                await _stick.EnsureConnectedAsync(forceProbe: true, ct).ConfigureAwait(false);
            }

            if (args.GetBool("probeAll", false))
            {
                await _stick.RefreshSticksAsync(ct).ConfigureAwait(false);
            }

            return Describe();
        });

    /// <summary>

    /// usb_stick_set_mode.

    /// </summary>
    public UsbStickTool SetMode => new(
        "usb_stick_set_mode",
        "Sets the USB advertiser mode (needs 'allow control'): off = kernel advertiser only (default), auto = stick if present, kernel advertiser otherwise, only = stick or nothing. The setting is stored. Devices that already advertise keep their advertiser until they reconnect.",
        false,
        ControlSchema.Object(["mode"], ("mode", Schema.String("New mode.", Modes))),
        ["mode"],
        (args, _) =>
        {
            _gate.RequireControl();
            _stick.Mode = LinuxUsbAdvertiserModes.TryParse(args.GetRequiredString("mode"), out var mode) ? mode : throw new McpArgumentException("Argument 'mode' must be off, auto or only.");
            return Task.FromResult(Describe());
        });

    /// <summary>

    /// usb_stick_get_params.

    /// </summary>
    public UsbStickTool GetParams => new(
        "usb_stick_get_params",
        "Parameters that apply to the sets the host starts on the stick: 'host' = overrides of interval (0.625 ms units, 32..16384) and TX power (dBm) that replace what the devices ask for (null = no override), 'limits' of the firmware, and, when the firmware speaks protocol 1.2, 'firmware' = its tuning values (chanMap, intervalSpread, updateMode and, with protocol 1.3, the shaper keys incl. shaperState).",
        true,
        ControlSchema.Object([]),
        [],
        async (_, _) =>
        {
            var answer = new JsonObject { ["host"] = DescribeTuning(_stick.Tuning), ["limits"] = DescribeCapabilities(_stick.GetStatus().Capabilities) };
            answer["firmware"] = await ReadFirmwareTuningAsync().ConfigureAwait(false);
            return answer;
        });

    /// <summary>

    /// usb_stick_set_params.

    /// </summary>
    public UsbStickTool SetParams => new(
        "usb_stick_set_params",
        "Changes the host overrides of the sets on the stick (needs 'allow control'): intervalUnits (32..16384, 0.625 ms units) and txPowerDbm replace what the devices request; clear removes both overrides. restartSets (default true) stops and starts the running device sets so the values take effect; persist stores them over a restart of the host.",
        false,
        ControlSchema.Object(
            [],
            ("intervalUnits", ControlSchema.Integer("Advertising interval override in 0.625 ms units.", 32, 16384)),
            ("txPowerDbm", ControlSchema.Integer("TX power override in dBm.", -127, 20)),
            ("clear", ControlSchema.Boolean("Remove both overrides before applying the other arguments.", false)),
            ("restartSets", ControlSchema.Boolean("Restart the running device sets afterwards.", true)),
            ("persist", ControlSchema.Boolean("Keep the overrides over a restart of the host.", false))),
        ["intervalUnits", "txPowerDbm", "clear", "restartSets", "persist"],
        async (args, _) =>
        {
            _gate.RequireControl();
            var current = args.GetBool("clear", false) ? new StickTuning() : _stick.Tuning;
            var tuning = current with
            {
                IntervalUnits = args.Has("intervalUnits") ? (ushort)args.GetInt("intervalUnits", 0, 32, 16384) : current.IntervalUnits,
                TxPowerDbm = args.Has("txPowerDbm") ? (sbyte)args.GetInt("txPowerDbm", 0, -127, 20) : current.TxPowerDbm,
            };
            if (_stick.SetTuning(tuning, args.GetBool("persist", false)) is { } problem)
            {
                throw new McpArgumentException(problem);
            }

            var restarted = args.GetBool("restartSets", true) ? await _stick.RestartDevicesAsync().ConfigureAwait(false) : 0;
            return new JsonObject { ["host"] = DescribeTuning(_stick.Tuning), ["restartedSets"] = restarted };
        });

    /// <summary>

    /// usb_stick_stats.

    /// </summary>
    public UsbStickTool Stats => new(
        "usb_stick_stats",
        "Latency and error figures of the stick: host side (SET_START / SET_UPDATE round trips min/avg/max/p95 in ms, failed requests, losses, reconnects; processing time of the stick for the telegrams of usb_stick_test_advertise), optionally 'sample' (asks the stick: running sets, parse errors, uptime) and, with protocol 1.2, 'firmware' (its own counters: frames, update processing time, BLE errors; with protocol 1.3 also shaperSlots, shaperCompletes, shaperSlotTimeouts, shaperGapMsMax, shaperStopLate and slotsMinusCompletes). 'reset' zeroes the host counters (and with firmware=true those of the firmware) after reading and needs 'allow control'.",
        false,
        ControlSchema.Object(
            [],
            ("sample", ControlSchema.Boolean("Ask the stick for its status now.", false)),
            ("firmware", ControlSchema.Boolean("Include the counters of the firmware (protocol 1.2).", false)),
            ("reset", ControlSchema.Boolean("Zero the counters after reading.", false))),
        ["sample", "firmware", "reset"],
        async (args, _) =>
        {
            var reset = args.GetBool("reset", false);
            if (reset)
            {
                _gate.RequireControl();
            }

            var answer = new JsonObject { ["host"] = DescribeStatistics(_stick.Statistics.Snapshot(reset)) };
            if (args.GetBool("sample", false))
            {
                var sample = await _stick.SampleAsync().ConfigureAwait(false);
                answer["sample"] = sample is null ? null : new JsonObject { ["advertising"] = sample.Advertising, ["activeMask"] = sample.ActiveMask, ["parseErrors"] = sample.ParseErrors, ["uptimeMs"] = sample.UptimeMs };
            }

            if (args.GetBool("firmware", false))
            {
                answer["firmware"] = DescribeFirmwareStats(await _firmware.GetStatsAsync(reset).ConfigureAwait(false));
            }

            return answer;
        });

    /// <summary>

    /// usb_stick_test_advertise.

    /// </summary>
    public UsbStickTool TestAdvertise => new(
        "usb_stick_test_advertise",
        "Advertises a test telegram through the stick without a device (needs 'allow control' and 'allow raw send'); for measuring latency and for sniffer comparisons. action=start (manufacturerId, dataHex, optional intervalUnits, txPowerDbm, pdu ind|scan|nonconn, flagsAd, durationMs) answers the set id, the TX power the stick applied and the round trip; action=update changes the data of a running set and answers the processing time of the stick in microseconds; action=stop / stop_all end them. Test sets stop by themselves after durationMs and when the stick is lost.",
        false,
        ControlSchema.Object(
            ["action"],
            ("action", Schema.String("What to do.", "start", "update", "stop", "stop_all")),
            ("setId", ControlSchema.Integer("Set id (update, stop).", 0, 31)),
            ("manufacturerId", ControlSchema.Integer("Manufacturer id (company identifier) of the telegram.", 0, 65535, 0xFFF0)),
            ("dataHex", Schema.String("Manufacturer data as hex string (up to 24 bytes with flags, 27 without).")),
            ("intervalUnits", ControlSchema.Integer("Advertising interval in 0.625 ms units.", 32, 16384, 32)),
            ("txPowerDbm", ControlSchema.Integer("TX power in dBm.", -127, 20)),
            ("pdu", Schema.String("Advertising PDU type.", Pdus)),
            ("flagsAd", ControlSchema.Boolean("Add the AD flags field.", true)),
            ("durationMs", ControlSchema.Integer("Stop the test set after this time.", 100, 3600000))),
        ["action", "setId", "manufacturerId", "dataHex", "intervalUnits", "txPowerDbm", "pdu", "flagsAd", "durationMs"],
        async (args, _) =>
        {
            _gate.RequireRaw();
            var test = _stick.TestAdvertiser;
            switch (args.GetRequiredString("action"))
            {
                case "start":
                    var start = new StickTestStart(
                        (ushort)args.GetInt("manufacturerId", 0xFFF0, 0, 65535),
                        ParseHex(args.GetString("dataHex") ?? throw new McpArgumentException("Argument 'dataHex' is required for start.")),
                        args.Has("intervalUnits") ? (ushort)args.GetInt("intervalUnits", 32, 32, 16384) : null,
                        args.Has("txPowerDbm") ? (sbyte)args.GetInt("txPowerDbm", 0, -127, 20) : null,
                        Array.IndexOf(Pdus, args.GetString("pdu") ?? "ind"),
                        args.GetBool("flagsAd", true),
                        args.Has("durationMs") ? args.GetInt("durationMs", 0, 100, 3600000) : null);
                    return DescribeResult(await test.StartAsync(start).ConfigureAwait(false));
                case "update":
                    return DescribeResult(await test.UpdateAsync(
                        SetIdOf(args),
                        (ushort)args.GetInt("manufacturerId", 0xFFF0, 0, 65535),
                        ParseHex(args.GetString("dataHex") ?? throw new McpArgumentException("Argument 'dataHex' is required for update."))).ConfigureAwait(false));
                case "stop":
                    await test.StopAsync(SetIdOf(args)).ConfigureAwait(false);
                    return new JsonObject { ["stopped"] = 1 };
                case "stop_all":
                    return new JsonObject { ["stopped"] = await test.StopAllAsync().ConfigureAwait(false) };
                default:
                    throw new McpArgumentException("Argument 'action' must be start, update, stop or stop_all.");
            }
        });

    /// <summary>

    /// usb_stick_reset.

    /// </summary>
    public UsbStickTool Reset => new(
        "usb_stick_reset",
        "Starts a fresh session with the stick (needs 'allow control'): test sets stop, the port is closed and opened again, HELLO is sent (that also restores the firmware defaults of protocol 1.2 tuning). Refused while devices of the host advertise through the stick.",
        false,
        ControlSchema.Object([]),
        [],
        async (_, ct) =>
        {
            _gate.RequireControl();
            try
            {
                await _stick.ReplaceConnectionAsync().ConfigureAwait(false);
            }
            catch (InvalidOperationException ex)
            {
                throw new StickToolException("sets_in_use", ex.Message);
            }

            await _stick.EnsureConnectedAsync(forceProbe: true, ct).ConfigureAwait(false);
            return Describe();
        });

    /// <summary>
    /// usb_stick_flash.
    /// </summary>
    public UsbStickTool Flash => new(
        "usb_stick_flash",
        "Writes a merged firmware image (flash offset 0x0) to ONE chosen stick with esptool (needs 'allow control' and confirm=true). target = MAC address (or by-id name) of the stick; required when more than one stick is plugged in. source = bundled (default: the image shipped with the host), release (newest GitHub release, needs a checksum) or path / url / contentBase64 (an own file; giving one of them implies it); sha256 verifies the image. path must be readable by the service: it runs sandboxed with its own empty /tmp and without /home, so use <data folder>/stick-firmware/ (/var/lib/brickcontroller2/stick-firmware/) or /opt/brickcontroller2/... or contentBase64 (image up to 8 MB; the MCP request of this host may be up to about 11 MB, only with a valid token). A stick that does not run BC2 firmware, and an image that is not a BC2 image, need overwriteUnknown=true. Before writing esptool checks chip (ESP32-S3), MAC (must be the target) and flash size; only the re-appearance of the SAME MAC counts afterwards. A stick other than the one in use is flashed without touching the connection of the host; the stick in use must not be used by devices. The job runs in the background: poll usb_stick_flash_status. Needs esptool (install-linux.sh --with-stick-tools).",
        false,
        ControlSchema.Object(
            ["confirm"],
            ("confirm", ControlSchema.Boolean("Must be true: flashing replaces the firmware of the stick.", false)),
            ("target", Schema.String("MAC address (70:AF:09:DF:54:68) or by-id name of the stick to flash; required with more than one stick.")),
            ("source", Schema.String("Where the image comes from; default bundled.", Sources)),
            ("overwriteUnknown", ControlSchema.Boolean("Confirm that a stick without BC2 firmware, or an image that is not a BC2 image, may be written.", false)),
            ("path", Schema.String("Image file on the host.")),
            ("url", Schema.String("https URL of the image.")),
            ("contentBase64", Schema.String("The image itself, base64 (the image up to 8 MB, the text up to about 11.2 million characters).")),
            ("sha256", Schema.String("Expected SHA-256 of the image as hex.")),
            ("baud", ControlSchema.Integer("Flash baud rate.", 115200, 2000000, 460800))),
        ["confirm", "target", "source", "overwriteUnknown", "path", "url", "contentBase64", "sha256", "baud"],
        async (args, _) =>
        {
            _gate.RequireControl();
            if (!args.GetBool("confirm", false))
            {
                throw new McpArgumentException("Flashing replaces the firmware of the stick: pass confirm=true.");
            }

            return DescribeJob(await _flasher.StartAsync(ReadFlashRequest(args)).ConfigureAwait(false));
        });

    /// <summary>
    /// Reads the arguments of usb_stick_flash into a request. An unknown source is refused. An own file (path, url, contentBase64) implies the source "file"; naming
    /// a source and giving a file of another kind is refused.
    /// </summary>
    private static StickFlashRequest ReadFlashRequest(ControlArgs args)
    {
        var path = args.GetString("path");
        var url = args.GetString("url");
        var contentText = args.GetString("contentBase64");
        var source = args.GetString("source");
        var fileGiven = path is not null || url is not null || contentText is not null;
        if (source is not null && !Sources.Contains(source))
        {
            // a typo must never fall back to the bundled image silently
            throw new McpArgumentException($"Unknown source '{source}'. Use one of: {string.Join(", ", Sources)}.");
        }

        if (source is "path" or "url" or "contentBase64" && !(source == "path" ? path is not null : source == "url" ? url is not null : contentText is not null))
        {
            throw new McpArgumentException($"source '{source}' needs the argument '{source}'.");
        }

        if (fileGiven && source is "bundled" or "release")
        {
            throw new McpArgumentException($"source '{source}' cannot be combined with an own file (path, url or contentBase64).");
        }

        if (contentText is { Length: > MaxContentBase64Chars })
        {
            throw new McpArgumentException($"Argument 'contentBase64' is too long: the image may be at most {MaxImageBytes / 1024 / 1024} MB.");
        }

        byte[]? content;
        try
        {
            content = contentText is null ? null : Convert.FromBase64String(contentText);
        }
        catch (FormatException)
        {
            throw new McpArgumentException("Argument 'contentBase64' is not valid base64.");
        }

        return new StickFlashRequest(
            path,
            url,
            content,
            args.GetString("sha256"),
            args.GetInt("baud", 460800, 115200, 2000000),
            Target: args.GetString("target"),
            OverwriteUnknown: args.GetBool("overwriteUnknown", false),
            Origin: fileGiven ? StickImageOrigin.File : source == "release" ? StickImageOrigin.Release : StickImageOrigin.Bundled);
    }

    /// <summary>

    /// usb_stick_flash_status.

    /// </summary>
    public UsbStickTool FlashStatus => new(
        "usb_stick_flash_status",
        "State of a flash job (newest job without jobId): state (queued, running, done, failed), phase (resolving, prechecking, writing, waiting, verifying, done, failed), percent of the write, target (MAC), imageVersion and imageOrigin, error text and errorCode, firmware before and after, the last lines of the esptool output.",
        true,
        ControlSchema.Object([], ("jobId", Schema.String("Job id from usb_stick_flash."))),
        ["jobId"],
        (args, _) => Task.FromResult(_flasher.GetJob(args.GetString("jobId")) is { } job ? DescribeJob(job) : new JsonObject { ["job"] = null }));

    /// <summary>

    /// usb_stick_get_firmware_tuning.

    /// </summary>
    public UsbStickTool GetFirmwareTuning => new(
        "usb_stick_get_firmware_tuning",
        "Reads the tuning values of the stick firmware (protocol 1.2): chanMap (1..7, bit0 = channel 37, bit1 = 38, bit2 = 39), intervalSpread (0..1024, 0.625 ms units added to the interval of sets started afterwards), updateMode (0 = update in place, 1 = restart the set on every update); with protocol 1.3 also the shaper keys shaperMode (0 off, 1 automatic above 5 sets, 2 always shaped), slotEvents (1..8), minSends (1..16), maxAgeMs (50..5000) and the read-only shaperState (0 = direct, 1 = shaped; shaperStateName gives the word). Answers not_supported with older firmware.",
        true,
        ControlSchema.Object([]),
        [],
        async (_, _) => await ReadFirmwareTuningAsync(throwIfUnsupported: true).ConfigureAwait(false) ?? new JsonObject());

    /// <summary>

    /// usb_stick_set_firmware_tuning.

    /// </summary>
    public UsbStickTool SetFirmwareTuning => new(
        "usb_stick_set_firmware_tuning",
        "Changes tuning values of the stick firmware (protocol 1.2, needs 'allow control'): chanMap, intervalSpread (apply to sets started afterwards: restart them with usb_stick_set_params restartSets), updateMode and, with protocol 1.3, the shaper keys shaperMode, slotEvents, minSends, maxAgeMs (shaperState is read only). The values are volatile: a new session (replug, keep-alive loss, usb_stick_reset) restores the firmware defaults. Answers the values the firmware applied.",
        false,
        ControlSchema.Object(
            [],
            ("chanMap", ControlSchema.Integer("Advertising channels, bit0 = 37, bit1 = 38, bit2 = 39.", 1, 7, 7)),
            ("intervalSpread", ControlSchema.Integer("Added to the interval of sets started afterwards (0.625 ms units).", 0, 1024, 0)),
            ("updateMode", ControlSchema.Integer("0 = update in place, 1 = restart the set on every update.", 0, 1, 0)),
            ("shaperMode", ControlSchema.Integer("Protocol 1.3: 0 = shaper off, 1 = automatic (shaped above 5 sets), 2 = always shaped.", 0, 2, 1)),
            ("slotEvents", ControlSchema.Integer("Protocol 1.3: advertising events per shaper slot.", 1, 8, 2)),
            ("minSends", ControlSchema.Integer("Protocol 1.3: events every new value must be confirmed on air.", 1, 16, 3)),
            ("maxAgeMs", ControlSchema.Integer("Protocol 1.3: an unchanged set not served for this long gets priority.", 50, 5000, 400))),
        ["chanMap", "intervalSpread", "updateMode", "shaperMode", "slotEvents", "minSends", "maxAgeMs"],
        async (args, _) =>
        {
            _gate.RequireControl();
            var applied = new JsonObject();
            foreach (var (name, limits) in StickFirmwareCodec.Keys)
            {
                // shaperState is read only and not part of the schema
                if (name != StickFirmwareCodec.ReadOnlyKey && args.Has(name))
                {
                    applied[name] = await _firmware.SetTuningAsync(name, args.GetInt(name, limits.Default, limits.Min, limits.Max)).ConfigureAwait(false);
                }
            }

            return applied;
        });

    /// <summary>
    /// usb_stick_firmware.
    /// </summary>
    public UsbStickTool Firmware => new(
        "usb_stick_firmware",
        "Read only: the firmware images that can be installed and the firmware every stick runs. bundled = the image shipped with the host (version, protocol, sha256, sourceCommit); release = the result of the last release check (checkRelease:true asks GitHub now: timeout 10 s, offline is a message, a release without checksum is shown but installable=false); newest = highest plain version among the bundled image and an installable release; sticks = every candidate with mac, port, state, firmware and updateAvailable (a stick gets an update only when it runs a plain version lower than newest, never a downgrade). The state of sticks that were not asked yet is 'unknown': call usb_stick_status with probeAll:true first.",
        true,
        ControlSchema.Object([], ("checkRelease", ControlSchema.Boolean("Ask GitHub for the newest release now (never done in the background).", false))),
        ["checkRelease"],
        async (args, ct) =>
        {
            if (args.GetBool("checkRelease", false))
            {
                await _flasher.Catalog.CheckReleaseAsync(ct).ConfigureAwait(false);
            }

            return DescribeFirmware();
        });

    /// <summary>
    /// usb_stick_set_preferred.
    /// </summary>
    public UsbStickTool SetPreferred => new(
        "usb_stick_set_preferred",
        "Chooses the stick BC2 advertises through (needs 'allow control'): target = MAC address (it need not be plugged in) or by-id name of a plugged in stick; clear:true removes the choice. With a choice ONLY that stick is opened by the advertiser path (none plugged in = no stick, the kernel advertiser in mode auto); without one the sticks are tried in the order of their MAC. Stored over restarts, the connection is replaced; refused while devices of the host advertise through the stick (sets_in_use).",
        false,
        ControlSchema.Object(
            [],
            ("target", Schema.String("MAC address or by-id name of the stick.")),
            ("clear", ControlSchema.Boolean("Remove the choice.", false))),
        ["target", "clear"],
        async (args, _) =>
        {
            _gate.RequireControl();
            var clear = args.GetBool("clear", false);
            var target = args.GetString("target");
            if (clear == (target is not null))
            {
                throw new McpArgumentException("Give exactly one of 'target' and 'clear'.");
            }

            await _stick.SetPreferredAsync(clear ? null : ResolvePreferred(target!)).ConfigureAwait(false);
            return Describe();
        });

    /// <summary>
    /// A MAC address is taken as it is (the stick may be plugged in later); a by-id name must belong to a stick that is plugged in now.
    /// </summary>
    private string ResolvePreferred(string target)
        => StickSelection.NormalizeMac(target) ?? StickFlasher.ResolveTarget(_stick.GetStatus().Candidates, target).Serial!;

    /// <summary>
    /// The answer of usb_stick_firmware.
    /// </summary>
    private JsonObject DescribeFirmware()
    {
        var catalog = _flasher.Catalog;
        var bundled = catalog.ReadBundled(out var problem);
        var check = catalog.LastCheck;
        var newest = catalog.NewestVersion(out var newestSource);
        var sticks = new JsonArray();
        foreach (var stick in _stick.GetStatus().Sticks ?? [])
        {
            sticks.Add(new JsonObject
            {
                ["mac"] = stick.Mac, ["port"] = stick.Candidate.Port, ["state"] = StateName(stick.State), ["firmware"] = stick.Firmware,
                ["protocol"] = stick.Protocol, ["preferred"] = stick.Preferred,
                ["updateAvailable"] = stick.State is StickCandidateState.InUse or StickCandidateState.Bc2Firmware && StickFirmwareCatalog.IsUpdate(stick.Firmware, newest),
            });
        }

        return new JsonObject
        {
            ["bundled"] = bundled is null ? null : new JsonObject
            {
                ["version"] = bundled.Version, ["protocol"] = bundled.Protocol, ["sha256"] = bundled.Sha256, ["sourceCommit"] = bundled.SourceCommit, ["flashSize"] = bundled.FlashSize,
            },
            ["bundledProblem"] = problem,
            ["release"] = check is null ? null : new JsonObject
            {
                ["code"] = check.Code, ["message"] = check.Message, ["checkedAt"] = check.CheckedAt.ToString("O", CultureInfo.InvariantCulture),
                ["tag"] = check.Image?.Tag, ["asset"] = check.Image?.AssetName, ["installable"] = check.HasInstallableImage,
            },
            ["newest"] = newest?.ToString(),
            ["newestSource"] = newest is null ? null : newestSource.ToString().ToLowerInvariant(),
            ["preferredStick"] = _stick.PreferredId,
            ["sticks"] = sticks,
        };
    }

    // The state of a stick as the lower case name with underscores the tools use.
    private static string StateName(StickCandidateState state) => state switch
    {
        StickCandidateState.InUse => "in_use",
        StickCandidateState.Bc2Firmware => "bc2_firmware",
        StickCandidateState.NoAnswer => "no_answer",
        _ => state.ToString().ToLowerInvariant(),
    };

    // The status answer shared by status, set_mode and reset.
    private JsonObject Describe()
    {
        var s = _stick.GetStatus();
        var sets = new JsonArray();
        foreach (var set in s.Sets)
        {
            sets.Add(new JsonObject
            {
                ["setId"] = (int)set.SetId, ["owner"] = set.Owner, ["intervalUnits"] = (int)set.IntervalUnits, ["txPowerDbm"] = (int)set.TxPowerDbm,
                ["manufacturerId"] = (int)set.ManufacturerId, ["dataLength"] = set.DataLength, ["running"] = set.Running,
            });
        }

        var candidates = new JsonArray();
        foreach (var c in s.Candidates)
        {
            var info = s.Sticks?.FirstOrDefault(i => i.Candidate.Port == c.Port);
            candidates.Add(new JsonObject
            {
                ["port"] = c.Port, ["byId"] = c.ById, ["vid"] = c.Vid, ["pid"] = c.Pid, ["serial"] = c.Serial,
                ["mac"] = info?.Mac, ["firmware"] = info?.Firmware, ["protocol"] = info?.Protocol,
                ["state"] = StateName(info?.State ?? StickCandidateState.Unknown),
                ["inUse"] = info?.State == StickCandidateState.InUse, ["preferred"] = info?.Preferred ?? false,
            });
        }

        return new JsonObject
        {
            ["mode"] = LinuxUsbAdvertiserModes.ToText(s.Mode),
            ["state"] = s.State,
            ["port"] = s.Port,
            ["byId"] = s.ById,
            ["firmware"] = s.Firmware,
            ["protocol"] = s.Protocol,
            ["deviceId"] = s.DeviceId,
            ["firmwareTuning"] = _firmware.Supported,
            ["limits"] = DescribeCapabilities(s.Capabilities),
            ["shaperFlags"] = s.Capabilities?.ShaperFlags,
            ["devices"] = _stick.DeviceCount,
            ["sets"] = sets,
            ["setsInUse"] = s.SetsInUse,
            ["setsTotal"] = s.SetsTotal,
            ["full"] = s.Full,
            ["devicesWithoutSlot"] = s.DevicesWithoutSlot,
            // live count of the advertisers on the kernel advertiser (not derived from the refusals, which reset on a release)
            ["devicesOnKernel"] = s.KernelAdvertisers,
            ["preferredStick"] = s.PreferredId,
            ["choice"] = s.Choice.ToString().ToLowerInvariant(),
            ["chosenStick"] = s.ChosenId,
            ["candidates"] = candidates,
        };
    }

    private static JsonObject? DescribeCapabilities(StickCapabilities? c) => c is null
        ? null
        : new JsonObject
        {
            ["maxSets"] = c.MaxSets, ["minIntervalUnits"] = c.MinIntervalUnits, ["maxIntervalUnits"] = c.MaxIntervalUnits, ["keepAliveMs"] = c.KeepAliveMs,
            ["maxDataWithFlags"] = c.MaxDataWithFlags, ["maxDataNoFlags"] = c.MaxDataNoFlags,
            // protocol 1.3: set ids the host may use (virtual sets), what the stick reported about them
            ["usableSets"] = c.UsableSets > 0 ? c.UsableSets : c.MaxSets, ["maxVirtualSets"] = c.MaxVirtualSets, ["physicalSets"] = c.PhysicalSets,
        };

    private static JsonObject DescribeTuning(StickTuning t) => new() { ["intervalUnits"] = (int?)t.IntervalUnits, ["txPowerDbm"] = (int?)t.TxPowerDbm };

    // Firmware tuning values; null when the firmware cannot tell (unless the caller wants the error).
    private async Task<JsonObject?> ReadFirmwareTuningAsync(bool throwIfUnsupported = false)
    {
        try
        {
            var values = new JsonObject();
            foreach (var name in StickFirmwareCodec.Keys.Keys)
            {
                try
                {
                    values[name] = await _firmware.GetTuningAsync(name).ConfigureAwait(false);
                }
                catch (StickToolException ex) when (ex.Code == "not_supported" && StickFirmwareCodec.Keys[name].Key >= StickFirmwareCodec.FirstShaperKey)
                {
                    // a stick older than protocol 1.3 simply has no shaper keys
                }
            }

            if (values[StickFirmwareCodec.ReadOnlyKey] is { } state)
            {
                values["shaperStateName"] = state.GetValue<int>() == 0 ? "direct" : "shaped";
            }

            return values;
        }
        catch (StickToolException) when (!throwIfUnsupported)
        {
            return null;
        }
    }

    private static JsonObject DescribeSeries(StickSeries s) => new()
    {
        ["count"] = s.Count, ["min"] = Math.Round(s.Min, 3), ["avg"] = Math.Round(s.Avg, 3), ["max"] = Math.Round(s.Max, 3), ["p95"] = Math.Round(s.P95, 3),
    };

    private static JsonObject DescribeStatistics(StickStatisticsSnapshot s) => new()
    {
        ["since"] = s.Since.ToString("O", CultureInfo.InvariantCulture),
        ["startCalls"] = s.StartCalls,
        ["updateCalls"] = s.UpdateCalls,
        ["failed"] = s.Failed,
        ["reconnects"] = s.Reconnects,
        ["losses"] = s.Losses,
        ["roundTripMs"] = DescribeSeries(s.RoundTripMs),
        ["processingUs"] = DescribeSeries(s.ProcessingUs),
        ["lastParseErrors"] = s.LastParseErrors,
        ["lastUptimeMs"] = s.LastUptimeMs,
        ["lastActiveMask"] = s.LastActiveMask,
    };

    private static JsonObject DescribeFirmwareStats(StickFirmwareStats s) => new()
    {
        ["uptimeMs"] = s.UptimeMs, ["framesRx"] = s.FramesRx, ["parseErrors"] = s.ParseErrors, ["setStarts"] = s.SetStarts, ["setUpdates"] = s.SetUpdates,
        ["bleErrors"] = s.BleErrors, ["updateUsLast"] = s.UpdateUsLast, ["updateUsMax"] = s.UpdateUsMax, ["updateUsTotal"] = s.UpdateUsTotal,
        ["updateUsAvg"] = s.SetUpdates == 0 ? null : Math.Round((double)s.UpdateUsTotal / s.SetUpdates, 1), ["gattDrops"] = s.GattDrops,
        // protocol 1.3 shaper counters; null with a 40 byte answer (older firmware)
        ["shaperSlots"] = s.ShaperSlots, ["shaperCompletes"] = s.ShaperCompletes, ["shaperSlotTimeouts"] = s.ShaperSlotTimeouts,
        ["shaperGapMsMax"] = s.ShaperGapMsMax, ["shaperStopLate"] = s.ShaperStopLate,
        ["slotsMinusCompletes"] = s.ShaperSlots is { } slots && s.ShaperCompletes is { } completes ? (long)slots - completes : null,
    };

    private static JsonObject DescribeResult(StickTestResult r) => new()
    {
        ["setId"] = (int)r.SetId, ["appliedTxPowerDbm"] = r.AppliedTxPowerDbm, ["processingUs"] = r.ProcessingUs, ["ackRoundTripMs"] = Math.Round(r.AckRttMs, 3),
    };

    private static JsonObject DescribeJob(StickFlashJob job) => new()
    {
        ["jobId"] = job.JobId,
        ["state"] = job.State.ToString().ToLowerInvariant(),
        ["phase"] = job.Phase.ToString().ToLowerInvariant(),
        ["percent"] = job.Percent,
        ["target"] = job.Target,
        ["imageVersion"] = job.ImageVersion,
        ["imageOrigin"] = job.ImageOrigin.ToString().ToLowerInvariant(),
        ["error"] = job.Error,
        ["errorCode"] = job.ErrorCode,
        ["oldFirmware"] = job.OldFirmware,
        ["newFirmware"] = job.NewFirmware,
        ["started"] = job.Started.ToString("O", CultureInfo.InvariantCulture),
        ["finished"] = job.Finished?.ToString("O", CultureInfo.InvariantCulture),
        ["log"] = new JsonArray(job.LogTail(20).Select(l => (JsonNode?)JsonValue.Create(l)).ToArray()),
    };

    // The required set id of update and stop.
    private static byte SetIdOf(ControlArgs args) =>
        args.Has("setId") ? (byte)args.GetInt("setId", 0, 0, 31) : throw new McpArgumentException("Argument 'setId' is required for this action.");

    // Hex string (spaces allowed) to bytes.
    private static byte[] ParseHex(string text)
    {
        var compact = text.Replace(" ", string.Empty, StringComparison.Ordinal);
        try
        {
            return Convert.FromHexString(compact);
        }
        catch (FormatException)
        {
            throw new McpArgumentException("Argument 'dataHex' must be a hex string with an even number of digits.");
        }
    }
}
