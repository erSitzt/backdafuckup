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
/// manage gets its address, in the subnet of a known interface that holds it. Hops on one machine (local disks, HotAdd, a
/// proxy's own drive, a target on the proxy itself) have none; a machine whose interfaces are unknown stays unknown.
/// Resolved per machine and peer, kept for 10 minutes.
/// </summary>
public sealed class DataPathInterfaces(IProxyPool proxies, TimeProvider time)
{
    private static readonly TimeSpan Keep = TimeSpan.FromMinutes(10);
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
    /// Whether a hop goes over the network at all (not within one machine): data except local disks, tape drives, HotAdd and
    /// an array snapshot hot-added by an ESXi host; an array snapshot LUN is read over the storage network (iSCSI). Metadata
    /// between a proxy and this server goes over its control connection.
    /// </summary>
    public static bool OverNetwork(DataPathLeg leg)
    {
        ArgumentNullException.ThrowIfNull(leg);
        return leg.Kind == DataPathEdgeKinds.Metadata
            ? leg.From.Machine != leg.To.Machine
            : leg.Kind == DataPathEdgeKinds.Data
              && leg.Transport is not ("local" or "tape" or IscsiLoopback)
              && !leg.Transport.StartsWith("hotadd", StringComparison.Ordinal)
              && !leg.Transport.StartsWith("array-esxi", StringComparison.Ordinal);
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
        var fromInterface = to is null ? null : InterfaceOf(leg.From.Machine, to, connected);
        var toInterface = from is null ? null : InterfaceOf(leg.To.Machine, from, connected);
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
        if (machine is null || address is null || machine == "server" || machine.StartsWith("proxy:", StringComparison.Ordinal))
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
            // As a proxy reaches it: the address its control connection came in on; else the route to an outside peer.
            if (Proxy(peer, connected) is { } proxy)
            {
                return Parse(proxy.ServerAddress);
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
            return HostInterfaces.Nearest(own, Proxy(peer, connected)?.Interfaces);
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
    private DataPathInterfaceDto? InterfaceOf(string? machine, IPAddress peer, IReadOnlyList<ProxyInfo> connected)
    {
        if (machine is null || !(machine == "server" || machine.StartsWith("proxy:", StringComparison.Ordinal)))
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
            if (RouteLookup(peer) is { } local && Own(now).FirstOrDefault(n => n.Addresses.Any(a => a.Split('/')[0] == local.ToString())) is { } nic)
            {
                var cidr = nic.Addresses.First(a => a.Split('/')[0] == local.ToString());
                result = new DataPathInterfaceDto(nic.Name, local.ToString(), Subnet(cidr), nic.SpeedBitsPerSecond);
            }
        }
        else if (Proxy(machine, connected) is { Interfaces: { } interfaces } && HostInterfaces.For(interfaces, peer) is { } match)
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
