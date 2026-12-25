// Stable error codes of the control tools.
using BrickController2.McpServer.Protocol;

namespace BrickController2.McpServer.Control;

/// <summary>
/// The control tools report policy and state problems as tool errors whose text starts with a stable code
/// (<c>&lt;code&gt;: &lt;text&gt;</c>), because <see cref="McpToolException"/> has no separate code field.
/// </summary>
public static class ControlErrors
{
    /// <summary>
    /// The "allow control" switch is off.
    /// </summary>
    public const string ControlDisabled = "control_disabled";

    /// <summary>
    /// The "allow raw send" switch is off.
    /// </summary>
    public const string RawDisabled = "raw_disabled";

    /// <summary>
    /// No device with this id.
    /// </summary>
    public const string UnknownDevice = "unknown_device";

    /// <summary>
    /// The device cannot be handled by the control tools.
    /// </summary>
    public const string Unsupported = "unsupported";

    /// <summary>
    /// The device is used by a page, the player or another connection owner.
    /// </summary>
    public const string DeviceInUse = "device_in_use";

    /// <summary>
    /// The connection belongs to the app, not to MCP.
    /// </summary>
    public const string NotOwned = "not_owned";

    /// <summary>
    /// The device is not connected.
    /// </summary>
    public const string NotConnected = "not_connected";

    /// <summary>
    /// The connect attempt failed.
    /// </summary>
    public const string ConnectFailed = "connect_failed";

    /// <summary>
    /// The own connect timeout fired.
    /// </summary>
    public const string ConnectTimeout = "connect_timeout";

    /// <summary>
    /// The request was cancelled.
    /// </summary>
    public const string Cancelled = "cancelled";

    /// <summary>
    /// The disconnect did not finish in time.
    /// </summary>
    public const string DisconnectTimeout = "disconnect_timeout";

    /// <summary>
    /// The UI thread did not pick up the work.
    /// </summary>
    public const string UiUnavailable = "ui_unavailable";

    /// <summary>
    /// Too many calls.
    /// </summary>
    public const string RateLimited = "rate_limited";

    /// <summary>
    /// The device threw while setting an output.
    /// </summary>
    public const string SetFailed = "set_failed";

    /// <summary>
    /// The device has no raw profile.
    /// </summary>
    public const string RawUnsupported = "raw_unsupported";

    /// <summary>
    /// The telegram uses a command that is never sent.
    /// </summary>
    public const string DeniedCommand = "denied_command";

    /// <summary>
    /// The telegram does not follow the grammar of the device.
    /// </summary>
    public const string MalformedTelegram = "malformed_telegram";

    /// <summary>
    /// More than 128 bytes or more than 4 messages.
    /// </summary>
    public const string PayloadTooLarge = "payload_too_large";

    /// <summary>
    /// The platform cannot advertise (no advertiser, advertising not supported).
    /// </summary>
    public const string AdvertiseUnsupported = "advertise_unsupported";

    /// <summary>
    /// The advertisement could not be started (Bluetooth off or the platform call failed).
    /// </summary>
    public const string AdvertiseFailed = "advertise_failed";

    /// <summary>
    /// Another advertisement is still running; only one runs at a time.
    /// </summary>
    public const string AdvertiseBusy = "advertise_busy";

    /// <summary>
    /// The device is in the middle of one of its own messages.
    /// </summary>
    public const string DeviceBusy = "device_busy";

    /// <summary>
    /// A BLE write failed.
    /// </summary>
    public const string WriteFailed = "write_failed";

    /// <summary>
    /// Storing or applying changed device settings failed (nothing was changed).
    /// </summary>
    public const string SettingsFailed = "settings_failed";

    /// <summary>
    /// The calibration did not finish within its own timeout (the state of the centre is unknown).
    /// </summary>
    public const string CalibrateTimeout = "calibrate_timeout";

    /// <summary>
    /// The device threw while calibrating or resetting an output.
    /// </summary>
    public const string CalibrateFailed = "calibrate_failed";

    /// <summary>
    /// A page change failed or did not take effect (the text lists the pages that were already closed).
    /// </summary>
    public const string NavigationFailed = "navigation_failed";

    /// <summary>
    /// A device of an open page is still connecting or disconnecting; changing the pages now could leave a connect loop
    /// of a closed page behind. Retry after a moment.
    /// </summary>
    public const string NavigationBusy = "navigation_busy";

