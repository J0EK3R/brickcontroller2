// CircuitRegistry: tracks which browser circuits are attached, for the dead-man rule of play and manual connections.
using System;
using System.Collections.Concurrent;
using System.Linq;
using BrickController2.Linux.Platform;
using Microsoft.AspNetCore.Components.Server.Circuits;

namespace BrickController2.Web.Services;

/// <summary>
/// Answers whether the browser circuit that owns a resource is still there.
/// </summary>
public interface ICircuitRegistry
{
    /// <summary>
    /// True while the circuit is connected or has been disconnected for less than the grace period.
    /// </summary>
    /// <param name="circuitId">Circuit identifier.</param>
    bool IsAlive(string circuitId);
}

/// <summary>
/// Singleton circuit book-keeping fed by <see cref="CircuitPresenceHandler"/>.
/// </summary>
public sealed class CircuitRegistry : ICircuitRegistry
{
    private readonly ConcurrentDictionary<string, DateTimeOffset?> _circuits = new(); // null = connected, else down since
    private readonly TimeProvider _time;

    /// <summary>
    /// Creates the registry.
    /// </summary>
    /// <param name="grace">How long a disconnected circuit still counts as alive (5 s by default).</param>
    /// <param name="time">Clock, replaceable in tests.</param>
    public CircuitRegistry(TimeSpan? grace = null, TimeProvider? time = null)
    {
        Grace = grace ?? TimeSpan.FromSeconds(5);
        _time = time ?? TimeProvider.System;
    }

    /// <summary>
    /// Grace period for a disconnected circuit.
    /// </summary>
    public TimeSpan Grace { get; }

    /// <summary>
    /// Marks the circuit as connected.
    /// </summary>
    public void Up(string circuitId) => _circuits[circuitId] = null;

    /// <summary>
    /// Marks the circuit as disconnected from now on.
    /// </summary>
    public void Down(string circuitId) => _circuits[circuitId] = _time.GetUtcNow();

    /// <summary>
    /// Removes the circuit for good.
    /// </summary>
    public void Closed(string circuitId) => _circuits.TryRemove(circuitId, out _);

    /// <summary>
    /// Number of circuits that are currently connected.
    /// </summary>
    public int ConnectedCount => _circuits.Values.Count(v => v is null);

    /// <inheritdoc />
    public bool IsAlive(string circuitId)
    {
        if (!_circuits.TryGetValue(circuitId, out var downSince))
        {
            return false;
        }

        return downSince is null || _time.GetUtcNow() - downSince.Value < Grace;
    }
}

/// <summary>
/// Scoped (one per circuit) handler that reports connection changes to the registry and exposes the circuit id.
/// </summary>
public sealed class CircuitPresenceHandler : CircuitHandler
{
    private readonly CircuitRegistry _registry;
    private readonly OpenPageRegistry _pages;

    /// <summary>
    /// Creates the handler and generates the circuit identifier.
    /// </summary>
    /// <param name="registry">Circuit book-keeping.</param>
    /// <param name="pages">Open pages; the ones of a closed circuit are dropped.</param>
    public CircuitPresenceHandler(CircuitRegistry registry, OpenPageRegistry pages)
    {
        _registry = registry;
        _pages = pages;
        CircuitId = Guid.NewGuid().ToString("N");
    }

    /// <summary>
    /// Identifier of this circuit (not the framework one; stable for the lifetime of the scope).
    /// </summary>
    public string CircuitId { get; }

    /// <inheritdoc />
    public override System.Threading.Tasks.Task OnCircuitOpenedAsync(Circuit circuit, System.Threading.CancellationToken cancellationToken)
    {
        _registry.Up(CircuitId);
        return System.Threading.Tasks.Task.CompletedTask;
    }

    /// <inheritdoc />
    public override System.Threading.Tasks.Task OnConnectionUpAsync(Circuit circuit, System.Threading.CancellationToken cancellationToken)
    {
        _registry.Up(CircuitId);
        return System.Threading.Tasks.Task.CompletedTask;
    }

    /// <inheritdoc />
    public override System.Threading.Tasks.Task OnConnectionDownAsync(Circuit circuit, System.Threading.CancellationToken cancellationToken)
    {
        _registry.Down(CircuitId);
        return System.Threading.Tasks.Task.CompletedTask;
    }

    /// <inheritdoc />
    public override System.Threading.Tasks.Task OnCircuitClosedAsync(Circuit circuit, System.Threading.CancellationToken cancellationToken)
    {
        _registry.Closed(CircuitId);
        _pages.RemoveCircuit(CircuitId);
        return System.Threading.Tasks.Task.CompletedTask;
    }
}
