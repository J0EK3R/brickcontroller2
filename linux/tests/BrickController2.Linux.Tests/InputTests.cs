// Tests of the browser gamepad mapper, WebInputDevice and WebInputDeviceService.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Autofac;
using BrickController2.Linux.Input;
using BrickController2.PlatformServices.InputDevice;
using BrickController2.PlatformServices.InputDeviceService;
using FluentAssertions;
using Xunit;

namespace BrickController2.Linux.Tests;

public class BrowserGamepadMapperTests
{
    private static float[] Buttons(params (int Index, float Value)[] set)
    {
        var buttons = new float[17];
        foreach (var (index, value) in set)
        {
            buttons[index] = value;
        }

        return buttons;
    }

    private static float Axis(IReadOnlyDictionary<(InputDeviceEventType, string), float> map, string code) => map[(InputDeviceEventType.Axis, code)];

    private static float Button(IReadOnlyDictionary<(InputDeviceEventType, string), float> map, string code) => map[(InputDeviceEventType.Button, code)];

    [Fact]
    public void SnapshotAlwaysContainsEveryCode()
    {
        var map = BrowserGamepadMapper.Map([], []);

        map.Keys.Should().BeEquivalentTo(BrowserGamepadMapper.AllCodes.Select(c => (c.Type, c.Code)));
        map.Values.Should().OnlyContain(v => v == 0f);
    }

    [Theory]
    [InlineData(0, "X")]
    [InlineData(1, "Y")]
    [InlineData(2, "Z")]
    [InlineData(3, "Rz")]
    public void SticksMapToXYZRzWithoutInversion(int index, string code)
    {
        var axes = new float[4];
        axes[index] = 0.5f;

        Axis(BrowserGamepadMapper.Map(axes, []), code).Should().Be(0.5f);

        axes[index] = -0.5f;
        Axis(BrowserGamepadMapper.Map(axes, []), code).Should().Be(-0.5f);
    }

    [Theory]
    [InlineData(0.04f, 0f)]
    [InlineData(-0.04f, 0f)]
    [InlineData(0.06f, 0.06f)]
    [InlineData(0.96f, 1f)]
    [InlineData(-0.96f, -1f)]
    [InlineData(5f, 1f)]
    [InlineData(float.NaN, 0f)]
    public void DeadZoneAndSnap(float raw, float expected) => Axis(BrowserGamepadMapper.Map([raw], []), "X").Should().BeApproximately(expected, 1e-6f);

    [Fact]
    public void TriggersBecomeBrakeAndGasAxes()
    {
        var map = BrowserGamepadMapper.Map([], Buttons((6, 0.4f), (7, 1f)));

        Axis(map, "Brake").Should().BeApproximately(0.4f, 1e-6f);
        Axis(map, "Gas").Should().Be(1f);
    }

    [Theory]
    [InlineData(12, "HatY", -1f)]
    [InlineData(13, "HatY", 1f)]
    [InlineData(14, "HatX", -1f)]
    [InlineData(15, "HatX", 1f)]
    public void DPadBecomesHatAxes(int button, string code, float expected) => Axis(BrowserGamepadMapper.Map([], Buttons((button, 1f))), code).Should().Be(expected);

    [Fact]
    public void OppositeDPadButtonsPreferPositive() => Axis(BrowserGamepadMapper.Map([], Buttons((12, 1f), (13, 1f))), "HatY").Should().Be(1f);

    [Theory]
    [InlineData(0, "ButtonA")]
    [InlineData(1, "ButtonB")]
    [InlineData(2, "ButtonX")]
    [InlineData(3, "ButtonY")]
    [InlineData(4, "ButtonL1")]
    [InlineData(5, "ButtonR1")]
    [InlineData(8, "ButtonSelect")]
    [InlineData(9, "ButtonStart")]
    [InlineData(10, "ButtonThumbl")]
    [InlineData(11, "ButtonThumbr")]
    public void ButtonsUseTheWinUiNames(int index, string code)
    {
        Button(BrowserGamepadMapper.Map([], Buttons((index, 1f))), code).Should().Be(1f);
        Button(BrowserGamepadMapper.Map([], Buttons((index, 0.4f))), code).Should().Be(0f, "below the press threshold");
    }
}

