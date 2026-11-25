using System.Collections.Concurrent;
using Backdafuckup.Tape.Scsi;

namespace Backdafuckup.Tape.Agent;

/// <summary>
/// The tape devices an agent has open for the server, by an id it gives each, so other parts of the same agent can use
/// the very device the server opened (a proxy writes tape archives from its repository to its drive; spec
/// 2026-11-24-1246). Only while the server waits for such work; the device stays the server's.
/// </summary>
public sealed class LocalTapeDevices
{
    private readonly ConcurrentDictionary<Guid, IScsiDevice> _open = new();

    public Guid Register(IScsiDevice device)
    {
        var id = Guid.NewGuid();
        _open[id] = device;
        return id;
    }

    public void Unregister(Guid id) => _open.TryRemove(id, out _);

    /// <summary>The device the server opened under <paramref name="id"/>, or null when it is closed (or never was).</summary>
    public IScsiDevice? Get(Guid id) => _open.GetValueOrDefault(id);

    /// <summary>Whether the server has any device open.</summary>
    public bool Any => !_open.IsEmpty;
}

/// <summary>A device the server opened through an agent that also uses it locally, under <see cref="LocalId"/>.</summary>
public interface ILocallyKnownDevice
{
    /// <summary>The agent's id of the device (see <see cref="LocalTapeDevices"/>); null for an agent without.</summary>
    Guid? LocalId { get; }
}
