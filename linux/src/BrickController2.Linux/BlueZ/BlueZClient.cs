// BlueZClient: IBlueZClient over the system D-Bus (Tmds.DBus.Protocol), written against the documented BlueZ 5.66 API.
//
// NOTE: only the connection / error handling is exercised by the container tests (against a private bus daemon);
// the BlueZ specific calls are verified on the Raspberry Pi.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Tmds.DBus.Protocol;

namespace BrickController2.Linux.BlueZ;

/// <summary>
/// Writes the body of a method call. <see cref="MessageWriter"/> is a mutable struct, so it must be passed by
/// reference; a plain <c>Action</c> would write into a copy and the call would go out with an empty body.
/// </summary>
/// <param name="writer">Writer positioned after the header.</param>
public delegate void WriteBody(ref MessageWriter writer);

/// <summary>
/// Talks to bluetoothd. All D-Bus specifics (message writing, signature strings, variant decoding) stay in this class.
/// </summary>
public sealed class BlueZClient : IBlueZClient
{
    private const string Service = "org.bluez";
    private const string PropertiesInterface = "org.freedesktop.DBus.Properties";
    private const string AdapterInterface = "org.bluez.Adapter1";
    private const string DeviceInterface = "org.bluez.Device1";
    private const string ServiceInterface = "org.bluez.GattService1";
    private const string CharacteristicInterface = "org.bluez.GattCharacteristic1";
    private const string AdvertisingManagerInterface = "org.bluez.LEAdvertisingManager1";
    private const string AdvertisementObjectPrefix = "/com/brickcontroller2/advertisement";

    private readonly string _busAddress;
    private readonly ILogger? _logger;
    private readonly string _adapterPath;
    private readonly SemaphoreSlim _connectLock = new(1, 1);
    private readonly ConcurrentDictionary<int, AdvertisementObject> _advertisements = new();
    private readonly ConcurrentDictionary<Subscription, Func<Task>> _watches = new();
    private ConnectionState _state;
    private bool _connected;
    private volatile bool _closed;
    private bool _disposed;

    /// <summary>
    /// The connection and its generation (counted up with every new connection; subscriptions remember the generation they were made on).
    /// </summary>
    private sealed record ConnectionState(DBusConnection Connection, int Generation);

    /// <summary>
    /// The current connection.
    /// </summary>
    private DBusConnection Connection => _state.Connection;

    /// <summary>
    /// Creates the client (the connection is opened on first use).
    /// </summary>
    /// <param name="adapter">Adapter name like hci0.</param>
    /// <param name="busAddress">D-Bus address; null = the system bus.</param>
    /// <param name="logger">Logger for problems in signal handlers and connection losses (optional).</param>
    public BlueZClient(string adapter, string? busAddress = null, ILogger? logger = null)
    {
        _adapterPath = "/org/bluez/" + adapter;
        _logger = logger;
        _busAddress = busAddress ?? DBusAddress.System ?? throw new InvalidOperationException("No system D-Bus address.");
        _state = new ConnectionState(new DBusConnection(_busAddress), 0);
    }

    /// <inheritdoc />
    public async Task<bool> AdapterExistsAsync()
    {
        try
        {
            await GetPropertyAsync(_adapterPath, AdapterInterface, "Powered").ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is BlueZException or DBusConnectFailedException or DBusConnectionException or System.IO.IOException)
        {
            return false;
        }
    }

    /// <inheritdoc />
    public async Task<bool> IsPoweredAsync() => VariantReading.Bool(await GetPropertyAsync(_adapterPath, AdapterInterface, "Powered").ConfigureAwait(false));

    /// <inheritdoc />
    public async Task<bool> HasAdvertisingManagerAsync()
    {
        var objects = await GetManagedObjectsAsync().ConfigureAwait(false);
        return objects.TryGetValue(_adapterPath, out var interfaces) && interfaces.ContainsKey(AdvertisingManagerInterface);
    }

