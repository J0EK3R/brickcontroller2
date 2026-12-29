// Tests of the building blocks of the web UI: dialog server, settings form, manual devices, channel test config,
// device pictures and the host translation service.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using BrickController2.CreationManagement;
using BrickController2.DeviceManagement;
using BrickController2.PlatformServices.InputDevice;
using BrickController2.Linux.Platform;
using BrickController2.Linux.Simulation;
using BrickController2.PlatformServices.Localization;
using BrickController2.Settings;
using BrickController2.UI.Services.Dialog;
using BrickController2.UI.Services.Translation;
using BrickController2.Linux.Extensions;
using BrickController2.Web.Components;
using BrickController2.Web.Dialogs;
using BrickController2.Web.Services;
using FluentAssertions;
using Xunit;

namespace BrickController2.Linux.Tests;

/// <summary>
/// The dialog server: every dialog kind answers through its model, tokens cancel, dialogs queue one at a time.
/// </summary>
public class WebDialogServerTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Waits until the server shows a dialog of the given kind.
    /// </summary>
    private static async Task<T> ShownAsync<T>(WebDialogServer server) where T : DialogModel
    {
        var until = DateTime.UtcNow + Wait;
        while (DateTime.UtcNow < until)
        {
            if (server.Current is T model)
            {
                return model;
            }

            await Task.Delay(5);
        }

        throw new TimeoutException($"No {typeof(T).Name} was shown.");
    }

    [Fact]
    public async Task Qr_ShowsTheRequestAndEndsWhenClosed()
    {
        var server = new WebDialogServer();
        var request = new QrDialogRequest("Token", "Full access", "http://1.2.3.4:8765/mcp", "<svg></svg>", "Close");
        var task = server.ShowQrAsync(request, CancellationToken.None);

        var model = await ShownAsync<QrDialogModel>(server);

        (model.Title, model.Warning, model.Caption, model.Svg, model.CloseText).Should().Be(("Token", "Full access", "http://1.2.3.4:8765/mcp", "<svg></svg>", "Close"));
        model.Cancel();
        await task.WaitAsync(Wait);
        server.IsDialogOpen.Should().BeFalse();
    }

    [Fact]
    public async Task Qr_ClosesWhenTheTokenFires()
    {
        var server = new WebDialogServer();
        using var cts = new CancellationTokenSource();
        var task = server.ShowQrAsync(new QrDialogRequest("T", "W", "C", "<svg/>", "X"), cts.Token);
        await ShownAsync<QrDialogModel>(server);

        cts.Cancel();

        await task.WaitAsync(Wait);
        server.IsDialogOpen.Should().BeFalse();
    }

    [Fact]
    public async Task Qr_BodyRendersTheSvgAsMarkup_WithoutTextElements()
    {
        using var harness = await Harness.CreateAsync();
        var model = new QrDialogModel { Title = "T", Warning = "W", Caption = "addr", Svg = "<svg viewBox=\"0 0 3 3\"><path d=\"M0 0h1v1h-1z\"/></svg>", CloseText = "Close" };

        var html = await harness.RenderAsync<QrDialogBody>("en", new Dictionary<string, object?> { ["Model"] = model });

        html.Should().Contain("<svg viewBox=\"0 0 3 3\"><path").And.NotContain("<text");
        html.Should().Contain("Close").And.Contain("W").And.Contain("addr");
    }

    [Fact]
    public async Task Message_EndsWhenTheButtonWasPressed()
    {
        var server = new WebDialogServer();
        var task = server.ShowMessageBoxAsync("T", "M", "OK", CancellationToken.None);
        var model = await ShownAsync<MessageDialogModel>(server);
        server.IsDialogOpen.Should().BeTrue();
        model.Cancel();
        await task.WaitAsync(Wait);
        server.IsDialogOpen.Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Question_ReturnsTheAnswer(bool answer)
    {
        var server = new WebDialogServer();
        var task = server.ShowQuestionDialogAsync("T", "M", "Yes", "No", CancellationToken.None);
        (await ShownAsync<QuestionDialogModel>(server)).Answer(answer);
        (await task.WaitAsync(Wait)).Should().Be(answer);
    }

    [Fact]
    public async Task Input_RejectsUnacceptableValues_AndReturnsTheSubmittedOne()
    {
        var server = new WebDialogServer();
        var task = server.ShowInputDialogAsync("abc", "hint", "OK", "Cancel", KeyboardType.Text, v => v.Length > 2, CancellationToken.None);
        var model = await ShownAsync<InputDialogModel>(server);
        model.Value.Should().Be("abc");
        model.Value = "ab";
        model.IsValid.Should().BeFalse();
        model.Value = "abcd";
        model.IsValid.Should().BeTrue();
        model.Submit();
        var result = await task.WaitAsync(Wait);
        result.IsOk.Should().BeTrue();
        result.Result.Should().Be("abcd");
    }

    [Fact]
    public async Task Input_Cancel_IsNotPositive()
    {
        var server = new WebDialogServer();
        var task = server.ShowInputDialogAsync("x", "", "OK", "Cancel", KeyboardType.Text, _ => true, CancellationToken.None);
        (await ShownAsync<InputDialogModel>(server)).Cancel();
        (await task.WaitAsync(Wait)).IsOk.Should().BeFalse();
    }

    [Fact]
    public async Task Selection_ReturnsTheChosenItem_OrNothingOnCancel()
    {
        var server = new WebDialogServer();
        var picked = server.ShowSelectionDialogAsync(new[] { "a", "b", "c" }, "Pick", "Cancel", CancellationToken.None);
        (await ShownAsync<SelectionDialogModel>(server)).Select(1);
        var result = await picked.WaitAsync(Wait);
        result.IsOk.Should().BeTrue();
        result.SelectedItem.Should().Be("b");

        var cancelled = server.ShowSelectionDialogAsync(new[] { "a" }, "Pick", "Cancel", CancellationToken.None);
        (await ShownAsync<SelectionDialogModel>(server)).Cancel();
        (await cancelled.WaitAsync(Wait)).IsOk.Should().BeFalse();
    }

    [Fact]
    public async Task Progress_EndsWhenTheActionEnds_AndReportsCancellation()
    {
        var server = new WebDialogServer();
        var finish = new TaskCompletionSource();
        var reported = new TaskCompletionSource();
        var task = server.ShowProgressDialogAsync(true, async (progress, token) =>
        {
            progress.Message = "working";
            progress.Percent = 40;
            reported.SetResult();
            await finish.Task;
        }, "Work", cancelButtonText: "Stop");
        var model = await ShownAsync<ProgressDialogModel>(server);
        await reported.Task.WaitAsync(Wait);
        model.Percent.Should().Be(40);
        finish.SetResult();
        (await task.WaitAsync(Wait)).IsCancelled.Should().BeFalse();

        var cancelled = server.ShowProgressDialogAsync(false, (_, token) => Task.Delay(Timeout.Infinite, token), "Work", cancelButtonText: "Stop");
        (await ShownAsync<ProgressDialogModel>(server)).Cancel();
        (await cancelled.WaitAsync(Wait)).IsCancelled.Should().BeTrue();
    }

    [Fact]
    public async Task Token_ClosesTheDialog()
    {
        var server = new WebDialogServer();
        using var source = new CancellationTokenSource();
        var task = server.ShowQuestionDialogAsync("T", "M", "Yes", "No", source.Token);
        await ShownAsync<QuestionDialogModel>(server);
        source.Cancel();
        (await task.WaitAsync(Wait)).Should().BeFalse();
        server.IsDialogOpen.Should().BeFalse();
    }

    [Fact]
    public async Task SecondDialog_WaitsForTheFirst()
    {
        var server = new WebDialogServer();
        var first = server.ShowQuestionDialogAsync("first", "M", "Yes", "No", CancellationToken.None);
        var firstModel = await ShownAsync<QuestionDialogModel>(server);
        var second = server.ShowMessageBoxAsync("second", "M", "OK", CancellationToken.None);
        await Task.Delay(50);
        server.Current.Should().BeSameAs(firstModel);
        firstModel.Answer(true);
        await first.WaitAsync(Wait);
        (await ShownAsync<MessageDialogModel>(server)).Title.Should().Be("second");
        server.Current!.Cancel();
        await second.WaitAsync(Wait);
    }
}

