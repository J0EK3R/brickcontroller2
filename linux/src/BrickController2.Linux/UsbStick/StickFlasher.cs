// StickFlasher: writes a firmware image onto ONE chosen USB advertiser stick with esptool (job based, one at a time).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace BrickController2.Linux.UsbStick;

/// <summary>
/// Flashes a stick through the USB Serial/JTAG port of its ESP32-S3: <c>esptool</c> resets the chip into the ROM bootloader by itself
/// (DTR/RTS sequence of the port, no button needed), writes the merged image at 0x0 and resets it again.
/// The target is always explicit: the stick is named by its MAC, looked up again right before every step that can renumber its tty,
/// checked with esptool (chip, MAC, flash size) before anything is written, and only the re-enumeration of the SAME MAC counts after the
/// write. A stick that is not the one the host advertises through is flashed without touching the connection of the host; the
/// target is reserved so that neither the hot plug poll nor a device creation opens it meanwhile.
/// </summary>
public sealed class StickFlasher
{
    /// <summary>
    /// Largest image the flasher accepts (the merged image of the stick is far smaller).
    /// </summary>
    public const int MaxImageBytes = StickImageValidator.MaxBytes;

    private const int KeptImages = 5;
    private const string Chip = "esp32s3";

    private static readonly TimeSpan PrecheckPortLimit = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Longest wait for the host to find its stick again before the end of a job is published.
    /// </summary>
    private static readonly TimeSpan ReconnectLimit = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Pause before esptool tries to connect again.
    /// </summary>
    private static readonly TimeSpan RetryPause = TimeSpan.FromSeconds(1);

    /// <summary>
    /// How often the read only pre-check is repeated after a connect failure.
    /// </summary>
    private const int PrecheckRetries = 2;

    /// <summary>
    /// How often the write is repeated after a connect failure before anything was written.
    /// </summary>
    private const int WriteRetries = 1;
    private static readonly TimeSpan Step = TimeSpan.FromMilliseconds(500);

    private readonly LinuxStickService _service;
    private readonly StickFirmwareCatalog _catalog;
    private readonly string _firmwareDirectory;
    private readonly ILogger _logger;
    private readonly IStickProcessRunner _runner;
    private readonly Func<string?> _esptoolResolver;
    private readonly Func<TimeSpan, Task> _delay;
    private readonly object _lock = new();
    private readonly Dictionary<string, StickFlashJob> _jobs = new();
    private readonly Dictionary<string, EsptoolCommandSet> _dialects = new(StringComparer.Ordinal);
    private StickFlashJob? _latest;

    /// <summary>
    /// Creates the flasher.
    /// </summary>
    /// <param name="service">The stick service (it knows the sticks, the connection and the reservations).</param>
    /// <param name="catalog">Bundled image and release check.</param>
    /// <param name="dataDirectory">Data folder of the host; images are stored in <c>stick-firmware</c> below it.</param>
    /// <param name="loggers">Logger factory.</param>
    /// <param name="runner">Runs esptool (tests pass a fake).</param>
    /// <param name="esptoolResolver">Finds esptool; null = <see cref="FindEsptool"/>.</param>
    /// <param name="delay">Waits while the stick re-enumerates (tests pass a fast fake).</param>
    public StickFlasher(
        LinuxStickService service,
        StickFirmwareCatalog catalog,
        string dataDirectory,
        ILoggerFactory loggers,
        IStickProcessRunner? runner = null,
        Func<string?>? esptoolResolver = null,
        Func<TimeSpan, Task>? delay = null)
    {
        _service = service;
        _catalog = catalog;
        _firmwareDirectory = Path.Combine(dataDirectory, "stick-firmware");
        _logger = loggers.CreateLogger<StickFlasher>();
        _runner = runner ?? new StickProcessRunner();
        _esptoolResolver = esptoolResolver ?? FindEsptool;
        _delay = delay ?? (span => Task.Delay(span));
    }

    /// <summary>
    /// Raised (on any thread) when a job changed its phase, progress or state.
    /// </summary>
    public event EventHandler? Changed;

    /// <summary>
    /// The catalog the flasher takes bundled and release images from.
    /// </summary>
    public StickFirmwareCatalog Catalog => _catalog;