    /// <inheritdoc />
    public async Task<int?> GetActiveAdvertisingInstancesAsync()
    {
        try
        {
            return VariantReading.Byte(await GetPropertyAsync(_adapterPath, AdvertisingManagerInterface, "ActiveInstances").ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is BlueZException or InvalidOperationException or DBusConnectionException or DBusConnectionClosedException or System.IO.IOException)
        {
            return null; // no advertising manager, or no D-Bus connection, or the property is not offered by this BlueZ version
        }
    }

    /// <inheritdoc />
    public async Task StartDiscoveryAsync()
    {
        var filter = new Dictionary<string, VariantValue>
        {
            ["Transport"] = VariantValue.String("le"),
            ["DuplicateData"] = VariantValue.Bool(true),
        };
        await CallAsync(_adapterPath, AdapterInterface, "SetDiscoveryFilter", "a{sv}", (ref MessageWriter w) => w.WriteDictionary(filter)).ConfigureAwait(false);
        try
        {
            await CallAsync(_adapterPath, AdapterInterface, "StartDiscovery").ConfigureAwait(false);
        }
        catch (BlueZException ex) when (ex.ErrorName.EndsWith("InProgress", StringComparison.Ordinal))
        {
            // somebody (bluetoothctl) already scans: fine, we receive the same updates
        }
    }

    /// <inheritdoc />
    public async Task StopDiscoveryAsync()
    {
        try
        {
            await CallAsync(_adapterPath, AdapterInterface, "StopDiscovery").ConfigureAwait(false);
        }
        catch (BlueZException ex) when (ex.ErrorName.EndsWith("Failed", StringComparison.Ordinal) || ex.ErrorName.EndsWith("NotReady", StringComparison.Ordinal))
        {
            // discovery was not running
        }
    }

    /// <inheritdoc />
    public IDisposable SubscribeDeviceUpdates(Action<BlueZDeviceInfo> callback)
    {
        var cts = new CancellationTokenSource();
        var known = new ConcurrentDictionary<string, Dictionary<string, VariantValue>>();

        // device appearances: InterfacesAdded on the object manager
        var added = WatchAsync(new MatchRule { Type = MessageType.Signal, Sender = Service, Interface = "org.freedesktop.DBus.ObjectManager", Member = "InterfacesAdded", Path = "/" },
            (ref Reader reader) =>
            {
                var path = reader.ReadObjectPathAsString();
                var interfaces = ReadInterfaces(ref reader);
                return (path, interfaces);
            },
            item =>
            {
                if (item.interfaces.TryGetValue(DeviceInterface, out var props) && !cts.IsCancellationRequested)
                {
                    known[item.path] = props;
                    callback(ToDeviceInfo(item.path, props));
                }
            });

        // property changes of devices (RSSI, manufacturer data, ...): merge into the last known state
        var changed = WatchAsync(new MatchRule { Type = MessageType.Signal, Sender = Service, Interface = PropertiesInterface, Member = "PropertiesChanged", PathNamespace = "/org/bluez" },
            (ref Reader reader) => (iface: reader.ReadString(), props: reader.ReadDictionaryOfStringToVariantValue()),
            (path, item) =>
            {
                if (item.iface != DeviceInterface || cts.IsCancellationRequested)
                {
                    return;
                }

                var state = known.GetOrAdd(path, _ => new Dictionary<string, VariantValue>());
                foreach (var pair in item.props)
                {
                    state[pair.Key] = pair.Value;
                }

                if (state.ContainsKey("Address"))
                {
                    callback(ToDeviceInfo(path, state));
                }
            });

        // devices BlueZ already knows (it keeps scanned devices cached) are reported right away
        _ = SeedAsync(known, callback, cts.Token);
        return new Subscription(() =>
        {
            cts.Cancel();
            added.Dispose();
            changed.Dispose();
        });
    }

    /// <inheritdoc />
    public async Task<BlueZDeviceInfo?> FindDeviceAsync(string address)
    {
        var objects = await GetManagedObjectsAsync().ConfigureAwait(false);
        foreach (var (path, interfaces) in objects)
        {
            if (interfaces.TryGetValue(DeviceInterface, out var props)
                && props.TryGetValue("Address", out var value)
                && string.Equals(VariantReading.String(value), address, StringComparison.OrdinalIgnoreCase))
            {
                return ToDeviceInfo(path, props);
            }
        }

        return null;
    }

    /// <inheritdoc />
    public async Task ConnectAsync(string devicePath, CancellationToken token)
    {
        using var registration = token.Register(() => _ = CallAsync(devicePath, DeviceInterface, "Disconnect"));
        await CallAsync(devicePath, DeviceInterface, "Connect").ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task DisconnectAsync(string devicePath) => CallAsync(devicePath, DeviceInterface, "Disconnect");

    /// <inheritdoc />
    public async Task<bool> WaitServicesResolvedAsync(string devicePath, TimeSpan timeout, CancellationToken token)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline && !token.IsCancellationRequested)
        {
            if (!VariantReading.Bool(await GetPropertyAsync(devicePath, DeviceInterface, "Connected").ConfigureAwait(false)))
            {
                return false;
            }

            if (VariantReading.Bool(await GetPropertyAsync(devicePath, DeviceInterface, "ServicesResolved").ConfigureAwait(false)))
            {
                return true;
            }

            await Task.Delay(100, token).ConfigureAwait(false);
        }

        return false;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<BlueZServiceInfo>> GetServicesAsync(string devicePath)
    {
        var objects = await GetManagedObjectsAsync().ConfigureAwait(false);
        var prefix = devicePath + "/";
        var services = new List<BlueZServiceInfo>();
        foreach (var (path, interfaces) in objects.Where(o => o.Key.StartsWith(prefix, StringComparison.Ordinal)).OrderBy(o => o.Key, StringComparer.Ordinal))
        {
            if (interfaces.TryGetValue(ServiceInterface, out var serviceProps))
            {
                var characteristics = objects
                    .Where(o => o.Key.StartsWith(path + "/", StringComparison.Ordinal) && o.Value.ContainsKey(CharacteristicInterface))
                    .OrderBy(o => o.Key, StringComparer.Ordinal)
                    .Select(o => new BlueZCharacteristicInfo(o.Key, Guid.Parse(VariantReading.String(o.Value[CharacteristicInterface]["UUID"]))))
                    .ToList();
                services.Add(new BlueZServiceInfo(path, Guid.Parse(VariantReading.String(serviceProps["UUID"])), characteristics));
            }
        }

        return services;
    }

    /// <inheritdoc />
    public IDisposable SubscribeConnection(string devicePath, Action<bool> connectedChanged)
        => WatchAsync(new MatchRule { Type = MessageType.Signal, Sender = Service, Interface = PropertiesInterface, Member = "PropertiesChanged", Path = devicePath },
            (ref Reader reader) => (iface: reader.ReadString(), props: reader.ReadDictionaryOfStringToVariantValue()),
            (_, item) =>
            {
                if (item.iface == DeviceInterface && item.props.TryGetValue("Connected", out var connected))
                {
                    connectedChanged(VariantReading.Bool(connected));
                }
            });

    /// <inheritdoc />
    public IDisposable SubscribeCharacteristic(string characteristicPath, Action<byte[]> valueChanged)
        => WatchAsync(new MatchRule { Type = MessageType.Signal, Sender = Service, Interface = PropertiesInterface, Member = "PropertiesChanged", Path = characteristicPath },
            (ref Reader reader) => (iface: reader.ReadString(), props: reader.ReadDictionaryOfStringToVariantValue()),
            (_, item) =>
            {
                if (item.iface == CharacteristicInterface && item.props.TryGetValue("Value", out var value))
                {
                    if (VariantReading.BytesOrNull(value) is { } bytes)
                    {
                        valueChanged(bytes);
                    }
                }
            });

    /// <inheritdoc />
    public Task<byte[]> ReadValueAsync(string characteristicPath, CancellationToken token)
        => CallAsync(characteristicPath, CharacteristicInterface, "ReadValue", "a{sv}", (ref MessageWriter w) => w.WriteDictionary(new Dictionary<string, VariantValue>()),
            (Message m, object? _) => m.GetBodyReader().ReadArrayOfByte().ToArray());

    /// <inheritdoc />
    public Task WriteValueAsync(string characteristicPath, byte[] data, bool withResponse, CancellationToken token)
        => CallAsync(characteristicPath, CharacteristicInterface, "WriteValue", "aya{sv}", (ref MessageWriter w) =>
        {
            w.WriteArray(data);
            w.WriteDictionary(new Dictionary<string, VariantValue> { ["type"] = VariantValue.String(withResponse ? "request" : "command") });
        });

    /// <inheritdoc />
    public Task StartNotifyAsync(string characteristicPath) => CallAsync(characteristicPath, CharacteristicInterface, "StartNotify");

    /// <inheritdoc />
    public Task StopNotifyAsync(string characteristicPath) => CallAsync(characteristicPath, CharacteristicInterface, "StopNotify");

    /// <inheritdoc />
    public async Task RegisterAdvertisementAsync(int advertisementId, ushort manufacturerId, byte[] data, int intervalMs, bool connectable)
    {
        // BlueZ 5.66 does not pick up property changes of a registered advertisement: replace it (unregister + register)
        await UnregisterAdvertisementAsync(advertisementId).ConfigureAwait(false);
        await EnsureConnectedAsync().ConfigureAwait(false);

        var path = AdvertisementObjectPrefix + advertisementId;
        var advertisement = new AdvertisementObject(path, manufacturerId, data, intervalMs, connectable);
        Connection.AddMethodHandler(advertisement);
        _advertisements[advertisementId] = advertisement;
        try
        {
            await CallAsync(_adapterPath, AdvertisingManagerInterface, "RegisterAdvertisement", "oa{sv}", (ref MessageWriter w) =>
            {
                w.WriteObjectPath(path);
                w.WriteDictionary(new Dictionary<string, VariantValue>());
            }).ConfigureAwait(false);
        }
        catch
        {
            Connection.RemoveMethodHandler(path);
            _advertisements.TryRemove(advertisementId, out _);
            throw;
        }
    }

    /// <inheritdoc />
    public async Task UnregisterAdvertisementAsync(int advertisementId)
    {
        if (!_advertisements.TryRemove(advertisementId, out var advertisement))
        {
            return;
        }

        try
        {
            await CallAsync(_adapterPath, AdvertisingManagerInterface, "UnregisterAdvertisement", "o", (ref MessageWriter w) => w.WriteObjectPath(advertisement.Path)).ConfigureAwait(false);
        }
        catch (BlueZException)
        {
            // BlueZ already dropped it (for example after bluetoothd restarted)
        }
        finally
        {
            Connection.RemoveMethodHandler(advertisement.Path);
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        _disposed = true;
        Connection.Dispose();
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Connects lazily, and again with a new connection after the old one was lost (subscriptions and exported
    /// advertisement objects are restored).
    /// </summary>
    private async Task EnsureConnectedAsync()
    {
        if (_connected && !_closed)
        {
            return;
        }

        var reconnected = false;
        await _connectLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!_connected)
            {
                await Connection.ConnectAsync().ConfigureAwait(false);
                _connected = true;
                _ = WatchDisconnectAsync(Connection);
            }
            else if (_closed)
            {
                await ReconnectAsync().ConfigureAwait(false);
                reconnected = true;
            }
        }
        finally
        {
            _connectLock.Release();
        }

        if (reconnected)
        {
            // outside the lock: the subscriptions call EnsureConnectedAsync themselves
            foreach (var start in _watches.Values)
            {
                _ = RunWatchStartAsync(start);
            }
        }
    }

    /// <summary>
    /// Replaces the dead connection (caller holds the connect lock). When connecting fails the old state stays and the next call tries again.
    /// </summary>
    private async Task ReconnectAsync()
    {
        _logger?.LogWarning("The D-Bus connection was lost, connecting again");
        var fresh = new DBusConnection(_busAddress);
        await fresh.ConnectAsync().ConfigureAwait(false);
        foreach (var advertisement in _advertisements.Values)
        {
            fresh.AddMethodHandler(advertisement); // BlueZ forgot them with the old connection; the transport registers them again on its next data change
        }

        var old = _state.Connection;
        _state = new ConnectionState(fresh, _state.Generation + 1);
        _closed = false;
        _ = WatchDisconnectAsync(fresh);
        try
        {
            old.Dispose();
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Disposing the dead D-Bus connection failed");
        }
    }

    /// <summary>
    /// Notes when a connection ends, so the next call opens a new one.
    /// </summary>
    private async Task WatchDisconnectAsync(DBusConnection connection)
    {
        var reason = await connection.DisconnectedAsync().ConfigureAwait(false);
        if (!_disposed && ReferenceEquals(Connection, connection))
        {
            _closed = true;
            _logger?.LogWarning(reason, "The D-Bus connection ended");
        }
    }

    /// <summary>
    /// A call failed because the connection is closed: the next call (or the retry) opens a new one.
    /// </summary>
    private void MarkClosed(DBusConnection failed)
    {
        if (ReferenceEquals(Connection, failed))
        {
            _closed = true;
        }
    }

    /// <summary>
    /// Calls a method without a result.
    /// </summary>
    private Task CallAsync(string path, string iface, string member, string? signature = null, WriteBody? body = null)
        => CallAsync<object?>(path, iface, member, signature, body, (_, _) => null);

    /// <summary>
    /// Calls a method and maps D-Bus errors to <see cref="BlueZException"/>.
    /// </summary>
    private async Task<T> CallAsync<T>(string path, string iface, string member, string? signature, WriteBody? body, MessageValueReader<T> reader)
    {
        for (var attempt = 1; ; attempt++)
        {
            await EnsureConnectedAsync().ConfigureAwait(false);
            var connection = Connection;
            try
            {
                return await CallOnceAsync(connection, path, iface, member, signature, body, reader).ConfigureAwait(false);
            }
            catch (DBusConnectionClosedException) when (attempt == 1)
            {
                MarkClosed(connection); // one retry on a fresh connection
            }
            catch (DBusConnectionClosedException)
            {
                MarkClosed(connection);
                throw;
            }
        }
    }

    private static async Task<T> CallOnceAsync<T>(DBusConnection connection, string path, string iface, string member, string? signature, WriteBody? body, MessageValueReader<T> reader)
    {
        MessageBuffer message;
        // no "using": a using variable is readonly and cannot be passed by reference to the body writer
        var writer = connection.GetMessageWriter();
        try
        {
            writer.WriteMethodCallHeader(destination: Service, path: path, @interface: iface, member: member, signature: signature);
            body?.Invoke(ref writer);
            message = writer.CreateMessage();
        }
        finally
        {
            writer.Dispose();
        }

        try
        {
            return await connection.CallMethodAsync(message, reader).ConfigureAwait(false);
        }
        catch (DBusErrorReplyException ex)
        {
            throw new BlueZException(ex.ErrorName ?? "org.bluez.Error", ex.ErrorMessage ?? string.Empty);
        }
    }

    /// <summary>
    /// <c>Properties.Get</c>.
    /// </summary>
    private Task<VariantValue> GetPropertyAsync(string path, string iface, string name)
        => CallAsync(path, PropertiesInterface, "Get", "ss", (ref MessageWriter w) =>
        {
            w.WriteString(iface);
            w.WriteString(name);
        }, (Message m, object? _) => m.GetBodyReader().ReadVariantValue());

    /// <summary>
    /// <c>ObjectManager.GetManagedObjects</c> decoded to path -> interface -> properties.
    /// </summary>
    private Task<Dictionary<string, Dictionary<string, Dictionary<string, VariantValue>>>> GetManagedObjectsAsync()
        => CallAsync("/", "org.freedesktop.DBus.ObjectManager", "GetManagedObjects", null, null, (Message m, object? _) =>
        {
            var reader = m.GetBodyReader();
            var result = new Dictionary<string, Dictionary<string, Dictionary<string, VariantValue>>>();
            var end = reader.ReadDictionaryStart();
            while (reader.HasNext(end))
            {
                var path = reader.ReadObjectPathAsString();
                result[path] = ReadInterfaces(ref reader);
            }

            return result;
        });

    /// <summary>
    /// Reads <c>a{sa{sv}}</c> (interface name -> properties).
    /// </summary>
    private static Dictionary<string, Dictionary<string, VariantValue>> ReadInterfaces(ref Reader reader)
    {
        var result = new Dictionary<string, Dictionary<string, VariantValue>>();
        var end = reader.ReadDictionaryStart();
        while (reader.HasNext(end))
        {
            var iface = reader.ReadString();
            result[iface] = reader.ReadDictionaryOfStringToVariantValue();
        }

        return result;
    }

    /// <summary>
    /// Reports devices BlueZ already holds in its cache to a new subscriber.
    /// </summary>
    private async Task SeedAsync(ConcurrentDictionary<string, Dictionary<string, VariantValue>> known, Action<BlueZDeviceInfo> callback, CancellationToken token)
    {
        try
        {
            foreach (var (path, interfaces) in await GetManagedObjectsAsync().ConfigureAwait(false))
            {
                if (!token.IsCancellationRequested && path.StartsWith(_adapterPath + "/", StringComparison.Ordinal) && interfaces.TryGetValue(DeviceInterface, out var props))
                {
                    known[path] = props;
                    callback(ToDeviceInfo(path, props));
                }
            }
        }
        catch (BlueZException)
        {
            // no cache to report
        }
    }

    /// <summary>
    /// Converts the properties of a Device1 object. A property of an unexpected shape is left out, the others are kept.
    /// </summary>
    internal static BlueZDeviceInfo ToDeviceInfo(string path, Dictionary<string, VariantValue> p)
    {
        T? Read<T>(string key, Func<VariantValue, T> read)
        {
            try
            {
                return p.TryGetValue(key, out var v) ? read(v) : default;
            }
            catch (InvalidOperationException)
            {
                return default; // unexpected type: treat as absent
            }
        }

        var manufacturer = new Dictionary<ushort, byte[]>();
        if (p.TryGetValue("ManufacturerData", out var md))
        {
            foreach (var pair in VariantReading.ByteDictionary(md, k => k.GetUInt16()))
            {
                manufacturer[pair.Key] = pair.Value;
            }
        }

        var serviceData = new Dictionary<Guid, byte[]>();
        if (p.TryGetValue("ServiceData", out var sd))
        {
            foreach (var pair in VariantReading.ByteDictionary(sd, k => k.GetString()))
            {
                if (Guid.TryParse(pair.Key, out var uuid))
                {
                    serviceData[uuid] = pair.Value;
                }
            }
        }

        var uuids = (Read("UUIDs", VariantReading.Strings) ?? [])
            .Select(s => Guid.TryParse(s, out var g) ? g : Guid.Empty).Where(g => g != Guid.Empty).ToList();

        return new BlueZDeviceInfo(path, Read("Address", VariantReading.String) ?? string.Empty, Read("Name", VariantReading.String), Read("Alias", VariantReading.String),
            Read("RSSI", v => (short?)VariantReading.Int16(v)), Read("Connected", VariantReading.Bool), Read("ServicesResolved", VariantReading.Bool), manufacturer, serviceData, uuids);
    }

    /// <summary>
    /// Starts a signal subscription; the returned object ends it.
    /// </summary>
    private IDisposable WatchAsync<T>(MatchRule rule, MessageValueReaderDelegate<T> read, Action<T> handler)
        => WatchAsync(rule, read, (_, item) => handler(item));

    /// <summary>
    /// Starts a signal subscription whose handler also receives the object path of the signal. The subscription is
    /// remembered and made again on a new connection after the old one was lost.
    /// </summary>
    private IDisposable WatchAsync<T>(MatchRule rule, MessageValueReaderDelegate<T> read, Action<string, T> handler)
    {
        Subscription? holder = null;
        holder = new Subscription(() => _watches.TryRemove(holder!, out _));
        Func<Task> start = () => StartWatchAsync(rule, read, handler, holder);
        _watches[holder] = start;
        _ = RunWatchStartAsync(start);
        return holder;
    }

    /// <summary>
    /// Starts (or restarts) one subscription; a failure is logged and the next reconnect tries again.
    /// </summary>
    private async Task RunWatchStartAsync(Func<Task> start)
    {
        try
        {
            await start().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Subscribing to a BlueZ signal failed");
        }
    }

    /// <summary>
    /// Adds the match on the current connection, unless this subscription already sits on it.
    /// </summary>
    /// <remarks>
    /// No exception may leave the callbacks: an exception in a signal callback makes the D-Bus library close the whole
    /// connection (that is how a wrongly decoded property once took every later call down).
    /// </remarks>
    private async Task StartWatchAsync<T>(MatchRule rule, MessageValueReaderDelegate<T> read, Action<string, T> handler, Subscription holder)
    {
        await EnsureConnectedAsync().ConfigureAwait(false);
        var state = _state;
        if (!holder.TryEnter(state.Generation))
        {
            return; // made on this connection already (a reconnect restarts all subscriptions)
        }

        var disposable = await state.Connection.AddMatchAsync<(string Path, T Value, bool Ok)>(
            rule,
            (Message message, object? _) =>
            {
                try
                {
                    var reader = message.GetBodyReader();
                    return (message.PathAsString ?? string.Empty, read(ref reader), true);
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning(ex, "A BlueZ signal ({Member}) could not be decoded and was ignored", rule.Member);
                    return (message.PathAsString ?? string.Empty, default!, false);
                }
            },
            (Exception? ex, (string Path, T Value, bool Ok) item, object? _, object? _) =>
            {
                if (ex is not null || !item.Ok)
                {
                    return;
                }

                try
                {
                    handler(item.Path, item.Value);
                }
                catch (Exception handlerEx)
                {
                    _logger?.LogWarning(handlerEx, "A handler of the BlueZ signal {Member} failed", rule.Member);
                }
            },
            ObserverFlags.None,
            null,
            null,
            true).ConfigureAwait(false);
        holder.SetInner(disposable);
    }

    /// <summary>
    /// Delegate for readers that take the body reader by reference.
    /// </summary>
    private delegate T MessageValueReaderDelegate<T>(ref Reader reader);

    /// <summary>
    /// Disposable that forwards to a late arriving inner subscription.
    /// </summary>
    private sealed class Subscription : IDisposable
    {
        private readonly Action _onDispose;
        private IDisposable? _inner;
        private bool _disposed;
        private int _generation = -1;

        public Subscription(Action onDispose) => _onDispose = onDispose;

        /// <summary>
        /// Claims the subscription for a connection generation.
        /// </summary>
        /// <returns>False when it already sits on that generation.</returns>
        public bool TryEnter(int generation)
        {
            lock (this)
            {
                if (_disposed || _generation == generation)
                {
                    return false;
                }

                _generation = generation;
                return true;
            }
        }

        public void SetInner(IDisposable inner)
        {
            lock (this)
            {
                if (_disposed)
                {
                    inner.Dispose();
                }
                else
                {
                    _inner = inner; // after a reconnect the previous inner belonged to the dead connection and is simply dropped
                }
            }
        }

        public void Dispose()
        {
            lock (this)
            {
                _disposed = true;
                _onDispose();
                _inner?.Dispose();
            }
        }
    }

    /// <summary>
    /// The exported <c>org.bluez.LEAdvertisement1</c> object BlueZ reads the advertisement from.
    /// </summary>
    private sealed class AdvertisementObject : IPathMethodHandler
    {
        private readonly ushort _manufacturerId;
        private readonly byte[] _data;
        private readonly int _intervalMs;
        private readonly bool _connectable;

        public AdvertisementObject(string path, ushort manufacturerId, byte[] data, int intervalMs, bool connectable)
        {
            _connectable = connectable;
            Path = path;
            _manufacturerId = manufacturerId;
            _data = data;
            _intervalMs = intervalMs;
        }

        public string Path { get; }

        public bool HandlesChildPaths => false;

        public ValueTask HandleMethodAsync(MethodContext context)
        {
            var request = context.Request;
            if (request.InterfaceAsString == PropertiesInterface && request.MemberAsString == "GetAll")
            {
                using var writer = context.CreateReplyWriter("a{sv}");
                writer.WriteDictionary(Properties());
                context.Reply(writer.CreateMessage());
            }
            else if (request.InterfaceAsString == PropertiesInterface && request.MemberAsString == "Get")
            {
                var name = ReadSecondString(request);
                if (Properties().TryGetValue(name, out var value))
                {
                    using var writer = context.CreateReplyWriter("v");
                    writer.WriteVariant(value);
                    context.Reply(writer.CreateMessage());
                }
                else
                {
                    context.ReplyError("org.freedesktop.DBus.Error.InvalidArgs", "Unknown property " + name);
                }
            }
            else if (request.InterfaceAsString == "org.bluez.LEAdvertisement1" && request.MemberAsString == "Release")
            {
                // BlueZ dropped the advertisement; nothing to do
                if (!context.NoReplyExpected)
                {
                    using var writer = context.CreateReplyWriter(null);
                    context.Reply(writer.CreateMessage());
                }
            }
            else
            {
                context.ReplyUnknownMethodError();
            }

            return ValueTask.CompletedTask;
        }

        private static string ReadSecondString(Message request)
        {
            var reader = request.GetBodyReader();
            reader.ReadString();
            return reader.ReadString();
        }

        private Dictionary<string, VariantValue> Properties()
        {
            var manufacturerData = new Dict<ushort, VariantValue>
            {
                { _manufacturerId, VariantValue.Array(_data) },
            };
            return new Dictionary<string, VariantValue>
            {
                // "peripheral" is connectable and BlueZ may put a Flags field in front of the data (when the adapter is
                // discoverable); "broadcast" is non-connectable and never gets one (bluez src/advertising.c: get_adv_flags)
                ["Type"] = VariantValue.String(_connectable ? "peripheral" : "broadcast"),
                ["ManufacturerData"] = manufacturerData.AsVariantValue(),
                ["MinInterval"] = VariantValue.UInt32((uint)_intervalMs),
                ["MaxInterval"] = VariantValue.UInt32((uint)_intervalMs),
            };
        }
    }
}
