// Unit tests for the local network permission request of the creation list page (Android 17: LAN access of the MCP server, MQTT client and camera view).
using BrickController2.CreationManagement;
using BrickController2.DeviceManagement;
using BrickController2.PlatformServices.Permission;
using BrickController2.PlatformServices.SharedFileStorage;
using BrickController2.CreationManagement.Sync;
using BrickController2.UI.Commands;
using BrickController2.UI.Services.Dialog;
using BrickController2.UI.Services.Navigation;
using BrickController2.UI.Services.Translation;
using BrickController2.UI.ViewModels;
using BrickController2.BusinessLogic;
using FluentAssertions;
using Microsoft.Maui.ApplicationModel;
using Moq;
using System;
using System.Collections.ObjectModel;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace BrickController2.Tests.UI.ViewModels;

public class CreationListPageLocalNetworkPermissionTests
{
    private readonly Mock<IDialogService> _dialogServiceMock = new();
    private readonly Mock<IBluetoothPermission> _bluetoothPermissionMock = new();
    private readonly Mock<ILocalNetworkPermission> _localNetworkPermissionMock = new();
    private readonly CreationListPageViewModel _viewModel;

    public CreationListPageLocalNetworkPermissionTests()
    {
        var translationService = new Mock<ITranslationService>();
        translationService.Setup(t => t.Translate(It.IsAny<string>())).Returns<string>(key => key);

        var creationManager = new Mock<ICreationManager>();
        creationManager.SetupGet(c => c.Creations).Returns(new ObservableCollection<Creation>());

        // the loading dialog simply runs its action
        _dialogServiceMock
            .Setup(d => d.ShowProgressDialogAsync(It.IsAny<bool>(), It.IsAny<Func<IProgressDialog, CancellationToken, Task>>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns<bool, Func<IProgressDialog, CancellationToken, Task>, string, string?, string?, CancellationToken>(async (_, action, _, _, _, token) =>
            {
                await action(Mock.Of<IProgressDialog>(), token);
                return default!;
            });
        _dialogServiceMock
            .Setup(d => d.ShowMessageBoxAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        _bluetoothPermissionMock.Setup(p => p.CheckStatusAsync()).ReturnsAsync(PermissionStatus.Granted);

        // no shared storage directory: the storage permission step is skipped
        var sharedStorage = new Mock<ISharedFileStorageService>();

        _viewModel = new CreationListPageViewModel(
            Mock.Of<INavigationService>(),
            translationService.Object,
            creationManager.Object,
            Mock.Of<IDeviceManager>(),
            Mock.Of<IPlayLogic>(),
            _dialogServiceMock.Object,
            sharedStorage.Object,
            Mock.Of<ICommandFactory<Creation>>(),
            _bluetoothPermissionMock.Object,
            _localNetworkPermissionMock.Object,
            Mock.Of<ICameraPermission>(),
            Mock.Of<IReadWriteExternalStoragePermission>(),
            Mock.Of<IItemSyncService>());
    }

    /// <summary>
    /// Shows the page and waits until the permission flow has reached the local network step, then gives the rest of
    /// the flow (which ends without any observable signal) a short time to finish.
    /// </summary>
    private async Task AppearAsync()
    {
        // OnAppearing is async void: poll until the local network step has been reached
        _viewModel.OnAppearing();
        for (var i = 0; i < 300 && _localNetworkPermissionMock.Invocations.Count == 0; i++)
        {
            await Task.Delay(10);
        }

        await Task.Delay(100);
    }

    [Fact]
    public async Task OnAppearing_AsksForMissingLocalNetworkPermission()
    {
        _localNetworkPermissionMock.Setup(p => p.CheckStatusAsync()).ReturnsAsync(PermissionStatus.Denied);
        _localNetworkPermissionMock.Setup(p => p.RequestAsync()).ReturnsAsync(PermissionStatus.Granted);

        await AppearAsync();

        _localNetworkPermissionMock.Verify(p => p.RequestAsync(), Times.Once);
    }

    [Fact]
    public async Task OnAppearing_DoesNotAskWhenGranted()
    {
        _localNetworkPermissionMock.Setup(p => p.CheckStatusAsync()).ReturnsAsync(PermissionStatus.Granted);

        await AppearAsync();

        _localNetworkPermissionMock.Verify(p => p.RequestAsync(), Times.Never);
    }

    [Fact]
    public async Task OnAppearing_RefusedLocalNetworkPermissionDoesNotWarnAboutBluetooth()
    {
        _localNetworkPermissionMock.Setup(p => p.CheckStatusAsync()).ReturnsAsync(PermissionStatus.Denied);
        _localNetworkPermissionMock.Setup(p => p.RequestAsync()).ReturnsAsync(PermissionStatus.Denied);

        await AppearAsync();

        _localNetworkPermissionMock.Verify(p => p.RequestAsync(), Times.Once);
        _dialogServiceMock.Verify(d => d.ShowMessageBoxAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task OnAppearing_RefusedBluetoothStillAsksForLocalNetworkAndWarns()
    {
        _bluetoothPermissionMock.Setup(p => p.CheckStatusAsync()).ReturnsAsync(PermissionStatus.Denied);
        _bluetoothPermissionMock.Setup(p => p.RequestAsync()).ReturnsAsync(PermissionStatus.Denied);
        _localNetworkPermissionMock.Setup(p => p.CheckStatusAsync()).ReturnsAsync(PermissionStatus.Denied);
        _localNetworkPermissionMock.Setup(p => p.RequestAsync()).ReturnsAsync(PermissionStatus.Granted);

        await AppearAsync();

        _localNetworkPermissionMock.Verify(p => p.RequestAsync(), Times.Once);
        _dialogServiceMock.Verify(d => d.ShowMessageBoxAsync("Warning", "BluetoothDevicesWillNOTBeAvailable", "Ok", It.IsAny<CancellationToken>()), Times.Once);
    }
}
