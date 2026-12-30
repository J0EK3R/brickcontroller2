// Tests of the clearer git storage settings: rows that need a repository, the advanced rows and the group summary.
using System;
using System.Collections.Generic;
using BrickController2.GitStorage.GitHub;
using BrickController2.GitStorage.Security;
using BrickController2.GitStorage.Settings;
using BrickController2.UI.Services.Navigation;
using BrickController2.UI.Services.Settings;
using FluentAssertions;
using Moq;
using Xunit;

namespace BrickController2.Tests.GitStorage;

public class GitSettingsSummaryTests
{
    private static GitBrowserSettingsItem Browser(GitStorageRig rig)
        => new(rig.Settings, rig.Service, Mock.Of<INavigationService>(), rig.Texts);

    private static GitRepositorySettingsItem Repository(GitStorageRig rig)
        => new(rig.Settings, rig.Service, rig.Dialogs, new FakeTranslation(), rig.Texts);

    private static GitBranchSettingsItem Branch(GitStorageRig rig)
        => new(rig.Settings, rig.Service, rig.Dialogs, new FakeTranslation(), rig.Texts);

    [Fact]
    public void RowsThatNeedARepository_AreHiddenUntilOneIsSet()
    {
        var rig = new GitStorageRig(configured: false);
        ISettingsItem repository = Repository(rig);
        ISettingsItem branch = Branch(rig);
        ISettingsItem browser = Browser(rig);

        repository.IsVisible.Should().BeTrue();
        branch.IsVisible.Should().BeFalse();
        browser.IsVisible.Should().BeFalse();

        rig.Settings.Repository = new RepoRef("o", "r");

        branch.IsVisible.Should().BeTrue();
        browser.IsVisible.Should().BeTrue();
    }

    [Fact]
    public void BranchAndCheckRowsAreAdvanced_TheOtherRepositoryRowsAreNot()
    {
        var rig = new GitStorageRig();
        var check = new GitCheckSettingsItem(rig.Settings, rig.Client, new GitTokenProvider(rig.Secrets), rig.Service, new GitHubErrorExplainer(rig.Texts), rig.Dialogs, new FakeTranslation(), rig.Texts);

        ((ISettingsItem)check).IsAdvanced.Should().BeTrue();
        ((ISettingsItem)check).IsVisible.Should().BeTrue();
        ((ISettingsItem)Branch(rig)).IsAdvanced.Should().BeTrue();
        ((ISettingsItem)Repository(rig)).IsAdvanced.Should().BeFalse();
        ((ISettingsItem)Browser(rig)).IsAdvanced.Should().BeFalse();
    }

    [Fact]
    public async System.Threading.Tasks.Task RowsRaiseIsVisible_WhenTheConfigurationChanges()
    {
        var rig = new GitStorageRig(configured: false);
        var browser = Browser(rig);
        var raised = new List<string?>();
        browser.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        browser.Attach();
        raised.Clear();

        rig.Settings.Repository = new RepoRef("o", "r");
        await rig.Service.ConfigurationChangedAsync();

        raised.Should().Contain(nameof(ISettingsItem.IsVisible));
        browser.Detach();
    }

    [Fact]
    public void Summary_IsTheRepository_OrNotConfigured()
    {
        var rig = new GitStorageRig(configured: false);
        var summary = new GitGroupSummary(rig.Settings, rig.Service, rig.Texts);

        summary.GroupId.Should().Be("Git storage");
        summary.Summary.Should().Be("Not configured");

        rig.Settings.Repository = new RepoRef("J0EK3R", "bc2-git-storage-test");

        summary.Summary.Should().Be("J0EK3R/bc2-git-storage-test");
    }

    [Fact]
    public async System.Threading.Tasks.Task Summary_RaisesPropertyChanged_WhenTheConfigurationChanges_UntilDetached()
    {
        var rig = new GitStorageRig(configured: false);
        var summary = new GitGroupSummary(rig.Settings, rig.Service, rig.Texts);
        var raised = 0;
        summary.PropertyChanged += (_, e) => raised += e.PropertyName == nameof(ISettingsGroupSummary.Summary) ? 1 : 0;
        summary.Attach();

        await rig.Service.ConfigurationChangedAsync();
        summary.Detach();
        await rig.Service.ConfigurationChangedAsync();

        raised.Should().Be(1);
    }
}
