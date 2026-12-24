// HostBackgroundService: the host is a service without foreground/background phases.
using System;
using BrickController2.UI.Services.Background;

namespace BrickController2.Linux.Platform;

/// <summary>
/// A headless service never goes to sleep and is never resumed, so the two events of
/// <see cref="IBackgroundService"/> are never raised (add/remove are no-ops). Blocks such as the MQTT control feature
/// ask for the service and subscribe; they simply never get a sleep notification here.
/// </summary>
public sealed class HostBackgroundService : IBackgroundService
{
    /// <inheritdoc />
    public event EventHandler<EventArgs> ApplicationSleepEvent
    {
        add { }
        remove { }
    }

    /// <inheritdoc />
    public event EventHandler<EventArgs> ApplicationResumeEvent
    {
        add { }
        remove { }
    }
}
