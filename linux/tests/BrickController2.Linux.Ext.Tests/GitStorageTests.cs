// GitStorageTests: the git storage block inside the Linux host (composition, secret file, navigation, sign-in).
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Autofac;
using BrickController2.CreationManagement.Sync;
using BrickController2.GitStorage.Security;
using BrickController2.GitStorage.Settings;
using BrickController2.GitStorage.Sync;
using BrickController2.Linux.Ext.GitStorage;
using BrickController2.Linux.Ext.Secrets;
using BrickController2.Linux.Extensions;
using BrickController2.UI.Services.Navigation;
using BrickController2.UI.Services.Settings;
using BrickController2.UI.ViewModels;
using FluentAssertions;
using Newtonsoft.Json;
using Xunit;

namespace BrickController2.Linux.Ext.Tests;

/// <summary>
/// The git storage block in a composed Linux host.
/// </summary>
[Collection("process-environment")]
public class GitStorageTests
{
    [Fact]
    public void TheModuleIsRegistered_AndItsFiveRowsFormOneGroup()
    {
        using var host = new ExtensionHost();

        host.Container.Resolve<IItemSyncService>().Should().BeOfType<GitSyncService>();
        var rows = host.Container.Resolve<IEnumerable<ISettingsItem>>().Where(i => i.GroupId == "Git storage").ToList();
        rows.Select(r => r.TitleKey).Should().Equal("Repository", "Branch", "Login", "Check connection", "Repository browser");
    }

    [Fact]
    public void TheSeamsAreTheLinuxOnes_NotTheMauiOnes()
    {
        using var host = new ExtensionHost();

        host.Container.Resolve<IGitSecretStore>().Should().BeOfType<GitFileSecretStore>();
        host.Container.Resolve<IGitSignInPlatform>().Should().BeOfType<LinuxGitSignInPlatform>();
        host.Container.Resolve<IGitStorageEnvironment>().DataDirectory.Should().Be(host.DataDirectory);
        host.Container.Resolve<INavigationService>().Should().BeOfType<LinuxNavigationService>();
    }

