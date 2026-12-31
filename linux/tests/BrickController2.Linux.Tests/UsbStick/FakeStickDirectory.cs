// FakeStickDirectory: several fake sticks with MACs behind the real selection rules (preferred stick, reservation, MAC order).
using System;
using System.Collections.Generic;
using System.Linq;
using BrickController2.Linux.UsbStick;
using BrickController2.PlatformServices.BluetoothLE.UsbStick;
using BrickController2.Tests.PlatformServices.BluetoothLE.UsbStick;

namespace BrickController2.Linux.Tests.UsbStick;

/// <summary>
/// An <see cref="IStickDirectory"/> on top of the <see cref="FakeStickLocator"/> of the shared tests. Ports are added to the inner locator
/// (with their fake firmware); this class adds the USB identity (MAC, by-id name) and applies <see cref="StickSelection"/> exactly like
/// the sysfs locator does, so the tests exercise the real rule.
/// </summary>
internal sealed class FakeStickDirectory : IStickDirectory
{
    private readonly HashSet<string> _reserved = new(StringComparer.Ordinal);

    /// <summary>
    /// Creates the directory.
    /// </summary>
    /// <param name="inner">The fake locator that owns ports and firmware.</param>
    /// <param name="preferred">Reads the preferred stick.</param>
    public FakeStickDirectory(FakeStickLocator inner, Func<string?> preferred)
    {
        Inner = inner;
        PreferredProvider = preferred;
    }

    /// <summary>
    /// The fake locator with the ports.
    /// </summary>
    public FakeStickLocator Inner { get; }

    /// <summary>
    /// Port -> MAC (null = a board without USB serial number).
    /// </summary>
    public Dictionary<string, string?> Serials { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Ports whose transport fails to open (another process holds them).
    /// </summary>
    public HashSet<string> BusyPorts { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Reads the preferred stick.
    /// </summary>
    public Func<string?> PreferredProvider { get; }

    /// <summary>
    /// True (default): sticks have a by-id link named after their MAC; false: they have none (the flasher refuses to write them).
    /// </summary>
    public bool ByIdLinks { get; set; } = true;

    /// <summary>
    /// Ports that were handed out through <see cref="EnumerateCandidates"/> in the order of the hand-out.
    /// </summary>
    public List<string> Enumerated { get; } = new();

    /// <summary>
    /// For every transport created: whether the stick was reserved at that moment (a probe of a reserved stick comes from the flasher).
    /// </summary>
    public List<(string Port, bool Reserved)> CreatedWhileReserved { get; } = new();

    /// <inheritdoc />
    public string? PreferredId => StickSelection.NormalizeMac(PreferredProvider());

    /// <inheritdoc />
    public IReadOnlyList<StickCandidate> FindCandidates() => Inner.Ports.Keys
        .OrderBy(p => p, StringComparer.Ordinal)
        .Select(p => new StickCandidate(p, ByIdLinks ? "usb-fake-" + (Serials.GetValueOrDefault(p) ?? p.Split((char)47).Last()) : null, "303a", "1001", Serials.GetValueOrDefault(p)))
        .ToList();

    /// <inheritdoc />
    public IEnumerable<IStickTransport> EnumerateCandidates()
    {
        foreach (var candidate in Usable())
        {
            Enumerated.Add(candidate.Port);
            yield return CreateTransport(candidate);
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<string> ListCandidatePortNames() => Usable().Select(c => c.Port).ToList();

    /// <inheritdoc />
    public IStickTransport CreateTransport(StickCandidate candidate)
    {
        var transport = new FakeStickTransport(candidate.Port, Inner.Ports.GetValueOrDefault(candidate.Port)) { FailOpen = BusyPorts.Contains(candidate.Port) };
        Inner.Created.Add(transport);
        CreatedWhileReserved.Add((candidate.Port, candidate.Serial is not null && IsReserved(candidate.Serial)));
        return transport;
    }

    /// <inheritdoc />
    public string? EsptoolPath(StickCandidate candidate) => candidate.ById is null ? null : "/dev/serial/by-id/" + candidate.ById;

    /// <inheritdoc />
    public IDisposable Reserve(string mac)
    {
        var key = StickSelection.NormalizeMac(mac)!;
        _reserved.Add(key);
        return new Release(() => _reserved.Remove(key));
    }

    /// <inheritdoc />
    public bool IsReserved(string mac) => StickSelection.NormalizeMac(mac) is { } key && _reserved.Contains(key);

    private IReadOnlyList<StickCandidate> Usable() => StickSelection.Usable(FindCandidates(), PreferredProvider(), IsReserved);

    private sealed class Release(Action action) : IDisposable
    {
        public void Dispose() => action();
    }
}
