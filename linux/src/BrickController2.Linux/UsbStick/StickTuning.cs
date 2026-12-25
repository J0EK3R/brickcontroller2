// StickTuning: host side parameters of the stick that an agent (or a person) can change while the host runs.
using System;
using System.Text.Json;
using BrickController2.PlatformServices.BluetoothLE.UsbStick;
using BrickController2.UI.Services.Preferences;

namespace BrickController2.Linux.UsbStick;

/// <summary>
/// Overrides applied to every set a device starts on the stick. A null value keeps what the device asks for (its own advertising
/// interval class and TX power class).
/// </summary>
/// <param name="IntervalUnits">Advertising interval in 0.625 ms units that replaces the interval of the device, or null.</param>
/// <param name="TxPowerDbm">TX power in dBm that replaces the TX power of the device (127 = maximum of the controller), or null.</param>
public sealed record StickTuning(ushort? IntervalUnits = null, sbyte? TxPowerDbm = null)
{
    /// <summary>
    /// Smallest interval the protocol allows (20 ms), used while the limits of the stick are not known.
    /// </summary>
    public const ushort ProtocolMinInterval = 32;

    /// <summary>
    /// Largest interval the protocol allows (10.24 s), used while the limits of the stick are not known.
    /// </summary>
    public const ushort ProtocolMaxInterval = 16384;

    /// <summary>
    /// Checks the values against the limits the stick reported in its HELLO answer (the protocol limits when it is not known).
    /// </summary>
    /// <param name="info">Capabilities of the connected stick or null.</param>
    /// <returns>A message when a value is out of range, otherwise null.</returns>
    public string? Validate(StickInfo? info)
    {
        var min = info?.MinInterval ?? ProtocolMinInterval;
        var max = info?.MaxInterval ?? ProtocolMaxInterval;
        if (IntervalUnits is { } interval && (interval < min || interval > max))
        {
            return $"intervalUnits must be between {min} and {max} (0.625 ms units).";
        }

        return null;
    }
}

/// <summary>
/// Persists the <see cref="StickTuning"/> in the preferences of the host (one JSON string) so it survives a restart.
/// </summary>
public sealed class StickTuningStore
{
    /// <summary>
    /// Name of the preference.
    /// </summary>
    public const string PreferenceKey = "UsbStickTuning";

    private readonly IPreferencesService _preferences;

    /// <summary>
    /// Creates the store.
    /// </summary>
    /// <param name="preferences">Preferences of the host.</param>
    public StickTuningStore(IPreferencesService preferences)
    {
        _preferences = preferences;
    }

    /// <summary>
    /// Reads the stored tuning; a missing or unreadable value means "no overrides".
    /// </summary>
    public StickTuning Load()
    {
        try
        {
            var text = _preferences.Get(PreferenceKey, string.Empty);
            return string.IsNullOrEmpty(text) ? new StickTuning() : JsonSerializer.Deserialize<StickTuning>(text) ?? new StickTuning();
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or FormatException or InvalidCastException)
        {
            return new StickTuning();
        }
    }

    /// <summary>
    /// Stores the tuning.
    /// </summary>
    public void Save(StickTuning tuning) => _preferences.Set(PreferenceKey, JsonSerializer.Serialize(tuning));
}
