// SettingsTopics: the topic tree of the settings page (left pane) built from the generic settings rows and the fixed topics.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using BrickController2.UI.Services.Settings;
using BrickController2.UI.Services.Translation;

namespace BrickController2.Web.Services;

/// <summary>
/// What a topic shows in the right pane.
/// </summary>
public enum SettingsTopicKind
{
    /// <summary>
    /// A parent node without content of its own; selecting it opens its first child.
    /// </summary>
    Parent,

    /// <summary>
    /// The theme switch.
    /// </summary>
    Appearance,

    /// <summary>
    /// The generic settings rows (<see cref="ISettingsItem"/>) of one group.
    /// </summary>
    Rows,

    /// <summary>
    /// The access token switch and the token.
    /// </summary>
    WebAccess,

    /// <summary>
    /// Host facts (data folder, URL, Bluetooth adapter).
    /// </summary>
    Host,
}

/// <summary>
/// One node of the settings tree.
/// </summary>
/// <param name="Id">Stable id; it is the last segment of the URL (<c>/settings/&lt;id&gt;</c>).</param>
/// <param name="Title">Text in the tree.</param>
/// <param name="Kind">What the right pane shows.</param>
/// <param name="Keywords">Extra words the search matches (labels of the rows, terms of the fixed topics).</param>
/// <param name="Children">Sub topics (empty for leaves).</param>
/// <param name="Items">The rows of a <see cref="SettingsTopicKind.Rows"/> topic.</param>
public sealed record SettingsTopic(
    string Id,
    string Title,
    SettingsTopicKind Kind,
    IReadOnlyList<string> Keywords,
    IReadOnlyList<SettingsTopic> Children,
    IReadOnlyList<ISettingsItem> Items)
{
    /// <summary>
    /// True when the topic has sub topics.
    /// </summary>
    public bool IsParent => Children.Count > 0;
}

/// <summary>
/// Builds, searches and navigates the tree of settings topics. Pure logic without Razor, so it is unit tested.
/// </summary>
public static class SettingsTopics
{
    /// <summary>
    /// Id of the topic the page opens first.
    /// </summary>
    public const string DefaultId = "appearance";

    /// <summary>
    /// Id of the access token topic (target of the redirects after switching the token or regenerating it).
    /// </summary>
    public const string WebAccessId = "web-access";

    // English source texts of the fixed topics: title and search words. They are also the keys of Strings.resx.
    private static readonly (string Id, string Title, SettingsTopicKind Kind, string[] Keywords)[] Fixed =
    [
        ("appearance", "Appearance", SettingsTopicKind.Appearance, ["theme", "dark", "light", "system", "colour", "language", "deutsch", "english", "german"]),
        (WebAccessId, "Web access", SettingsTopicKind.WebAccess, ["access token", "login", "password", "regenerate", "security"]),
        ("host", "Host", SettingsTopicKind.Host, ["data folder", "listen url", "bluetooth adapter", "advertising", "simulation", "settings.json"]),
    ];

    /// <summary>
    /// Titles of the parent topics (English source texts).
    /// </summary>
    private static readonly string[] ParentTitles = ["General", "Integrations"];

    /// <summary>
    /// Every English source text of the fixed topics (titles and search words) that the UI looks up in its resources.
    /// </summary>
    public static IEnumerable<string> SourceTexts => Fixed.Select(f => f.Title).Concat(Fixed.SelectMany(f => f.Keywords)).Concat(ParentTitles);

