// Tests of the camera panel switch: off only stores the value, on rebuilds the pages.
using System;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.CameraView.Settings;
using BrickController2.UI.Services.Dialog;
using BrickController2.UI.Services.Navigation;
using BrickController2.UI.Services.Translation;
using Microsoft.Maui;
using Moq;
using Xunit;

namespace BrickController2.Tests.CameraView;

/// <summary>
/// Tests for <see cref="CameraPanelSwitch"/> (the reload itself needs the real app and is checked on the device).
/// </summary>
public class CameraPanelSwitchTests
{
    private static (CameraPanelSwitch Switch, CameraSettingsStore Store, Mock<IDialogService> Dialogs) Create()
    {
        var store = new CameraSettingsStore(new FakePreferences());
        var dialogs = new Mock<IDialogService>();
        var translation = new Mock<ITranslationService>();
        translation.Setup(t => t.Translate(It.IsAny<string>())).Returns<string>(k => k);
        var panelSwitch = new CameraPanelSwitch(store, dialogs.Object, Mock.Of<INavigationService>(), translation.Object, Mock.Of<IApplication>());
        return (panelSwitch, store, dialogs);
    }

    /// <summary>
    /// Switching off stores the value and does not touch the pages.
    /// </summary>
    [Fact]
    public void SwitchOff_StoresWithoutReload()
    {
        var (panelSwitch, store, dialogs) = Create();

        panelSwitch.SetEnabled(false);

        Assert.False(store.Enabled);
        dialogs.VerifyNoOtherCalls();
    }

    /// <summary>
    /// Switching on stores the value and starts the reload (progress dialog); a failing reload must not throw.
    /// </summary>
    [Fact]
    public async Task SwitchOn_StoresAndReloads()
    {
        var (panelSwitch, store, dialogs) = Create();
        store.Enabled = false;
        dialogs.Setup(d => d.ShowProgressDialogAsync(It.IsAny<bool>(), It.IsAny<Func<IProgressDialog, CancellationToken, Task>>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Throws(new InvalidOperationException("dialog failed"));

        panelSwitch.SetEnabled(true);
        await Task.Delay(100);

        Assert.True(store.Enabled);
        dialogs.Verify(d => d.ShowProgressDialogAsync(It.IsAny<bool>(), It.IsAny<Func<IProgressDialog, CancellationToken, Task>>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }
}
