// HostRunner: wires command line, data folder, settings, auth, Blazor and the BrickController2 core into one web host.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Autofac;
using Autofac.Extensions.DependencyInjection;
using BrickController2.CreationManagement;
using BrickController2.DeviceManagement;
using BrickController2.Linux.Bluetooth;
using BrickController2.Linux.Composition;
using BrickController2.Linux.Extensions;
using BrickController2.Web;
using BrickController2.Web.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components.Server.Circuits;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BrickController2.Host;

/// <summary>
/// Orchestrates the start of the host; <see cref="Program"/> only forwards to it.
/// </summary>
public static class HostRunner
{
    private static readonly string HostAssemblyName = typeof(HostRunner).Assembly.GetName().Name!;

    /// <summary>
    /// Version and git revision taken from the assembly.
    /// </summary>
    public static VersionInfo VersionDetails { get; } = VersionInfo.Parse(typeof(HostRunner).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);

    /// <summary>
    /// Application version text, for example "2026.3 (51)"; the single source is the root Directory.Build.props.
    /// </summary>
    public static string Version => VersionDetails.Display;

    /// <summary>
    /// Runs the host or one of the CLI verbs.
    /// </summary>
    /// <param name="args">Command line arguments.</param>
    /// <param name="stdout">Where verbs print to (tests pass a writer).</param>
    /// <param name="stderr">Where errors are printed to.</param>
    /// <param name="cancel">Optional token to stop a running host (tests).</param>
    /// <returns>Process exit code.</returns>
    public static async Task<int> RunAsync(string[] args, TextWriter stdout, TextWriter stderr, System.Threading.CancellationToken cancel = default)
    {
        var cli = CommandLine.Parse(args);
        if (cli.Error is not null)
        {
            await stderr.WriteLineAsync(cli.Error + "\n\n" + CommandLine.HelpText);
            return 2;
        }

        if (cli.Help)
        {
            await stdout.WriteLineAsync(CommandLine.HelpText);
            return 0;
        }

        if (cli.Version)
        {
            await stdout.WriteLineAsync(Version);
            return 0;
        }

        var dataDir = PrepareDataDirectory(cli.DataDir);
        var tokens = new TokenStore(dataDir);
        if (cli.RegenerateToken)
        {
            await stdout.WriteLineAsync(tokens.Regenerate());
            return 0;
        }

        if (cli.ShowToken)
        {
            await stdout.WriteLineAsync(tokens.GetOrCreate());
            return 0;
        }

        var settings = HostSettings.Load(Path.Combine(dataDir, "settings.json"), out var settingsProblem);
        if (cli.AdvBench)
        {
            return await BrickController2.Linux.Bluetooth.AdvertisingBench.RunAsync(settings.Bluetooth.Adapter, stdout);
        }

        var url = cli.Url ?? settings.Web.Url;
        if (cli.NoAuth && !AllLoopback(url))
        {
            await stderr.WriteLineAsync("--no-auth is only allowed with a loopback URL (127.0.0.1, localhost, [::1]).");
            return 2;
        }

        var app = BuildApp(cli, settings, dataDir, url, tokens, out var logBuffer);
        if (settingsProblem is not null)
        {
            app.Logger.LogWarning("{Problem}", settingsProblem);
        }

        // load what the UI shows before the first request arrives
        await app.Services.GetRequiredService<IDeviceManager>().LoadDevicesAsync();
        await app.Services.GetRequiredService<ICreationManager>().LoadCreationsAndSequencesAsync();

        RaiseThreadPoolMinimum();
        app.Logger.LogInformation("BrickController2 {Version} (commit {Revision}) listening on {Url} (data: {Data}, simulate: {Sim})", Version, VersionDetails.Revision.Length > 0 ? VersionDetails.Revision : "unknown", url, dataDir, cli.Simulate);
        await app.RunAsync(cancel);
        return 0;
    }

    /// <summary>
    /// Resolves the data folder, creates it and points XDG_DATA_HOME at it, because the core stores its databases in
    /// the LocalApplicationData folder. Fails fast when that did not take effect.
    /// </summary>
    /// <param name="requested">Value of --data-dir or null.</param>
    public static string PrepareDataDirectory(string? requested)
    {
        var xdg = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        var dir = requested
            ?? (string.IsNullOrWhiteSpace(xdg)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share", "brickcontroller2")
                : xdg);
        dir = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar);
        Directory.CreateDirectory(dir);
        Environment.SetEnvironmentVariable("XDG_DATA_HOME", dir);

