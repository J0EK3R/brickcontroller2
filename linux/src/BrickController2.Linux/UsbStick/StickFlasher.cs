// StickFlasher: writes a firmware image onto the USB advertiser stick with esptool (job based, one at a time).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.PlatformServices.BluetoothLE.UsbStick;
using Microsoft.Extensions.Logging;

namespace BrickController2.Linux.UsbStick;

/// <summary>
/// Where the firmware image comes from. Exactly one of <see cref="Path"/>, <see cref="Url"/> and <see cref="Content"/> is set.
/// </summary>
/// <param name="Path">File on the host (copied there by the agent, for example with scp).</param>
/// <param name="Url">http(s) address of the image.</param>
/// <param name="Content">The image itself (small images only, see <see cref="StickFlasher.MaxImageBytes"/>).</param>
/// <param name="Sha256">Expected SHA-256 of the image as hex; the flash is refused when it differs.</param>
/// <param name="Baud">Baud rate esptool uses (the USB port ignores it, esptool wants a value).</param>
/// <param name="Address">Flash address as hex, <c>0x0</c> for the merged image of the release.</param>
public sealed record StickFlashRequest(string? Path, string? Url, byte[]? Content, string? Sha256 = null, int Baud = 460800, string Address = "0x0");

/// <summary>
/// States of a flash job.
/// </summary>
public enum StickFlashState
{
    /// <summary>
    /// Accepted, not started yet.
    /// </summary>
    Queued,

    /// <summary>
    /// esptool or the wait for the stick is running.
    /// </summary>
    Running,

    /// <summary>
    /// Written and the stick answered again.
    /// </summary>
    Done,

    /// <summary>
    /// Failed, see <see cref="StickFlashJob.Error"/>.
    /// </summary>
    Failed,
}

/// <summary>
/// One flash job and what happened in it.
/// </summary>
public sealed class StickFlashJob
{
    private readonly object _lock = new();
    private readonly List<string> _log = new();
    private StickFlashState _state = StickFlashState.Queued;
    private string? _error;
    private string? _oldFirmware;
    private string? _newFirmware;
    private DateTimeOffset? _finished;

    /// <summary>
    /// Creates a job.
    /// </summary>
    /// <param name="jobId">Identifier handed to the caller.</param>
    public StickFlashJob(string jobId)
    {
        JobId = jobId;
        Started = DateTimeOffset.UtcNow;
    }

    /// <summary>
    /// Identifier of the job.
    /// </summary>
    public string JobId { get; }

    /// <summary>
    /// When the job was accepted.
    /// </summary>
    public DateTimeOffset Started { get; }

    /// <summary>
    /// Current state.
    /// </summary>
    public StickFlashState State => Read(() => _state);

    /// <summary>
    /// Why the job failed (null otherwise).
    /// </summary>
    public string? Error => Read(() => _error);

    /// <summary>
    /// Firmware version before the flash, when the stick answered.
    /// </summary>
    public string? OldFirmware => Read(() => _oldFirmware);

    /// <summary>
    /// Firmware version that answered after the flash.
    /// </summary>
    public string? NewFirmware => Read(() => _newFirmware);

    /// <summary>
    /// When the job ended (null while it runs).
    /// </summary>
    public DateTimeOffset? Finished => Read(() => _finished);

    /// <summary>
    /// The last lines of the output of the job (esptool and the steps of the flasher).
    /// </summary>
    /// <param name="count">Number of lines.</param>
    public IReadOnlyList<string> LogTail(int count = 40) => Read(() => (IReadOnlyList<string>)_log.TakeLast(count).ToList());

    internal void Log(string line)
    {
        lock (_lock)
        {
            _log.Add(line);
            if (_log.Count > 400)
            {
                _log.RemoveRange(0, _log.Count - 400);
            }
        }
    }

    internal void Set(StickFlashState state, string? error = null, string? oldFirmware = null, string? newFirmware = null)
    {
        lock (_lock)
        {
            _state = state;
            _error = error ?? _error;
            _oldFirmware = oldFirmware ?? _oldFirmware;
            _newFirmware = newFirmware ?? _newFirmware;
            if (state is StickFlashState.Done or StickFlashState.Failed)
            {
                _finished = DateTimeOffset.UtcNow;
            }
        }
    }

    private T Read<T>(Func<T> read)
    {
        lock (_lock)
        {
            return read();
        }
    }
}

