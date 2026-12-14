using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Backdafuckup.Contracts;
using Backdafuckup.Core.Proxies;

namespace Backdafuckup.Server.Engine;

/// <summary>
/// The network interfaces of a data path's hops (spec 2026-11-27-1346). On this server: a route lookup to the peer, the
/// interface that has the local address. On a proxy: the interfaces its agent reported, the one whose subnet holds the peer
/// (else the one with the default route). Peers: proxies as this server sees them and as they see each other, this server as
/// each proxy reaches it (also for the metadata a proxy exchanges with it), an array's iSCSI portals and the NBD hosts the
/// reading proxy reaches, the LUNs under repository disks, buckets and restore targets by name. A machine this server does not
/// manage gets its address, in the subnet of a known interface that holds it. A computer backed up by its agent
/// (<c>computer:&lt;id&gt;</c>) has the cards its agent reported with the backup (<see cref="Remember"/>) and the address the server sees
/// its requests from. Hops on one machine (local disks, HotAdd, a proxy's own drive, a target on the proxy itself) have
/// none; a machine whose interfaces are unknown stays unknown. Resolved per machine and peer, kept for 10 minutes.
/// </summary>
public sealed class DataPathInterfaces(IProxyPool proxies, TimeProvider time)
{
    private static readonly TimeSpan Keep = TimeSpan.FromMinutes(10);

    /// <summary>How long a computer's cards are known after its backup said them.</summary>
    private static readonly TimeSpan KeepHosts = TimeSpan.FromDays(1);

    private readonly ConcurrentDictionary<string, (DataPathHost Host, DateTimeOffset At)> _hosts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (IPAddress? Address, DateTimeOffset At)> _names = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<(string Machine, IPAddress Peer), (DataPathInterfaceDto? Interface, DateTimeOffset At)> _cache = new();
    private (IReadOnlyList<HostInterface> Interfaces, DateTimeOffset At)? _own;

    /// <summary>This server's interfaces (tests replace them).</summary>
    internal Func<IReadOnlyList<HostInterface>> OwnInterfaces { get; set; } = HostInterfaces.Current;

    /// <summary>The local address this server uses for a peer (tests replace the route lookup).</summary>
    internal Func<IPAddress, IPAddress?> RouteLookup { get; set; } = HostInterfaces.LocalAddressFor;

    /// <summary>The transport of a hop to an iSCSI target on the proxy itself (a lab's target server): within one machine.</summary>
    public const string IscsiLoopback = "iscsi loopback";

    /// <summary>
    /// Whether a hop goes over the network at all (not within one machine): data except local disks, tape drives, HotAdd, a
    /// Hyper-V host's files read by its agent and an array snapshot hot-added by an ESXi host; an array snapshot LUN is read
    /// over the storage network (iSCSI). Metadata between a proxy and this server goes over its control connection.
    /// </summary>
    public static bool OverNetwork(DataPathLeg leg)
    {
        ArgumentNullException.ThrowIfNull(leg);
        return leg.Kind == DataPathEdgeKinds.Metadata
            ? leg.From.Machine != leg.To.Machine
            : leg.Kind == DataPathEdgeKinds.Data
              && leg.Transport is not ("local" or "tape" or IscsiLoopback)
              && !leg.Transport.StartsWith("hotadd", StringComparison.Ordinal)
              && !leg.Transport.StartsWith(Backdafuckup.HyperV.HyperVArtifactKinds.Transport, StringComparison.Ordinal)
              && !leg.Transport.StartsWith("array-esxi", StringComparison.Ordinal);
    }

    /// <summary>A computer's cards and the address the server sees it at, as its backup reported them (<c>computer:&lt;id&gt;</c>).</summary>
    public void Remember(string machine, DataPathHost host)
    {
        ArgumentNullException.ThrowIfNull(machine);
        ArgumentNullException.ThrowIfNull(host);
        _hosts[machine] = (host, time.GetUtcNow());
        foreach (var key in _cache.Keys.Where(k => k.Machine == machine))
        {
            _cache.TryRemove(key, out _);
        }
    }

    /// <summary>The interfaces on both ends of a hop (null where not known).</summary>
    public async Task<(DataPathInterfaceDto? From, DataPathInterfaceDto? To)> ForAsync(DataPathLeg leg, CancellationToken cancellationToken)
    {
        if (!OverNetwork(leg))
        {
            return (null, null);
        }

        var connected = proxies.Connected();
        var to = await AddressOfAsync(leg.To.Machine, leg.From.Machine, connected, cancellationToken).ConfigureAwait(false);
        var from = await AddressOfAsync(leg.From.Machine, leg.To.Machine, connected, cancellationToken).ConfigureAwait(false);
        var fromInterface = to is null ? null : Side(leg.From.Machine, leg.To.Machine, to, connected);
        var toInterface = from is null ? null : Side(leg.To.Machine, leg.From.Machine, from, connected);
        return (fromInterface ?? Unmanaged(leg.From.Machine, from, connected), toInterface ?? Unmanaged(leg.To.Machine, to, connected));
    }

