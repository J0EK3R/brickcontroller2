// Tests of the flash job with a fake esptool (a shell script) and the fake stick firmware.
using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using BrickController2.Linux.UsbStick;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BrickController2.Linux.Tests.UsbStick;

public sealed class StickFlasherTests : IDisposable
{
    private readonly StickRig _rig = new();
    private readonly string _tools = Directory.CreateTempSubdirectory("bc2-esptool").FullName;

    public void Dispose()
    {
        _rig.Dispose();
        Directory.Delete(_tools, recursive: true);
    }

    private string Script(string body)
    {
        var path = Path.Combine(_tools, "esptool");
        File.WriteAllText(path, "#!/bin/sh\n" + body + "\n");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    private StickFlasher Flasher(string? esptool) => new(_rig.Service, _rig.Locator, _rig.Folder, NullLoggerFactory.Instance,
        esptoolResolver: () => esptool, delay: _ => Task.Delay(1));

    private static byte[] Image(byte first = 0xE9) => [first, 1, 2, 3, 4];

    private static async Task<StickFlashJob> FinishedAsync(StickFlasher flasher, StickFlashJob job)
    {
        await StickRig.UntilAsync(() => job.State is StickFlashState.Done or StickFlashState.Failed);
        return flasher.GetJob(job.JobId)!;
    }

    [Fact]
    public async Task SuccessfulFlashRunsEsptoolAndProbesTheStickAgain()
    {
        var args = Path.Combine(_tools, "args.txt");
        var flasher = Flasher(Script($"echo \"$@\" > {args}\necho written"));

        var job = await FinishedAsync(flasher, await flasher.StartAsync(new StickFlashRequest(null, null, Image())));

        job.State.Should().Be(StickFlashState.Done, string.Join("|", job.LogTail()));
        job.NewFirmware.Should().NotBeNull();
        var line = File.ReadAllText(args);
        line.Should().Contain("--chip esp32s3").And.Contain("--port /dev/ttyACM1").And.Contain("--before default_reset").And.Contain("--after hard_reset").And.Contain("write_flash 0x0 ");
        job.LogTail().Should().Contain("written");
        _rig.Service.GetStatus().State.Should().Be("connected");
        Directory.GetFiles(Path.Combine(_rig.Folder, "stick-firmware")).Should().ContainSingle();
    }

    [Fact]
    public async Task FailingEsptoolFailsTheJobWithAHint()
    {
        var flasher = Flasher(Script("echo boom\nexit 2"));

        var job = await FinishedAsync(flasher, await flasher.StartAsync(new StickFlashRequest(null, null, Image())));

        job.State.Should().Be(StickFlashState.Failed);
        job.Error.Should().Contain("flash_failed").And.Contain("exit code 2").And.Contain("button");
    }

    [Fact]
    public async Task EsptoolThatHangsIsStopped()
    {
        var flasher = Flasher(Script("sleep 30"));
        flasher.EsptoolTimeout = TimeSpan.FromMilliseconds(300);

        var job = await FinishedAsync(flasher, await flasher.StartAsync(new StickFlashRequest(null, null, Image())));

        job.State.Should().Be(StickFlashState.Failed);
        job.Error.Should().Contain("did not finish");
    }

    [Fact]
    public async Task ChecksumMismatchIsRefusedBeforeAnythingHappens()
    {
        var flasher = Flasher(Script("exit 0"));

        var start = () => flasher.StartAsync(new StickFlashRequest(null, null, Image(), Sha256: new string('0', 64)));

        (await start.Should().ThrowAsync<StickToolException>()).Which.Code.Should().Be("sha_mismatch");
        flasher.GetJob().Should().BeNull();
    }

    [Fact]
    public async Task MatchingChecksumIsAccepted()
    {
        var image = Image();
        var flasher = Flasher(Script("exit 0"));

        var job = await FinishedAsync(flasher, await flasher.StartAsync(new StickFlashRequest(null, null, image, Sha256: Convert.ToHexString(SHA256.HashData(image)).ToLowerInvariant())));

        job.State.Should().Be(StickFlashState.Done);
    }

    [Fact]
    public async Task ImageWithoutEspMagicIsRefused()
    {
        var flasher = Flasher(Script("exit 0"));

        var start = () => flasher.StartAsync(new StickFlashRequest(null, null, Image(0x00)));

        (await start.Should().ThrowAsync<StickToolException>()).Which.Code.Should().Be("invalid_image");
    }

    [Fact]
    public async Task ImageCanComeFromAFile()
    {
        var file = Path.Combine(_tools, "fw.bin");
        File.WriteAllBytes(file, Image());
        var flasher = Flasher(Script("exit 0"));

        var job = await FinishedAsync(flasher, await flasher.StartAsync(new StickFlashRequest(file, null, null)));

        job.State.Should().Be(StickFlashState.Done);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task ExactlyOneSourceIsRequired(int sources)
    {
        var file = Path.Combine(_tools, "fw.bin");
        File.WriteAllBytes(file, Image());
        var flasher = Flasher(Script("exit 0"));
        var request = sources == 0 ? new StickFlashRequest(null, null, null) : new StickFlashRequest(file, null, Image());

        var start = () => flasher.StartAsync(request);

        (await start.Should().ThrowAsync<StickToolException>()).Which.Code.Should().Be("invalid_argument");
    }

    [Fact]
    public async Task SecondJobIsRefusedWhileOneRuns()
    {
        var flasher = Flasher(Script("sleep 2"));
        var first = await flasher.StartAsync(new StickFlashRequest(null, null, Image()));
        await StickRig.UntilAsync(() => first.State == StickFlashState.Running);

        var second = () => flasher.StartAsync(new StickFlashRequest(null, null, Image()));

        (await second.Should().ThrowAsync<StickToolException>()).Which.Code.Should().Be("flash_busy");
        await FinishedAsync(flasher, first);
    }

    [Fact]
    public async Task DevicesOnTheStickBlockTheFlash()
    {
        await StickRig.StartDeviceAsync(_rig.Service);
        var flasher = Flasher(Script("exit 0"));

        var start = () => flasher.StartAsync(new StickFlashRequest(null, null, Image()));

        (await start.Should().ThrowAsync<StickToolException>()).Which.Code.Should().Be("sets_in_use");
    }

    [Fact]
    public async Task MissingEsptoolIsReported()
    {
        var flasher = Flasher(null);

        var start = () => flasher.StartAsync(new StickFlashRequest(null, null, Image()));

        (await start.Should().ThrowAsync<StickToolException>()).Which.Code.Should().Be("esptool_missing");
    }

    [Fact]
    public async Task NoStickFailsTheJob()
    {
        using var empty = new StickRig(plugged: false);
        var flasher = new StickFlasher(empty.Service, empty.Locator, empty.Folder, NullLoggerFactory.Instance, esptoolResolver: () => Script("exit 0"), delay: _ => Task.Delay(1));

        var job = await FinishedAsync(flasher, await flasher.StartAsync(new StickFlashRequest(null, null, Image())));

        job.State.Should().Be(StickFlashState.Failed);
        job.Error.Should().StartWith("no_stick");
    }

    [Fact]
    public void ArgumentsAreValidated()
    {
        var flasher = Flasher(Script("exit 0"));

        new[]
        {
            new StickFlashRequest(null, null, Image(), Address: "0x"),
            new StickFlashRequest(null, null, Image(), Baud: 5),
            new StickFlashRequest(null, null, Image(), Sha256: "abc"),
        }.Select(r => Assert.ThrowsAsync<StickToolException>(() => flasher.StartAsync(r)).GetAwaiter().GetResult().Code)
            .Should().OnlyContain(code => code == "invalid_argument");
    }
}
