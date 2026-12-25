// UiLanguage: the languages of the web UI and the rule that picks one for a request (pure logic, no ASP.NET types).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace BrickController2.Web.Services;

/// <summary>
/// Languages of the web UI. The setting is one of <see cref="Browser"/>, <see cref="English"/> or <see cref="German"/>;
/// <see cref="Resolve"/> turns it plus the browser preference into the culture of a request.
/// </summary>
public static class UiLanguage
{
    /// <summary>
    /// Setting value: follow the browser (Accept-Language), English when the browser asks for nothing supported.
    /// </summary>
    public const string Browser = "system";

    /// <summary>
    /// Setting value and culture name of English.
    /// </summary>
    public const string English = "en";

    /// <summary>
    /// Setting value and culture name of German.
    /// </summary>
    public const string German = "de";

    /// <summary>
    /// The cultures the UI is translated into (the first one is the fallback).
    /// </summary>
    public static readonly IReadOnlyList<string> Supported = [English, German];

    /// <summary>
    /// The choices of the setting with the label shown for them; the language names are endonyms and never translated,
    /// the label of <see cref="Browser"/> is looked up by the control.
    /// </summary>
    public static readonly IReadOnlyList<string> Choices = [Browser, English, German];

    /// <summary>
    /// True for the three values of the setting.
    /// </summary>
    public static bool IsValid(string? setting) => setting is Browser or English or German;

    /// <summary>
    /// The setting as it is stored: unknown or missing values mean <see cref="Browser"/>.
    /// </summary>
    public static string Normalize(string? setting)
    {
        var trimmed = setting?.Trim().ToLowerInvariant();
        return IsValid(trimmed) ? trimmed! : Browser;
    }

    /// <summary>
    /// Culture name for server code without a browser (MCP, MQTT, dialogs of background jobs): the explicit choice, else English.
    /// </summary>
    public static string ForServer(string? setting)
    {
        var normalized = Normalize(setting);
        return normalized == Browser ? English : normalized;
    }

    /// <summary>
    /// Picks the culture name of a request: an explicit choice wins; with <see cref="Browser"/> the first language of the
    /// Accept-Language header (by quality) that is supported (<c>de-AT</c> counts as <c>de</c>); otherwise English.
    /// </summary>
    /// <param name="setting">The stored setting (anything unknown counts as system).</param>
    /// <param name="acceptLanguage">Raw Accept-Language header or null.</param>
    public static string Resolve(string? setting, string? acceptLanguage)
    {
        var normalized = Normalize(setting);
        if (normalized != Browser)
        {
            return normalized;
        }

        foreach (var tag in PreferredTags(acceptLanguage))
        {
            var primary = tag.Split('-', 2)[0];
            if (Supported.Contains(primary, StringComparer.Ordinal))
            {
                return primary;
            }
        }

        return English;
    }

    /// <summary>
    /// The language tags of an Accept-Language header, best quality first (stable for equal qualities); malformed
    /// entries and quality 0 ("not acceptable") are skipped.
    /// </summary>
    private static IEnumerable<string> PreferredTags(string? header)
    {
        if (string.IsNullOrWhiteSpace(header))
        {
            return [];
        }

        var entries = new List<(string Tag, double Quality, int Order)>();
        var order = 0;
        foreach (var part in header.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var pieces = part.Split(';', StringSplitOptions.TrimEntries);
            var quality = ParseQuality(pieces.Skip(1));
            if (pieces[0].Length > 0 && quality > 0)
            {
                entries.Add((pieces[0].ToLowerInvariant(), quality, order++));
            }
        }

        return entries.OrderByDescending(e => e.Quality).ThenBy(e => e.Order).Select(e => e.Tag);
    }

    /// <summary>
    /// Value of a <c>q=0.8</c> parameter; 1 when there is none, 0 when it cannot be read.
    /// </summary>
    private static double ParseQuality(IEnumerable<string> parameters)
    {
        foreach (var parameter in parameters)
        {
            if (parameter.StartsWith("q=", StringComparison.OrdinalIgnoreCase))
            {
                return double.TryParse(parameter.AsSpan(2), NumberStyles.Float, CultureInfo.InvariantCulture, out var q) ? q : 0;
            }
        }

        return 1;
    }
}
