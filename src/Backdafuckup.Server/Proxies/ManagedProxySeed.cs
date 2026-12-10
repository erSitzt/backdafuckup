using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Backdafuckup.Core.Hypervisor;

namespace Backdafuckup.Server.Proxies;

/// <summary>
/// The cloud-init seed of a managed proxy VM (NoCloud: a CD labelled CIDATA with <c>user-data</c>, <c>meta-data</c> and
/// <c>network-config</c>). The cloud image has no VMware Tools, so cloud-init cannot read guestinfo (spike S2). The files are
/// JSON, which YAML reads as it is, so no value can change their structure. The user data holds the install command with
/// its one-time token, no password; the CD is removed once the proxy enrolled.
/// </summary>
public static class ManagedProxySeed
{
    public const string VolumeLabel = "CIDATA";

    public const string SshUser = "bdfu";

    /// <param name="address">The static address ("a.b.c.d/nn") from the placement's pool, or null for DHCP.</param>
    public static byte[] Build(Guid proxyId, string hostName, string installCommand, ManagedProxyConfig config, ManagedProxyNetwork network, string? address)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(network);
        return SeedIso.Build(new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["user-data"] = Encoding.UTF8.GetBytes(UserData(hostName, installCommand, config)),
            ["meta-data"] = Encoding.UTF8.GetBytes(MetaData(proxyId, hostName)),
            ["network-config"] = Encoding.UTF8.GetBytes(NetworkConfig(network, address)),
        }, VolumeLabel, DateTimeOffset.UtcNow);
    }

    internal static string UserData(string hostName, string installCommand, ManagedProxyConfig config)
    {
        var keys = config.SshKeys?.Where(k => !string.IsNullOrWhiteSpace(k)).Select(k => k.Trim()).ToList() ?? [];
        var users = new JsonArray { "default" };
        if (keys.Count > 0)
        {
            users.Add(new JsonObject
            {
                ["name"] = SshUser,
                ["sudo"] = "ALL=(ALL) NOPASSWD:ALL",
                ["shell"] = "/bin/bash",
                ["lock_passwd"] = true,
                ["ssh_authorized_keys"] = new JsonArray([.. keys.Select(k => (JsonNode)k)]),
            });
        }

        var commands = new JsonArray();
        if (keys.Count == 0)
        {
            // Nobody can log in anyway (no password, no key); with SSH off, nothing listens either.
            commands.Add("systemctl disable --now ssh.service ssh.socket 2>/dev/null || true");
        }

        commands.Add(installCommand);
        var data = new JsonObject
        {
            ["hostname"] = hostName,
            ["ssh_pwauth"] = false,
            ["disable_root"] = true,
            ["users"] = users,
            ["package_update"] = false,
            ["write_files"] = new JsonArray
            {
                new JsonObject
                {
                    ["path"] = "/etc/apt/apt.conf.d/20auto-upgrades",
                    ["content"] = "APT::Periodic::Update-Package-Lists \"1\";\nAPT::Periodic::Unattended-Upgrade \"1\";\n",
                },
            },
            ["runcmd"] = commands,
        };
        if (config.NtpServers is { Count: > 0 } servers)
        {
            data["ntp"] = new JsonObject { ["enabled"] = true, ["servers"] = new JsonArray([.. servers.Select(s => (JsonNode)s)]) };
        }

        return "#cloud-config\n" + data.ToJsonString(Options) + "\n";
    }

    internal static string MetaData(Guid proxyId, string hostName) =>
        new JsonObject { ["instance-id"] = $"bdfu-{proxyId:N}", ["local-hostname"] = hostName }.ToJsonString(Options) + "\n";

    /// <summary>Netplan version 2 for the one NIC (named en… in the guest): DHCP, or the static address with gateway and DNS.</summary>
    internal static string NetworkConfig(ManagedProxyNetwork network, string? address)
    {
        ArgumentNullException.ThrowIfNull(network);
        var nic = new JsonObject { ["match"] = new JsonObject { ["name"] = "en*" } };
        if (network.Dhcp || address is null)
        {
            nic["dhcp4"] = true;
        }
        else
        {
            nic["dhcp4"] = false;
            nic["addresses"] = new JsonArray(address);
            if (network.Gateway is { Length: > 0 } gateway)
            {
                nic["routes"] = new JsonArray(new JsonObject { ["to"] = "default", ["via"] = gateway });
            }

            var nameservers = new JsonObject();
            if (network.DnsServers is { Count: > 0 } dns)
            {
                nameservers["addresses"] = new JsonArray([.. dns.Select(d => (JsonNode)d)]);
            }

            if (network.SearchDomains is { Count: > 0 } search)
            {
                nameservers["search"] = new JsonArray([.. search.Select(d => (JsonNode)d)]);
            }

            if (nameservers.Count > 0)
            {
                nic["nameservers"] = nameservers;
            }
        }

        return new JsonObject { ["version"] = 2, ["ethernets"] = new JsonObject { ["nic0"] = nic } }.ToJsonString(Options) + "\n";
    }

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };
}