/// <summary>
/// The generic settings form of the device settings page.
/// </summary>
public class SettingsFormTests
{
    private sealed class KeyTranslation : ITranslationService
    {
        public string Translate(string key) => key.ToUpperInvariant();
    }

    private static NamedSetting Setting(string name, object value, object defaultValue, string group = "") => new() { Name = name, Value = value, DefaultValue = defaultValue, Group = group };

    [Fact]
    public void Kinds_AreDetectedByValueType()
    {
        SettingField.KindOf(Setting("a", true, false)).Should().Be(SettingKind.Bool);
        SettingField.KindOf(Setting("a", DeviceType.SBrick, DeviceType.SBrick)).Should().Be(SettingKind.Enum);
        SettingField.KindOf(Setting("a", 1.5, 1.0)).Should().Be(SettingKind.Double);
        SettingField.KindOf(Setting("a", new Percent(50), new Percent(10))).Should().Be(SettingKind.Percent);
        SettingField.KindOf(Setting("a", new RgbColor(1, 0, 0), new RgbColor(0, 0, 0))).Should().Be(SettingKind.Color);
        Assert.Throws<InvalidOperationException>(() => SettingField.KindOf(Setting("a", "text", "text")));
    }

    [Fact]
    public void Form_GroupsTranslatesAndDetectsChanges()
    {
        var form = new SettingsForm([Setting("b", 2.0, 1.0, "g1"), Setting("a", true, false, "g1"), Setting("c", 1.0, 1.0)], new KeyTranslation());
        form.Groups.Select(g => g.Title).Should().BeEquivalentTo("G1", string.Empty);
        form.Groups.Single(g => g.Title == "G1").Fields.Select(f => f.Name).Should().Equal("a", "b");
        form.HasChanges.Should().BeFalse();
        form.HasNonDefaultValue.Should().BeTrue();

        var field = form.Fields.Single(f => f.Name == "b");
        field.Current = 3.0;
        form.HasChanges.Should().BeTrue();
        form.ChangedSettings().Should().ContainSingle().Which.Value.Should().Be(3.0);

        form.ResetToDefaults();
        form.Fields.All(f => f.HasNonDefaultValue == false).Should().BeTrue();
        form.HasChanges.Should().BeTrue("the reset differs from the stored values until it is saved");
    }

