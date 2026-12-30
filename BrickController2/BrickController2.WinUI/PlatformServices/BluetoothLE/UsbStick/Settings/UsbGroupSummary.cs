// One-line summary of the "USB stick" group on the settings page, shown below the header while the group is collapsed.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using BrickController2.UI.Services.Settings;

namespace BrickController2.PlatformServices.BluetoothLE.UsbStick.Settings;

/// <summary>
/// Summary of the USB stick group: "not found" (or lost / incompatible) while there is no usable stick, otherwise the
/// serial port and the modes in use, e.g. "COM7 · advertiser · GATT". Registered in Autofac as
/// <see cref="ISettingsGroupSummary"/>.
/// </summary>
public sealed class UsbGroupSummary : ISettingsGroupSummary
{
    /// <summary>
    /// Separates the parts of the summary.
    /// </summary>
    public const string Separator = " \u00B7 ";

    private readonly IUsbAdvertiserService _advertiser;
    private readonly IUsbGattService _gatt;
    private readonly IUsbStickStrings _strings;
    private readonly Action<Action> _dispatch;

    /// <summary>
    /// Creates the summary.
    /// </summary>
    /// <param name="advertiser">The advertiser service (mode and stick state).</param>
    /// <param name="gatt">The GATT service (mode).</param>
    /// <param name="strings">Lookup of the USB stick texts.</param>
    /// <param name="dispatch">Runs an action on the UI thread (the stick events come from background threads).</param>
    public UsbGroupSummary(IUsbAdvertiserService advertiser, IUsbGattService gatt, IUsbStickStrings strings, Action<Action> dispatch)
    {
        _advertiser = advertiser;
        _gatt = gatt;
        _strings = strings;
        _dispatch = dispatch;
    }

    /// <inheritdoc />
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <inheritdoc />
    public string GroupId => UsbSettingsItemBase.UsbStickGroupId;

    /// <inheritdoc />
    public string Summary
    {
        get
        {
            var advertiserOn = _advertiser.Mode != UsbAdvertiserMode.Off;
            var gattOn = _gatt.GattMode != UsbGattMode.WindowsOnly;
            if (!advertiserOn && !gattOn)
            {
                // both modes keep the stick out of use: the stick state is irrelevant
                return _strings.Get("UsbSummaryOff");
            }

            var status = _advertiser.Status;
            switch (status.State)
            {
                case UsbStickState.Connected:
                case UsbStickState.Idle:
                    var parts = new List<string> { string.IsNullOrEmpty(status.PortName) ? _strings.Get("UsbSummaryConnected") : status.PortName };
                    if (advertiserOn)
                    {
                        parts.Add(_strings.Get("UsbSummaryAdvertiser"));
                    }

                    if (gattOn)
                    {
                        parts.Add(_strings.Get("UsbSummaryGatt"));
                    }

                    return string.Join(Separator, parts);
                case UsbStickState.Lost:
                    return _strings.Get("UsbSummaryLost");
                case UsbStickState.Incompatible:
                    return _strings.Get("UsbSummaryIncompatible");
                default:
                    return _strings.Get("UsbSummaryNotFound");
            }
        }
    }

    /// <inheritdoc />
    public void Attach()
    {
        _advertiser.StatusChanged += OnChanged;
        _gatt.StatusChanged += OnChanged;
    }

    /// <inheritdoc />
    public void Detach()
    {
        _advertiser.StatusChanged -= OnChanged;
        _gatt.StatusChanged -= OnChanged;
    }

    // The stick events come from background threads: marshal to the UI thread before raising the property change.
    private void OnChanged(object? sender, EventArgs e)
        => _dispatch(() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Summary))));
}
