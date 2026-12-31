// FakeEsptool: an in-memory esptool for the flasher tests (version, flash-id and write-flash with scriptable output and side effects).
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.Linux.UsbStick;

namespace BrickController2.Linux.Tests.UsbStick;

/// <summary>
/// Plays the part of esptool 4 or 5. Every call is recorded; the output of <c>flash-id</c> is the captured output of a real ESP32-S3 with
/// the MAC and flash size of the test, and a write can run a callback that changes the world (a stick that now answers, a renumbered tty).
/// </summary>
internal sealed class FakeEsptool : IStickProcessRunner
{
    /// <summary>
    /// What <c>esptool version</c> prints (esptool 5.7.0 by default).
    /// </summary>
    public string VersionText { get; set; } = "esptool v5.7.0\n5.7.0";

    /// <summary>
    /// MAC the chip reports in <c>flash-id</c> (any case, esptool prints lower case).
    /// </summary>
    public string ChipMac { get; set; } = "70:af:09:df:54:68";

    /// <summary>
    /// Flash size line of <c>flash-id</c>.
    /// </summary>
    public string FlashSize { get; set; } = "8MB";

    /// <summary>
    /// Replaces the output of <c>flash-id</c> completely when set.
    /// </summary>
    public string[]? FlashIdLines { get; set; }

    /// <summary>
    /// Exit code of <c>flash-id</c>.
    /// </summary>
    public int FlashIdExit { get; set; }

    /// <summary>
    /// Exit code of the write.
    /// </summary>
    public int WriteExit { get; set; }

    /// <summary>
    /// Runs after <c>flash-id</c> has printed (for example renumber the tty).
    /// </summary>
    public Action? AfterFlashId { get; set; }

    /// <summary>
    /// Runs while the write "happens" (for example the stick now runs the new firmware); gets the arguments.
    /// </summary>
    public Action<IReadOnlyList<string>>? OnWrite { get; set; }

    /// <summary>
    /// Answers of the next <c>flash-id</c> runs in order (output, exit code); when empty the normal answer is given.
    /// </summary>
    public Queue<(string[] Lines, int Exit)> FlashIdScript { get; } = new();

    /// <summary>
    /// Answers of the next writes in order (output, exit code); when empty the normal write happens.
    /// </summary>
    public Queue<(string[] Lines, int Exit)> WriteScript { get; } = new();

    /// <summary>
    /// The output of esptool when it cannot reach the bootloader.
    /// </summary>
    public static readonly string[] ConnectFailure =
    [
        "esptool v5.7.0",
        "Connecting......",
        "A fatal error occurred: Failed to connect to ESP32-S3: No serial data received.",
    ];

    /// <summary>
    /// All runs in order: the arguments of each.
    /// </summary>
    public List<IReadOnlyList<string>> Calls { get; } = new();

    /// <summary>
    /// The runs that wrote (write-flash / write_flash).
    /// </summary>
    public IEnumerable<IReadOnlyList<string>> Writes => Calls.Where(IsWrite);

    /// <summary>
    /// The runs that read the chip (flash-id / flash_id).
    /// </summary>
    public IEnumerable<IReadOnlyList<string>> FlashIds => Calls.Where(c => c.Contains("flash-id") || c.Contains("flash_id"));

    private static bool IsWrite(IReadOnlyList<string> call) => call.Contains("write-flash") || call.Contains("write_flash");

    /// <inheritdoc />
    public Task<int> RunAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout, Action<string> onLine, CancellationToken cancellationToken)
    {
        lock (Calls)
        {
            Calls.Add(arguments.ToArray());
        }

        if (arguments.SequenceEqual(EsptoolCommandSet.VersionArguments))
        {
            VersionText.Split('\n').ToList().ForEach(onLine);
            return Task.FromResult(0);
        }

        if (IsWrite(arguments) && WriteScript.Count > 0)
        {
            var (scripted, scriptedExit) = WriteScript.Dequeue();
            scripted.ToList().ForEach(onLine);
            return Task.FromResult(scriptedExit);
        }

        if (!IsWrite(arguments) && FlashIdScript.Count > 0)
        {
            var (scripted, scriptedExit) = FlashIdScript.Dequeue();
            scripted.ToList().ForEach(onLine);
            return Task.FromResult(scriptedExit);
        }

        if (IsWrite(arguments))
        {
            // the progress lines of esptool 4 and its deprecation note for the underscore spelling
            onLine("Warning: Deprecated: Command 'write_flash' is deprecated. Use 'write-flash' instead.");
            onLine("Writing at 0x00010000... (30 %)");
            onLine("Writing at 0x00020000... (100 %)");
            OnWrite?.Invoke(arguments);
            return Task.FromResult(WriteExit);
        }

        (FlashIdLines ?? CapturedFlashId()).ToList().ForEach(onLine);
        AfterFlashId?.Invoke();
        return Task.FromResult(FlashIdExit);
    }

    /// <summary>
    /// The output of esptool 5.7.0 on the real stick, with this fake's MAC and flash size.
    /// </summary>
    public string[] CapturedFlashId() =>
    [
        "esptool v5.7.0",
        "Serial port /dev/serial/by-id/usb-Espressif_USB_JTAG_serial_debug_unit-if00:",
        "Connecting...",
        "Detecting chip type... ESP32-S3",
        "Chip type:          ESP32-S3 (QFN56) (revision v0.2)",
        "Features:           Wi-Fi, BT 5 (LE), Dual Core + LP Core, 240MHz, Embedded Flash 8MB (GD)",
        "USB mode:           USB-Serial/JTAG",
        $"MAC:                {ChipMac}",
        $"Detected flash size: {FlashSize}",
        "Hard resetting via RTS pin...",
    ];
}
