// UiMessageException: an InvalidOperationException whose text a page can show in its own language.
using System;

namespace BrickController2.Web.Services;

/// <summary>
/// Error with a user readable message. <see cref="Exception.Message"/> is the English text (logs, tests); pages translate
/// <see cref="Key"/> and <see cref="Args"/> with their localizer instead.
/// </summary>
public sealed class UiMessageException : InvalidOperationException
{
    /// <summary>
    /// Creates the exception.
    /// </summary>
    /// <param name="key">English source text (composite format string), see <see cref="UiText.Key"/>.</param>
    /// <param name="inner">The exception that caused this one, or null.</param>
    /// <param name="args">Arguments of the format string.</param>
    public UiMessageException(string key, Exception? inner = null, params object[] args)
        : base(string.Format(System.Globalization.CultureInfo.InvariantCulture, key, args), inner)
    {
        Key = key;
        Args = args;
    }

    /// <summary>
    /// English source text, the key of the UI resources.
    /// </summary>
    public string Key { get; }

    /// <summary>
    /// Arguments of <see cref="Key"/>.
    /// </summary>
    public object[] Args { get; }
}