    /// <summary>
    /// The page name is not one of the pages <c>navigate</c> can open.
    /// </summary>
    public const string UnknownPage = "unknown_page";

    /// <summary>
    /// No creation with this id or name.
    /// </summary>
    public const string UnknownCreation = "unknown_creation";

    /// <summary>
    /// The creation has no controller profile with this id or name.
    /// </summary>
    public const string UnknownProfile = "unknown_profile";

    /// <summary>
    /// A name matches more than one creation or profile.
    /// </summary>
    public const string Ambiguous = "ambiguous";

    /// <summary>
    /// The page would connect a device that MCP owns a connection to.
    /// </summary>
    public const string DeviceOwnedByMcp = "device_owned_by_mcp";

    /// <summary>
    /// A device scan is running (page or another call), so scanning, renaming and deleting devices are refused.
    /// </summary>
    public const string ScanBusy = "scan_busy";

    /// <summary>
    /// Bluetooth is switched off, so a scan cannot run.
    /// </summary>
    public const string BluetoothOff = "bluetooth_off";

    /// <summary>
    /// Storing the new device name failed (the name is unchanged).
    /// </summary>
    public const string RenameFailed = "rename_failed";

    /// <summary>
    /// Deleting the device failed (the device is still listed).
    /// </summary>
    public const string DeleteFailed = "delete_failed";

    /// <summary>
    /// The device type given to add_manual_devices is not a manual device type of this build.
    /// </summary>
    public const string UnknownDeviceType = "unknown_device_type";

    /// <summary>
    /// The bundle or app JSON is malformed or breaks the schema (the text names the JSON path). Nothing was changed.
    /// </summary>
    public const string InvalidBundle = "invalid_bundle";

    /// <summary>
    /// The bundle has a newer version than this server understands.
    /// </summary>
    public const string UnsupportedVersion = "unsupported_version";

    /// <summary>
    /// The input is a compact (gzip) share string, which this server does not read.
    /// </summary>
    public const string UnsupportedFormat = "unsupported_format";

    /// <summary>
    /// The bundle text is larger than the limit.
    /// </summary>
    public const string BundleTooLarge = "bundle_too_large";

    /// <summary>
    /// A count, length or value of the bundle is beyond the limits.
    /// </summary>
    public const string LimitExceeded = "limit_exceeded";

    /// <summary>
    /// A name is empty, too long or contains control characters.
    /// </summary>
    public const string InvalidName = "invalid_name";

    /// <summary>
    /// Another creation or sequence already has this name (case-insensitive).
    /// </summary>
    public const string NameTaken = "name_taken";

    /// <summary>
    /// No sequence with this id or name.
    /// </summary>
    public const string UnknownSequence = "unknown_sequence";

    /// <summary>
    /// The creation or sequence is open in an editor or the player; <c>navigate back</c> or <c>home</c> frees it.
    /// </summary>
    public const string ItemInUse = "item_in_use";

    /// <summary>
    /// The sequence is still used by creations (use <c>force</c> to delete it anyway).
    /// </summary>
    public const string SequenceReferenced = "sequence_referenced";

    /// <summary>
    /// A test run of this sequence is active; stop it first.
    /// </summary>
    public const string SequenceRunning = "sequence_running";

    /// <summary>
    /// The store (database) failed; nothing was written.
    /// </summary>
    public const string StoreFailed = "store_failed";

    /// <summary>
    /// Some writes were done before a later one failed (the text lists them).
    /// </summary>
    public const string PartialWrite = "partial_write";

    /// <summary>
    /// A lease or sequence run is active on the channel; set the value to 0 first.
    /// </summary>
    public const string ChannelBusy = "channel_busy";

    /// <summary>
    /// The maximum number of simultaneous sequence runs is reached.
    /// </summary>
    public const string TooManyRuns = "too_many_runs";

    /// <summary>
    /// No sequence run with this id.
    /// </summary>
    public const string UnknownRun = "unknown_run";

    /// <summary>
    /// Creates the tool exception for a code.
    /// </summary>
    /// <param name="code">One of the constants of this class.</param>
    /// <param name="text">Human readable explanation.</param>
    public static McpToolException Make(string code, string text) => new($"{code}: {text}");
}
