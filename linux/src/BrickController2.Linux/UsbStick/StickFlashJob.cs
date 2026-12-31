// StickFlashJob: the request, the phases and the progress of one firmware flash of a stick.
using System;
using System.Collections.Generic;
using System.Linq;

namespace BrickController2.Linux.UsbStick;

/// <summary>
/// What to flash and onto which stick. At most one of <see cref="Path"/>, <see cref="Url"/> and <see cref="Content"/> is set (an own
/// file); without any of them the image of <see cref="Origin"/> is used (the bundled image by default).
/// </summary>
/// <param name="Path">File on the host (copied there by the agent, for example with scp).</param>
/// <param name="Url">http(s) address of the image.</param>
/// <param name="Content">The image itself (small images only, see <see cref="StickImageValidator.MaxBytes"/>).</param>
/// <param name="Sha256">Expected SHA-256 of the image as hex; the flash is refused when it differs.</param>
/// <param name="Baud">Baud rate esptool uses (the USB port ignores it, esptool wants a value).</param>
/// <param name="Address">Flash address as hex, <c>0x0</c> for the merged image.</param>
/// <param name="Target">The stick: its MAC or its by-id name. Required when more than one stick is plugged in.</param>
/// <param name="OverwriteUnknown">The caller confirms that a stick without BC2 firmware, or an image that is not a BC2 image, may be written.</param>
/// <param name="Origin">Which image to use when no own file is given: bundled (default) or the newest release.</param>
public sealed record StickFlashRequest(
    string? Path,
    string? Url,
    byte[]? Content,
    string? Sha256 = null,
    int Baud = 460800,
    string Address = "0x0",
    string? Target = null,
    bool OverwriteUnknown = false,
    StickImageOrigin Origin = StickImageOrigin.Bundled);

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
/// The step a running job is in (for the progress display).
/// </summary>
public enum StickFlashPhase
{
    /// <summary>
    /// Looking up the target stick.
    /// </summary>
    Resolving,

    /// <summary>
    /// esptool checks chip, MAC and flash size without writing.
    /// </summary>
    Prechecking,

    /// <summary>
    /// esptool writes the image.
    /// </summary>
    Writing,

    /// <summary>
    /// Waiting for the stick to appear again.
    /// </summary>
    Waiting,

    /// <summary>
    /// Asking the stick which firmware it runs now.
    /// </summary>
    Verifying,

    /// <summary>
    /// Finished successfully.
    /// </summary>
    Done,

    /// <summary>
    /// Finished with an error.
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
    private readonly Action? _changed;
    private StickFlashState _state = StickFlashState.Queued;
    private StickFlashPhase _phase = StickFlashPhase.Resolving;
    private int _percent;
    private string? _error;
    private string? _errorCode;
    private string? _oldFirmware;
    private string? _newFirmware;
    private DateTimeOffset? _finished;

    /// <summary>
    /// Creates a job.
    /// </summary>
    /// <param name="jobId">Identifier handed to the caller.</param>
    /// <param name="target">MAC of the stick that is written.</param>
    /// <param name="imageVersion">Version text of the image.</param>
    /// <param name="imageOrigin">Where the image came from.</param>
    /// <param name="changed">Called after every change of state, phase or progress.</param>
    public StickFlashJob(string jobId, string? target = null, string? imageVersion = null, StickImageOrigin imageOrigin = StickImageOrigin.File, Action? changed = null)
    {
        JobId = jobId;
        Target = target;
        ImageVersion = imageVersion;
        ImageOrigin = imageOrigin;
        _changed = changed;
        Started = DateTimeOffset.UtcNow;
    }

    /// <summary>
    /// Identifier of the job.
    /// </summary>
    public string JobId { get; }

    /// <summary>
    /// MAC of the stick that is written.
    /// </summary>
    public string? Target { get; }

    /// <summary>
    /// Version text of the image (the manifest version, the release tag, the build text of an own file, or null).
    /// </summary>
    public string? ImageVersion { get; }

    /// <summary>
    /// Where the image came from.
    /// </summary>
    public StickImageOrigin ImageOrigin { get; }

    /// <summary>
    /// When the job was accepted.
    /// </summary>
    public DateTimeOffset Started { get; }

    /// <summary>
    /// Current state.
    /// </summary>
    public StickFlashState State => Read(() => _state);

    /// <summary>
    /// Current step.
    /// </summary>
    public StickFlashPhase Phase => Read(() => _phase);

    /// <summary>
    /// Progress of the write, 0 to 100 (0 before the write starts).
    /// </summary>
    public int Percent => Read(() => _percent);

    /// <summary>
    /// Why the job failed (null otherwise): the code, a colon and the sentence.
    /// </summary>
    public string? Error => Read(() => _error);

    /// <summary>
    /// The stable code of the error (for example <c>mac_mismatch</c>), null when there is none.
    /// </summary>
    public string? ErrorCode => Read(() => _errorCode);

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

    internal void SetPhase(StickFlashPhase phase)
    {
        lock (_lock)
        {
            _phase = phase;
            _state = phase switch
            {
                StickFlashPhase.Done => StickFlashState.Done,
                StickFlashPhase.Failed => StickFlashState.Failed,
                _ => StickFlashState.Running,
            };
            if (phase is StickFlashPhase.Done or StickFlashPhase.Failed)
            {
                _finished = DateTimeOffset.UtcNow;
            }
        }

        _changed?.Invoke();
    }

    internal void SetPercent(int percent)
    {
        lock (_lock)
        {
            _percent = Math.Clamp(percent, 0, 100);
        }

        _changed?.Invoke();
    }

    internal void SetOldFirmware(string? oldFirmware)
    {
        lock (_lock)
        {
            _oldFirmware = oldFirmware ?? _oldFirmware;
        }
    }

    internal void Complete(string newFirmware)
    {
        lock (_lock)
        {
            _newFirmware = newFirmware;
            _percent = 100;
        }

        SetPhase(StickFlashPhase.Done);
    }

    internal void Fail(string code, string message)
    {
        lock (_lock)
        {
            _errorCode = code;
            _error = $"{code}: {message}";
        }

        SetPhase(StickFlashPhase.Failed);
    }

    private T Read<T>(Func<T> read)
    {
        lock (_lock)
        {
            return read();
        }
    }
}
