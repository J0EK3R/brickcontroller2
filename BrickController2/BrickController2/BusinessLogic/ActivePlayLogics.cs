// Registry of the running playbacks: lets a safety mechanism stop all of them without a reference to the Play page.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using BrickController2.CreationManagement;

namespace BrickController2.BusinessLogic;

/// <summary>
/// What a running playback plays right now.
/// </summary>
/// <param name="Creation">The creation open on the Play page; null if the page did not tell.</param>
/// <param name="Profile">The active controller profile; null if none is selected.</param>
public sealed record ActivePlay(Creation? Creation, ControllerProfile? Profile);

/// <summary>
/// Knows every <see cref="IPlayLogic"/> between its <see cref="IPlayLogic.StartPlay"/> and <see cref="IPlayLogic.StopPlay"/>
/// (the Play page creates one per page, so nothing else can reach them). <see cref="StopAllOutputs"/> stops all of them
/// for input sources that cannot be trusted to send a release, for example remote control over a network.
/// </summary>
public static class ActivePlayLogics
{
    // copy-on-write: registration changes are rare, StopAllOutputs only reads one immutable snapshot
    private static IPlayLogic[] _active = [];
    private static readonly object _gate = new();

    /// <summary>
    /// Raised after a playback was registered or unregistered and after a playback changed its creation or active
    /// profile. Raised on the thread that caused the change (normally the UI thread); handlers must not block.
    /// </summary>
    public static event Action? Changed;

    /// <summary>
    /// The creation and profile of every running playback (a snapshot, in registration order).
    /// </summary>
    public static IReadOnlyList<ActivePlay> Current
        => Volatile.Read(ref _active).Select(p => new ActivePlay(p.Creation, p.ActiveProfile)).ToList();

    /// <summary>
    /// Raises <see cref="Changed"/>. A playback calls it when its creation or active profile changed.
    /// </summary>
    public static void NotifyChanged()
    {
        try
        {
            Changed?.Invoke();
        }
        catch (Exception)
        {
            // a faulty observer must never break playback
        }
    }

    /// <summary>
    /// Adds a playback; it is removed again when the returned object is disposed. Registering twice is allowed.
    /// </summary>
    /// <param name="playLogic">The running playback.</param>
    /// <returns>The registration; dispose it when the playback ends.</returns>
    public static IDisposable Register(IPlayLogic playLogic)
    {
        lock (_gate)
        {
            _active = [.. _active, playLogic];
        }

        NotifyChanged();

        return new Registration(playLogic);
    }

    /// <summary>
    /// Calls <see cref="IPlayLogic.StopAllOutputs"/> on every registered playback. A failing playback does not
    /// prevent the others from being stopped; nothing is thrown.
    /// </summary>
    public static void StopAllOutputs()
    {
        // read the reference once: the array is never modified, only replaced
        foreach (var playLogic in Volatile.Read(ref _active))
        {
            try
            {
                playLogic.StopAllOutputs();
            }
            catch (Exception)
            {
                // best effort: continue with the next playback
            }
        }
    }

    // Removes exactly one entry of its playback when disposed (idempotent).
    private sealed class Registration(IPlayLogic playLogic) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            lock (_gate)
            {
                var list = new List<IPlayLogic>(_active);
                list.Remove(playLogic);
                _active = [.. list];
            }

            NotifyChanged();
        }
    }
}