    /// <summary>
    /// How long esptool may run before it is stopped (tests shorten it).
    /// </summary>
    internal TimeSpan EsptoolTimeout { get; set; } = TimeSpan.FromSeconds(120);

    /// <summary>
    /// How long the flasher waits for the written stick to answer again (tests shorten it).
    /// </summary>
    internal TimeSpan AnswerLimit { get; set; } = TimeSpan.FromSeconds(15);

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

        const string installed = "/opt/brickcontroller2-tools/venv/bin/esptool";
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
    /// Picks the target out of the sticks that exist now.
    /// </summary>
    /// <param name="sticks">The sticks (fresh from sysfs).</param>
    /// <param name="target">MAC or by-id name; null = the only stick.</param>
    /// <exception cref="StickToolException">no_stick, target_ambiguous, target_not_found or target_no_mac.</exception>
    public static StickCandidate ResolveTarget(IReadOnlyList<StickCandidate> sticks, string? target)
    {
        if (string.IsNullOrWhiteSpace(target))
        {
            return sticks.Count switch
            {
                0 => throw new StickToolException("no_stick", "No serial device with the USB identity of the stick (303A:1001) was found."),
                1 => Checked(sticks[0]),
                _ => throw new StickToolException("target_ambiguous", $"{sticks.Count} sticks are plugged in: name the stick to flash by its MAC address."),
            };
        }

        var mac = StickSelection.NormalizeMac(target);
        var matches = sticks.Where(s => mac is not null
            ? string.Equals(StickSelection.NormalizeMac(s.Serial), mac, StringComparison.Ordinal)
            : string.Equals(s.ById, Path.GetFileName(target), StringComparison.Ordinal)).ToList();
        return matches.Count switch
        {
            0 => throw new StickToolException("target_not_found", $"No stick {target} is plugged in."),
            1 => Checked(matches[0]),
            _ => throw new StickToolException("target_ambiguous", $"More than one stick matches {target}."),
        };

        static StickCandidate Checked(StickCandidate candidate) => StickSelection.NormalizeMac(candidate.Serial) is null
            ? throw new StickToolException("target_no_mac", $"The stick on {candidate.Port} reports no USB serial number (MAC), so it cannot be told apart safely and is not flashed.")
            : candidate;
    }

    /// <summary>
    /// Checks the request, loads and verifies the image, resolves and checks the target and starts the job.
    /// </summary>
    /// <param name="request">What to flash and onto which stick.</param>
    /// <returns>The job; it runs in the background.</returns>
    /// <exception cref="StickToolException">invalid_argument, flash_busy, esptool_missing, invalid_image, sha_mismatch, not_esp32s3, no_stick,
    /// target_ambiguous, target_not_found, target_no_mac, stick_busy, needs_confirmation_overwrite, needs_confirmation_foreign_image or sets_in_use.</exception>
    public async Task<StickFlashJob> StartAsync(StickFlashRequest request)
    {
        ValidateRequest(request);
        ThrowWhenBusy();
        var esptool = _esptoolResolver()
            ?? throw new StickToolException("esptool_missing", "esptool is not installed. Run install-linux.sh --with-stick-tools or set BC2_ESPTOOL (see docs/usb-stick.md).");

        var (image, origin, version) = await LoadImageAsync(request).ConfigureAwait(false);
        var info = StickImageValidator.Inspect(image, request.Sha256);
        version = origin == StickImageOrigin.File ? info.BuildVersion : version;

        var target = ResolveTarget(_service.ListSticks(), request.Target);
        var inUse = _service.IsInUse(target);

        // The stick is reserved before it is probed, so that neither the hot plug poll nor a device creation can open it between
        // the probe and the write. A stick in use is reserved later: its live connection must not be disturbed by a refused request.
        // The firmware the stick runs BEFORE the write is read now: once the target is reserved, the status lists it without firmware.
        var mac = StickSelection.NormalizeMac(target.Serial)!;
        var oldFirmware = inUse ? _service.GetStatus().Sticks?.FirstOrDefault(s => s.Mac == mac)?.Firmware : null;
        var reservation = inUse ? null : _service.ReserveStick(target);
        try
        {
            var state = StickCandidateState.InUse;
            if (!inUse)
            {
                var probe = await _service.ProbeCandidateAsync(target).ConfigureAwait(false);
                state = probe.State;
                oldFirmware = probe.Firmware; // null when the stick has no BC2 firmware
            }

            RequireConfirmations(request, info, state);
            if (inUse && _service.DeviceCount > 0)
            {
                throw new StickToolException("sets_in_use", "Devices of the host advertise through this stick: disconnect them first.");
            }

            reservation ??= _service.ReserveStick(target);
            var imagePath = await StoreImageAsync(image).ConfigureAwait(false);
            var job = CreateJob(target, origin, version, oldFirmware);
            var handedOver = reservation;
            reservation = null; // the job owns the reservation from here on and releases it when it ends
            _ = Task.Run(() => RunAsync(job, request, esptool, imagePath, info, inUse, handedOver));
            return job;
        }
        finally
        {
            reservation?.Dispose(); // every refusal and failure before the hand-over
        }
    }

