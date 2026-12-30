// Production source of the played creation: reads the registry of running playbacks of the core (hook play-observer).
using System;
using System.Linq;
using BrickController2.BusinessLogic;

namespace BrickController2.Mqtt.Play;

/// <summary>
/// Adapter from <see cref="ActivePlayLogics"/> to <see cref="IMqttPlayInfoSource"/>.
/// </summary>
public sealed class ActivePlayLogicsPlayInfoSource : IMqttPlayInfoSource
{
    /// <inheritdoc />
    public event Action? Changed
    {
        add => ActivePlayLogics.Changed += value;
        remove => ActivePlayLogics.Changed -= value;
    }

    /// <inheritdoc />
    public MqttPlayInfo? Current
    {
        get
        {
            try
            {
                return Read();
            }
            catch (InvalidOperationException)
            {
                // the profile is edited on the UI thread while this runs on another one: one more try
                return Read();
            }
        }
    }

    // The first playback that knows its creation (there is one Play page at a time).
    private static MqttPlayInfo? Read()
    {
        var play = ActivePlayLogics.Current.FirstOrDefault(p => p.Creation is not null);
        if (play?.Creation is null)
        {
            return null;
        }

        var (axes, buttons) = PlayProfileInputs.From(play.Profile);
        return new MqttPlayInfo(play.Creation.Name, play.Profile?.Name ?? string.Empty, axes, buttons);
    }
}
