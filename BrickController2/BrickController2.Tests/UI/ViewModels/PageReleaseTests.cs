// Unit tests of the three pages that drive devices (device page, channel setup, player): closing the page zeroes the outputs
// before the device is disconnected, holds advertising devices briefly only when they were driven, and never blocks the caller.
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.CreationManagement;
using BrickController2.DeviceManagement;
using BrickController2.BusinessLogic;
using BrickController2.PlatformServices.InputDevice;
using BrickController2.PlatformServices.InputDeviceService;
using BrickController2.Tests.UI.Helpers;
using BrickController2.UI.Services.Dialog;
using BrickController2.UI.Services.Navigation;
using BrickController2.UI.Services.Translation;
using BrickController2.UI.ViewModels;
using FluentAssertions;
using Moq;
using Xunit;

namespace BrickController2.Tests.UI.ViewModels;

public class PageReleaseTests
{
    private static readonly TimeSpan Hold = TimeSpan.FromMilliseconds(500);

    private readonly FakeClock _clock = new();
    private readonly Mock<IDeviceManager> _deviceManager = new();
    private readonly Mock<IDialogService> _dialog = new();

    public PageReleaseTests()
    {
        _deviceManager.Setup(m => m.IsBluetoothOnAsync()).ReturnsAsync(true);
        // run the connect action like the real dialog does
        _dialog.Setup(d => d.ShowProgressDialogAsync(It.IsAny<bool>(), It.IsAny<Func<IProgressDialog, CancellationToken, Task>>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns<bool, Func<IProgressDialog, CancellationToken, Task>, string, string?, string?, CancellationToken>(
                async (_, action, _, _, _, token) =>
                {
                    await action(Mock.Of<IProgressDialog>(), token);
                    return new ProgressDialogResult(false);
                });
    }

    private static FakeAdvertisingDevice Advertising(FakeBehavior b)
    {
        var d = new FakeAdvertisingDevice(b);
        d.SetState(DeviceState.Connected);
        return d;
    }

    private static Mock<ITranslationService> Translation()
    {
        var t = new Mock<ITranslationService>();
        t.Setup(x => x.Translate(It.IsAny<string>())).Returns<string>(k => k);
        return t;
    }

    private DevicePageViewModel DevicePage(Device device)
        => new(Mock.Of<INavigationService>(), Translation().Object, _deviceManager.Object, _dialog.Object, new NavigationParameters(("device", device)), _clock);

    private static async Task SettleAsync(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++)
        {
            await Task.Delay(10);
        }
    }

    // ---- device page ----

    [Fact]
    public async Task DevicePage_HeldSliders_AreZeroedBeforeDisconnect_AllChannels()
    {
        var b = new FakeBehavior { Channels = 4 };
        var page = DevicePage(Advertising(b));
        page.DeviceOutputs.ElementAt(0).Output = 80;
        page.DeviceOutputs.ElementAt(1).Output = -50;
        b.Log.Clear();

        page.OnDisappearing();
        await _clock.WaitForTimerAsync();
        _clock.Advance(Hold);
        await SettleAsync(() => b.Log.Entries.Contains("disconnect"));

        b.Log.Entries.Should().Equal("set 0 0", "set 1 0", "set 2 0", "set 3 0", "disconnect");
    }

    [Fact]
    public async Task DevicePage_DrivenAdvertisingDevice_IsHeldForTheZeroHold()
    {
        var b = new FakeBehavior();
        var page = DevicePage(Advertising(b));
        page.DeviceOutputs.First().Output = 80;

        page.OnDisappearing();
        await _clock.WaitForTimerAsync();
        _clock.Advance(TimeSpan.FromMilliseconds(499));
        await Task.Delay(50);
        b.Log.Entries.Should().NotContain("disconnect");

        _clock.Advance(TimeSpan.FromMilliseconds(1));
        await SettleAsync(() => b.Log.Entries.Contains("disconnect"));
        b.Log.Entries.Count(e => e == "disconnect").Should().Be(1);
    }

    [Fact]
    public async Task DevicePage_NeverDriven_IsDisconnectedWithoutWaiting()
    {
        var b = new FakeBehavior();
        var page = DevicePage(Advertising(b));

        page.OnDisappearing(); // the clock is never advanced

        await SettleAsync(() => b.Log.Entries.Contains("disconnect"));
        b.Log.Entries.Should().Contain("disconnect");
        _clock.PendingTimers.Should().Be(0);
    }

    [Fact]
    public async Task DevicePage_SliderReleasedLongAgo_IsDisconnectedWithoutWaiting()
    {
        var b = new FakeBehavior();
        var page = DevicePage(Advertising(b));
        page.DeviceOutputs.First().Output = 80;
        page.DeviceOutputs.First().Output = 0;
        _clock.Advance(TimeSpan.FromSeconds(2));

        page.OnDisappearing();

        await SettleAsync(() => b.Log.Entries.Contains("disconnect"));
        b.Log.Entries.Should().Contain("disconnect");
    }

    [Fact]
    public async Task DevicePage_SliderReleasedRecently_OnlyWaitsForTheRemainder()
    {
        var b = new FakeBehavior();
        var page = DevicePage(Advertising(b));
        page.DeviceOutputs.First().Output = 80;
        page.DeviceOutputs.First().Output = 0;
        _clock.Advance(TimeSpan.FromMilliseconds(400));

        page.OnDisappearing();
        await _clock.WaitForTimerAsync();
        _clock.Advance(TimeSpan.FromMilliseconds(100));

        await SettleAsync(() => b.Log.Entries.Contains("disconnect"));
        b.Log.Entries.Should().Contain("disconnect");
    }

    [Fact]
    public async Task DevicePage_GattDevice_IsZeroedAndDisconnectedWithoutHold()
    {
        var b = new FakeBehavior { Channels = 2 };
        var device = new FakeGattDevice(b);
        device.SetState(DeviceState.Connected);
        var page = DevicePage(device);
        page.DeviceOutputs.First().Output = 80;
        b.Log.Clear();

        page.OnDisappearing();

        await SettleAsync(() => b.Log.Entries.Contains("disconnect"));
        b.Log.Entries.Should().Equal("set 0 0", "set 1 0", "disconnect");
    }

    [Fact]
    public async Task DevicePage_OnDisappearing_DoesNotBlockTheCaller()
    {
        var b = new FakeBehavior();
        var page = DevicePage(Advertising(b));
        page.DeviceOutputs.First().Output = 80;

        // returns although the hold is still pending (async void, nothing waits on the clock)
        page.OnDisappearing();
        await _clock.WaitForTimerAsync();

        _clock.PendingTimers.Should().Be(1);
        b.Log.Entries.Should().NotContain("disconnect");
        _clock.Advance(Hold);
        await SettleAsync(() => b.Log.Entries.Contains("disconnect"));
    }

    [Fact]
    public async Task DevicePage_ReopenedDuringTheHold_DoesNotConnectBeforeTheReleaseFinished()
    {
        var b = new FakeBehavior { DisconnectGate = new TaskCompletionSource() };
        var device = Advertising(b);
        var first = DevicePage(device);
        first.DeviceOutputs.First().Output = 80;

        first.OnDisappearing();
        await _clock.WaitForTimerAsync();

        var second = DevicePage(device);
        second.OnAppearing();
        _clock.Advance(Hold);                 // hold over -> device enters Disconnecting and waits on the gate
        await SettleAsync(() => device.DeviceState == DeviceState.Disconnecting);
        await Task.Delay(200);                // the new page would have connected by now if it did not wait

        b.Log.Entries.Should().NotContain("connect");

        b.DisconnectGate.SetResult();
        await SettleAsync(() => b.Log.Entries.Contains("connect"));
        b.Log.Entries.Should().Contain("connect");
        b.Log.Entries.IndexOf("connect").Should().BeGreaterThan(b.Log.Entries.IndexOf("disconnect"));

        second.OnDisappearing();
    }

    // ---- channel setup page ----

    [Fact]
    public async Task ChannelSetupPage_HeldTestValue_IsZeroedBeforeDisconnect()
    {
        var b = new FakeBehavior { Channels = 2 };
        var device = Advertising(b);
        var action = new ControllerAction { DeviceId = device.Id, Channel = 1, ChannelOutputType = ChannelOutputType.StepperMotor };
        var page = new ChannelSetupPageViewModel(Mock.Of<INavigationService>(), Translation().Object, _deviceManager.Object, _dialog.Object,
            new NavigationParameters(("device", device), ("controlleraction", action), ("ischanneltest", true)), _clock);
        // the servo test button leaves the value (reset=false); a stepper action has output processing from the start, so no reconnect happens
        page.ServoTestCommand.Execute("1");
        await SettleAsync(() => b.Log.Entries.Contains("set 1 1"));
        b.Log.Clear();

        page.OnDisappearing();
        await _clock.WaitForTimerAsync();
        _clock.Advance(Hold);
        await SettleAsync(() => b.Log.Entries.Contains("disconnect"));

        b.Log.Entries.Should().Equal("set 0 0", "set 1 0", "disconnect");
    }

    // ---- player page ----

    [Fact]
    public async Task PlayerPage_PlayedInput_ZeroesAllDevicesBeforeDisconnectWithOneHold()
    {
        var b1 = new FakeBehavior { Channels = 1 };
        var b2 = new FakeBehavior { Channels = 1, Address = "00:99" };
        var d1 = Advertising(b1);
        var d2 = new FakeAdvertisingDevice(b2);
        d2.SetState(DeviceState.Connected);
        _deviceManager.Setup(m => m.GetDeviceById(d1.Id)).Returns(d1);
        _deviceManager.Setup(m => m.GetDeviceById(d2.Id)).Returns(d2);

        var creation = new Creation();
        var profile = new ControllerProfile();
        var ev = new ControllerEvent();
        ev.ControllerActions.Add(new ControllerAction { DeviceId = d1.Id, Channel = 0 });
        ev.ControllerActions.Add(new ControllerAction { DeviceId = d2.Id, Channel = 0 });
        profile.ControllerEvents.Add(ev);
        creation.ControllerProfiles.Add(profile);

        var inputService = new Mock<IInputDeviceEventService>();
        var page = new PlayerPageViewModel(Mock.Of<INavigationService>(), Translation().Object, _deviceManager.Object, _dialog.Object,
            inputService.Object, Mock.Of<IPlayLogic>(), new NavigationParameters(("creation", creation)), _clock);
        page.OnAppearing();
        inputService.Raise(s => s.InputDeviceEvent += null, this, new InputDeviceEventArgs("pad", InputDeviceEventType.Axis, "x", 1f));

        page.OnDisappearing();
        await _clock.WaitForTimerAsync();
        _clock.PendingTimers.Should().Be(1);
        _clock.Advance(Hold);
        await SettleAsync(() => b1.Log.Entries.Contains("disconnect"));

        b1.Log.Entries.Should().Equal("set 0 0", "disconnect");
        await SettleAsync(() => b2.Log.Entries.Contains("disconnect"));
        b2.Log.Entries.Should().Equal("set 0 0", "disconnect");
    }
}