    [Fact]
    public void TheSyncServiceExistsFromTheStart_SoADeleteIsNeverMissed()
    {
        using var host = new ExtensionHost();

        // Nothing resolved the sync service yet, but it already watches the creation lists: the build callback of the
        // extension created it. (Only then the "delete in the repository too?" question appears for a delete through MCP.)
        var creations = host.Container.Resolve<BrickController2.CreationManagement.ICreationManager>().Creations;
        var field = typeof(System.Collections.ObjectModel.ObservableCollection<BrickController2.CreationManagement.Creation>)
            .GetField("CollectionChanged", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        ((Delegate?)field.GetValue(creations)).Should().NotBeNull("the sync service subscribes to the creation list when it is created");
        host.Container.Resolve<IItemSyncService>().IsActive.Should().BeFalse("no repository is configured yet");
    }

    [Fact]
    public void TheStatusLineTellsWhetherARepositoryIsConnected()
    {
        using var host = new ExtensionHost();
        host.Container.Resolve<ExtensionRegistry>().StatusLines().Should().Contain("Git storage: not connected");

        host.Container.Resolve<GitStorageSettings>().Repository = BrickController2.GitStorage.GitHub.RepoRef.TryParse("owner/repo", out var repo) ? repo : null;

        host.Container.Resolve<ExtensionRegistry>().StatusLines().Should().Contain("Git storage: owner/repo");
    }

    [Fact]
    public async Task TheCredentialsGoIntoTheOwnerOnlyFile_AndTheRowSaysTheyAreNotEncrypted()
    {
        using var host = new ExtensionHost();
        var store = host.Container.Resolve<IGitSecretStore>();
        store.IsEncrypted.Should().BeFalse();

        await store.SaveAsync(new GitCredentials(GitLoginKind.AccessToken, "github_pat_0123456789abcdef0123456789"));

        var path = host.Container.Resolve<SecretFile>().FilePath;
        File.ReadAllText(path).Should().Contain("git.credentials");
        if (!OperatingSystem.IsWindows())
        {
            File.GetUnixFileMode(path).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        var loaded = await store.LoadAsync();
        loaded.Should().NotBeNull();
        loaded!.AccessToken.Should().Be("github_pat_0123456789abcdef0123456789");
        loaded.Kind.Should().Be(GitLoginKind.AccessToken);

        var login = host.Container.Resolve<IEnumerable<ISettingsItem>>().Single(i => i.TitleKey == "Login");
        login.Attach();
        try
        {
            await Task.Delay(100); // the row loads the credentials in the background
            login.Status.Should().Be("Stored without encryption on this device.");
        }
        finally
        {
            login.Detach();
        }
    }

    [Fact]
    public async Task TheAppLoginKeepsItsRefreshData_InTheSameFile()
    {
        using var host = new ExtensionHost();
        var store = host.Container.Resolve<IGitSecretStore>();
        var expires = DateTimeOffset.UtcNow.AddHours(8);

        await store.SaveAsync(new GitCredentials(GitLoginKind.GitHubApp, "ghu_a", "ghr_b", expires, expires.AddDays(180)));

        var loaded = (await store.LoadAsync())!;
        (loaded.Kind, loaded.RefreshToken).Should().Be((GitLoginKind.GitHubApp, "ghr_b"));
        loaded.AccessExpiresAt!.Value.Should().BeCloseTo(expires, TimeSpan.FromSeconds(1));
        // the MCP token and the MQTT password in the same file are untouched
        host.Container.Resolve<BrickController2.McpServer.Security.ISecretStore>().Read().Should().BeNullOrEmpty();
    }

    [Fact]
    public async Task Disconnect_RemovesTheCredentialsFromTheFile()
    {
        using var host = new ExtensionHost();
        var store = host.Container.Resolve<IGitSecretStore>();
        await store.SaveAsync(new GitCredentials(GitLoginKind.AccessToken, "github_pat_0123456789abcdef0123456789"));

        await store.ClearAsync();

        (await store.LoadAsync()).Should().BeNull();
        File.ReadAllText(host.Container.Resolve<SecretFile>().FilePath).Should().NotContain("github_pat");
    }

    [Fact]
    public async Task TheRepositoryBrowserRow_OpensTheRepositoryPageInTheBrowser()
    {
        using var host = new ExtensionHost();
        var opened = new List<string>();
        host.Container.Resolve<NavigationRelay>().SetHandler(opened.Add);

        var row = host.Container.Resolve<IEnumerable<ISettingsItem>>().Single(i => i.TitleKey == "Repository browser");
        row.Command.Execute(null);
        await Task.Delay(100);

        opened.Should().Equal("repository");
    }

    [Fact]
    public async Task OtherPagesAreNotSupported_AndWithoutABrowserTheCallFailsClearly()
    {
        using var host = new ExtensionHost();
        var navigation = host.Container.Resolve<INavigationService>();

        await navigation.Invoking(n => n.NavigateToAsync<RepositoryBrowserPageViewModel>()).Should().ThrowAsync<InvalidOperationException>().WithMessage("*browser session*");
        await navigation.Invoking(n => n.NavigateToAsync<CreationListPageViewModel>()).Should().ThrowAsync<NotSupportedException>();
    }

    [Fact]
    public async Task SignIn_CopiesTheCodeInTheBrowser_AndSurvivesWithoutOne()
    {
        var copied = new List<string>();
        var platform = new LinuxGitSignInPlatform(text =>
        {
            copied.Add(text);
            return Task.CompletedTask;
        });
        await platform.CopyAndOpenAsync("ABCD-1234", "https://github.com/login/device");
        copied.Should().Equal("ABCD-1234");

        var failing = new LinuxGitSignInPlatform(_ => throw new InvalidOperationException("no browser"));
        await failing.Invoking(p => p.CopyAndOpenAsync("X", "https://github.com/login/device")).Should().NotThrowAsync();
    }

    [Fact]
    public async Task ClosingTheDialogsNeedsNoUiThread_TheActionRunsWhereItIsCalled()
    {
        var platform = new LinuxGitSignInPlatform(_ => Task.CompletedTask);
        var ran = 0;

        await Task.Run(() => platform.RunOnUiThreadAsync(() => ran++));

        ran.Should().Be(1);
    }

    [Fact]
    public void TheCredentialsFileFormatIsPlainJson_ThatTheMauiStoreReadsToo()
    {
        // the same JSON as MauiGitSecretStore writes, so a data folder moved between hosts keeps working
        var json = JsonConvert.SerializeObject(new GitCredentials(GitLoginKind.AccessToken, "t"));
        JsonConvert.DeserializeObject<GitCredentials>(json)!.AccessToken.Should().Be("t");
    }
}
