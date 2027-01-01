// Tests of the flash job: explicit target, pre-check, reservation, re-resolving by MAC, only the target's answer counts, both esptool dialects.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.Linux.UsbStick;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BrickController2.Linux.Tests.UsbStick;

public sealed class StickFlasherTests : IDisposable
{
    private const string NewMac = "70:AF:09:DF:54:68";
    private const string NewPort = "/dev/ttyACM0";
    private const string OldPort = "/dev/ttyACM1";

    private readonly StickRig _rig = new();
    private readonly string _tools = Directory.CreateTempSubdirectory("bc2-esptool").FullName;
    private readonly string _bundledDirectory = Directory.CreateTempSubdirectory("bc2-bundled").FullName;
    private readonly FakeEsptool _esptool = new();

    public void Dispose()
    {
        _rig.Dispose();
        Directory.Delete(_tools, recursive: true);
        Directory.Delete(_bundledDirectory, recursive: true);
    }

    private static byte[] Image(string? project = "bc2-usb-advertiser", ushort chip = 9, byte flash = 3) =>
        StickImageValidatorTests.Image(chip: chip, flashNibble: flash, appProject: project);

    private static string Sha(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    /// <summary>
    /// Bundled image 0.4.0 on disk.
    /// </summary>
    private StickFirmwareCatalog Catalog(Func<HttpRequestMessage, HttpResponseMessage>? http = null)
    {
        var image = Image();
        File.WriteAllBytes(Path.Combine(_bundledDirectory, "fw.bin"), image);
        File.WriteAllText(Path.Combine(_bundledDirectory, "manifest.json"),
            $$"""{"version":"0.4.0","protocol":"1.3","chip":"esp32s3","flashSize":"8MB","sha256":"{{Sha(image)}}","file":"fw.bin","sourceCommit":"4342d39"}""");
        return new StickFirmwareCatalog(() => _bundledDirectory, http is null ? null : () => new Canned(http));
    }

    private StickFlasher Flasher(StickFirmwareCatalog? catalog = null, IStickProcessRunner? runner = null, string? esptool = "/fake/esptool") =>
        new(_rig.Service, catalog ?? Catalog(), _rig.Folder, NullLoggerFactory.Instance, runner ?? _esptool, () => esptool, _ => Task.Delay(1)) { AnswerLimit = TimeSpan.FromSeconds(1) };

    /// <summary>
    /// The host advertises through the old stick (pinned), a second stick without BC2 firmware sits on the lower tty.
    /// </summary>
    private async Task<FakeStickDevicePair> TwoSticksAsync(bool newStickSilent = true)
    {
        var fresh = _rig.PlugAt(NewPort, NewMac);
        fresh.Silent = newStickSilent;
        await _rig.Service.SetPreferredAsync(StickRig.FirstMac);
        return new FakeStickDevicePair(_rig.Stick!, fresh);
    }

    private sealed record FakeStickDevicePair(BrickController2.Tests.PlatformServices.BluetoothLE.UsbStick.FakeStickDevice Old, BrickController2.Tests.PlatformServices.BluetoothLE.UsbStick.FakeStickDevice New);

    private static async Task<StickFlashJob> FinishedAsync(StickFlashJob job)
    {
        await StickRig.UntilAsync(() => job.State is StickFlashState.Done or StickFlashState.Failed);
        return job;
    }

    private int OpenedCount(string port) => _rig.Locator.Created.Count(t => t.Name == port && t.WasOpened);

    private static StickFlashRequest Request(string? target = NewMac, bool overwrite = true, byte[]? content = null) =>
        new(null, null, content, Target: target, OverwriteUnknown: overwrite, Origin: content is null ? StickImageOrigin.Bundled : StickImageOrigin.File);

    // ------------------------------------------------------------------ the safe path: another stick than the one in use

    [Fact]
    public async Task NewStickIsFlashedWithoutTouchingTheStickInUse()
    {
        var sticks = await TwoSticksAsync();
        var connection = _rig.Service.Connection;
        var openedOld = OpenedCount(OldPort);
        _esptool.OnWrite = _ => sticks.New.Silent = false; // the new stick now runs BC2 firmware
        var flasher = Flasher();

        var job = await FinishedAsync(await flasher.StartAsync(Request()));

        job.State.Should().Be(StickFlashState.Done, string.Join("|", job.LogTail()));
        job.Phase.Should().Be(StickFlashPhase.Done);
        job.Percent.Should().Be(100);
        job.Target.Should().Be(NewMac);
        job.ImageVersion.Should().Be("0.4.0");
        job.ImageOrigin.Should().Be(StickImageOrigin.Bundled);
        job.NewFirmware.Should().NotBeNull();
        job.OldFirmware.Should().BeNull(); // the new stick had no BC2 firmware before
        _rig.Service.Connection.Should().BeSameAs(connection, "the connection of the host is never replaced");
        _rig.Service.GetStatus().Port.Should().Be(OldPort);
        OpenedCount(OldPort).Should().Be(openedOld, "the stick in use is never opened a second time");
        _rig.Service.GetStatus().Sticks!.Single(s => s.Mac == NewMac).State.Should().Be(StickCandidateState.Bc2Firmware);
        _rig.StickDirectory.IsReserved(NewMac).Should().BeFalse("the reservation ends with the job");
    }

    [Fact]
    public async Task FlashingTheStickInUseKeepsTheKnownStateOfTheOtherStick()
    {
        var sticks = await TwoSticksAsync(newStickSilent: false); // both answer; the old one is in use
        await _rig.Service.RefreshSticksAsync();                   // the other stick was asked before
        _rig.Service.GetStatus().Sticks!.Single(s => s.Mac == NewMac).State.Should().Be(StickCandidateState.Bc2Firmware);
        _esptool.ChipMac = StickRig.FirstMac.ToLowerInvariant(); // esptool talks to the stick that is flashed now
        var flasher = Flasher();

        var job = await FinishedAsync(await flasher.StartAsync(Request(StickRig.FirstMac)));

        job.State.Should().Be(StickFlashState.Done, string.Join("|", job.LogTail()));
        var other = _rig.Service.GetStatus().Sticks!.Single(s => s.Mac == NewMac);
        other.State.Should().Be(StickCandidateState.Bc2Firmware, "the other stick was not flashed and not unplugged: it stays known");
        other.Firmware.Should().NotBeNull();
        sticks.New.Silent.Should().BeFalse();
    }

    [Fact]
    public async Task EsptoolGetsTheByIdNameOfTheTargetAndTheHyphenSpellingOfVersion5()
    {
        var sticks = await TwoSticksAsync();
        _esptool.OnWrite = _ => sticks.New.Silent = false;

        await FinishedAsync(await Flasher().StartAsync(Request()));

        _esptool.Calls[0].Should().Equal("version");
        var port = "/dev/serial/by-id/usb-fake-" + NewMac;
        _esptool.FlashIds.Single().Should().Equal("--chip", "esp32s3", "--port", port, "--baud", "460800", "--before", "default-reset", "--after", "no-reset", "flash-id");
        var write = _esptool.Writes.Single();
        write.Take(11).Should().Equal("--chip", "esp32s3", "--port", port, "--baud", "460800", "--before", "default-reset", "--after", "hard-reset", "write-flash");
        write[11].Should().Be("0x0");
        write[12].Should().StartWith(Path.Combine(_rig.Folder, "stick-firmware"));
        write.Should().NotContain("--flash-size");
    }

    [Fact]
    public async Task Esptool4GetsTheUnderscoreSpelling()
    {
        var sticks = await TwoSticksAsync();
        _esptool.VersionText = "esptool.py v4.14.0\n4.14.0";
        _esptool.OnWrite = _ => sticks.New.Silent = false;

        var job = await FinishedAsync(await Flasher().StartAsync(Request()));

        job.State.Should().Be(StickFlashState.Done);
        _esptool.FlashIds.Single().Should().Contain("default_reset").And.Contain("no_reset").And.Contain("flash_id");
        _esptool.Writes.Single().Should().Contain("write_flash").And.Contain("hard_reset");
    }

    [Fact]
    public async Task DialectIsDetectedOncePerEsptool()
    {
        var sticks = await TwoSticksAsync();
        _esptool.OnWrite = _ => sticks.New.Silent = false;
        var flasher = Flasher();

        await FinishedAsync(await flasher.StartAsync(Request()));
        await FinishedAsync(await flasher.StartAsync(Request(overwrite: false))); // now a BC2 stick: reinstall without confirmation

        _esptool.Calls.Count(c => c.SequenceEqual(EsptoolCommandSet.VersionArguments)).Should().Be(1);
        _esptool.Writes.Should().HaveCount(2);
    }

    [Fact]
    public async Task DeprecationNotesDoNotFailTheJob()
    {
        var sticks = await TwoSticksAsync();
        _esptool.OnWrite = _ => sticks.New.Silent = false;

        var job = await FinishedAsync(await Flasher().StartAsync(Request()));

        job.State.Should().Be(StickFlashState.Done);
        job.LogTail(100).Should().Contain(l => l.Contains("deprecated"));
    }

    [Fact]
    public async Task TargetIsReservedWhileEsptoolWrites()
    {
        var sticks = await TwoSticksAsync();
        bool? reserved = null;
        var enumeratedBefore = 0;
        _esptool.OnWrite = _ =>
        {
            reserved = _rig.StickDirectory.IsReserved(NewMac);
            enumeratedBefore = _rig.StickDirectory.Enumerated.Count;
            _rig.StickDirectory.ListCandidatePortNames().Should().NotContain(NewPort); // neither the poll nor a device creation can see it
            sticks.New.Silent = false;
        };

        await FinishedAsync(await Flasher().StartAsync(Request()));

        reserved.Should().BeTrue();
        _rig.StickDirectory.Enumerated.Should().NotContain(NewPort);
    }

    [Fact]
    public async Task StickWithoutAByIdLinkIsRefusedBeforeAnythingIsWritten()
    {
        await TwoSticksAsync();
        _rig.StickDirectory.ByIdLinks = false; // the tty number could change under the job, so the tty is never handed to esptool

        var job = await FinishedAsync(await Flasher().StartAsync(Request()));

        job.State.Should().Be(StickFlashState.Failed);
        job.ErrorCode.Should().Be("no_by_id_link");
        job.Error.Should().Contain("by-id").And.Contain("Nothing was written");
        _esptool.FlashIds.Should().BeEmpty();
        _esptool.Writes.Should().BeEmpty();
    }

    [Fact]
    public async Task TtyThatIsRenumberedAfterThePrecheckIsLookedUpAgain()
    {
        var sticks = await TwoSticksAsync();
        _esptool.AfterFlashId = () => Renumber(NewPort, "/dev/ttyACM4");
        _esptool.OnWrite = _ => sticks.New.Silent = false;

        var job = await FinishedAsync(await Flasher().StartAsync(Request()));

        job.State.Should().Be(StickFlashState.Done, string.Join("|", job.LogTail()));
        string.Join(' ', _esptool.Writes.Single()).Should().Contain("/dev/serial/by-id/").And.NotContain(NewPort);
    }

    // ------------------------------------------------------------------ esptool that cannot connect at first

    [Fact]
    public async Task PrecheckSucceedsOnTheSecondAttemptAfterAConnectFailure()
    {
        var sticks = await TwoSticksAsync();
        _esptool.FlashIdScript.Enqueue((FakeEsptool.ConnectFailure, 2));
        _esptool.OnWrite = _ => sticks.New.Silent = false;

        var job = await FinishedAsync(await Flasher().StartAsync(Request()));

        job.State.Should().Be(StickFlashState.Done, string.Join("|", job.LogTail()));
        _esptool.FlashIds.Should().HaveCount(2);
        _esptool.FlashIds.Select(c => string.Join(' ', c)).Should().OnlyContain(c => c.Contains("/dev/serial/by-id/"), "the port is resolved again for every try");
        _esptool.Writes.Should().HaveCount(1);
    }

    [Fact]
    public async Task PrecheckGivesUpAfterThreeConnectFailures()
    {
        await TwoSticksAsync();
        for (var i = 0; i < 5; i++)
        {
            _esptool.FlashIdScript.Enqueue((FakeEsptool.ConnectFailure, 2));
        }

        var job = await FinishedAsync(await Flasher().StartAsync(Request()));

        job.ErrorCode.Should().Be("precheck_failed");
        _esptool.FlashIds.Should().HaveCount(3, "one try and two more");
        _esptool.Writes.Should().BeEmpty();
    }

    [Fact]
    public async Task MacMismatchIsNeverRetried()
    {
        await TwoSticksAsync();
        _esptool.ChipMac = "9c:cc:01:e0:5e:1c";

        var job = await FinishedAsync(await Flasher().StartAsync(Request()));

        job.ErrorCode.Should().Be("mac_mismatch");
        _esptool.FlashIds.Should().HaveCount(1);
    }

    [Fact]
    public async Task WrongChipIsNeverRetriedEvenWhenTheOutputAlsoMentionsAConnectFailure()
    {
        await TwoSticksAsync();
        _esptool.FlashIdScript.Enqueue((["Failed to connect", "A fatal error occurred: This chip is ESP32-C3 not ESP32-S3. Wrong --chip argument?"], 2));

        var job = await FinishedAsync(await Flasher().StartAsync(Request()));

        job.ErrorCode.Should().Be("not_esp32s3");
        _esptool.FlashIds.Should().HaveCount(1);
    }

    [Fact]
    public async Task WriteIsTriedOnceMoreWhenEsptoolCouldNotConnectBeforeWriting()
    {
        var sticks = await TwoSticksAsync();
        _esptool.WriteScript.Enqueue((FakeEsptool.ConnectFailure, 2));
        _esptool.OnWrite = _ => sticks.New.Silent = false;

        var job = await FinishedAsync(await Flasher().StartAsync(Request()));

        job.State.Should().Be(StickFlashState.Done, string.Join("|", job.LogTail()));
        _esptool.Writes.Should().HaveCount(2);
    }

    [Fact]
    public async Task WriteIsNotRetriedAfterThePrecheckFailedTwiceAndTheWriteFailsAgain()
    {
        await TwoSticksAsync();
        _esptool.WriteScript.Enqueue((FakeEsptool.ConnectFailure, 2));
        _esptool.WriteScript.Enqueue((FakeEsptool.ConnectFailure, 2));

        var job = await FinishedAsync(await Flasher().StartAsync(Request()));

        job.ErrorCode.Should().Be("flash_failed");
        _esptool.Writes.Should().HaveCount(2, "one try and one more, not endless");
    }

    [Theory]
    [InlineData("Writing at 0x00010000... (30 %)")]
    [InlineData("Erasing flash (this may take a while)...")]
    public async Task WriteIsNotRetriedOnceWritingBegan(string progressLine)
    {
        await TwoSticksAsync();
        _esptool.WriteScript.Enqueue(([progressLine, "A fatal error occurred: Failed to connect to ESP32-S3: No serial data received."], 2));

        var job = await FinishedAsync(await Flasher().StartAsync(Request()));

        job.ErrorCode.Should().Be("flash_failed");
        _esptool.Writes.Should().HaveCount(1);
    }

    // ------------------------------------------------------------------ the reservation starts before the probe

    [Fact]
    public async Task TargetIsReservedWhileItIsProbedBeforeTheJobStarts()
    {
        await TwoSticksAsync();
        _rig.StickDirectory.CreatedWhileReserved.Clear();

        await FinishedAsync(await Flasher().StartAsync(Request()));

        _rig.StickDirectory.CreatedWhileReserved.Should().Contain(x => x.Port == NewPort)
            .And.OnlyContain(x => x.Port != NewPort || x.Reserved, "the probe of the target happens under the reservation");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReservationIsReleasedWhenTheStartIsRefused(bool unconfirmed)
    {
        await TwoSticksAsync();
        var flasher = Flasher();

        var act = () => flasher.StartAsync(unconfirmed ? Request(overwrite: false) : Request(content: Image(project: "other-app")) with { OverwriteUnknown = false });

        (await act.Should().ThrowAsync<StickToolException>()).Which.Code.Should().StartWith("needs_confirmation");
        _rig.StickDirectory.IsReserved(NewMac).Should().BeFalse();
        flasher.GetJob().Should().BeNull("a refused start leaves no job behind");
    }

    [Fact]
    public async Task ReservationIsReleasedWhenTheImageIsInvalid()
    {
        await TwoSticksAsync();

        var act = () => Flasher().StartAsync(Request(content: [1, 2, 3]));

        (await act.Should().ThrowAsync<StickToolException>()).Which.Code.Should().Be("invalid_image");
        _rig.StickDirectory.IsReserved(NewMac).Should().BeFalse();
    }

    [Fact]
    public async Task ReservationIsReleasedWhenTheJobEnds()
    {
        await TwoSticksAsync();
        _esptool.FlashIdExit = 2;

        var job = await FinishedAsync(await Flasher().StartAsync(Request()));

        job.State.Should().Be(StickFlashState.Failed);
        await StickRig.UntilAsync(() => !_rig.StickDirectory.IsReserved(NewMac));
    }

    private void Renumber(string from, string to)
    {
        _rig.Locator.Ports[to] = _rig.Locator.Ports[from];
        _rig.Locator.Ports.Remove(from);
        _rig.StickDirectory.Serials[to] = _rig.StickDirectory.Serials[from];
        _rig.StickDirectory.Serials.Remove(from);
    }

    // ------------------------------------------------------------------ nothing is written when the checks fail

    [Fact]
    public async Task OtherSticksAnswerNeverCountsAsTheTargetAnswer()
    {
        await TwoSticksAsync(); // the new stick stays silent after the write; the old stick answers fine
        var flasher = Flasher();

        var job = await FinishedAsync(await flasher.StartAsync(Request()));

        job.State.Should().Be(StickFlashState.Failed);
        job.ErrorCode.Should().Be("flash_failed");
        job.Error.Should().Contain(NewMac).And.Contain("did not answer");
        _rig.Service.GetStatus().State.Should().Be("connected"); // the host's stick is still connected, but that is not the answer we waited for
    }

    [Fact]
    public async Task MacOfEsptoolThatDiffersFromTheTargetStopsBeforeTheWrite()
    {
        await TwoSticksAsync();
        _esptool.ChipMac = "9c:cc:01:e0:5e:1c"; // esptool connected to the OTHER stick

        var job = await FinishedAsync(await Flasher().StartAsync(Request()));

        job.ErrorCode.Should().Be("mac_mismatch");
        job.Error.Should().Contain("Nothing was written");
        _esptool.Writes.Should().BeEmpty();
    }

    [Fact]
    public async Task Esp32C3IsRefusedBeforeTheWrite()
    {
        await TwoSticksAsync();
        _esptool.FlashIdLines = ["esptool v5.7.0", "Connecting...", "A fatal error occurred: This chip is ESP32-C3 not ESP32-S3. Wrong --chip argument?"];
        _esptool.FlashIdExit = 2;

        var job = await FinishedAsync(await Flasher().StartAsync(Request()));

        job.ErrorCode.Should().Be("not_esp32s3");
        _esptool.Writes.Should().BeEmpty();
    }

    [Fact]
    public async Task ChipThatIsNotReportedAsEsp32S3IsRefused()
    {
        await TwoSticksAsync();
        _esptool.FlashIdLines = ["Chip type:          ESP32-C3 (revision v0.4)", "MAC:                70:af:09:df:54:68", "Detected flash size: 4MB"];

        var job = await FinishedAsync(await Flasher().StartAsync(Request()));

        job.ErrorCode.Should().Be("not_esp32s3");
        _esptool.Writes.Should().BeEmpty();
    }

    [Fact]
    public async Task TooSmallFlashIsRefusedBeforeTheWrite()
    {
        await TwoSticksAsync();
        _esptool.FlashSize = "4MB";

        var job = await FinishedAsync(await Flasher().StartAsync(Request()));

        job.ErrorCode.Should().Be("flash_too_small");
        _esptool.Writes.Should().BeEmpty();
    }

    [Fact]
    public async Task PrecheckThatCannotConnectFailsWithAHintAndWritesNothing()
    {
        await TwoSticksAsync();
        _esptool.FlashIdLines = ["Connecting......", "A fatal error occurred: Failed to connect to ESP32-S3: No serial data received."];
        _esptool.FlashIdExit = 2;

        var job = await FinishedAsync(await Flasher().StartAsync(Request()));

        job.ErrorCode.Should().Be("precheck_failed");
        job.Error.Should().Contain("button");
        _esptool.Writes.Should().BeEmpty();
    }

    [Fact]
    public async Task StickThatVanishesAfterTheCheckIsNotWrittenToAnotherPort()
    {
        await TwoSticksAsync();
        _esptool.AfterFlashId = () => _rig.Locator.Ports.Remove(NewPort);

        var job = await FinishedAsync(await Flasher().StartAsync(Request()));

        job.ErrorCode.Should().Be("target_not_found");
        _esptool.Writes.Should().BeEmpty();
    }

    [Fact]
    public async Task FailingWriteFailsTheJobWithAHintAndFreesTheStick()
    {
        await TwoSticksAsync();
        _esptool.WriteExit = 2;

        var job = await FinishedAsync(await Flasher().StartAsync(Request()));

        job.State.Should().Be(StickFlashState.Failed);
        job.Error.Should().Contain("flash_failed").And.Contain("exit code 2").And.Contain("button");
        _rig.StickDirectory.IsReserved(NewMac).Should().BeFalse();
    }

    [Fact]
    public async Task AFailedWriteDoesNotLeaveTheOldFirmwareShownForAStickThatIsNotInUse()
    {
        var sticks = await TwoSticksAsync(newStickSilent: false); // the other stick answers and is known
        await _rig.Service.RefreshSticksAsync();
        _rig.Service.GetStatus().Sticks!.Single(s => s.Mac == NewMac).State.Should().Be(StickCandidateState.Bc2Firmware);
        _esptool.WriteExit = 2;
        _esptool.OnWrite = _ => sticks.New.Silent = true; // the write broke the stick: it does not answer any more

        var job = await FinishedAsync(await Flasher().StartAsync(Request(overwrite: true)));

        job.State.Should().Be(StickFlashState.Failed);
        _rig.Service.GetStatus().Sticks!.Single(s => s.Mac == NewMac).State.Should().NotBe(StickCandidateState.Bc2Firmware, "its firmware is not known any more");
    }

    [Fact]
    public async Task AFailedWriteDoesNotLeaveTheOldFirmwareShownForTheStickInUse()
    {
        await TwoSticksAsync();
        _esptool.ChipMac = StickRig.FirstMac.ToLowerInvariant();
        _esptool.WriteExit = 2;
        _esptool.OnWrite = _ => _rig.Stick!.Silent = true;

        var job = await FinishedAsync(await Flasher().StartAsync(Request(StickRig.FirstMac, overwrite: true)));

        job.State.Should().Be(StickFlashState.Failed);
        _rig.Service.GetStatus().Sticks!.Single(s => s.Mac == StickRig.FirstMac).State.Should().NotBe(StickCandidateState.Bc2Firmware);
    }

    // ------------------------------------------------------------------ explicit target and confirmations

    [Fact]
    public async Task TwoSticksNeedAnExplicitTarget()
    {
        await TwoSticksAsync();

        var start = () => Flasher().StartAsync(Request(target: null));

        (await start.Should().ThrowAsync<StickToolException>()).Which.Code.Should().Be("target_ambiguous");
        _esptool.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task UnknownTargetIsRefused()
    {
        await TwoSticksAsync();

        var start = () => Flasher().StartAsync(Request(target: "11:22:33:44:55:66"));

        (await start.Should().ThrowAsync<StickToolException>()).Which.Code.Should().Be("target_not_found");
    }

    [Fact]
    public async Task TargetCanBeNamedByItsByIdName()
    {
        var sticks = await TwoSticksAsync();
        _esptool.OnWrite = _ => sticks.New.Silent = false;

        var job = await FinishedAsync(await Flasher().StartAsync(Request(target: "usb-fake-" + NewMac)));

        job.State.Should().Be(StickFlashState.Done);
        job.Target.Should().Be(NewMac);
    }

    [Fact]
    public async Task SingleStickNeedsNoTarget()
    {
        _esptool.ChipMac = StickRig.FirstMac;
        var flasher = Flasher();

        var job = await FinishedAsync(await flasher.StartAsync(Request(target: null, overwrite: false)));

        job.State.Should().Be(StickFlashState.Done, string.Join("|", job.LogTail()));
        job.Target.Should().Be(StickRig.FirstMac);
    }

    [Fact]
    public async Task StickWithoutMacIsNotFlashable()
    {
        _rig.StickDirectory.Serials["/dev/ttyACM1"] = null;

        var start = () => Flasher().StartAsync(Request(target: null));

        (await start.Should().ThrowAsync<StickToolException>()).Which.Code.Should().Be("target_no_mac");
    }

    [Fact]
    public async Task StickWithoutBc2FirmwareNeedsTheOverwriteConfirmation()
    {
        await TwoSticksAsync();

        var start = () => Flasher().StartAsync(Request(overwrite: false));

        (await start.Should().ThrowAsync<StickToolException>()).Which.Code.Should().Be("needs_confirmation_overwrite");
        _esptool.Calls.Should().BeEmpty("nothing ran before the confirmation");
    }

    [Fact]
    public async Task BusyPortIsReportedInsteadOfCallingEsptool()
    {
        await TwoSticksAsync();
        _rig.StickDirectory.BusyPorts.Add(NewPort);

        var start = () => Flasher().StartAsync(Request());

        (await start.Should().ThrowAsync<StickToolException>()).Which.Code.Should().Be("stick_busy");
    }

    [Fact]
    public async Task ImageThatIsNotABc2ImageNeedsTheConfirmationEvenForABc2Stick()
    {
        await TwoSticksAsync(newStickSilent: false); // the new stick already runs BC2 firmware
        var foreign = Image(project: "esphome");

        var start = () => Flasher().StartAsync(Request(overwrite: false, content: foreign));
        var confirmed = await Flasher().StartAsync(Request(overwrite: true, content: foreign));

        (await start.Should().ThrowAsync<StickToolException>()).Which.Code.Should().Be("needs_confirmation_foreign_image");
        (await FinishedAsync(confirmed)).State.Should().Be(StickFlashState.Done);
    }

    [Fact]
    public async Task ImageForAnotherChipIsRefusedBeforeAnythingElse()
    {
        await TwoSticksAsync();

        var start = () => Flasher().StartAsync(Request(content: Image(chip: 5)));

        (await start.Should().ThrowAsync<StickToolException>()).Which.Code.Should().Be("not_esp32s3");
        _esptool.Calls.Should().BeEmpty();
    }

    // ------------------------------------------------------------------ the stick in use, and the other rules

    [Fact]
    public async Task StickInUseIsFlashedWithTheOldBehaviourAndTheHostReconnects()
    {
        var flasher = Flasher();
        var before = _rig.Service.Connection;
        (await _rig.Service.EnsureConnectedAsync(forceProbe: true)).Should().BeTrue();
        _esptool.ChipMac = StickRig.FirstMac;

        var job = await FinishedAsync(await flasher.StartAsync(Request(target: StickRig.FirstMac, overwrite: false)));

        job.State.Should().Be(StickFlashState.Done, string.Join("|", job.LogTail()));
        job.OldFirmware.Should().NotBeNull();
        _rig.Service.GetStatus().State.Should().Be("connected");
        _rig.Service.Connection.Should().NotBeSameAs(before, "the port had to be closed for esptool");
    }

    [Theory]
    [InlineData(StickFlashState.Done)]
    [InlineData(StickFlashState.Failed)]
    public async Task FinishedJobShowsTheStateThatIsFinalAtTheMomentItIsPublished(StickFlashState outcome)
    {
        var flasher = Flasher();
        (await _rig.Service.EnsureConnectedAsync(forceProbe: true)).Should().BeTrue();
        _esptool.ChipMac = StickRig.FirstMac;
        if (outcome == StickFlashState.Failed)
        {
            // writing began and then esptool failed: no retry, the job fails and the host still has to get its stick back
            _esptool.WriteScript.Enqueue((["Erasing flash (this may take a while)...", "A fatal error occurred: write failed"], 2));
        }

        string? stateAtTheEnd = null;
        var reservedAtTheEnd = true;
        // looks at the host at the very moment the job turns Done or Failed (a listener runs on the thread that publishes the change)
        flasher.Changed += (_, _) =>
        {
            var job = flasher.GetJob();
            if (job?.State == outcome && stateAtTheEnd is null)
            {
                stateAtTheEnd = _rig.Service.GetStatus().State;
                reservedAtTheEnd = _rig.StickDirectory.IsReserved(StickRig.FirstMac);
            }
        };

        var job = await FinishedAsync(await flasher.StartAsync(Request(target: StickRig.FirstMac, overwrite: false)));

        job.State.Should().Be(outcome, string.Join("|", job.LogTail()));
        stateAtTheEnd.Should().Be("connected", "the host has its stick back when the job is reported as done");
        reservedAtTheEnd.Should().BeFalse("the reservation has ended when the job is reported as done");
    }

    [Fact]
    public async Task StickReconnectedAfterTheFlashIsReleasedAgainWithTheModeOff()
    {
        var flasher = Flasher();
        (await _rig.Service.EnsureConnectedAsync(forceProbe: true)).Should().BeTrue();
        _esptool.ChipMac = StickRig.FirstMac;

        var job = await FinishedAsync(await flasher.StartAsync(Request(target: StickRig.FirstMac, overwrite: false)));

        job.State.Should().Be(StickFlashState.Done, string.Join("|", job.LogTail()));
        _rig.Service.Mode.Should().Be(LinuxUsbAdvertiserMode.Off);
        (await StickRig.UntilAsync(() => _rig.Service.GetStatus().State == "idle", seconds: 12)).Should().BeTrue("the reconnect after the flash must not hold the port for ever");
    }

    [Fact]
    public async Task ReinstallOnAStickNotInUseReportsItsFirmwareBeforeTheWrite()
    {
        var sticks = await TwoSticksAsync(newStickSilent: false); // the new stick already runs BC2 firmware
        _esptool.OnWrite = _ => sticks.New.Silent = false;

        var job = await FinishedAsync(await Flasher().StartAsync(Request()));

        job.State.Should().Be(StickFlashState.Done, string.Join("|", job.LogTail()));
        job.OldFirmware.Should().NotBeNullOrEmpty("a reserved stick is listed without firmware, so the probe result has to be used");
    }

    [Fact]
    public async Task ReinstallOnTheStickInUseReportsItsFirmwareBeforeTheWrite()
    {
        (await _rig.Service.EnsureConnectedAsync(forceProbe: true)).Should().BeTrue();
        var before = _rig.Service.GetStatus().Sticks!.Single(s => s.Mac == StickRig.FirstMac).Firmware;
        before.Should().NotBeNullOrEmpty();
        _esptool.ChipMac = StickRig.FirstMac;

        var job = await FinishedAsync(await Flasher().StartAsync(Request(target: StickRig.FirstMac, overwrite: false)));

        job.State.Should().Be(StickFlashState.Done, string.Join("|", job.LogTail()));
        job.OldFirmware.Should().Be(before);
    }

    [Fact]
    public async Task StickWithoutBc2FirmwareKeepsOldFirmwareNull()
    {
        var sticks = await TwoSticksAsync(); // the new stick is silent: no BC2 firmware
        _esptool.OnWrite = _ => sticks.New.Silent = false;

        var job = await FinishedAsync(await Flasher().StartAsync(Request()));

        job.State.Should().Be(StickFlashState.Done, string.Join("|", job.LogTail()));
        job.OldFirmware.Should().BeNull();
    }

    [Fact]
    public async Task DevicesOnTheStickInUseBlockTheFlashOfThatStick()
    {
        await StickRig.StartDeviceAsync(_rig.Service);

        var start = () => Flasher().StartAsync(Request(target: StickRig.FirstMac, overwrite: false));

        (await start.Should().ThrowAsync<StickToolException>()).Which.Code.Should().Be("sets_in_use");
        _esptool.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task DevicesOnTheStickInUseDoNotBlockTheFlashOfAnotherStick()
    {
        var sticks = await TwoSticksAsync();
        await StickRig.StartDeviceAsync(_rig.Service);
        _esptool.OnWrite = _ => sticks.New.Silent = false;

        var job = await FinishedAsync(await Flasher().StartAsync(Request()));

        job.State.Should().Be(StickFlashState.Done, string.Join("|", job.LogTail()));
        _rig.Service.DeviceCount.Should().Be(1);
    }

    [Fact]
    public async Task SecondJobIsRefusedWhileOneRuns()
    {
        var sticks = await TwoSticksAsync();
        var gate = new ManualResetEventSlim();
        _esptool.OnWrite = _ => { gate.Wait(TimeSpan.FromSeconds(10)); sticks.New.Silent = false; };
        var flasher = Flasher();
        var first = await flasher.StartAsync(Request());
        await StickRig.UntilAsync(() => first.Phase == StickFlashPhase.Writing);

        var second = () => flasher.StartAsync(Request());

        (await second.Should().ThrowAsync<StickToolException>()).Which.Code.Should().Be("flash_busy");
        gate.Set();
        await FinishedAsync(first);
    }

    [Fact]
    public async Task MissingEsptoolIsReported()
    {
        await TwoSticksAsync();

        var start = () => Flasher(esptool: null).StartAsync(Request());

        (await start.Should().ThrowAsync<StickToolException>()).Which.Code.Should().Be("esptool_missing");
    }

    [Fact]
    public async Task NoStickAtAllIsReported()
    {
        _rig.Unplug();

        var start = () => Flasher().StartAsync(Request(target: null));

        (await start.Should().ThrowAsync<StickToolException>()).Which.Code.Should().Be("no_stick");
    }

    [Fact]
    public async Task ArgumentsAreValidated()
    {
        var flasher = Flasher();
        var requests = new[]
        {
            new StickFlashRequest(null, null, Image(), Address: "0x"),
            new StickFlashRequest(null, null, Image(), Address: "0x8000"),
            new StickFlashRequest(null, null, Image(), Baud: 5),
            new StickFlashRequest(null, null, Image(), Sha256: "abc"),
            new StickFlashRequest("/x", null, Image()),
            new StickFlashRequest(null, null, Image(), Origin: StickImageOrigin.Release),
        };

        foreach (var request in requests)
        {
            var start = () => flasher.StartAsync(request);
            (await start.Should().ThrowAsync<StickToolException>()).Which.Code.Should().Be("invalid_argument");
        }
    }

    // ------------------------------------------------------------------ image sources

    [Theory]
    [InlineData("/tmp/stick-missing.bin")]
    [InlineData("/home/user/stick-missing.bin")]
    public async Task MissingFileBelowTmpOrHomeSaysTheServiceMayNotSeeItAndNamesAFolderThatWorks(string path)
    {
        var start = () => Flasher().StartAsync(new StickFlashRequest(path, null, null, Origin: StickImageOrigin.File));

        var message = (await start.Should().ThrowAsync<StickToolException>()).Which.Message;

        message.Should().Contain("cannot see it").And.Contain("private /tmp").And.Contain("stick-firmware");
    }

    [Fact]
    public async Task MissingFileElsewhereGetsTheShortMessage()
    {
        var start = () => Flasher().StartAsync(new StickFlashRequest("/opt/nothing-here.bin", null, null, Origin: StickImageOrigin.File));

        var message = (await start.Should().ThrowAsync<StickToolException>()).Which.Message;

        message.Should().Be("File /opt/nothing-here.bin does not exist.");
    }

    [Fact]
    public async Task ChecksumMismatchOfAnOwnFileIsRefusedBeforeAnythingHappens()
    {
        await TwoSticksAsync();
        var request = Request(content: Image()) with { Sha256 = new string('0', 64) };

        var start = () => Flasher().StartAsync(request);

        (await start.Should().ThrowAsync<StickToolException>()).Which.Code.Should().Be("sha_mismatch");
        Flasher().GetJob().Should().BeNull();
    }

    [Fact]
    public async Task ImageCanComeFromAFileWithItsBuildVersion()
    {
        var sticks = await TwoSticksAsync();
        _esptool.OnWrite = _ => sticks.New.Silent = false;
        var file = Path.Combine(_tools, "fw.bin");
        File.WriteAllBytes(file, StickImageValidatorTests.Image(appVersion: "v0.9.1"));

        var job = await FinishedAsync(await Flasher().StartAsync(new StickFlashRequest(file, null, null, Target: NewMac, OverwriteUnknown: true, Origin: StickImageOrigin.File)));

        job.State.Should().Be(StickFlashState.Done);
        job.ImageOrigin.Should().Be(StickImageOrigin.File);
        job.ImageVersion.Should().Be("v0.9.1");
    }

    [Fact]
    public async Task ReleaseImageIsCheckedDownloadedAndVerified()
    {
        var sticks = await TwoSticksAsync();
        _esptool.OnWrite = _ => sticks.New.Silent = false;
        var image = Image();
        var catalog = Catalog(request => request.RequestUri!.AbsolutePath.StartsWith("/repos/")
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($$"""{"tag_name":"v0.5.0","assets":[{"name":"bc2-usb-advertiser-0.5.0-merged.bin","browser_download_url":"https://example.invalid/a","digest":"sha256:{{Sha(image)}}"}]}""", Encoding.UTF8, "application/json") }
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(image) });

        var job = await FinishedAsync(await Flasher(catalog).StartAsync(new StickFlashRequest(null, null, null, Target: NewMac, OverwriteUnknown: true, Origin: StickImageOrigin.Release)));

        job.State.Should().Be(StickFlashState.Done, string.Join("|", job.LogTail()));
        job.ImageOrigin.Should().Be(StickImageOrigin.Release);
        job.ImageVersion.Should().Be("0.5.0");
    }

    [Fact]
    public async Task ReleaseWithoutChecksumIsNotInstalled()
    {
        await TwoSticksAsync();
        var catalog = Catalog(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"tag_name":"v0.1.0","assets":[{"name":"bc2-usb-advertiser-0.1.0-merged.bin","browser_download_url":"https://example.invalid/a"}]}""") });

        var start = () => Flasher(catalog).StartAsync(new StickFlashRequest(null, null, null, Target: NewMac, OverwriteUnknown: true, Origin: StickImageOrigin.Release));

        (await start.Should().ThrowAsync<StickToolException>()).Which.Code.Should().Be("release_unavailable");
    }

    [Fact]
    public async Task DamagedBundledImageIsNotWritten()
    {
        await TwoSticksAsync();
        var catalog = Catalog();
        File.WriteAllBytes(Path.Combine(_bundledDirectory, "fw.bin"), Image(project: "other"));

        var start = () => Flasher(catalog).StartAsync(Request());

        (await start.Should().ThrowAsync<StickToolException>()).Which.Code.Should().Be("sha_mismatch");
        _esptool.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task OnlyTheNewestCopiesOfStoredImagesAreKept()
    {
        var sticks = await TwoSticksAsync();
        _esptool.OnWrite = _ => sticks.New.Silent = false;
        var flasher = Flasher();
        for (var i = 0; i < 7; i++)
        {
            await FinishedAsync(await flasher.StartAsync(Request(overwrite: i == 0)));
            await Task.Delay(1100); // the file name carries the second
        }

        Directory.GetFiles(Path.Combine(_rig.Folder, "stick-firmware")).Should().HaveCount(5);
    }

    // ------------------------------------------------------------------ the real process runner with a shell script as esptool

    [Fact]
    public async Task RealRunnerWorksEndToEndWithAScriptAsEsptool()
    {
        var sticks = await TwoSticksAsync();
        var script = Path.Combine(_tools, "esptool");
        var args = Path.Combine(_tools, "args.txt");
        File.WriteAllText(script, $$"""
            #!/bin/sh
            echo "$@" >> {{args}}
            case "$1" in
              version) echo "esptool v5.7.0"; echo "5.7.0";;
              *) case "$*" in
                   *flash-id*) echo "Chip type:          ESP32-S3 (QFN56)"; echo "MAC:                70:af:09:df:54:68"; echo "Detected flash size: 8MB";;
                   *) echo "Writing at 0x00010000... (50 %)"; touch {{Path.Combine(_tools, "written")}};;
                 esac;;
            esac
            """);
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var flasher = new StickFlasher(_rig.Service, Catalog(), _rig.Folder, NullLoggerFactory.Instance, esptoolResolver: () => script, delay: _ => Task.Delay(1));
        // the script cannot flip the fake stick, so a watcher does it when the script wrote
        _ = Task.Run(async () => { await StickRig.UntilAsync(() => File.Exists(Path.Combine(_tools, "written"))); sticks.New.Silent = false; });

        var job = await FinishedAsync(await flasher.StartAsync(Request()));

        job.State.Should().Be(StickFlashState.Done, string.Join("|", job.LogTail()));
        File.ReadAllLines(args).Should().HaveCount(3);
        job.LogTail(100).Should().Contain("Writing at 0x00010000... (50 %)");
    }

    [Fact]
    public async Task EsptoolThatHangsIsStopped()
    {
        await TwoSticksAsync();
        var script = Path.Combine(_tools, "esptool");
        File.WriteAllText(script, "#!/bin/sh\nif [ \"$1\" = version ]; then echo esptool v5.0.0; exit 0; fi\nsleep 30\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var flasher = new StickFlasher(_rig.Service, Catalog(), _rig.Folder, NullLoggerFactory.Instance, esptoolResolver: () => script, delay: _ => Task.Delay(1));
        flasher.EsptoolTimeout = TimeSpan.FromMilliseconds(300);

        var job = await FinishedAsync(await flasher.StartAsync(Request()));

        job.State.Should().Be(StickFlashState.Failed);
        job.Error.Should().Contain("did not answer within");
    }

    private sealed class Canned(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(answer(request));
    }
}