    [Fact]
    public void HexColours_RoundTrip_AndRejectGarbage()
    {
        SettingField.ToHex(new RgbColor(1f, 0.5f, 0f)).Should().Be("#ff8000");
        var parsed = SettingField.FromHex("#ff8000");
        parsed.Should().NotBeNull();
        SettingField.ToHex(parsed!.Value).Should().Be("#ff8000");
        SettingField.FromHex("ff8000").Should().BeNull();
        SettingField.FromHex("#zzzzzz").Should().BeNull();
        SettingField.FromHex(null).Should().BeNull();
    }
}

/// <summary>
/// Manual devices, channel test configuration, pictures and translation on a composed host. The harness changes XDG_DATA_HOME
/// (process wide), so these tests run in the serial collection like every other harness user.
/// </summary>
[Collection("process-environment")]
public class WebServiceUnitTests
{
    [Fact]
    public async Task ManualDevices_PlanAndApply_CreateAndDelete()
    {
        using var harness = await Harness.CreateAsync();
        var service = harness.Container.Resolve<ManualDeviceService>();
        var groups = service.Groups();
        groups.Should().NotBeEmpty();
        groups.Select(g => g.Name).Should().OnlyContain(n => n.Contains(" - "));
        var entry = groups.SelectMany(g => g.Entries).First();
        entry.Existing.Should().BeNull();

        var create = ManualDeviceService.Plan(groups, new HashSet<string> { entry.Key });
        create.ToCreate.Should().ContainSingle();
        create.ToDelete.Should().BeEmpty();
        await service.ApplyAsync(create);
        harness.Container.Resolve<IDeviceManager>().Devices.Should().ContainSingle();

        // after creating, the entry is recognised by type + address and unticking it deletes the device
        var again = service.Groups().SelectMany(g => g.Entries).Single(e => e.Key == entry.Key);
        again.Existing.Should().NotBeNull();
        var delete = ManualDeviceService.Plan(service.Groups(), new HashSet<string>());
        delete.ToDelete.Should().ContainSingle();
        service.CreationsUsing(delete.ToDelete).Should().BeEmpty();
        await service.ApplyAsync(delete);
        harness.Container.Resolve<IDeviceManager>().Devices.Should().BeEmpty();
    }

