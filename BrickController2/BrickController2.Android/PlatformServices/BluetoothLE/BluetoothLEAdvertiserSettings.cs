using System;

namespace BrickController2.Droid.PlatformServices.BluetoothLE;

/// <summary>
/// The tuning values of the Android advertiser in one place.
/// Change them here (or at runtime in a debug build) to compare variants on a device.
/// </summary>
internal static class BluetoothLEAdvertiserSettings
{
    /// <summary>
    /// Smallest and largest number of advertising sets
    /// </summary>
    private const int MinSetCount = 1;
    private const int MaxSetCount = 4;

    /// <summary>
    /// Advertising interval of one set in milliseconds (the minimum interval of the legacy advertising set)
    /// </summary>
    private const int AdvertisingIntervalMs = 100;

    private static int _setCount = 2;

    /// <summary>
    /// Number of advertising sets that are tried to run in parallel (clamped to 1..4).
    /// 1 behaves like a single advertiser. Whether the phone really runs that many is not known beforehand,
    /// the group continues with fewer sets if a start fails.
    /// </summary>
    public static int SetCount
    {
        get => _setCount;
        set => _setCount = Math.Clamp(value, MinSetCount, MaxSetCount);
    }

    /// <summary>
    /// Minimum spacing between two updates of the advertised data.
    /// An update faster than the advertising interval cannot reach the air anyway, so 20 ms is far
    /// below the useful limit while still keeping the command rate to the controller at 50 per second.
    /// </summary>
    public static TimeSpan UpdatePacing { get; set; } = TimeSpan.FromMilliseconds(20);

    /// <summary>
    /// Delay between the starts of two sets, so their advertising events are spread over the interval
    /// as evenly as the controller allows.
    /// </summary>
    public static TimeSpan StaggerDelay => TimeSpan.FromMilliseconds((double)AdvertisingIntervalMs / SetCount);
}
