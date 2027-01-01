// A scripted BLE stack for the MKH4.0 / MKH6.0 hubs: it answers the T...W requests like the module and can lose the
// link at chosen moments, so connect tests need neither hardware nor timing.

using BrickController2.DeviceManagement;
using BrickController2.PlatformServices.BluetoothLE;
using BrickController2.Protocols;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace BrickController2.Tests.DeviceManagement.MouldKing;

/// <summary>
/// How one connection (one call of GetKnownDeviceAsync) of the fake behaves.
/// </summary>
internal sealed record FakeLinkScript
{
    /// <summary>
    /// The link is lost (State = Disconnected + disconnect callback) before the connect call returns.
    /// </summary>
    public bool LoseOnConnect { get; init; }

    /// <summary>
    /// The link is lost (State + callback) when the first write arrives, which is not answered.
    /// </summary>
    public bool LoseOnFirstWrite { get; init; }

    /// <summary>
    /// The link is gone (State = Disconnected, all writes fail) but no callback is raised.
    /// </summary>
    public bool SilentDropOnConnect { get; init; }

    /// <summary>
    /// The module answers the first request (T041AABBW).
    /// </summary>
    public bool AnswerFirst { get; init; } = true;

    /// <summary>
    /// The module answers all later requests.
    /// </summary>
    public bool AnswerLater { get; init; } = true;

    /// <summary>
    /// The connect call finds no services (like a failed connect on the platform).
    /// </summary>
    public bool NoServices { get; init; }

    /// <summary>
    /// The connect call first takes this long on <see cref="FakeMkh4Hub.Clock"/> (null = no wait). Together with
    /// <see cref="NoServices"/> or <see cref="ThrowOnConnect"/> it models a link that is lost inside the platform
    /// connect (fast) or a hub that is not there (slow). The platform never reports "connected" nor returns services,
    /// and raises no disconnect callback (the real platforms swallow it in that phase).
    /// </summary>
    public TimeSpan? ConnectDuration { get; init; }

    /// <summary>
    /// The connect call ends with an exception instead of services (the shape of a failed BlueZ connect).
    /// </summary>
    public bool ThrowOnConnect { get; init; }

    /// <summary>
    /// The connect call is connected (callbacks and state are set) but does not return until the test calls
    /// <see cref="FakeMkh4Link.ReleaseConnect"/> or the connect token is cancelled (a slow platform connect).
    /// </summary>
    public bool HoldConnect { get; init; }

    /// <summary>
    /// The link is gone at the first write (State = Disconnected), the write fails and no callback is raised.
    /// </summary>
    public bool SilentDropOnFirstWrite { get; init; }

    /// <summary>
    /// The first N writes fail although the link is up (a transient write error, not a link loss).
    /// </summary>
    public int FailFirstWrites { get; init; }

    /// <summary>
    /// Decides per packet whether the platform refuses the write although the link is up (true = refuse), like
    /// Android does while the previous GATT operation is still in progress. Called for every write attempt
    /// with the packet bytes. Null = nothing is refused.
    /// </summary>
    public Func<byte[], bool>? RefusePacket { get; init; }

    /// <summary>
    /// Awaited before a packet is accepted, with the token of the write. Lets a test hold a write between two packets;
    /// like a real write it ends with an <see cref="OperationCanceledException"/> when the token is cancelled.
    /// </summary>
    public Func<byte[], CancellationToken, Task>? PacketGate { get; init; }

    /// <summary>
    /// The platform disconnect does not return until the test calls <see cref="FakeMkh4Link.ReleaseDisconnect"/>.
    /// </summary>
    public bool HoldDisconnect { get; init; }

    /// <summary>
    /// The module answers every position message (T3) with "T027300W" (processed), like the real MKH6.0 does.
    /// Off by default, so that existing tests keep waiting for the answer as before.
    /// </summary>
    public bool Answer73 { get; init; }

    /// <summary>
    /// Clock that is read when a complete message is written, the readings are listed in
    /// <see cref="FakeMkh4Link.WriteTimes"/> (the same manual clock as the device uses). Null = no readings.
    /// </summary>
    public Func<TimeSpan>? WriteClock { get; init; }
}

/// <summary>
/// The fake BLE service: every GetKnownDeviceAsync call creates the next link with the next script.
/// </summary>
internal sealed class FakeMkh4Hub : IBluetoothLEService
{
    private readonly Func<int, FakeLinkScript> _scriptFor;

    public FakeMkh4Hub(Func<int, FakeLinkScript> scriptFor)
    {
        _scriptFor = scriptFor;
    }

    /// <summary>
    /// All links created so far, in order of the connection attempts.
    /// </summary>
    public List<FakeMkh4Link> Links { get; } = new();

