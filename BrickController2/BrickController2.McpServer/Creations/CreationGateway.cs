// The one door to the creation store: serial, on the UI thread, with the in-use check.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.CreationManagement;
using BrickController2.DeviceManagement;
using BrickController2.McpServer.Control;
using BrickController2.McpServer.Control.Sequences;

namespace BrickController2.McpServer.Creations;

/// <summary>
/// What a unit of work sees on the UI thread.
/// </summary>
public sealed class GatewayScope
{
    private readonly UiOpenItems? _open;
    private readonly Func<Sequence, bool> _isRunning;

    internal GatewayScope(ICreationManager manager, IDeviceManager devices, UiOpenItems? open, Func<Sequence, bool> isRunning)
    {
        Manager = manager;
        Devices = devices;
        _open = open;
        _isRunning = isRunning;
    }

    /// <summary>
    /// The creation manager (bound collections: only touch them inside the work item).
    /// </summary>
    public ICreationManager Manager { get; }

    /// <summary>
    /// The device manager.
    /// </summary>
    public IDeviceManager Devices { get; }

    /// <summary>
    /// What the pages have open, or null when the probe failed (only possible for reads).
    /// </summary>
    public UiOpenItems? Open => _open;

    /// <summary>
    /// Refuses a creation that is open in an editor page or in the player.
    /// </summary>
    /// <param name="creation">The creation that would be changed.</param>
    public void RequireCreationFree(Creation creation)
    {
        var open = RequireOpen();
        if (open.EditedCreationIds.Contains(creation.Id))
        {
            throw ControlErrors.Make(ControlErrors.ItemInUse, $"Creation '{creation.Name}' is open in the creation editor; close it first (navigate back or home).");
        }

        if (open.PlayedCreationIds.Contains(creation.Id))
        {
            throw ControlErrors.Make(ControlErrors.ItemInUse, $"Creation '{creation.Name}' is open in the player; close it first (navigate back or home).");
        }
    }

    /// <summary>
    /// Refuses a sequence that is open in the sequence editor, used by a creation in the player, or (for a rename) used by a
    /// creation in an editor.
    /// </summary>
    /// <param name="sequence">The sequence that would be changed.</param>
    /// <param name="renaming">Whether the name changes (the cascade then rewrites the actions of the creations that use it).</param>
    public void RequireSequenceFree(Sequence sequence, bool renaming)
    {
        var open = RequireOpen();
        if (open.EditedSequenceIds.Contains(sequence.Id))
        {
            throw ControlErrors.Make(ControlErrors.ItemInUse, $"Sequence '{sequence.Name}' is open in the sequence editor; close it first (navigate back or home).");
        }

        foreach (var creation in CreationQueries.CreationsUsing(Manager.Creations, sequence.Name))
        {
            if (open.PlayedCreationIds.Contains(creation.Id))
            {
                throw ControlErrors.Make(ControlErrors.ItemInUse, $"Creation '{creation.Name}', which uses sequence '{sequence.Name}', is open in the player; close it first (navigate back or home).");
            }

            if (renaming && open.EditedCreationIds.Contains(creation.Id))
            {
                throw ControlErrors.Make(ControlErrors.ItemInUse, $"Creation '{creation.Name}' uses sequence '{sequence.Name}' and is open in an editor; a rename would rewrite it. Close it first (navigate back or home).");
            }
        }

        if (_isRunning(sequence))
        {
            throw ControlErrors.Make(ControlErrors.SequenceRunning, $"A test run of sequence '{sequence.Name}' is active; stop_sequence first.");
        }
    }

    private UiOpenItems RequireOpen()
        => _open ?? throw ControlErrors.Make(ControlErrors.UiUnavailable, "The open pages could not be read; nothing was changed.");
}

/// <summary>
/// Runs every creation and sequence tool on the UI thread, one at a time. The collections of <see cref="ICreationManager"/>
/// are bound to the UI, so even reads must happen there. Serialising all tools makes "check, then write" consistent between
/// MCP calls; a change the user makes in the UI in between is covered by the in-use refusal and by repeating the name check
/// right before each write.
/// </summary>
public sealed class CreationGateway
{
    private static readonly TimeSpan DispatchTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromMilliseconds(500);

    private readonly Lazy<ICreationManager> _creations;
    private readonly IDeviceManager _devices;
    private readonly ControlSession _session;
    private readonly SequenceRunner _runner;
    private readonly TimeProvider _time;
    private readonly ControlAudit _audit;
    private readonly SemaphoreSlim _serial = new(1, 1);
    private readonly TokenBucket _writeRate;

    /// <summary>
    /// Creates the gateway.
    /// </summary>
    public CreationGateway(Lazy<ICreationManager> creations, IDeviceManager devices, ControlSession session, SequenceRunner runner, TimeProvider time, ControlAudit audit)
    {
        _creations = creations;
        _devices = devices;
        _session = session;
        _runner = runner;
        _time = time;
        _audit = audit;
        _writeRate = new TokenBucket(time, 10, 10);
    }