    [Fact]
    public async Task ManualDevices_ReportCreationsThatUseADevice()
    {
        using var harness = await Harness.CreateAsync();
        var device = await harness.AddSBrickAsync();
        var creations = harness.Container.Resolve<ICreationManager>();
        var creation = await creations.AddCreationAsync("Car");
        var profile = await creations.AddControllerProfileAsync(creation, "P");
        var controllerEvent = await creations.AddOrGetControllerEventAsync(profile, "controller", InputDeviceEventType.Axis, "X");
        await creations.AddOrUpdateControllerActionAsync(controllerEvent, device.Id, 0, false, ControllerButtonType.Normal, ControllerAxisType.Normal,
            ControllerAxisCharacteristic.Linear, 100, 0, 0, ChannelOutputType.NormalMotor, 90, 0, 90, string.Empty, string.Empty, default);
        harness.Container.Resolve<ManualDeviceService>().CreationsUsing([device]).Should().Equal("Car");
    }

    [Fact]
    public void ChannelTestConfig_ClampsAngles_AndBuildsTheConfiguration()
    {
        ChannelTestConfig.ClampAngle(0).Should().Be(ChannelTestConfig.MinAngle);
        ChannelTestConfig.ClampAngle(1000).Should().Be(ChannelTestConfig.MaxAngle);
        ChannelTestConfig.ClampAngle(90).Should().Be(90);
        var configuration = new ChannelTestConfig(ChannelOutputType.ServoMotor, 100, 5, 7).ToConfiguration(2);
        configuration.Channel.Should().Be(2);
        configuration.ChannelOutputType.Should().Be(ChannelOutputType.ServoMotor);
        configuration.MaxServoAngle.Should().Be(100);
        configuration.ServoBaseAngle.Should().Be(5);
        configuration.StepperAngle.Should().Be(7);
    }

    [Fact]
    public async Task ChannelTestConfig_FirstSupported_MatchesTheDevice()
    {
        using var harness = await Harness.CreateAsync();
        var manager = harness.Container.Resolve<IDeviceManager>();
        await manager.CreateDeviceAsync(DeviceType.BuWizz3, "BuWizz 3", SimulatedBluetoothLEService.BuWizz3Address, []);
        var device = manager.GetDeviceById($"BuWizz3#{SimulatedBluetoothLEService.BuWizz3Address}")!;
        ChannelTestConfig.FirstSupported(device, 0).Should().Be(ChannelOutputType.ServoMotor);
    }

    [Fact]
    public async Task DeviceImages_ResolveKnownTypes_AndRefuseUnsafeNames()
    {
        using var harness = await Harness.CreateAsync();
        var images = harness.Container.Resolve<DeviceImages>();
        var url = images.UrlFor(DeviceType.SBrick, small: true);
        url.Should().StartWith(DeviceImages.UrlPrefix);
        using (var stream = DeviceImages.Open(url![DeviceImages.UrlPrefix.Length..]))
        {
            stream.Should().NotBeNull();
        }

        DeviceImages.Open("../secret.png").Should().BeNull();
        DeviceImages.Open("missing.png").Should().BeNull();
    }

    [Fact]
    public void Translation_UsesTheCoreResources_AndKeepsUnknownKeys()
    {
        var translation = new HostTranslationService(new HostLocalizationService());
        translation.Translate("DeviceSettings").Should().NotBeNullOrEmpty().And.NotBe("DeviceSettings");
        translation.Translate("no-such-key-xyz").Should().Be("no-such-key-xyz");
        translation.Translate(string.Empty).Should().BeEmpty();
    }
}