/// <summary>
/// Runs a command line program (esptool); replaced by a fake in tests that must not depend on the real tool.
/// </summary>
public interface IStickProcessRunner
{
    /// <summary>
    /// Runs the program and reports every output line.
    /// </summary>
    /// <param name="fileName">Program.</param>
    /// <param name="arguments">Arguments (no shell is involved).</param>
    /// <param name="timeout">Kills the program after this time.</param>
    /// <param name="onLine">Receives each line of standard output and standard error.</param>
    /// <param name="cancellationToken">Kills the program.</param>
    /// <returns>The exit code; -1 when the program was killed because of the timeout.</returns>
    Task<int> RunAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout, Action<string> onLine, CancellationToken cancellationToken);
}

/// <summary>
/// <see cref="IStickProcessRunner"/> on <see cref="Process"/>.
/// </summary>
public sealed class StickProcessRunner : IStickProcessRunner
{
    /// <inheritdoc />
    public async Task<int> RunAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout, Action<string> onLine, CancellationToken cancellationToken)
    {
        var info = new ProcessStartInfo(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = info };
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) { onLine(e.Data); } };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) { onLine(e.Data); } };
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        try
        {
            await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
            process.WaitForExit(); // lets the output handlers finish
            return process.ExitCode;
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            return -1;
        }
    }
}

/// <summary>
/// Flashes the stick through the USB Serial/JTAG port of its ESP32-S3: <c>esptool</c> resets the chip into the ROM bootloader by
/// itself (DTR/RTS sequence of the port, no button needed), writes the merged image at 0x0 and resets it again. A flash needs the port for
/// itself, so the connection is closed first and opened again afterwards; devices of the host that advertise through the stick make
/// the flash refuse (they would be left without a set).
/// </summary>
public sealed class StickFlasher
{
    /// <summary>
    /// Largest image the flasher accepts (the merged image of the stick is far smaller).
    /// </summary>
    public const int MaxImageBytes = 8 * 1024 * 1024;

    /// <summary>
    /// First byte of every ESP image (the bootloader at 0x0 starts with it).
    /// </summary>
    private const byte EspImageMagic = 0xE9;

    private static readonly TimeSpan ReenumerationLimit = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ReenumerationStep = TimeSpan.FromMilliseconds(500);

    private readonly LinuxStickService _service;
    private readonly IStickLocator _locator;
    private readonly string _firmwareDirectory;
    private readonly ILogger _logger;
    private readonly IStickProcessRunner _runner;
    private readonly Func<string?> _esptoolResolver;
    private readonly Func<TimeSpan, Task> _delay;
    private readonly object _lock = new();
    private readonly Dictionary<string, StickFlashJob> _jobs = new();
    private StickFlashJob? _latest;

    /// <summary>
    /// Creates the flasher.
    /// </summary>
    /// <param name="service">The stick service.</param>
    /// <param name="locator">Lists the serial devices (also while the stick is in its ROM bootloader).</param>
    /// <param name="dataDirectory">Data folder of the host; images are stored in <c>stick-firmware</c> below it.</param>
    /// <param name="loggers">Logger factory.</param>
    /// <param name="runner">Runs esptool (tests pass a fake).</param>
    /// <param name="esptoolResolver">Finds esptool; null = <see cref="FindEsptool"/>.</param>
    /// <param name="delay">Waits while the stick re-enumerates (tests pass a fast fake).</param>
    internal StickFlasher(
        LinuxStickService service,
        IStickLocator locator,
        string dataDirectory,
        ILoggerFactory loggers,
        IStickProcessRunner? runner = null,
        Func<string?>? esptoolResolver = null,
        Func<TimeSpan, Task>? delay = null)
    {
        _service = service;
        _locator = locator;
        _firmwareDirectory = Path.Combine(dataDirectory, "stick-firmware");
        _logger = loggers.CreateLogger<StickFlasher>();
        _runner = runner ?? new StickProcessRunner();
        _esptoolResolver = esptoolResolver ?? FindEsptool;
        _delay = delay ?? (span => Task.Delay(span));
    }

    /// <summary>
    /// How long esptool may run before it is stopped (tests shorten it).
    /// </summary>
    internal TimeSpan EsptoolTimeout { get; set; } = TimeSpan.FromSeconds(120);

    /// <summary>
    /// Finds esptool: the environment variable <c>BC2_ESPTOOL</c>, then the virtual environment the installer creates, then the PATH.
    /// </summary>
    /// <returns>The path or program name, or null when esptool is not installed.</returns>
    public static string? FindEsptool()
    {
        var configured = Environment.GetEnvironmentVariable("BC2_ESPTOOL");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return File.Exists(configured) ? configured : null;
        }