    /// <summary>
    /// Registers the job of a request that passed all checks (and refuses when another job started meanwhile).
    /// </summary>
    /// <param name="target">The stick to flash.</param>
    /// <param name="origin">Where the image comes from.</param>
    /// <param name="version">Version of the image.</param>
    /// <param name="oldFirmware">Firmware the stick ran before the write (null when it had no BC2 firmware).</param>
    private StickFlashJob CreateJob(StickCandidate target, StickImageOrigin origin, string? version, string? oldFirmware)
    {
        var mac = StickSelection.NormalizeMac(target.Serial)!;
        var job = new StickFlashJob(Guid.NewGuid().ToString("N")[..12], mac, version, origin, () => Changed?.Invoke(this, EventArgs.Empty));
        lock (_lock)
        {
            ThrowWhenBusy();
            _jobs[job.JobId] = job;
            _latest = job;
        }

        job.SetOldFirmware(oldFirmware);
        return job;
    }

    /// <summary>
    /// Refuses to start while another job runs.
    /// </summary>
    private void ThrowWhenBusy()
    {
        lock (_lock)
        {
            if (_latest is { State: StickFlashState.Queued or StickFlashState.Running })
            {
                throw new StickToolException("flash_busy", $"Flash job {_latest.JobId} is still running.");
            }
        }
    }

    /// <summary>
    /// Overwriting something that is not a BC2 stick, or writing something that is not a BC2 image, needs the caller's explicit yes.
    /// </summary>
    private static void RequireConfirmations(StickFlashRequest request, StickImageInfo image, StickCandidateState state)
    {
        if (state == StickCandidateState.Busy)
        {
            throw new StickToolException("stick_busy", "The port of the stick is held by another program; close it and try again.");
        }

        var isBc2 = state is StickCandidateState.InUse or StickCandidateState.Bc2Firmware or StickCandidateState.Incompatible;
        if (!isBc2 && !request.OverwriteUnknown)
        {
            throw new StickToolException("needs_confirmation_overwrite", "This stick does not run BC2 stick firmware (or did not answer): its current firmware would be overwritten. Confirm with overwriteUnknown.");
        }

        if (!image.IsBc2Image && !request.OverwriteUnknown)
        {
            throw new StickToolException("needs_confirmation_foreign_image", "The image is not a BC2 stick image (no bc2-usb-advertiser application descriptor). Confirm with overwriteUnknown.");
        }
    }