    /// <summary>
    /// What a repository lies on when that is a machine of its own: the iSCSI LUN under the repository disk of the proxy
    /// that holds it (as the proxy reported its disks), reached over the network, or on the proxy itself.
    /// </summary>
    public (DataPathNode Node, string Transport)? BackingOf(DataPathNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (node.Kind != DataPathNodeKinds.Repository || node.Path is not { } path || Proxy(node.Machine, proxies.Connected()) is not { } holder
            || proxies.RepositoryLunOf(holder.Id, path) is not { } lun)
        {
            return null;
        }

        var backing = DataPathNode.Lun(holder.Id, lun);
        var own = (holder.Interfaces?.SelectMany(n => n.Addresses) ?? holder.Addresses ?? []).Select(a => a.Split('/')[0]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var portals = backing.Machine?.Split(',') ?? [];
        return (backing, portals.Length > 0 && portals.All(own.Contains) ? IscsiLoopback : "iscsi");
    }

    /// <summary>
    /// A machine this server does not manage (an array's portal, a NAS, a hypervisor host): no interface name, its address,
    /// and the subnet of a known interface (this server's, a connected proxy's) that holds it; null when none does.
    /// </summary>
    private DataPathInterfaceDto? Unmanaged(string? machine, IPAddress? address, IReadOnlyList<ProxyInfo> connected)
    {
        if (machine is null || address is null || machine == "server" || machine.StartsWith("proxy:", StringComparison.Ordinal) || machine.StartsWith("computer:", StringComparison.Ordinal))
        {
            return null;
        }

        var known = Own(time.GetUtcNow()).Concat(connected.SelectMany(p => p.Interfaces ?? [])).ToList();
        return HostInterfaces.SubnetOf(known, address) is { } subnet ? new DataPathInterfaceDto(string.Empty, address.ToString(), subnet, null) : null;
    }

    /// <summary>The address under which <paramref name="peer"/> reaches <paramref name="machine"/>.</summary>
    private async Task<IPAddress?> AddressOfAsync(string? machine, string? peer, IReadOnlyList<ProxyInfo> connected, CancellationToken cancellationToken)
    {
        if (machine is null)
        {
            return null;
        }

        if (machine == "server")
        {
            // As a proxy or a computer reaches it: the address its connection came in on (a computer's, else the route to its
            // address as seen here); else the route to an outside peer.
            if (Proxy(peer, connected) is { } proxy)
            {
                return Parse(proxy.ServerAddress);
            }

            if (Computer(peer) is { } computer)
            {
                return Parse(computer.ServerAddress) ?? (Parse(computer.RemoteAddress) is { } seen ? RouteLookup(seen) : null);
            }

            return peer is null || peer == "server" ? null : await ResolveAsync(peer, cancellationToken).ConfigureAwait(false) is { } outside ? RouteLookup(outside) : null;
        }

        if (Proxy(machine, connected) is { } self)
        {
            if (peer == "server")
            {
                return Parse(self.RemoteAddress);
            }

            var own = self.Interfaces?.SelectMany(n => n.Addresses).ToList() ?? (self.Addresses ?? []).ToList();
            return HostInterfaces.Nearest(own, Proxy(peer, connected)?.Interfaces ?? Computer(peer)?.Interfaces);
        }

        if (machine.StartsWith("computer:", StringComparison.Ordinal))
        {
            // As this server sees it, else its address in a subnet of the peer (a proxy it sends to directly).
            if (Computer(machine) is not { } host)
            {
                return null;
            }

            return peer == "server"
                ? Parse(host.RemoteAddress)
                : HostInterfaces.Nearest([.. host.Interfaces.SelectMany(n => n.Addresses)], Proxy(peer, connected)?.Interfaces) ?? Parse(host.RemoteAddress);
        }

        if (machine.StartsWith("proxy:", StringComparison.Ordinal))
        {
            return null;
        }

        // Several addresses (the NBD endpoints a platform offers): the one in a subnet of the reading proxy, else the first.
        if (machine.Contains(',', StringComparison.Ordinal))
        {
            var candidates = machine.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var near = HostInterfaces.Nearest(candidates, Proxy(peer, connected)?.Interfaces);
            return near ?? await ResolveAsync(candidates[0], cancellationToken).ConfigureAwait(false);
        }

        return await ResolveAsync(machine, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The interface of <paramref name="machine"/> that carries its traffic to <paramref name="peer"/>.</summary>
    /// <summary>
    /// The interface of <paramref name="machine"/> toward a peer: for this server, the card holding the address the peer's
    /// connection came in on (a proxy's or a computer's, when known), else the one the route to the peer's address takes.
    /// </summary>
    private DataPathInterfaceDto? Side(string? machine, string? peerMachine, IPAddress peer, IReadOnlyList<ProxyInfo> connected) =>
        machine == "server" && Parse(Proxy(peerMachine, connected)?.ServerAddress ?? Computer(peerMachine)?.ServerAddress) is { } here && Held(here, time.GetUtcNow()) is { } held
            ? held
            : InterfaceOf(machine, peer, connected);

    /// <summary>This server's card holding <paramref name="local"/>; null when none does.</summary>
    private DataPathInterfaceDto? Held(IPAddress local, DateTimeOffset now)
    {
        var text = local.ToString();
        return Own(now).FirstOrDefault(n => n.Addresses.Any(a => a.Split('/')[0] == text)) is { } nic
            ? new DataPathInterfaceDto(nic.Name, text, Subnet(nic.Addresses.First(a => a.Split('/')[0] == text)), nic.SpeedBitsPerSecond)
            : null;
    }

    private DataPathInterfaceDto? InterfaceOf(string? machine, IPAddress peer, IReadOnlyList<ProxyInfo> connected)
    {
        if (machine is null || !(machine == "server" || machine.StartsWith("proxy:", StringComparison.Ordinal) || machine.StartsWith("computer:", StringComparison.Ordinal)))
        {
            return null;
        }

        var now = time.GetUtcNow();
        if (_cache.TryGetValue((machine, peer), out var cached) && now - cached.At < Keep)
        {
            return cached.Interface;
        }

        DataPathInterfaceDto? result = null;
        if (machine == "server")
        {
            result = RouteLookup(peer) is { } local ? Held(local, now) : null;
        }
        else if ((Proxy(machine, connected)?.Interfaces ?? Computer(machine)?.Interfaces) is { } interfaces && HostInterfaces.For(interfaces, peer) is { } match)
        {
            result = new DataPathInterfaceDto(match.Interface.Name, match.Address, match.Subnet, match.Interface.SpeedBitsPerSecond);
        }

        _cache[(machine, peer)] = (result, now);
        return result;
    }

    private IReadOnlyList<HostInterface> Own(DateTimeOffset now)
    {
        if (_own is { } own && now - own.At < TimeSpan.FromMinutes(1))
        {
            return own.Interfaces;
        }

        var interfaces = OwnInterfaces();
        _own = (interfaces, now);
        return interfaces;
    }

    private DataPathHost? Computer(string? machine) =>
        machine is not null && machine.StartsWith("computer:", StringComparison.Ordinal) && _hosts.TryGetValue(machine, out var known) && time.GetUtcNow() - known.At < KeepHosts
            ? known.Host
            : null;

    private static ProxyInfo? Proxy(string? machine, IReadOnlyList<ProxyInfo> connected) =>
        machine is not null && machine.StartsWith("proxy:", StringComparison.Ordinal) && Guid.TryParse(machine.AsSpan("proxy:".Length), out var id)
            ? connected.FirstOrDefault(p => p.Id == id)
            : null;

    private async Task<IPAddress?> ResolveAsync(string name, CancellationToken cancellationToken)
    {
        if (IPAddress.TryParse(name, out var literal))
        {
            return literal;
        }

        var now = time.GetUtcNow();
        if (_names.TryGetValue(name, out var cached) && now - cached.At < Keep)
        {
            return cached.Address;
        }

        IPAddress? address = null;
        try
        {
            var addresses = await Dns.GetHostAddressesAsync(name, cancellationToken).ConfigureAwait(false);
            address = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? addresses.FirstOrDefault();
        }
        catch (SocketException)
        {
            // Unknown name: no interface for it.
        }

        _names[name] = (address, now);
        return address;
    }

    private static IPAddress? Parse(string? address)
    {
        if (address is null || !IPAddress.TryParse(address.Split('%')[0], out var ip))
        {
            return null;
        }

        return ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;
    }

    private static string Subnet(string cidr)
    {
        var parts = cidr.Split('/');
        return HostInterfaces.For([new HostInterface("x", [cidr], null, false)], IPAddress.Parse(parts[0]))?.Subnet ?? cidr;
    }
}

/// <summary>
/// A machine the server knows only from what it reported: its cards (addresses with prefix), the address the server sees it
/// at, and the server's address its requests came in on.
/// </summary>
public sealed record DataPathHost(IReadOnlyList<HostInterface> Interfaces, string? RemoteAddress, string? ServerAddress = null);

/// <summary>A backup session whose source is a machine of its own (a computer): its cards, for the data path.</summary>
public interface INetworkHostSession
{
    DataPathHost? NetworkHost { get; }
}