        const string installed = "/opt/brickcontroller2/tools/venv/bin/esptool";
        if (File.Exists(installed))
        {
            return installed;
        }

        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        return path.Split(':', StringSplitOptions.RemoveEmptyEntries)
            .SelectMany(directory => new[] { "esptool", "esptool.py" }.Select(name => Path.Combine(directory, name)))
            .FirstOrDefault(File.Exists);
    }

    /// <summary>
    /// The newest job, or the one with the given id.
    /// </summary>
    /// <param name="jobId">Job id or null for the newest job.</param>
    public StickFlashJob? GetJob(string? jobId = null)
    {
        lock (_lock)
        {
            return jobId is null ? _latest : _jobs.GetValueOrDefault(jobId);
        }
    }

    /// <summary>
    /// Checks the request, stores the image and starts the job.
    /// </summary>
    /// <param name="request">What to flash.</param>
    /// <returns>The job; it runs in the background.</returns>
    /// <exception cref="StickToolException">invalid_argument, flash_busy, sets_in_use, esptool_missing, invalid_image or sha_mismatch.</exception>
    public async Task<StickFlashJob> StartAsync(StickFlashRequest request)
    {
        ValidateRequest(request);
        var esptool = _esptoolResolver()
            ?? throw new StickToolException("esptool_missing", "esptool is not installed. Run install-linux.sh --with-stick-tools or set BC2_ESPTOOL (see docs/usb-stick.md).");
        if (_service.DeviceCount > 0)
        {
            throw new StickToolException("sets_in_use", "Devices of the host advertise through the stick: disconnect them first.");
        }

        var imagePath = await StoreImageAsync(request).ConfigureAwait(false);
        var job = new StickFlashJob(Guid.NewGuid().ToString("N")[..12]);
        lock (_lock)
        {
            if (_latest is { State: StickFlashState.Queued or StickFlashState.Running })
            {
                throw new StickToolException("flash_busy", $"Flash job {_latest.JobId} is still running.");
            }

            _jobs[job.JobId] = job;
            _latest = job;
        }

        _ = Task.Run(() => RunAsync(job, request, esptool, imagePath));
        return job;
    }

    /// <summary>
    /// The steps of a job: close the port, run esptool, wait for the stick to come back, probe it.
    /// </summary>
    private async Task RunAsync(StickFlashJob job, StickFlashRequest request, string esptool, string imagePath)
    {
        string? oldFirmware = null;
        try
        {
            job.Set(StickFlashState.Running);
            await _service.EnsureConnectedAsync(forceProbe: true).ConfigureAwait(false);
            var before = _service.GetStatus();
            oldFirmware = before.Firmware;
            var port = before.Port ?? _locator.ListCandidatePortNames().FirstOrDefault()
                ?? throw new StickToolException("no_stick", "No serial device with the USB identity of the stick (303A:1001) was found.");
            job.Log($"stick on {port}, firmware {oldFirmware ?? "unknown (no answer)"}");
            job.Set(StickFlashState.Running, oldFirmware: oldFirmware);

            using (_service.BeginExclusive())
            {
                await _service.ReplaceConnectionAsync().ConfigureAwait(false);
                var arguments = new[]
                {
                    "--chip", "esp32s3", "--port", port, "--baud", request.Baud.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    "--before", "default_reset", "--after", "hard_reset", "write_flash", request.Address, imagePath,
                };
                job.Log("esptool " + string.Join(' ', arguments));
                var exit = await _runner.RunAsync(esptool, arguments, EsptoolTimeout, job.Log, CancellationToken.None).ConfigureAwait(false);
                if (exit != 0)
                {
                    throw new StickToolException("flash_failed", exit == -1
                        ? "esptool did not finish within 120 s and was stopped."
                        : $"esptool failed with exit code {exit}. If the chip does not enter its bootloader, unplug the stick, hold its button while plugging it in and flash again.");
                }
            }

            var newFirmware = await WaitForStickAsync(job).ConfigureAwait(false);
            job.Set(StickFlashState.Done, newFirmware: newFirmware);
            _logger.LogInformation("Stick flashed: {Old} -> {New}", oldFirmware, newFirmware);
        }
        catch (StickToolException ex)
        {
            job.Log(ex.Message);
            job.Set(StickFlashState.Failed, $"{ex.Code}: {ex.Message}", oldFirmware);
            _logger.LogWarning("Stick flash failed: {Message}", ex.Message);
        }
        catch (Exception ex)
        {
            job.Log(ex.Message);
            job.Set(StickFlashState.Failed, "flash_failed: " + ex.Message, oldFirmware);
            _logger.LogWarning(ex, "Stick flash failed");
        }
    }

    /// <summary>
    /// Waits until the stick shows up again after the reset and answers HELLO.
    /// </summary>
    /// <returns>The firmware version that answered.</returns>
    private async Task<string> WaitForStickAsync(StickFlashJob job)
    {
        job.Log("waiting for the stick to come back");
        var waited = TimeSpan.Zero;
        while (waited <= ReenumerationLimit)
        {
            if (_locator.ListCandidatePortNames().Count > 0 && await _service.EnsureConnectedAsync(forceProbe: true).ConfigureAwait(false))
            {
                var firmware = _service.GetStatus().Firmware ?? "unknown";
                job.Log($"stick answers, firmware {firmware}");
                return firmware;
            }

            await _delay(ReenumerationStep).ConfigureAwait(false);
            waited += ReenumerationStep;
        }

        throw new StickToolException("flash_failed", "The image was written, but the stick did not answer within 15 s. Unplug it and plug it in again.");
    }

    /// <summary>
    /// Argument checks that need neither the stick nor the file.
    /// </summary>
    private static void ValidateRequest(StickFlashRequest request)
    {
        var sources = (request.Path is null ? 0 : 1) + (request.Url is null ? 0 : 1) + (request.Content is null ? 0 : 1);
        if (sources != 1)
        {
            throw new StickToolException("invalid_argument", "Give exactly one of path, url and base64.");
        }

        if (!System.Text.RegularExpressions.Regex.IsMatch(request.Address, "^0x[0-9a-fA-F]{1,8}$"))
        {
            throw new StickToolException("invalid_argument", "address must be hexadecimal, for example 0x0.");
        }

        if (request.Baud is < 9600 or > 2_000_000)
        {
            throw new StickToolException("invalid_argument", "baud must be between 9600 and 2000000.");
        }

        if (request.Sha256 is not null && !System.Text.RegularExpressions.Regex.IsMatch(request.Sha256, "^[0-9a-fA-F]{64}$"))
        {
            throw new StickToolException("invalid_argument", "sha256 must be 64 hex digits.");
        }
    }

    /// <summary>
    /// Reads the image from its source, checks size, SHA-256 and the image magic, and stores it below the data folder.
    /// </summary>
    /// <returns>Path of the stored image.</returns>
    private async Task<string> StoreImageAsync(StickFlashRequest request)
    {
        byte[] image;
        if (request.Content is not null)
        {
            image = request.Content;
        }
        else if (request.Path is not null)
        {
            var file = new FileInfo(request.Path);
            if (!file.Exists)
            {
                throw new StickToolException("invalid_argument", $"File {request.Path} does not exist.");
            }

            if (file.Length > MaxImageBytes)
            {
                throw new StickToolException("invalid_image", $"The file is larger than {MaxImageBytes / 1024 / 1024} MB.");
            }

            image = await File.ReadAllBytesAsync(request.Path).ConfigureAwait(false);
        }
        else
        {
            image = await DownloadAsync(request.Url!).ConfigureAwait(false);
        }

        if (image.Length is 0 or > MaxImageBytes)
        {
            throw new StickToolException("invalid_image", $"The image must have between 1 byte and {MaxImageBytes / 1024 / 1024} MB.");
        }

        if (request.Sha256 is not null && !string.Equals(Convert.ToHexString(SHA256.HashData(image)), request.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new StickToolException("sha_mismatch", "The SHA-256 of the image does not match.");
        }

        if (request.Address.Equals("0x0", StringComparison.OrdinalIgnoreCase) && image[0] != EspImageMagic)
        {
            throw new StickToolException("invalid_image", "An image for address 0x0 must be a merged ESP image (it starts with 0xE9).");
        }

        Directory.CreateDirectory(_firmwareDirectory);
        var stored = Path.Combine(_firmwareDirectory, $"stick-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}-{Convert.ToHexString(SHA256.HashData(image))[..8]}.bin");
        await File.WriteAllBytesAsync(stored, image).ConfigureAwait(false);
        return stored;
    }

    /// <summary>
    /// Downloads an image over http(s), at most <see cref="MaxImageBytes"/>.
    /// </summary>
    private static async Task<byte[]> DownloadAsync(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            throw new StickToolException("invalid_argument", "url must be an http or https address.");
        }

        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        try
        {
            using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > MaxImageBytes)
            {
                throw new StickToolException("invalid_image", $"The download is larger than {MaxImageBytes / 1024 / 1024} MB.");
            }

            return await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            throw new StickToolException("invalid_argument", $"Download failed: {ex.Message}");
        }
    }
}