    /// <summary>
    /// The audit trace.
    /// </summary>
    public ControlAudit Audit => _audit;

    /// <summary>
    /// The device manager (for tools that describe devices).
    /// </summary>
    public IDeviceManager Devices => _devices;

    /// <summary>
    /// The sequence test runner.
    /// </summary>
    public SequenceRunner Runner => _runner;

    /// <summary>
    /// The current time (for the export time stamp).
    /// </summary>
    public DateTimeOffset Now => _time.GetUtcNow();

    /// <summary>
    /// Takes one token of the shared rate limit of the changing tools (10 calls per second).
    /// </summary>
    public void TakeWriteToken()
    {
        if (!_writeRate.TryTake(1, out var retryAfterMs))
        {
            throw ControlErrors.Make(ControlErrors.RateLimited, $"At most 10 creation or sequence changes per second; retryAfterMs={retryAfterMs}.");
        }
    }

    /// <summary>
    /// Runs the work on the UI thread while holding the serial lock. A dispatch timeout means nothing was started.
    /// </summary>
    /// <typeparam name="T">Result type.</typeparam>
    /// <param name="work">The work; refusals are tool exceptions.</param>
    /// <param name="needOpenItems">Whether the in-use state is needed (always true for changes; a failing probe then refuses the call).</param>
    /// <param name="token">Cancels the wait for the lock and for the hand-over, never a running write.</param>
    public async Task<T> RunAsync<T>(Func<GatewayScope, Task<T>> work, bool needOpenItems, CancellationToken token)
    {
        await _serial.WaitAsync(token);
        try
        {
            T result = default!;
            try
            {
                await _session.Dispatcher.InvokeAsync(
                    async () =>
                    {
                        var open = await ReadOpenItemsAsync(needOpenItems, token);
                        result = await work(new GatewayScope(_creations.Value, _devices, open, _runner.IsRunningFor));
                    },
                    DispatchTimeout,
                    token);
            }
            catch (UiDispatchTimeoutException)
            {
                throw ControlErrors.Make(ControlErrors.UiUnavailable, "The UI thread did not pick up the work; nothing was changed.");
            }

            return result;
        }
        finally
        {
            _serial.Release();
        }
    }

    // A probe that throws or is too slow means "unknown": a change is refused, a read goes on without the in-use facts.
    private async Task<UiOpenItems?> ReadOpenItemsAsync(bool required, CancellationToken token)
    {
        try
        {
            using var limit = new CancellationTokenSource(ProbeTimeout, _time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, token);
            return await _session.Probe.GetOpenItemsAsync(linked.Token).WaitAsync(linked.Token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
        {
            _audit.Warning($"open pages probe failed: {ex.Message}");
            return required
                ? throw ControlErrors.Make(ControlErrors.UiUnavailable, "The open pages could not be read; nothing was changed.")
                : null;
        }
    }
}

/// <summary>
/// Read-only lookups over the store that several tools share.
/// </summary>
public static class CreationQueries
{
    /// <summary>
    /// Whether an action plays a sequence.
    /// </summary>
    /// <param name="action">The action.</param>
    public static bool UsesSequence(ControllerAction action) => action.ButtonType == ControllerButtonType.Sequence || action.AxisType == ControllerAxisType.Sequence;

    /// <summary>
    /// The creations with at least one action that plays the sequence (by exact name, like the app).
    /// </summary>
    /// <param name="creations">The creations.</param>
    /// <param name="sequenceName">Sequence name.</param>
    public static IReadOnlyList<Creation> CreationsUsing(IEnumerable<Creation> creations, string sequenceName)
        => creations.Where(c => c.ControllerProfiles.Any(p => p.ControllerEvents.Any(e => e.ControllerActions.Any(a => UsesSequence(a) && a.SequenceName == sequenceName)))).ToList();

    /// <summary>
    /// Distinct creation / profile pairs that play the sequence.
    /// </summary>
    /// <param name="creations">The creations.</param>
    /// <param name="sequenceName">Sequence name.</param>
    public static IReadOnlyList<(string Creation, string Profile)> UsedBy(IEnumerable<Creation> creations, string sequenceName)
        => creations.SelectMany(c => c.ControllerProfiles
                .Where(p => p.ControllerEvents.Any(e => e.ControllerActions.Any(a => UsesSequence(a) && a.SequenceName == sequenceName)))
                .Select(p => (Creation: c.Name, Profile: p.Name)))
            .Distinct().ToList();

    /// <summary>
    /// Names of the sequences that exist.
    /// </summary>
    /// <param name="sequences">The sequences.</param>
    public static IReadOnlySet<string> SequenceNames(IEnumerable<Sequence> sequences) => sequences.Select(s => s.Name).ToHashSet(StringComparer.Ordinal);
}
