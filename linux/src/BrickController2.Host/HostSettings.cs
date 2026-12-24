// HostSettings: the small settings.json of the data folder (web URL, bluetooth adapter and advertiser).
using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using BrickController2.Linux.Composition;
using BrickController2.Web.Services;

namespace BrickController2.Host;

/// <summary>
/// Persistent host settings. Missing file or keys fall back to the defaults.
/// </summary>
public sealed class HostSettings
{
    /// <summary>
    /// Default URL: all interfaces, port 8790.
    /// </summary>
    public const string DefaultUrl = "http://0.0.0.0:8790";

    /// <summary>
    /// Web section.
    /// </summary>
    public WebSection Web { get; set; } = new();

    /// <summary>
    /// Bluetooth section.
    /// </summary>
    public BluetoothSection Bluetooth { get; set; } = new();

    /// <summary>
    /// Web options.
    /// </summary>
    public sealed class WebSection
    {
        /// <summary>
        /// Listen URL(s), separated by semicolons.
        /// </summary>
        public string Url { get; set; } = DefaultUrl;

        /// <summary>
        /// True when the web UI asks for the access token. Off by default, also when the key is missing.
        /// </summary>
        public bool RequireToken { get; set; }

        /// <summary>
        /// True when every response forbids embedding the UI in a frame of another site (clickjacking protection).
        /// Off by default, also when the key is missing: any page may then show the UI in an iframe.
        /// </summary>
        public bool BlockEmbedding { get; set; }

        private string _language = UiLanguage.Browser;

        /// <summary>
        /// UI language: <c>system</c> (browser language, English fallback), <c>en</c> or <c>de</c>. A missing key or an
        /// unknown value means <c>system</c>.
        /// </summary>
        public string Language
        {
            get => _language;
            set => _language = UiLanguage.Normalize(value);
        }
    }

    /// <summary>
    /// Bluetooth options.
    /// </summary>
    public sealed class BluetoothSection
    {
        /// <summary>
        /// Adapter name, for example hci0.
        /// </summary>
        public string Adapter { get; set; } = "hci0";

        /// <summary>
        /// Advertising backend: auto, bluez or mgmt.
        /// </summary>
        [JsonConverter(typeof(JsonStringEnumConverter))]
        public AdvertiserKind Advertiser { get; set; } = AdvertiserKind.Auto;

        /// <summary>
        /// True: advertising devices share the hardware sets through the advertising shaper; false (default): one instance per device.
        /// The environment variable BC2_ADVERTISING_SHAPER (on / off) overrides it.
        /// </summary>
        public bool AdvertisingShaper { get; set; }

        /// <summary>
        /// Number of hardware advertising sets the shaper may use (default 1, the CYW43455 of a Raspberry Pi has one legacy set).
        /// The environment variable BC2_ADVERTISING_SETS overrides it.
        /// </summary>
        public int AdvertisingSets { get; set; } = 1;

        /// <summary>
        /// Dwell of a telegram on a shaper set in milliseconds (20..1000, default 40). The environment variable
        /// BC2_ADVERTISING_DWELL_MS overrides it.
        /// </summary>
        public int AdvertisingDwellMs { get; set; } = 40;
    }

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) },
    };

    /// <summary>
    /// Loads the settings; a missing or unreadable file yields the defaults.
    /// </summary>
    /// <param name="path">Path of settings.json.</param>
    /// <param name="problem">Receives a description when the file existed but could not be used.</param>
    public static HostSettings Load(string path, out string? problem)
    {
        problem = null;
        if (!File.Exists(path))
        {
            return new HostSettings();
        }

        try
        {
            return JsonSerializer.Deserialize<HostSettings>(File.ReadAllText(path), Json) ?? new HostSettings();
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            problem = $"settings.json ignored: {ex.Message}";
            return new HostSettings();
        }
    }

    /// <summary>
    /// Writes the settings file.
    /// </summary>
    /// <param name="path">Path of settings.json.</param>
    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(this, Json));
    }
}