    /// <summary>
    /// The steps of a job (the target is already reserved by StartAsync; the reservation ends here): check it with esptool, write, wait for the same MAC, ask it.
    /// </summary>
    private async Task RunAsync(StickFlashJob job, StickFlashRequest request, string esptool, string imagePath, StickImageInfo image, bool targetInUse, IDisposable reservation)
    {
        var mac = job.Target!;
        var service = _service;
        IDisposable? exclusive = null;
        var restoreConnection = targetInUse || service.PreferredId == mac;
        // the end of the job (done or failed) is only published after the clean-up below: whoever sees a finished job may
        // start the next one or look at the host's connection, and both must already be in their final state
        Action? publishResult = null;
        try
        {
            job.SetPhase(StickFlashPhase.Resolving);
            var candidate = FindByMac(mac) ?? throw new StickToolException("target_not_found", $"The stick {mac} is no longer plugged in.");
            if (targetInUse)
            {
                // the port of the host's own connection has to be closed first; devices were refused in StartAsync
                exclusive = service.BeginExclusive();
                await service.ReplaceConnectionAsync().ConfigureAwait(false);
            }

            job.Log($"target {mac} on {candidate.Port}, firmware {job.OldFirmware ?? "unknown"}");
            var commands = await DetectDialectAsync(esptool, job).ConfigureAwait(false);

            job.SetPhase(StickFlashPhase.Prechecking);
            await PrecheckAsync(job, esptool, commands, mac, request, image).ConfigureAwait(false);

            job.SetPhase(StickFlashPhase.Writing);
            // from here on the stick may end up in any state: what was known about it is not shown any more
            service.ForgetProbe(mac);
            candidate = await WaitForCandidateAsync(mac, PrecheckPortLimit).ConfigureAwait(false)
                ?? throw new StickToolException("target_not_found", $"The stick {mac} disappeared after the check (unplugged?). Nothing was written.");
            await WriteAsync(job, esptool, commands, candidate, request, imagePath).ConfigureAwait(false);

            job.SetPhase(StickFlashPhase.Waiting);
            var newFirmware = await WaitForTargetAsync(job, mac).ConfigureAwait(false);
            publishResult = () => job.Complete(newFirmware);
            _logger.LogInformation("Stick {Mac} flashed: {Old} -> {New}", mac, job.OldFirmware, newFirmware);
        }
        catch (StickToolException ex)
        {
            job.Log(ex.Message);
            publishResult = () => job.Fail(ex.Code, ex.Message);
            _logger.LogWarning("Stick flash failed: {Message}", ex.Message);
        }
        catch (Exception ex)
        {
            job.Log(ex.Message);
            publishResult = () => job.Fail("flash_failed", ex.Message);
            _logger.LogWarning(ex, "Stick flash failed");
        }
        finally
        {
            // every step runs and the result is always published, even when a release throws: a job that stays Running blocks every new flash
            Release(reservation.Dispose);
            Release(() => exclusive?.Dispose());
            try
            {
                if (restoreConnection)
                {
                    await ReconnectAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                publishResult?.Invoke();
            }
        }
    }

    /// <summary>
    /// Runs one clean-up step; a failure is only logged so that the remaining steps still run.
    /// </summary>
    /// <param name="step">The step.</param>
    private void Release(Action step)
    {
        try
        {
            step();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Clean-up step after the flash failed");
        }
    }

    /// <summary>
    /// Lets the host find its stick again after the job (best effort; a failure is only logged). The wait is bounded because the end of the
    /// job is published after it: a probe that never answers must not keep the job running for ever.
    /// </summary>
    private async Task ReconnectAsync()
    {
        using var limit = new CancellationTokenSource(ReconnectLimit);
        try
        {
            await _service.EnsureConnectedAsync(forceProbe: true, limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested)
        {
            _logger.LogWarning("Reconnect after the flash took longer than {Seconds} s and was given up", ReconnectLimit.TotalSeconds);
        }
        catch (Exception ex)
        {
            _logger.LogDebug("Reconnect after the flash failed: {Message}", ex.Message);
        }
    }

    /// <summary>
    /// Runs <c>esptool version</c> once per esptool and chooses the dialect; an esptool that does not answer gets the underscores.
    /// </summary>
    private async Task<EsptoolCommandSet> DetectDialectAsync(string esptool, StickFlashJob job)
    {
        lock (_lock)
        {
            if (_dialects.TryGetValue(esptool, out var known))
            {
                return known;
            }
        }

        var lines = new List<string>();
        var exit = await _runner.RunAsync(esptool, EsptoolCommandSet.VersionArguments, TimeSpan.FromSeconds(10), lines.Add, CancellationToken.None).ConfigureAwait(false);
        var commands = EsptoolCommandSet.FromVersionOutput(exit == 0 ? string.Join('\n', lines) : null);
        job.Log($"esptool {commands.Version ?? "(version unknown)"}, {commands.Dialect} spelling");
        lock (_lock)
        {
            _dialects[esptool] = commands;
        }

        return commands;
    }

    /// <summary>
    /// Connects with esptool without writing: the chip must be an ESP32-S3, the MAC must be the target's, the flash must hold the image.
    /// </summary>
    private async Task PrecheckAsync(StickFlashJob job, string esptool, EsptoolCommandSet commands, string mac, StickFlashRequest request, StickImageInfo image)
    {
        var (lines, exit) = await RunFlashIdAsync(job, esptool, commands, mac, request).ConfigureAwait(false);

        if (StickEsptoolOutput.FindWrongChip(lines) is { } wrong)
        {
            throw new StickToolException("not_esp32s3", $"The stick is not an ESP32-S3 ({wrong}). Nothing was written.");
        }

        if (exit != 0)
        {
            throw new StickToolException("precheck_failed", exit == -1
                ? "esptool did not answer within 120 s and was stopped. Nothing was written."
                : $"esptool could not read the stick (exit code {exit}). Nothing was written. If the chip does not enter its bootloader, unplug the stick, hold its button while plugging it in and try again.");
        }

        var chip = StickEsptoolOutput.ParseChipInfo(lines);
        if (!chip.IsEsp32S3)
        {
            throw new StickToolException("not_esp32s3", $"The stick did not report an ESP32-S3 ({chip.Chip ?? "no chip line"}). Nothing was written.");
        }

        if (!string.Equals(chip.Mac, mac, StringComparison.Ordinal))
        {
            throw new StickToolException("mac_mismatch", $"esptool talked to a stick with MAC {chip.Mac ?? "unknown"}, not to {mac}. Nothing was written.");
        }

        StickImageValidator.CheckFits(image, chip.FlashBytes);
        job.Log($"checked: {chip.Chip}, MAC {chip.Mac}, {chip.FlashBytes / 1024 / 1024} MB flash");
    }

    /// <summary>
    /// Runs <c>flash-id</c> (read only). The first esptool call right after the host let go of the port often fails at "Connecting", so a
    /// connect failure is tried again up to <see cref="PrecheckRetries"/> more times: after a pause and with the port looked up again. A wrong
    /// chip, a MAC mismatch or any other answer is final and never retried.
    /// </summary>
    private async Task<(List<string> Lines, int Exit)> RunFlashIdAsync(StickFlashJob job, string esptool, EsptoolCommandSet commands, string mac, StickFlashRequest request)
    {
        for (var attempt = 0; ; attempt++)
        {
            var candidate = await WaitForCandidateAsync(mac, PrecheckPortLimit).ConfigureAwait(false)
                ?? throw new StickToolException("target_not_found", $"The stick {mac} is no longer plugged in.");
            var lines = new List<string>();
            var arguments = commands.FlashId(Chip, EsptoolPortOf(candidate), request.Baud);
            job.Log("esptool " + string.Join(' ', arguments));
            var exit = await _runner.RunAsync(esptool, arguments, EsptoolTimeout, line => { lines.Add(line); job.Log(line); }, CancellationToken.None).ConfigureAwait(false);

            var retry = exit > 0 && attempt < PrecheckRetries && StickEsptoolOutput.FindWrongChip(lines) is null && StickEsptoolOutput.IsConnectFailure(lines);
            if (!retry)
            {
                return (lines, exit);
            }

            job.Log($"esptool could not connect (attempt {attempt + 1} of {PrecheckRetries + 1}); trying again");
            await _delay(RetryPause).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Writes the image; the percent of the output drives the progress. A failure to connect before anything was erased or written is
    /// tried once more; a failure after that is final.
    /// </summary>
    private async Task WriteAsync(StickFlashJob job, string esptool, EsptoolCommandSet commands, StickCandidate candidate, StickFlashRequest request, string imagePath)
    {
        var mac = job.Target!;
        for (var attempt = 0; ; attempt++)
        {
            var arguments = commands.WriteFlash(Chip, EsptoolPortOf(candidate), request.Baud, request.Address, imagePath);
            job.Log("esptool " + string.Join(' ', arguments));
            var lines = new List<string>();
            var exit = await _runner.RunAsync(esptool, arguments, EsptoolTimeout, line =>
            {
                lines.Add(line);
                job.Log(line);
                if (StickEsptoolOutput.ParseProgress(line) is { } percent)
                {
                    job.SetPercent(percent);
                }

                if (StickEsptoolOutput.IsDeprecationNote(line))
                {
                    _logger.LogDebug("esptool: {Line}", line);
                }
            }, CancellationToken.None).ConfigureAwait(false);
            if (exit == 0)
            {
                return;
            }

            // Only a failure to connect before anything was erased or written may be tried again (once); a failure after that is final.
            if (exit > 0 && attempt < WriteRetries && StickEsptoolOutput.IsConnectFailure(lines) && !StickEsptoolOutput.WritingStarted(lines))
            {
                job.Log("esptool could not connect before writing; trying once more");
                await _delay(RetryPause).ConfigureAwait(false);
                candidate = await WaitForCandidateAsync(mac, PrecheckPortLimit).ConfigureAwait(false)
                    ?? throw new StickToolException("target_not_found", $"The stick {mac} disappeared before the second try. Nothing was written.");
                continue;
            }

            throw new StickToolException("flash_failed", exit == -1
                ? "esptool did not finish within 120 s and was stopped."
                : $"esptool failed with exit code {exit}. If the chip does not enter its bootloader, unplug the stick, hold its button while plugging it in and flash again.");
        }
    }

    /// <summary>
    /// Waits until the stick WITH THIS MAC shows up again and answers HELLO. An answer from another stick never counts: only the
    /// candidate with the target MAC is probed.
    /// </summary>
    /// <returns>The firmware version that answered.</returns>
    private async Task<string> WaitForTargetAsync(StickFlashJob job, string mac)
    {
        job.Log($"waiting for the stick {mac} to come back");
        var waited = TimeSpan.Zero;
        while (waited <= AnswerLimit)
        {
            var candidate = FindByMac(mac);
            if (candidate is not null)
            {
                job.SetPhase(StickFlashPhase.Verifying);
                var started = Stopwatch.GetTimestamp();
                var result = await _service.ProbeCandidateAsync(candidate).ConfigureAwait(false);
                waited += Stopwatch.GetElapsedTime(started); // a probe of a silent stick takes its time as well
                if (result.State == StickCandidateState.Bc2Firmware)
                {
                    var firmware = result.Firmware ?? "unknown";
                    job.Log($"stick {mac} answers, firmware {firmware}");
                    return firmware;
                }

                job.SetPhase(StickFlashPhase.Waiting);
            }

            await _delay(Step).ConfigureAwait(false);
            waited += Step;
        }

        throw new StickToolException("flash_failed", $"The image was written, but the stick {mac} did not answer within {AnswerLimit.TotalSeconds:0} s. Unplug it and plug it in again.");
    }

    /// <summary>
    /// The candidate with this MAC right now, or null.
    /// </summary>
    private StickCandidate? FindByMac(string mac)
        => _service.ListSticks().FirstOrDefault(c => string.Equals(StickSelection.NormalizeMac(c.Serial), mac, StringComparison.Ordinal));

    /// <summary>
    /// Waits (up to <paramref name="limit"/>) until a candidate with this MAC exists; the tty may be renumbered by the reset of a step before.
    /// </summary>
    private async Task<StickCandidate?> WaitForCandidateAsync(string mac, TimeSpan limit)
    {
        var waited = TimeSpan.Zero;
        while (true)
        {
            var candidate = FindByMac(mac);
            if (candidate is not null || waited >= limit)
            {
                return candidate;
            }

            await _delay(Step).ConfigureAwait(false);
            waited += Step;
        }
    }

    /// <summary>
    /// The device name for esptool: the by-id link (it holds the MAC and survives a renumbered tty).
    /// </summary>
    /// <exception cref="StickToolException">no_by_id_link: without the link the tty node would be used, and a renumbered tty could hit another stick.</exception>
    private string EsptoolPortOf(StickCandidate candidate)
        => _service.EsptoolPath(candidate)
            ?? throw new StickToolException("no_by_id_link", $"The stick on {candidate.Port} has no /dev/serial/by-id link (is the udev rule installed?), so it cannot be addressed safely. Nothing was written.");

    /// <summary>
    /// Argument checks that need neither the stick nor the file.
    /// </summary>
    private static void ValidateRequest(StickFlashRequest request)
    {
        var sources = (request.Path is null ? 0 : 1) + (request.Url is null ? 0 : 1) + (request.Content is null ? 0 : 1);
        if (sources > 1)
        {
            throw new StickToolException("invalid_argument", "Give at most one of path, url and base64.");
        }

        if (sources == 1 && request.Origin != StickImageOrigin.File && request.Origin != StickImageOrigin.Bundled)
        {
            throw new StickToolException("invalid_argument", "An own file cannot be combined with the release source.");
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

        if (!request.Address.Equals("0x0", StringComparison.OrdinalIgnoreCase))
        {
            throw new StickToolException("invalid_argument", "Only the merged image at address 0x0 can be flashed.");
        }
    }

    // Folders the service cannot see: it runs with PrivateTmp (its own empty /tmp) and ProtectHome (no /home, /root, /run/user).
    private static readonly string[] HiddenFolders = ["/tmp/", "/var/tmp/", "/home/", "/root/", "/run/user/"];

    /// <summary>
    /// The error for a file that cannot be found. A file below /tmp or /home may exist for the user but not for the service (systemd
    /// sandbox), so the message says that and names a folder the service can read.
    /// </summary>
    /// <param name="path">The path the caller gave.</param>
    private string MissingFileMessage(string path)
    {
        if (!HiddenFolders.Any(folder => path.StartsWith(folder, StringComparison.Ordinal)))
        {
            return $"File {path} does not exist.";
        }

        return $"File {path} does not exist or the service cannot see it: the service runs with a private /tmp and without access to /home, so a file there " +
               $"is invisible to it. Copy the file to {_firmwareDirectory} (or below /opt/brickcontroller2) and give that path, or send the image as contentBase64.";
    }

    /// <summary>
    /// Gets the image from its source: an own file (path, url, content), the bundled image or the newest release.
    /// </summary>
    /// <returns>The image, where it came from and its version text (null for an own file; the build text is read from the image later).</returns>
    private async Task<(byte[] Image, StickImageOrigin Origin, string? Version)> LoadImageAsync(StickFlashRequest request)
    {
        if (request.Content is not null)
        {
            return (request.Content, StickImageOrigin.File, null);
        }

        if (request.Path is not null)
        {
            var file = new FileInfo(request.Path);
            if (!file.Exists)
            {
                throw new StickToolException("invalid_argument", MissingFileMessage(request.Path));
            }

            if (file.Length > MaxImageBytes)
            {
                throw new StickToolException("invalid_image", $"The file is larger than {MaxImageBytes / 1024 / 1024} MB.");
            }

            return (await File.ReadAllBytesAsync(request.Path).ConfigureAwait(false), StickImageOrigin.File, null);
        }

        if (request.Url is not null)
        {
            return (await Catalog.DownloadUrlAsync(request.Url).ConfigureAwait(false), StickImageOrigin.File, null);
        }

        if (request.Origin == StickImageOrigin.Release)
        {
            // an explicit request for the release image is also the explicit "check for updates"
            var check = _catalog.LastCheck is { HasInstallableImage: true } known ? known : await _catalog.CheckReleaseAsync().ConfigureAwait(false);
            var release = check.HasInstallableImage ? check.Image! : throw new StickToolException("release_unavailable", check.Message);
            return (await _catalog.DownloadAsync(release).ConfigureAwait(false), StickImageOrigin.Release, release.Tag.TrimStart('v'));
        }

        var (bundled, content) = await _catalog.LoadBundledAsync().ConfigureAwait(false);
        return (content, StickImageOrigin.Bundled, bundled.Version);
    }

    /// <summary>
    /// Stores the verified image below the data folder (esptool reads it from there) and keeps only the newest few copies.
    /// </summary>
    /// <returns>Path of the stored image.</returns>
    private async Task<string> StoreImageAsync(byte[] image)
    {
        Directory.CreateDirectory(_firmwareDirectory);
        var stored = Path.Combine(_firmwareDirectory, $"stick-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}-{Convert.ToHexString(SHA256.HashData(image))[..8]}.bin");
        await File.WriteAllBytesAsync(stored, image).ConfigureAwait(false);
        foreach (var old in Directory.GetFiles(_firmwareDirectory, "stick-*.bin").OrderByDescending(f => f, StringComparer.Ordinal).Skip(KeptImages))
        {
            File.Delete(old);
        }

        return stored;
    }
}