[Collection("process-environment")]
public class WebInputDeviceServiceTests
{
    private static IReadOnlyDictionary<(InputDeviceEventType, string), float> One(string code, float value)
        => new Dictionary<(InputDeviceEventType, string), float> { [(InputDeviceEventType.Axis, code)] = value };

    [Fact]
    public async Task DeviceAppearsWhilePlayingAndForwardsOnlyChanges()
    {
        using var h = await Harness.CreateAsync();
        var service = h.Container.Resolve<WebInputDeviceService>();
        var events = h.Container.Resolve<IInputDeviceEventService>();
        var received = new List<InputDeviceEventArgs>();
        service.Attach("circuit-a", "Chrome");

        service.HasDevice("circuit-a").Should().BeFalse("devices only exist while somebody listens");
        EventHandler<InputDeviceEventArgs> handler = (_, e) => received.Add(e);
        events.InputDeviceEvent += handler;

        service.HasDevice("circuit-a").Should().BeTrue();
        service.Submit("circuit-a", One("X", 0.5f)).Should().BeTrue();
        service.Submit("circuit-a", One("X", 0.5f)); // unchanged: no event
        service.Submit("circuit-a", One("X", 0.75f));

        received.Should().HaveCount(2);
        received.Should().OnlyContain(e => e.InputDeviceId == "Controller 1");
        received[1].InputDeviceEvents[(InputDeviceEventType.Axis, "X")].Should().Be(0.75f);
        events.InputDeviceEvent -= handler;
    }

    [Fact]
    public async Task EachBrowserGetsItsOwnControllerNumber()
    {
        using var h = await Harness.CreateAsync();
        var service = h.Container.Resolve<WebInputDeviceService>();
        var events = h.Container.Resolve<IInputDeviceEventService>();
        var ids = new List<string>();
        service.Attach("a", "Chrome");
        service.Attach("b", "Firefox");
        EventHandler<InputDeviceEventArgs> handler = (_, e) => ids.Add(e.InputDeviceId);
        events.InputDeviceEvent += handler;

        service.Submit("a", One("X", 1));
        service.Submit("b", One("X", 1));

        ids.Should().Equal("Controller 1", "Controller 2");
        events.InputDeviceEvent -= handler;
    }

    [Fact]
    public async Task DetachingReleasesHeldValues()
    {
        using var h = await Harness.CreateAsync();
        var service = h.Container.Resolve<WebInputDeviceService>();
        var events = h.Container.Resolve<IInputDeviceEventService>();
        var received = new List<InputDeviceEventArgs>();
        service.Attach("a", "Chrome");
        EventHandler<InputDeviceEventArgs> handler = (_, e) => received.Add(e);
        events.InputDeviceEvent += handler;
        service.Submit("a", One("X", 1));

        service.Detach("a");

        received.Last().InputDeviceEvents[(InputDeviceEventType.Axis, "X")].Should().Be(0f);
        service.Submit("a", One("X", 1)).Should().BeFalse();
        events.InputDeviceEvent -= handler;
    }

    [Fact]
    public async Task AttachingWhilePlayingCreatesTheDeviceAtOnce()
    {
        using var h = await Harness.CreateAsync();
        var service = h.Container.Resolve<WebInputDeviceService>();
        var events = h.Container.Resolve<IInputDeviceEventService>();
        EventHandler<InputDeviceEventArgs> handler = (_, _) => { };
        events.InputDeviceEvent += handler;

        service.Attach("late", "Edge");

        service.HasDevice("late").Should().BeTrue();
        events.InputDeviceEvent -= handler;
        service.HasDevice("late").Should().BeFalse("the manager removes all devices with the last listener");
    }
}
