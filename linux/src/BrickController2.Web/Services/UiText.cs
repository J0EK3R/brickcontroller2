// UiText: marks English source texts that services hand to the pages, which translate them when they render.
namespace BrickController2.Web.Services;

/// <summary>
/// Services run without a browser, so they cannot know the language of the page that shows their message. They keep the
/// English source text (the key of <c>Strings.resx</c>) and the page translates it with its localizer. Wrapping the text
/// in <see cref="Key"/> marks it for the resource completeness test, which looks for every such text in both resource files.
/// </summary>
public static class UiText
{
    /// <summary>
    /// Returns the English source text unchanged; use it for a text that a page later looks up with <c>L[text, args]</c>.
    /// </summary>
    /// <param name="englishSource">English text, a composite format string when arguments follow.</param>
    public static string Key(string englishSource) => englishSource;
}