    /// <summary>
    /// Reads the DeviceState of the device under test. Set by the test, used to record what the UI would see
    /// at the moments the platform is called.
    /// </summary>
    public Func<DeviceState>? StateProbe { get; set; }

    /// <summary>
    /// The DeviceState seen by every platform call: "connect:N" and "disconnect:N" for link N (0-based).
    /// </summary>
    public List<(string Call, DeviceState State)> Observed { get; } = new();

    internal void Observe(string call)
    {
        if (StateProbe is { } probe)
        {
            lock (Observed)
            {
                Observed.Add((call, probe()));
            }
        }
    }

    /// <summary>
    /// Clock of the connect durations of the scripts (<see cref="FakeLinkScript.ConnectDuration"/>), set by the test.
    /// </summary>
    public TimeProvider Clock { get; set; } = TimeProvider.System;

    /// <summary>
    /// Answer of IsBluetoothOnAsync.
    /// </summary>
    public bool BluetoothOn { get; set; } = true;

    /// <summary>
    /// If true, the platform does not know the device at all.
    /// </summary>
    public bool DeviceUnknown { get; set; }

    /// <summary>
    /// If set, GetKnownDeviceAsync does not return before this source is completed (a slow device lookup).
    /// </summary>
    public TaskCompletionSource? GetKnownGate { get; set; }

    /// <summary>
    /// If true, the next GetKnownDeviceAsync call throws (and the flag is reset).
    /// </summary>
    public bool ThrowOnNextGetKnown { get; set; }

    /// <summary>
    /// Number of GetKnownDeviceAsync calls that started (also the ones that wait at the gate).
    /// </summary>
    public int GetKnownCalls => Volatile.Read(ref _getKnownCalls);

    private int _getKnownCalls;

    public async Task<IBluetoothLEDevice?> GetKnownDeviceAsync(string address)
    {
        Interlocked.Increment(ref _getKnownCalls);
        if (GetKnownGate is { } gate)
        {
            await gate.Task.ConfigureAwait(false);
        }

        if (ThrowOnNextGetKnown)
        {
            ThrowOnNextGetKnown = false;
            throw new InvalidOperationException("scripted failure of the device lookup");
        }

        if (DeviceUnknown)
        {
            return null;
        }

        FakeMkh4Link link;
        lock (Links)
        {
            link = new FakeMkh4Link(_scriptFor(Links.Count), this, Links.Count);
            Links.Add(link);
        }

        return link;
    }

    public Task<bool> IsBluetoothLESupportedAsync() => Task.FromResult(true);

    public Task<bool> IsBluetoothLEAdvertisingSupportedAsync() => Task.FromResult(false);

    public Task<bool> IsBluetoothOnAsync() => Task.FromResult(BluetoothOn);

    public Task<bool> ScanDevicesAsync(Action<ScanResult> scanCallback, CancellationToken token) => Task.FromResult(true);

    public IBluetoothLEAdvertiserDevice? CreateBluetoothLEAdvertiserDevice() => null;
}

/// <summary>
/// One connection of the fake module.
/// </summary>
internal sealed class FakeMkh4Link : IBluetoothLEDevice
{
    private static readonly Guid ServiceUuid = BluetoothLowEnergy.GetGuid(0xae3a);
    private static readonly Guid WriteUuid = BluetoothLowEnergy.GetGuid(0xae3b);
    private static readonly Guid NotifyUuid = BluetoothLowEnergy.GetGuid(0xae3c);

    private readonly FakeLinkScript _script;
    private readonly object _lock = new();
    private readonly List<string> _writes = new();
    private readonly List<TimeSpan> _writeTimes = new();
    private readonly List<string> _packets = new();
    private readonly TaskCompletionSource<string> _firstSpeedMessage = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private Action<Guid, byte[]?>? _onCharacteristicChanged;
    private Action<IBluetoothLEDevice>? _onDeviceDisconnected;
    private int _writeCount;
    private int _writeAttempts;
    private int _setupWriteAttempts;
    private volatile bool _connectHeld;
    private volatile bool _disconnectHeld;
    private readonly TaskCompletionSource _disconnectRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _connectRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly FakeMkh4Hub _hub;
    private readonly int _index;

    /// <summary>
    /// Message of the module protocol that is being assembled from 20-byte packets.
    /// </summary>
    private string _assembly = string.Empty;

    public FakeMkh4Link(FakeLinkScript script, FakeMkh4Hub hub, int index)
    {
        _script = script;
        _hub = hub;
        _index = index;
    }

    public BluetoothLEDeviceState State { get; private set; } = BluetoothLEDeviceState.Disconnected;

    /// <summary>
    /// Number of DisconnectAsync calls.
    /// </summary>
    public int DisconnectCalls { get; private set; }