        var effective = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData).TrimEnd(Path.DirectorySeparatorChar);
        if (!string.Equals(effective, dir, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"The core would store its databases in '{effective}' instead of the data folder '{dir}'.");
        }

        return dir;
    }

    /// <summary>
    /// The shaper switch: BC2_ADVERTISING_SHAPER=on|off overrides settings.json (so a systemd drop-in can switch it).
    /// </summary>
    private static bool ShaperFromEnvironment(bool fromFile)
        => Environment.GetEnvironmentVariable("BC2_ADVERTISING_SHAPER")?.Trim().ToLowerInvariant() switch
        {
            "on" or "true" or "1" => true,
            "off" or "false" or "0" => false,
            _ => fromFile,
        };

    /// <summary>
    /// The number of hardware sets: BC2_ADVERTISING_SETS overrides settings.json.
    /// </summary>
    private static int SetsFromEnvironment(int fromFile)
        => int.TryParse(Environment.GetEnvironmentVariable("BC2_ADVERTISING_SETS"), NumberStyles.None, CultureInfo.InvariantCulture, out var sets) ? sets : fromFile;

    /// <summary>
    /// The dwell in milliseconds: BC2_ADVERTISING_DWELL_MS overrides settings.json.
    /// </summary>
    internal static int DwellFromEnvironment(int fromFile)
        => int.TryParse(Environment.GetEnvironmentVariable("BC2_ADVERTISING_DWELL_MS"), NumberStyles.None, CultureInfo.InvariantCulture, out var dwell) ? dwell : fromFile;

    /// <summary>
    /// Smallest number of thread-pool threads the pool creates at once. The default is the number of cores (four on a
    /// Raspberry Pi); beyond it the pool adds a thread only every 0.5 to 1 s, so a few blocked threads (socket calls,
    /// locks, synchronous logging) would delay every timer of the process by that much. Only raises, never lowers; idle
    /// threads cost nothing.
    /// </summary>
    internal static void RaiseThreadPoolMinimum()
    {
        System.Threading.ThreadPool.GetMinThreads(out var workers, out var io);
        System.Threading.ThreadPool.SetMinThreads(Math.Max(workers, MinPoolThreads), Math.Max(io, MinPoolThreads));
    }

    /// <summary>
    /// Pool minimum of the host.
    /// </summary>
    private const int MinPoolThreads = 32;

    /// <summary>
    /// True when every URL of the semicolon separated list is a loopback address.
    /// </summary>
    public static bool AllLoopback(string urls) => urls.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .All(u => Uri.TryCreate(u.Replace("*", "0.0.0.0").Replace("+", "0.0.0.0"), UriKind.Absolute, out var uri)
            && (uri.IsLoopback || uri.Host == "[::1]"));

    /// <summary>
    /// Builds the web application with all services and the request pipeline.
    /// </summary>
    private static WebApplication BuildApp(CommandLine cli, HostSettings settings, string dataDir, string url, TokenStore tokens, out LogBuffer logBuffer)
    {
        var options = new LinuxHostOptions
        {
            DataDirectory = dataDir,
            Simulate = cli.Simulate,
            Adapter = settings.Bluetooth.Adapter,
            Advertiser = settings.Bluetooth.Advertiser,
            AdvertisingShaper = ShaperFromEnvironment(settings.Bluetooth.AdvertisingShaper),
            AdvertisingSets = LinuxBluetoothLEService.ClampSets(SetsFromEnvironment(settings.Bluetooth.AdvertisingSets)),
            AdvertisingDwellMs = LinuxBluetoothLEService.ClampDwell(DwellFromEnvironment(settings.Bluetooth.AdvertisingDwellMs)),
        };
        var info = new HostInfo(Version, DateTimeOffset.UtcNow, dataDir, cli.Simulate, options.Adapter,
            options.Advertiser.ToString().ToLowerInvariant(), url,
            options.AdvertisingShaper ? $"on, {options.AdvertisingSets} hardware set(s), dwell {options.AdvertisingDwellMs} ms" : "off", VersionDetails.Revision);
        logBuffer = new LogBuffer();
        // the login is off unless settings.json or --require-token ask for it; --no-auth wins over both
        var auth = new WebAuth(tokens.GetOrCreate(), !cli.NoAuth && (cli.RequireToken || settings.Web.RequireToken),
            blockEmbedding: settings.Web.BlockEmbedding);

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory, ApplicationName = HostAssemblyName });
        // when started from the build output (not published) the static files of the Razor class library live in the
        // package/project folders; this resolves them from the runtime manifest (a no-op for a published app)
        builder.WebHost.UseStaticWebAssets();
        builder.WebHost.UseUrls(url.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        builder.Logging.AddProvider(new LogBufferProvider(logBuffer));
        // one request line per page request would fill the journal (and the console pipe) for no use; problems still show
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);

        var buffer = logBuffer;
        var language = new UiLanguageSetting(settings.Web.Language);
        // code without a request (MCP, MQTT, background jobs) follows the explicit choice, else English
        CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.GetCultureInfo(UiLanguage.ForServer(language.Value));
        // optional extensions (MCP, MQTT, ...) next to the executable; their modules are registered after the web services
        IReadOnlyList<ILinuxHostExtension> extensions = cli.NoExtensions ? [] : ExtensionLoader.Load(AppContext.BaseDirectory);
        var clipboard = new ClipboardRelay();
        var qr = new QrRelay();
        var extensionContext = new LinuxExtensionContext(dataDir, cli.Simulate, clipboard, qr);
        builder.Host.UseServiceProviderFactory(new AutofacServiceProviderFactory());
        builder.Host.ConfigureContainer<ContainerBuilder>(cb =>
            HostComposition.Configure(cb, options, LinuxBluetooth.Register, [new WebServicesModule(info, buffer, auth, language), new ExtensionsModule(extensions, extensionContext, clipboard, qr)]));

        builder.Services.AddRazorComponents().AddInteractiveServerComponents()
            // imports and pasted exports are bigger than the 32 KB default of a circuit message
            .AddHubOptions(options => options.MaximumReceiveMessageSize = 4 * 1024 * 1024);
        // embedding is allowed unless the option is on: drop the X-Frame-Options header of the antiforgery service here;
        // the CSP frame-ancestors default of the interactive render mode is dropped at MapRazorComponents below.
        // WebEndpoints sets both headers itself while the option is on.
        builder.Services.AddAntiforgery(o => o.SuppressXFrameOptionsHeader = true);
        builder.Services.AddLocalization();
        builder.Services.AddScoped<CircuitPresenceHandler>();
        builder.Services.AddScoped<ToastService>();
        builder.Services.AddScoped<CircuitHandler>(sp => sp.GetRequiredService<CircuitPresenceHandler>());
        // the USB stick first: it stops after the devices (and the kernel instances) are gone
        builder.Services.AddHostedService<UsbStickLifecycleService>();
        // registered next: starts before and stops after the ShutdownService, so the instances are removed last
        builder.Services.AddHostedService<AdvertisingLifecycleService>();
        builder.Services.AddHostedService<ShutdownService>();

        var app = builder.Build();
        var settingsPath = Path.Combine(dataDir, "settings.json");
        var endpoints = new WebEndpoints(auth, tokens, Version, required =>
        {
            // remember the choice for the next start
            settings.Web.RequireToken = required;
            settings.Save(settingsPath);
        }, block =>
        {
            settings.Web.BlockEmbedding = block;
            settings.Save(settingsPath);
        }, language, choice =>
        {
            settings.Web.Language = choice;
            settings.Save(settingsPath);
        });

        // first: the login page and the endpoints of the guard render in the language of the request as well
        app.UseRequestLocalization(UiRequestCulture.CreateOptions(language));
        app.Use(endpoints.GuardAsync);
        app.UseAntiforgery();
        // explicit manifest name: the entry assembly differs when the host runs inside a test process
        app.MapStaticAssets(Path.Combine(AppContext.BaseDirectory, HostAssemblyName + ".staticwebassets.endpoints.json"));
        // pictures of the device types, embedded in the core assembly (behind the login guard above)
        app.MapGet(DeviceImages.UrlPrefix + "{name}", (string name) =>
            DeviceImages.Open(name) is { } stream
                ? Results.File(stream, "image/png", enableRangeProcessing: false)
                : Results.NotFound());
        app.MapRazorComponents<BrickController2.Web.App>().AddInteractiveServerRenderMode(o => o.ContentSecurityFrameAncestorsPolicy = null);
        return app;
    }
}
