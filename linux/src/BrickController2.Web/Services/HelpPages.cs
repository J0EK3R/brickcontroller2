// HelpPages: topic list and HTML rendering of the help documents the core embeds (doc/<lang>/<topic>/README.md).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using BrickController2.DeviceManagement;
using BrickController2.UI.Services.Help;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace BrickController2.Web.Services;

/// <summary>
/// One entry of the help index.
/// </summary>
/// <param name="Path">Topic path, for example "pages/creation".</param>
/// <param name="Title">Title (first heading, or the path).</param>
public sealed record HelpEntry(string Path, string Title);

/// <summary>
/// Lists and renders the help topics of the core. Language follows the culture passed in (the browser language).
/// Raw HTML in the markdown is dropped; links between topics become links of the web UI; help icons become data URIs.
/// </summary>
public sealed class HelpPages
{
    private static readonly Regex Heading = new(@"^#\s+(?<t>.+)$", RegexOptions.Multiline | RegexOptions.Compiled);
    private static readonly Regex SvgStyle = new(@"<style\b[^>]*>.*?</style>", RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder().UsePipeTables().UseAutoLinks().DisableHtml().Build();

    /// <summary>
    /// All topics of the English folder (every language has the same topic set), pages first, then devices.
    /// </summary>
    public IReadOnlyList<HelpEntry> Topics { get; } = LoadTopics();

    /// <summary>
    /// True when a device type has a help document.
    /// </summary>
    /// <param name="path">Topic path.</param>
    public bool Has(string path) => Find(path, CultureInfo.CurrentUICulture) is not null;

    /// <summary>
    /// Topic path of the help document of a device type (<c>devices/&lt;type&gt;</c>, the same mapping as the app), or null when the
    /// type has no help document.
    /// </summary>
    /// <param name="type">The device type.</param>
    public string? TopicFor(DeviceType type)
    {
        var path = HelpTopic.ForDevice(type).Path;
        return Has(path) ? path : null;
    }

    /// <summary>
    /// Renders a topic to HTML, or returns null when it does not exist.
    /// </summary>
    /// <param name="path">Topic path.</param>
    /// <param name="culture">Language to prefer.</param>
    public async Task<(string Title, string Html)?> RenderAsync(string path, CultureInfo culture)
    {
        var topic = new HelpTopic(path);
        var resource = Find(path, culture);
        if (resource is null)
        {
            return null;
        }

        using var markdownStream = typeof(HelpTopic).Assembly.GetManifestResourceStream(resource)!;
        using var markdownReader = new StreamReader(markdownStream);
        var markdown = await markdownReader.ReadToEndAsync();

        var document = Markdown.Parse(markdown, Pipeline);
        foreach (var link in document.Descendants<LinkInline>().Where(l => !l.IsImage && l.Url is not null).ToList())
        {
            var target = ResolveLink(topic, link.Url!);
            if (target is not null)
            {
                link.Url = "help/" + target;
            }
        }

        foreach (var image in document.Descendants<LinkInline>().Where(l => l.IsImage && l.Url is not null).ToList())
        {
            // help icons are inlined, device pictures come from the image endpoint of the host; others stay as written
            image.Url = IconDataUri(image.Url!) ?? DevicePictureUrl(image.Url!) ?? image.Url;
        }

        return (Heading.Match(markdown) is { Success: true } m ? m.Groups["t"].Value.Trim() : path, document.ToHtml(Pipeline));
    }

    /// <summary>
    /// Finds the embedded document of a topic: culture folder (de-AT), language folder (de), then English.
    /// </summary>
    private static string? Find(string path, CultureInfo culture)
    {
        var folders = new List<string>();
        if (!string.IsNullOrEmpty(culture.Name))
        {
            folders.Add(culture.Name);
        }

        if (culture.TwoLetterISOLanguageName is { Length: > 0 } language && language != "iv")
        {
            folders.Add(language);
        }

        folders.Add("en");
        var names = typeof(HelpTopic).Assembly.GetManifestResourceNames();
        foreach (var folder in folders)
        {
            var wanted = $"doc/{folder}/{path}/README.md";
            var hit = names.FirstOrDefault(n => string.Equals(n.Replace('\\', '/'), wanted, StringComparison.OrdinalIgnoreCase));
            if (hit is not null)
            {
                return hit;
            }
        }

        return null;
    }

    /// <summary>
    /// Turns a relative link to another README.md into that topic's path (null for any other link).
    /// </summary>
    private static string? ResolveLink(HelpTopic from, string href)
    {
        if (string.IsNullOrWhiteSpace(href) || href.Contains("://") || href.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var file = href.Split('#', '?')[0];
        if (!file.EndsWith("/README.md", StringComparison.OrdinalIgnoreCase) || !Uri.TryCreate(new Uri($"http://help/{from.Path}/"), file, out var resolved))
        {
            return null;
        }

        var resolvedPath = resolved.AbsolutePath.Trim('/');
        return resolvedPath[..^"/README.md".Length];
    }

    /// <summary>
    /// Maps a link to an app image (.../UI/Images/name.png) to the picture endpoint of the host.
    /// </summary>
    private static string? DevicePictureUrl(string url)
    {
        var normalized = url.Replace('\\', '/');
        var index = normalized.LastIndexOf("UI/Images/", StringComparison.OrdinalIgnoreCase);
        return index < 0 || !normalized.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
            ? null
            : DeviceImages.UrlPrefix + normalized[(index + "UI/Images/".Length)..].ToLowerInvariant();
    }

    private static string? IconDataUri(string url)
    {
        var normalized = url.Replace('\\', '/');
        var index = normalized.LastIndexOf("icons/", StringComparison.OrdinalIgnoreCase);
        if (index < 0 || !normalized.EndsWith(".svg", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        using var stream = typeof(HelpTopic).Assembly.GetManifestResourceStream("doc/icons/" + normalized[(index + 6)..]);
        if (stream is null)
        {
            return null;
        }

        using var reader = new StreamReader(stream);
        var svg = SvgStyle.Replace(reader.ReadToEnd(), string.Empty);
        return "data:image/svg+xml;base64," + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(svg));
    }

    private static IReadOnlyList<HelpEntry> LoadTopics()
    {
        const string Prefix = "doc/en/";
        const string Suffix = "/README.md";
        var assembly = typeof(HelpTopic).Assembly;
        var result = new List<HelpEntry>();
        foreach (var name in assembly.GetManifestResourceNames().Select(n => n.Replace('\\', '/')))
        {
            if (!name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) || !name.EndsWith(Suffix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var path = name[Prefix.Length..^Suffix.Length];
            result.Add(new HelpEntry(path, Title(path)));
        }

        return result.OrderBy(e => e.Path.StartsWith("pages/", StringComparison.Ordinal) ? 0 : 1).ThenBy(e => e.Title, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// Title of a topic: a readable form of the last path segment (the document heading is only read when a page is opened).
    /// </summary>
    private static string Title(string path)
    {
        var last = path[(path.LastIndexOf('/') + 1)..].Replace('-', ' ').Replace('_', ' ');
        return last.Length == 0 ? path : char.ToUpperInvariant(last[0]) + last[1..];
    }
}