    /// <summary>
    /// Completes with the first speed message (T144... or T1E4...) written on this link.
    /// </summary>
    public Task<string> FirstSpeedMessage => _firstSpeedMessage.Task;

    /// <summary>
    /// Every accepted packet in the order it arrived (single ack bytes included).
    /// </summary>
    public IReadOnlyList<string> Packets
    {
        get
        {
            lock (_lock)
            {
                return _packets.ToArray();
            }
        }
    }

    /// <summary>
    /// All complete messages successfully written (ack bytes are not listed).
    /// </summary>
    public IReadOnlyList<string> Writes
    {
        get
        {
            lock (_lock)
            {
                return _writes.ToArray();
            }
        }
    }

    /// <summary>
    /// Clock reading (<see cref="FakeLinkScript.WriteClock"/>) at the write of each message of <see cref="Writes"/>, same order.
    /// </summary>
    public IReadOnlyList<TimeSpan> WriteTimes
    {
        get
        {
            lock (_lock)
            {
                return _writeTimes.ToArray();
            }
        }
    }

    /// <summary>
    /// True while the connect call waits because of <see cref="FakeLinkScript.HoldConnect"/>.
    /// </summary>
    public bool ConnectHeld => _connectHeld;

    /// <summary>
    /// Number of write calls (successful or not) on this link.
    /// </summary>
    public int WriteAttempts => Volatile.Read(ref _writeAttempts);

    /// <summary>
    /// Number of write calls made while the device was "Connecting", so the writes of the connect setup alone
    /// (the stop messages of the teardown are written while "Disconnecting").
    /// </summary>
    public int SetupWriteAttempts => Volatile.Read(ref _setupWriteAttempts);

    /// <summary>
    /// True while the platform disconnect waits because of <see cref="FakeLinkScript.HoldDisconnect"/>.
    /// </summary>
    public bool DisconnectHeld => _disconnectHeld;

    /// <summary>
    /// Lets a held disconnect call return.
    /// </summary>
    public void ReleaseDisconnect() => _disconnectRelease.TrySetResult();

    /// <summary>
    /// Lets a held connect call return.
    /// </summary>
    public void ReleaseConnect() => _connectRelease.TrySetResult();

    public async Task<IEnumerable<IGattService>?> ConnectAndDiscoverServicesAsync(
        bool autoConnect,
        Action<Guid, byte[]?> onCharacteristicChanged,
        Action<IBluetoothLEDevice> onDeviceDisconnected,
        CancellationToken token)
    {
        _hub.Observe($"connect:{_index}");
        _onCharacteristicChanged = onCharacteristicChanged;
        _onDeviceDisconnected = onDeviceDisconnected;

        // a connect that fails inside the platform: it takes its time, the state never becomes "Connected"
        // and no callback is raised (the callback is only kept so that a test can raise it late, see RaiseLateDisconnectCallback)
        if (_script.ConnectDuration is { } duration)
        {
            await Task.Delay(duration, _hub.Clock, token).ConfigureAwait(false);
        }

        if (_script.ThrowOnConnect)
        {
            throw new InvalidOperationException("scripted failure of the platform connect");
        }

        if (_script.NoServices)
        {
            return null;
        }

        State = BluetoothLEDeviceState.Connected;

        if (_script.HoldConnect)
        {
            _connectHeld = true;
            await _connectRelease.Task.WaitAsync(token).ConfigureAwait(false);
        }

        if (_script.LoseOnConnect)
        {
            LoseLink();
        }
        else if (_script.SilentDropOnConnect)
        {
            State = BluetoothLEDeviceState.Disconnected;
        }

        return new IGattService[] { new FakeService() };
    }

    /// <summary>
    /// The link breaks: the state changes and the platform raises its disconnect callback.
    /// </summary>
    public void LoseLink()
    {
        State = BluetoothLEDeviceState.Disconnected;
        _onDeviceDisconnected?.Invoke(this);
    }

    /// <summary>
    /// Raises the disconnect callback once more without any state change (a late duplicate of an old callback).
    /// </summary>
    public void RaiseLateDisconnectCallback() => _onDeviceDisconnected?.Invoke(this);

    /// <summary>
    /// Raises a notification of the module (a late answer of an old connection).
    /// </summary>
    public void RaiseNotification(string message)
        => _onCharacteristicChanged?.Invoke(NotifyUuid, System.Text.Encoding.ASCII.GetBytes(message));

    public async Task DisconnectAsync()
    {
        _hub.Observe($"disconnect:{_index}");
        DisconnectCalls++;
        if (_script.HoldDisconnect)
        {
            _disconnectHeld = true;
            await _disconnectRelease.Task.ConfigureAwait(false);
        }

        State = BluetoothLEDeviceState.Disconnected;
    }

