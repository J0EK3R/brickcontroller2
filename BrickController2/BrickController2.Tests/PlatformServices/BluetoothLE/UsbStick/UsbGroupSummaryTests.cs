// Tests of the one-line summary of the USB stick settings group (mocked services, fake string lookup).
using System;
using BrickController2.PlatformServices.BluetoothLE.UsbStick;
using BrickController2.PlatformServices.BluetoothLE.UsbStick.Settings;
using BrickController2.UI.Services.Settings;
using FluentAssertions;
using Moq;
using Xunit;

namespace BrickController2.Tests.PlatformServices.BluetoothLE.UsbStick;

public class UsbGroupSummaryTests
{
    /// <summary>
    /// Fake texts: the key itself.
    /// </summary>
    private sealed class KeyStrings : IUsbStickStrings
    {
        public string Get(string key) => key;
        public string Get(string key, string extra) => key + " " + extra;
    }

    private readonly Mock<IUsbAdvertiserService> _advertiser = new();
    private readonly Mock<IUsbGattService> _gatt = new();

    public UsbGroupSummaryTests()
    {
        _advertiser.SetupProperty(a => a.Mode, UsbAdvertiserMode.Auto);
        _advertiser.SetupGet(a => a.Status).Returns(new UsbStickStatus(UsbStickState.NotFound, null, null));
        _gatt.SetupProperty(g => g.GattMode, UsbGattMode.Auto);
    }

    private UsbGroupSummary Summary() => new(_advertiser.Object, _gatt.Object, new KeyStrings(), a => a());

    private void SetStatus(UsbStickState state, string? port = null)
        => _advertiser.SetupGet(a => a.Status).Returns(new UsbStickStatus(state, port, "0.1.0"));

    [Fact]
    public void GroupId_IsTheGroupOfTheRows()
    {
        Summary().GroupId.Should().Be("UsbStick");
    }

    [Theory]
    [InlineData(UsbStickState.NotFound, "UsbSummaryNotFound")]
    [InlineData(UsbStickState.Lost, "UsbSummaryLost")]
    [InlineData(UsbStickState.Incompatible, "UsbSummaryIncompatible")]
    public void Summary_WithoutAUsableStick_ShowsTheState(UsbStickState state, string expected)
    {
        SetStatus(state);

        Summary().Summary.Should().Be(expected);
    }

    [Theory]
    [InlineData(UsbAdvertiserMode.Auto, UsbGattMode.Auto, "COM7 \u00B7 UsbSummaryAdvertiser \u00B7 UsbSummaryGatt")]
    [InlineData(UsbAdvertiserMode.Off, UsbGattMode.Auto, "COM7 \u00B7 UsbSummaryGatt")]
    [InlineData(UsbAdvertiserMode.Auto, UsbGattMode.WindowsOnly, "COM7 \u00B7 UsbSummaryAdvertiser")]
    [InlineData(UsbAdvertiserMode.Auto, UsbGattMode.StickOnly, "COM7 \u00B7 UsbSummaryAdvertiser \u00B7 UsbSummaryGatt")]
    public void Summary_WithAStick_ShowsThePortAndTheModesInUse(UsbAdvertiserMode advertiser, UsbGattMode gatt, string expected)
    {
        _advertiser.Object.Mode = advertiser;
        _gatt.Object.GattMode = gatt;
        SetStatus(UsbStickState.Connected, "COM7");

        Summary().Summary.Should().Be(expected);
    }

    [Fact]
    public void Summary_WithAnIdleStickWithoutPortName_SaysConnected()
    {
        SetStatus(UsbStickState.Idle);

        Summary().Summary.Should().Be("UsbSummaryConnected \u00B7 UsbSummaryAdvertiser \u00B7 UsbSummaryGatt");
    }

    [Fact]
    public void Summary_WhenTheStickIsNotUsedAtAll_SaysSo_WhateverTheStickState()
    {
        _advertiser.Object.Mode = UsbAdvertiserMode.Off;
        _gatt.Object.GattMode = UsbGattMode.WindowsOnly;
        SetStatus(UsbStickState.Connected, "COM7");

        Summary().Summary.Should().Be("UsbSummaryOff");
    }

    [Fact]
    public void Summary_RaisesPropertyChanged_ForAdvertiserAndGattEvents_UntilDetached()
    {
        var summary = Summary();
        var raised = 0;
        summary.PropertyChanged += (_, e) => raised += e.PropertyName == nameof(ISettingsGroupSummary.Summary) ? 1 : 0;
        summary.Attach();

        _advertiser.Raise(a => a.StatusChanged += null, EventArgs.Empty);
        _gatt.Raise(g => g.StatusChanged += null, EventArgs.Empty);
        summary.Detach();
        _advertiser.Raise(a => a.StatusChanged += null, EventArgs.Empty);
        _gatt.Raise(g => g.StatusChanged += null, EventArgs.Empty);

        raised.Should().Be(2);
    }
}
