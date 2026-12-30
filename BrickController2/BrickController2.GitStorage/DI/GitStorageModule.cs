// Autofac registrations of git storage (the only hook the platform heads need).
using System;
using Autofac;
using BrickController2.CreationManagement.Sync;
using BrickController2.Extensions;
using BrickController2.GitStorage.GitHub;
using BrickController2.GitStorage.Localization;
using BrickController2.GitStorage.Qr;
using BrickController2.GitStorage.Security;
using BrickController2.GitStorage.Serialization;
using BrickController2.GitStorage.Settings;
using BrickController2.GitStorage.Sync;

namespace BrickController2.GitStorage.DI;

/// <summary>
/// Registers git storage: the GitHub client, the sync service that replaces the inactive core default, the secret store
/// and the five settings rows. Nothing connects until the user configured a repository and a login; no timer, no polling.
/// </summary>
public sealed class GitStorageModule : Module
{
    /// <inheritdoc />
    protected override void Load(ContainerBuilder builder)
    {
        builder.RegisterInstance(TimeProvider.System).As<TimeProvider>().SingleInstance().IfNotRegistered(typeof(TimeProvider));

        // storage and settings
        builder.RegisterType<MauiGitStorageEnvironment>().As<IGitStorageEnvironment>().SingleInstance();
        builder.RegisterType<GitStorageSettings>().AsSelf().SingleInstance();
        builder.RegisterType<MauiGitSecretStore>().AsSelf().SingleInstance();

        // the encrypted storage is slow (0.35 s per read on a phone) and every request needs the token: keep it in memory
        builder.Register(c => new CachingGitSecretStore(c.Resolve<MauiGitSecretStore>())).As<IGitSecretStore>().SingleInstance();
        builder.RegisterType<MauiGitSignInPlatform>().As<IGitSignInPlatform>().SingleInstance();
        builder.RegisterType<SyncStateStore>().AsSelf().SingleInstance();
        builder.RegisterType<GitStorageTexts>().AsSelf().SingleInstance();
        builder.RegisterType<GitHubErrorExplainer>().AsSelf().SingleInstance();
        builder.RegisterType<ItemSerializer>().AsSelf().SingleInstance();
        builder.RegisterType<QrImageService>().AsSelf().SingleInstance();

        // network: one HttpClient without redirects, the token provider refreshes GitHub App tokens
        builder.Register(_ => GitHubHttp.Create()).AsSelf().SingleInstance();
        builder.Register(c => new DeviceFlowClient(c.Resolve<System.Net.Http.HttpClient>(), GitHubAppDefaults.ClientId, c.Resolve<TimeProvider>()))
            .AsSelf().SingleInstance();
        builder.Register(c => new GitTokenProvider(c.Resolve<IGitSecretStore>(), c.Resolve<DeviceFlowClient>(), c.Resolve<TimeProvider>())).AsSelf().SingleInstance();
        builder.Register(c =>
        {
            var tokens = c.Resolve<GitTokenProvider>();
            return (IGitHubClient)new GitHubClient(
                c.Resolve<System.Net.Http.HttpClient>(),
                tokens.GetAccessTokenAsync,
                refreshAfterUnauthorized: tokens.RefreshAfterUnauthorizedAsync);
        }).As<IGitHubClient>().SingleInstance();

        // the real sync service wins over the core's inactive default (the core registers its default with PreserveExistingDefaults)
        builder.RegisterType<GitSyncService>().AsSelf().As<IItemSyncService>().SingleInstance();

        builder.RegisterSettingsItem<GitRepositorySettingsItem>();
        builder.RegisterSettingsItem<GitBranchSettingsItem>();
        builder.RegisterSettingsItem<GitLoginSettingsItem>();
        builder.RegisterSettingsItem<GitCheckSettingsItem>();
        builder.RegisterSettingsItem<GitBrowserSettingsItem>();
        // The summary line below the header of the collapsed group.
        builder.RegisterSettingsGroupSummary<GitGroupSummary>();
    }
}
