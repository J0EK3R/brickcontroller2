// Switches of the control features: allow control and allow raw (both persisted).
using System;
using BrickController2.UI.Services.Preferences;

namespace BrickController2.McpServer.Control.Settings;

/// <summary>
/// The two opt-in switches. Both are off by default; the values are read at every call (never cached by the callers).
/// </summary>
public interface IMcpControlSettings
{
    /// <summary>
    /// Whether the client may connect devices and drive motors. Persisted.
    /// </summary>
    bool AllowControl { get; set; }

    /// <summary>
    /// Whether the client may send free telegrams. Persisted; switching control off clears it as well.
    /// </summary>
    bool AllowRaw { get; set; }

    /// <summary>
    /// Raw sending is only effective while control is allowed as well.
    /// </summary>
    bool EffectiveRaw => AllowControl && AllowRaw;

    /// <summary>
    /// Raised (on the thread that changed the value) after a value changed.
    /// </summary>
    event EventHandler? Changed;
}

/// <inheritdoc />
public sealed class McpControlSettings : IMcpControlSettings
{
    private const string Section = "Mcp";
    private const string AllowControlKey = "AllowControl";
    private const string AllowRawKey = "AllowRaw";

    private readonly IPreferencesService _preferences;

    // Serialises the check-then-write of both setters; the getters stay lock-free and read the stored value at once.
    private readonly object _writeLock = new();

    /// <summary>
    /// Creates the settings.
    /// </summary>
    /// <param name="preferences">Storage of the persisted switches.</param>
    public McpControlSettings(IPreferencesService preferences)
    {
        _preferences = preferences;
    }

    /// <inheritdoc />
    public event EventHandler? Changed;

    /// <inheritdoc />
    public bool AllowControl
    {
        get => _preferences.Get(AllowControlKey, false, Section);
        set
        {
            lock (_writeLock)
            {
                if (AllowControl == value)
                {
                    return;
                }

                if (!value && _preferences.Get(AllowRawKey, false, Section))
                {
                    // Raw is only meaningful with control: clear it FIRST and persist that, then write control. A kill
                    // between the two writes then leaves "control on, raw off" and never "control off, raw on" (which
                    // would bring raw back silently when control is switched on again). Written only if it was on.
                    _preferences.Set(AllowRawKey, false, Section);
                }

                _preferences.Set(AllowControlKey, value, Section);
            }

            // Raised outside the lock so a handler may read or write the switches again.
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <inheritdoc />
    public bool EffectiveRaw => AllowControl && AllowRaw;

    /// <inheritdoc />
    /// <remarks>
    /// Raw may be switched on while control is off (a confirmed choice of the user). It then stays on and is effective as
    /// soon as control is switched on; it is deliberately neither refused nor cleared at that moment.
    /// </remarks>
    public bool AllowRaw
    {
        get => _preferences.Get(AllowRawKey, false, Section);
        set
        {
            lock (_writeLock)
            {
                if (AllowRaw == value)
                {
                    return;
                }

                _preferences.Set(AllowRawKey, value, Section);
            }

            Changed?.Invoke(this, EventArgs.Empty);
        }
    }
}
