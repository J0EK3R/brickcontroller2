using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using BrickController2.PlatformServices.BluetoothLE;

namespace BrickController2.Tests.PlatformServices.BluetoothLE;

/// <summary>
/// Fake advertising set that records every operation. Operations complete synchronously unless a test
/// installs a gate or a failure.
/// </summary>
internal sealed class FakeAdvertisingSlot : IAdvertisingSlot
{
    /// <summary>
    /// One recorded operation: "start", "update", "stop" or "dispose" with the payload it carried
    /// </summary>
    public record Call(string Operation, byte[]? Data);

    /// <summary>kind of the set, fixed at creation like on the real platform</summary>
    public AdvertisingKind Kind { get; init; } = AdvertisingKind.NonConnectable;

    /// <summary>
    /// Telegrams that were handed to this set although they need the other kind of set (must stay empty).
    /// </summary>
    public SynchronizedList<byte[]> KindViolations { get; } = new();

    /// <summary>all operations in order</summary>
    public SynchronizedList<Call> Calls { get; } = new();

    /// <summary>the payload the set currently advertises, null if no set is running</summary>
    public byte[]? OnAir
    {
        get => _onAir;
        private set => _onAir = value;
    }

    // written by the pool threads that run the operations, read by the test thread
    private volatile byte[]? _onAir;

    /// <summary>result of the next start (false = start fails)</summary>
    public bool StartSucceeds { get; set; } = true;

    /// <summary>result of the next updates (false = update fails and the set stays as it is)</summary>
    public bool UpdateSucceeds { get; set; } = true;

    /// <summary>if set, the start waits for this task before it completes (slow start)</summary>
    public Task? StartGate { get; set; }

    /// <summary>if set, update calls wait for this task before they complete</summary>
    public Task? UpdateGate { get; set; }

    /// <summary>
    /// If set, the synchronous part of every update blocks until it is signalled, like a binder call that does not return
    /// (the returned task is created only after that).
    /// </summary>
    public System.Threading.ManualResetEventSlim? SyncBlock { get; set; }

    /// <summary>if true, StopAsync throws (after recording the call)</summary>
    public bool StopThrows { get; set; }

    /// <summary>
    /// Time source in milliseconds, set by the harness; used to remember when a running set was stopped, so that a platform
    /// that releases stopped sets slowly can be simulated.
    /// </summary>
    public Func<int>? Clock { get; set; }

    /// <summary>time (Clock) at which a running set was stopped or disposed, -1 if it was not</summary>
    public int StoppedAtMs { get; private set; } = -1;

    /// <summary>raised after every recorded operation (used by the tests that run the real pump)</summary>
    public event Action? Changed;

    /// <summary>true after Dispose</summary>
    public bool Disposed { get; private set; }

    /// <inheritdoc />
    public bool IsActive => OnAir != null;

    /// <inheritdoc />
    public event Action<IAdvertisingSlot>? Lost;

    /// <summary>
    /// Optional hook for the randomised tests: called with the operation name ("start", "update"); returns null for an
    /// immediate normal result or a task that decides later (result false = the operation fails).
    /// </summary>
    public Func<string, Task<bool>?>? Interceptor { get; set; }

    /// <summary>highest number of start / update operations that ran at the same time</summary>
    public int MaxConcurrentOperations { get; private set; }

    private int _operationsInFlight;

    /// <inheritdoc />
    public async Task<bool> StartAsync(AdvertisingInterval advertisingInterval, TxPowerLevel txPowerLevel, ushort manufacturerId, byte[] rawData)
    {
        Calls.Add(new Call("start", rawData));
        CheckKind(manufacturerId, rawData);
        using IDisposable operation = BeginOperation();
        if (StartGate != null)
        {
            await StartGate;
        }

        bool accepted = Interceptor?.Invoke("start") is { } decision ? await decision : true;

        // a set that was disposed while it was starting never gets on air
        if (StartSucceeds && accepted && !Disposed)
        {
            OnAir = rawData;
        }

        Changed?.Invoke();
        return StartSucceeds && accepted && !Disposed;
    }

    /// <inheritdoc />
    public Task<bool> UpdateAsync(ushort manufacturerId, byte[] rawData)
    {
        CheckKind(manufacturerId, rawData);
        return ReplaceAsync("update", rawData);
    }

    /// <summary>
    /// Records a telegram that does not belong on this kind of set.
    /// </summary>
    private void CheckKind(ushort manufacturerId, byte[] rawData)
    {
        if (AdvertisingKinds.Of(manufacturerId, rawData) != Kind)
        {
            KindViolations.Add(rawData);
        }
    }

    private async Task<bool> ReplaceAsync(string name, byte[] rawData)
    {
        Calls.Add(new Call(name, rawData));
        SyncBlock?.Wait();
        using IDisposable operation = BeginOperation();
        if (UpdateGate != null)
        {
            await UpdateGate;
        }

        bool accepted = Interceptor?.Invoke(name) is { } decision ? await decision : true;
        if (!UpdateSucceeds || !accepted || OnAir == null)
        {
            return false;
        }

        OnAir = rawData;
        Changed?.Invoke();
        return true;
    }

    private IDisposable BeginOperation()
    {
        MaxConcurrentOperations = Math.Max(MaxConcurrentOperations, ++_operationsInFlight);
        return new Ending(() => _operationsInFlight--);
    }

    private sealed class Ending(Action end) : IDisposable
    {
        public void Dispose() => end();
    }

    /// <summary>if set, the stop waits for this task before the set is off air (slow release of the platform)</summary>
    public Task? StopGate { get; set; }

    /// <inheritdoc />
    public async Task StopAsync()
    {
        Calls.Add(new Call("stop", null));
        if (StopGate != null)
        {
            await StopGate;
        }

        MarkStopped();
        OnAir = null;
        Changed?.Invoke();
        if (StopThrows)
        {
            throw new InvalidOperationException("stop failed");
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Calls.Add(new Call("dispose", null));
        Disposed = true;
        MarkStopped();
        OnAir = null;
    }

    /// <summary>
    /// Remembers the time at which a running set is stopped for the first time.
    /// </summary>
    private void MarkStopped()
    {
        if (OnAir != null && StoppedAtMs < 0 && Clock != null)
        {
            StoppedAtMs = Clock();
        }
    }

    /// <summary>
    /// Simulates a set that vanished without being stopped.
    /// </summary>
    public void RaiseLost()
    {
        OnAir = null;
        Lost?.Invoke(this);
    }
}