    /// <summary>
    /// Builds the tree: "General" (appearance, the rows of the General and Input groups), "Web access", "Integrations" (every
    /// other row group, for example MCP and MQTT of the extension) and "Host". Empty parents are left out.
    /// </summary>
    /// <param name="items">All generic settings rows (core, platform and block rows).</param>
    /// <param name="translation">Translates the group ids and row titles.</param>
    /// <param name="text">Translates the English source texts of the fixed topics (titles and search words) into the UI language;
    /// null keeps English. The search words of a topic are the English and the translated ones, so both languages find it.</param>
    public static IReadOnlyList<SettingsTopic> Build(IEnumerable<ISettingsItem> items, ITranslationService translation, Func<string, string>? text = null)
    {
        text ??= source => source;

        // rows are sorted by Order first, then grouped; a group keeps the position of its first row (see ISettingsItem.Order)
        var groups = items.OrderBy(i => i.Order).GroupBy(i => i.GroupId).ToList();

        SettingsTopic RowsTopic(IGrouping<string, ISettingsItem> group) => new(
            "group-" + Slug(group.Key),
            translation.Translate(group.Key),
            SettingsTopicKind.Rows,
            group.Select(i => translation.Translate(i.TitleKey)).ToList(),
            [],
            group.ToList());

        SettingsTopic FixedTopic(string id) => Fixed.Where(f => f.Id == id).Select(f => Leaf(id, text(f.Title), f.Kind,
            f.Keywords.Concat(f.Keywords.Select(text)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray())).Single();

        var general = new List<SettingsTopic> { FixedTopic("appearance") };
        general.AddRange(groups.Where(g => g.Key is SettingsGroupIds.General or SettingsGroupIds.Input).Select(RowsTopic));

        var integrations = groups.Where(g => g.Key is not (SettingsGroupIds.General or SettingsGroupIds.Input)).Select(RowsTopic).ToList();

        var roots = new List<SettingsTopic> { Parent("general", text("General"), general) };
        roots.Add(FixedTopic(WebAccessId));
        if (integrations.Count > 0)
        {
            roots.Add(Parent("integrations", text("Integrations"), integrations));
        }

        roots.Add(FixedTopic("host"));
        return roots;
    }

    /// <summary>
    /// Finds a topic by id anywhere in the tree.
    /// </summary>
    /// <param name="roots">The tree.</param>
    /// <param name="id">Topic id (may be null or unknown).</param>
    public static SettingsTopic? Find(IEnumerable<SettingsTopic> roots, string? id)
        => id is null ? null : Flatten(roots).FirstOrDefault(t => t.Id == id);

    /// <summary>
    /// The topic to show for an id: the topic itself, the first child of a parent, or the default topic for null / unknown ids.
    /// </summary>
    /// <param name="roots">The tree.</param>
    /// <param name="id">Requested topic id from the URL.</param>
    public static SettingsTopic Resolve(IReadOnlyList<SettingsTopic> roots, string? id)
    {
        var topic = Find(roots, id) ?? Find(roots, DefaultId) ?? roots[0];
        while (topic.IsParent)
        {
            topic = topic.Children[0];
        }

        return topic;
    }

    /// <summary>
    /// The parent of a topic, or null for a root.
    /// </summary>
    /// <param name="roots">The tree.</param>
    /// <param name="topic">The topic.</param>
    public static SettingsTopic? ParentOf(IEnumerable<SettingsTopic> roots, SettingsTopic topic)
        => Flatten(roots).FirstOrDefault(t => t.Children.Any(c => c.Id == topic.Id));

    /// <summary>
    /// Keeps the topics that match the search text (title or keywords, case-insensitive). A parent stays when it matches itself
    /// (with all its children) or when a child matches (with the matching children only).
    /// </summary>
    /// <param name="roots">The tree.</param>
    /// <param name="query">The search text; empty returns the tree unchanged.</param>
    public static IReadOnlyList<SettingsTopic> Filter(IReadOnlyList<SettingsTopic> roots, string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return roots;
        }

        var text = query.Trim();
        var result = new List<SettingsTopic>();
        foreach (var topic in roots)
        {
            if (Matches(topic, text))
            {
                result.Add(topic);
                continue;
            }

            var children = Filter(topic.Children, text);
            if (children.Count > 0)
            {
                result.Add(topic with { Children = children });
            }
        }

        return result;
    }

    /// <summary>
    /// Lower-case id fragment of a group id or title ("MCP server" becomes "mcp-server").
    /// </summary>
    /// <param name="text">The text.</param>
    public static string Slug(string text)
    {
        var builder = new StringBuilder();
        foreach (var c in text.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(c))
            {
                builder.Append(c);
            }
            else if (builder.Length > 0 && builder[^1] != '-')
            {
                builder.Append('-');
            }
        }

        return builder.ToString().Trim('-');
    }

    private static bool Matches(SettingsTopic topic, string text)
        => topic.Title.Contains(text, StringComparison.OrdinalIgnoreCase)
           || topic.Keywords.Any(k => k.Contains(text, StringComparison.OrdinalIgnoreCase));

    private static IEnumerable<SettingsTopic> Flatten(IEnumerable<SettingsTopic> roots)
        => roots.SelectMany(t => new[] { t }.Concat(Flatten(t.Children)));

    private static SettingsTopic Leaf(string id, string title, SettingsTopicKind kind, params string[] keywords)
        => new(id, title, kind, keywords, [], []);

    private static SettingsTopic Parent(string id, string title, IReadOnlyList<SettingsTopic> children)
        => new(id, title, SettingsTopicKind.Parent, [], children, []);
}
