using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Backdafuckup.Core.Proxies;

/// <summary>A network interface of a machine (spec 2026-11-27-1346).</summary>
/// <param name="Addresses">Its unicast addresses with their prefix length (CIDR), e.g. <c>10.0.0.5/24</c>.</param>
/// <param name="SpeedBitsPerSecond">The link speed the operating system reports; null when it reports none.</param>
/// <param name="DefaultRoute">It has a default gateway: traffic to addresses outside every interface's subnet leaves here.</param>
public sealed record HostInterface(string Name, IReadOnlyList<string> Addresses, long? SpeedBitsPerSecond, bool DefaultRoute);

/// <summary>A machine's network interfaces, and which of them carries the traffic to an address.</summary>
public static class HostInterfaces
{
    /// <summary>The interfaces of this machine that are up (not the loopback).</summary>
    public static IReadOnlyList<HostInterface> Current()
    {
        var result = new List<HostInterface>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            try
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }

                var properties = nic.GetIPProperties();
                var addresses = properties.UnicastAddresses
                    .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork || (a.Address.AddressFamily == AddressFamily.InterNetworkV6 && !a.Address.IsIPv6LinkLocal))
                    .Select(a => $"{a.Address}/{a.PrefixLength}")
                    .ToList();
                if (addresses.Count == 0)
                {
                    continue;
                }

                long? speed = null;
                try
                {
                    speed = nic.Speed > 0 ? nic.Speed : null;
                }
                catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException or IOException or InvalidOperationException)
                {
                    // Some virtual interfaces report no speed.
                }

                var gateway = properties.GatewayAddresses.Any(g => !g.Address.Equals(IPAddress.Any) && !g.Address.Equals(IPAddress.IPv6Any));
                result.Add(new HostInterface(nic.Name, addresses, speed, gateway));
            }
            catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException)
            {
                // An interface that cannot be read is left out.
            }
        }

        return result;
    }

    /// <summary>
    /// The interface of <paramref name="interfaces"/> whose subnet holds <paramref name="peer"/> (the longest prefix), else the
    /// one with the default route; with the address it uses there. Null when neither is known.
    /// </summary>
    public static (HostInterface Interface, string Address, string Subnet)? For(IReadOnlyList<HostInterface>? interfaces, IPAddress peer)
    {
        ArgumentNullException.ThrowIfNull(peer);
        if (interfaces is null || interfaces.Count == 0)
        {
            return null;
        }

        (HostInterface, string, string, int)? best = null;
        foreach (var nic in interfaces)
        {
            foreach (var cidr in nic.Addresses)
            {
                if (Parse(cidr) is { } parsed && parsed.Address.AddressFamily == peer.AddressFamily && Network(peer, parsed.Prefix).Equals(Network(parsed.Address, parsed.Prefix))
                    && (best is null || parsed.Prefix > best.Value.Item4))
                {
                    best = (nic, parsed.Address.ToString(), $"{Network(parsed.Address, parsed.Prefix)}/{parsed.Prefix}", parsed.Prefix);
                }
            }
        }

        if (best is { } found)
        {
            return (found.Item1, found.Item2, found.Item3);
        }

        var routed = interfaces.FirstOrDefault(n => n.DefaultRoute);
        if (routed is null)
        {
            return null;
        }

        var own = routed.Addresses.Select(Parse).FirstOrDefault(a => a is { } p && p.Address.AddressFamily == peer.AddressFamily);
        return own is { } address ? (routed, address.Address.ToString(), $"{Network(address.Address, address.Prefix)}/{address.Prefix}") : null;
    }

    /// <summary>The address of <paramref name="addresses"/> (plain or CIDR) that shares a subnet with <paramref name="interfaces"/>, else the first.</summary>
    public static IPAddress? Nearest(IReadOnlyList<string>? addresses, IReadOnlyList<HostInterface>? interfaces)
    {
        var parsed = (addresses ?? []).Select(a => IPAddress.TryParse(a.Split('/')[0], out var ip) ? ip : null).OfType<IPAddress>().ToList();
        return parsed.FirstOrDefault(ip => For(interfaces?.Select(n => n with { DefaultRoute = false }).ToList(), ip) is not null) ?? parsed.FirstOrDefault();
    }

    /// <summary>The subnet of <paramref name="interfaces"/> that holds <paramref name="address"/> (the longest prefix), or null; no default route is taken.</summary>
    public static string? SubnetOf(IReadOnlyList<HostInterface>? interfaces, IPAddress address) =>
        For(interfaces?.Select(n => n with { DefaultRoute = false }).ToList(), address)?.Subnet;

    /// <summary>The address of an endpoint written "address", "address:port" or "[v6 address]:port".</summary>
    public static string HostOf(string endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        var trimmed = endpoint.Trim();
        if (trimmed.StartsWith('[') && trimmed.IndexOf(']', StringComparison.Ordinal) is > 0 and var close)
        {
            return trimmed[1..close];
        }

        if (IPAddress.TryParse(trimmed, out _))
        {
            return trimmed;
        }

        var colon = trimmed.LastIndexOf(':');
        return colon > 0 && trimmed.IndexOf(':', StringComparison.Ordinal) == colon ? trimmed[..colon] : trimmed;
    }

    /// <summary>The local address this machine uses to reach <paramref name="peer"/>: a route lookup by connecting a UDP socket (no packet is sent).</summary>
    public static IPAddress? LocalAddressFor(IPAddress peer)
    {
        ArgumentNullException.ThrowIfNull(peer);
        try
        {
            using var socket = new Socket(peer.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            socket.Connect(new IPEndPoint(peer, 9));
            return (socket.LocalEndPoint as IPEndPoint)?.Address;
        }
        catch (SocketException)
        {
            return null;
        }
    }

    private static (IPAddress Address, int Prefix)? Parse(string cidr)
    {
        var parts = cidr.Split('/');
        return IPAddress.TryParse(parts[0], out var address) && parts.Length == 2 && int.TryParse(parts[1], System.Globalization.CultureInfo.InvariantCulture, out var prefix)
            ? (address, prefix)
            : null;
    }

    private static IPAddress Network(IPAddress address, int prefix)
    {
        var bytes = address.GetAddressBytes();
        for (var i = 0; i < bytes.Length; i++)
        {
            var bits = Math.Clamp(prefix - (i * 8), 0, 8);
            bytes[i] &= (byte)(0xFF << (8 - bits));
        }

        return new IPAddress(bytes);
    }
}