    public Task<bool> EnableNotificationAsync(IGattCharacteristic characteristic, CancellationToken token)
        => Task.FromResult(State == BluetoothLEDeviceState.Connected);

    public Task<bool> DisableNotificationAsync(IGattCharacteristic characteristic, CancellationToken token) => Task.FromResult(true);

    public Task<byte[]?> ReadAsync(IGattCharacteristic characteristic, CancellationToken token) => Task.FromResult<byte[]?>(null);

    public Task<bool> WriteAsync(IGattCharacteristic characteristic, byte[] data, CancellationToken token) => Task.FromResult(false);

    public async Task<bool> WriteNoResponseAsync(IGattCharacteristic characteristic, byte[] data, CancellationToken token)
    {
        if (_script.PacketGate is { } gate)
        {
            await gate(data, token).ConfigureAwait(false);
        }

        return WriteAccepted(data);
    }

    /// <summary>
    /// Accepts or refuses a packet like the link of the module does.
    /// </summary>
    private bool WriteAccepted(byte[] data)
    {
        var attemptNumber = Interlocked.Increment(ref _writeAttempts);
        if (_hub.StateProbe?.Invoke() == DeviceState.Connecting)
        {
            Interlocked.Increment(ref _setupWriteAttempts);
        }

        if (_script.SilentDropOnFirstWrite && attemptNumber == 1)
        {
            State = BluetoothLEDeviceState.Disconnected;
        }

        // a transient write error on a working link
        if (attemptNumber <= _script.FailFirstWrites)
        {
            return false;
        }

        // a refused packet never reaches the module
        if (_script.RefusePacket?.Invoke(data) == true)
        {
            return false;
        }

        // like the platforms: nothing is written while the link is not connected
        if (State != BluetoothLEDeviceState.Connected)
        {
            return false;
        }

        // every accepted packet in order, to detect torn messages
        lock (_lock)
        {
            _packets.Add(System.Text.Encoding.ASCII.GetString(data));
        }

        // single ack bytes are not interesting
        if (data.Length == 1 && data[0] == 0x01)
        {
            return true;
        }

        // long messages arrive in packets, a message is complete at its closing 'W'
        var packet = System.Text.Encoding.ASCII.GetString(data);
        _assembly = packet.StartsWith('T') ? packet : _assembly + packet;
        if (!_assembly.EndsWith('W'))
        {
            return true;
        }

        var message = _assembly;
        int count;
        lock (_lock)
        {
            _writes.Add(message);
            _writeTimes.Add(_script.WriteClock?.Invoke() ?? TimeSpan.Zero);
            count = ++_writeCount;
        }

        // speed message of any port count: "T1" + one hex digit of the length + command 4 (T144 for 4 ports, T1E4 for 6)
        if (message.Length > 3 && message.StartsWith("T1", StringComparison.Ordinal) && message[3] == '4')
        {
            _firstSpeedMessage.TrySetResult(message);
        }

        if (_script.LoseOnFirstWrite && count == 1)
        {
            LoseLink();
            return true;
        }

        var answer = AnswerTo(message, message.StartsWith("T041", StringComparison.Ordinal));
        if (answer is not null)
        {
            // the answer arrives as notification of the AE3C characteristic
            _onCharacteristicChanged?.Invoke(NotifyUuid, System.Text.Encoding.ASCII.GetBytes(answer));
        }

        return true;
    }

    /// <summary>
    /// The answer of the module: request X is answered with the command 7X, only setup requests are answered.
    /// </summary>
    private string? AnswerTo(string message, bool isFirstRequest)
    {
        // position message: "processed" notification, if the script wants it
        if (message.Length > 3 && message[3] == '3' && _script.Answer73)
        {
            return "T027300W";
        }

        if (message.Length < 5 || "1EC6FB9A8".IndexOf(message[3]) < 0)
        {
            return null;
        }

        if (isFirstRequest ? !_script.AnswerFirst : !_script.AnswerLater)
        {
            return null;
        }

        return message[3] switch
        {
            '1' => "T01711W",
            'E' => "T067E410012W",
            'C' => "T027C02W",
            _ => $"T017{message[3]}0W",
        };
    }

    private sealed class FakeService : IGattService
    {
        public Guid Uuid => ServiceUuid;

        public IEnumerable<IGattCharacteristic> Characteristics { get; } = new IGattCharacteristic[]
        {
            new FakeCharacteristic(WriteUuid),
            new FakeCharacteristic(NotifyUuid),
        };
    }

    private sealed class FakeCharacteristic : IGattCharacteristic
    {
        public FakeCharacteristic(Guid uuid)
        {
            Uuid = uuid;
        }

        public Guid Uuid { get; }
    }
}
