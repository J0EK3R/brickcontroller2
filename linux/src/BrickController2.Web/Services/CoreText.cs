// CoreText: the texts the core already translates (TranslationResources), for reuse in the web pages.
using BrickController2.UI.Services.Translation;
using Microsoft.Extensions.Localization;
using BrickController2.Web.Resources;

namespace BrickController2.Web.Services;

/// <summary>
/// Looks texts up in the core translations (device settings rows, buttons and names of the app) so the web UI does not keep a
/// second copy of them. The culture is the one of the running request or circuit.
/// </summary>
public sealed class CoreText
{
    private readonly ITranslationService _core;
    private readonly IStringLocalizer<Strings> _own;

    /// <summary>
    /// Creates the helper.
    /// </summary>
    /// <param name="core">The core translation service.</param>
    /// <param name="own">The resources of the web UI, used when the core has no entry.</param>
    public CoreText(ITranslationService core, IStringLocalizer<Strings> own)
    {
        _core = core;
        _own = own;
    }

    /// <summary>
    /// The core translation of a core key (for example <c>Devices</c>, <c>Cancel</c>); the key itself when the core has none.
    /// </summary>
    /// <param name="coreKey">Key of <c>TranslationResources</c>.</param>
    public string this[string coreKey] => _core.Translate(coreKey);

    /// <summary>
    /// The core translation when the core knows the key, else the text of the web UI resources (key = English text).
    /// For data driven labels that mix both sources, for example the navigation.
    /// </summary>
    /// <param name="key">Core key or English text of the web UI.</param>
    public string Of(string key)
    {
        var text = _core.Translate(key);
        return text != key ? text : _own[key].Value;
    }
}
