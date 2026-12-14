using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using Backdafuckup.Core.Agents;

namespace Backdafuckup.Proxy;

/// <summary>
/// The proxy agent's control WebSocket (outbound from the agent to <see cref="ControlPath"/>, authenticated with the
/// agent's key). The server holds all logic and sends commands; the agent reports its block devices, attaches and
/// releases them, and serves an opened device as NBD over a second WebSocket per stream (<see cref="TunnelPath"/>,
/// authenticated with a one-time token).
/// </summary>
public static class ProxyAgentProtocol
{
    public const int Version = 1;

    public const int MaxMessage = 1024 * 1024;

    /// <summary>The agent can serve a hot-added disk (vSphere HotAdd).</summary>
    public const string CapabilityHotAdd = Core.Proxies.ProxyCapabilities.HotAdd;

    /// <summary>The agent serves opened devices as NBD over tunnels.</summary>
    public const string CapabilityNbd = Core.Proxies.ProxyCapabilities.Nbd;

    /// <summary>Reads array snapshot LUNs presented to its host object (the SAN self-check passed).</summary>
    public const string CapabilitySan = Core.Proxies.ProxyCapabilities.San;

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    /// <summary>enroll.json: what the server leaves next to the agent's settings when it installs the agent itself (<see cref="PushedEnrollment"/>).</summary>
    public const string PushedEnrollmentFile = "enroll.json";

    public static string ControlPath(Guid proxyId) => $"api/agent/proxies/{proxyId:D}/control";

    public static string TunnelPath(Guid proxyId, Guid streamId) => $"api/agent/proxies/{proxyId:D}/tunnel/{streamId:D}";

    /// <summary>The tape channel: the tape agent protocol (<c>Backdafuckup.Tape.Agent</c>) over the proxy's key, while the console has tape on for it.</summary>
    public static string TapePath(Guid proxyId) => $"api/agent/proxies/{proxyId:D}/tape";

    /// <summary>The proxy may serve tape devices (see <see cref="TapePath"/>).</summary>
    public const string CapabilityTape = Core.Proxies.ProxyCapabilities.Tape;

    /// <summary>A lane of the repository connection (spec 2026-11-24-1246): session id, lane number and lane count in the query.</summary>
    public static string RepositoryPath(Guid proxyId, Guid session, int lane, int lanes) =>
        $"api/agent/proxies/{proxyId:D}/repository?session={session:D}&lane={lane}&lanes={lanes}";

    /// <summary>The proxy can hold repositories (see <see cref="RepositoryPath"/>).</summary>
    public const string CapabilityRepository = Core.Proxies.ProxyCapabilities.Repository;

    /// <summary>The proxy can prepare repository disks (<see cref="ProxyMessageTypes.DiskScan"/>, <see cref="ProxyMessageTypes.DiskPrepare"/>).</summary>
    public const string CapabilityRepositoryDisks = Core.Proxies.ProxyCapabilities.RepositoryDisks;

    /// <summary>Backs up disks it reads itself (array snapshot LUNs, NBD exports) into a repository it holds (stage 4).</summary>
    public const string CapabilityDirectSources = Core.Proxies.ProxyCapabilities.DirectSources;

    /// <summary>Writes a disk it reads into another proxy's repository through that proxy's data port, and has one itself (stage 5).</summary>
    public const string CapabilityProxyToProxy = Core.Proxies.ProxyCapabilities.ProxyToProxy;

    /// <summary>Takes a computer agent's chunks on its data port into a repository it holds (spec 2026-12-03-1937).</summary>
    public const string CapabilityAgentUpload = Core.Proxies.ProxyCapabilities.AgentUpload;

    /// <summary>Connects an iSCSI tape library's targets itself (<see cref="ProxyMessageTypes.TapeIscsiConnect"/>).</summary>
    public const string CapabilityTapeIscsi = Core.Proxies.ProxyCapabilities.TapeIscsi;

    /// <summary>Copies objects between two repositories it holds, on its machine (<c>RepoOp.CopyObject</c>).</summary>
    public const string CapabilityCopyLocal = Core.Proxies.ProxyCapabilities.CopyLocal;

    /// <summary>Pushes copies into another proxy's import through its data port, and lends its own (<c>RepoOp.PushToAttached</c>).</summary>
    public const string CapabilityCopyPush = Core.Proxies.ProxyCapabilities.CopyPush;

    /// <summary>Holds repositories on S3-compatible object storage (their keys come with the server's open request).</summary>
    public const string CapabilityRepositoryObjectStore = Core.Proxies.ProxyCapabilities.RepositoryObjectStore;

    /// <summary>Creates and opens encrypted repositories with the key the server sends (spec 2026-12-09-2316).</summary>
    public const string CapabilityRepositoryEncryption = Core.Proxies.ProxyCapabilities.RepositoryEncryption;

    /// <summary>Creates and opens repositories with S3 Object Lock (spec 2026-12-09-2316).</summary>
    public const string CapabilityRepositoryObjectLock = Core.Proxies.ProxyCapabilities.RepositoryObjectLock;

    /// <inheritdoc cref="Core.Proxies.ProxyCapabilities.HyperV"/>
    public const string CapabilityHyperV = Core.Proxies.ProxyCapabilities.HyperV;

    /// <inheritdoc cref="Core.Proxies.ProxyCapabilities.HyperVVhdx"/>
    public const string CapabilityHyperVVhdx = Core.Proxies.ProxyCapabilities.HyperVVhdx;

    /// <inheritdoc cref="Core.Proxies.ProxyCapabilities.HyperVGuestState"/>
    public const string CapabilityHyperVGuestState = Core.Proxies.ProxyCapabilities.HyperVGuestState;

    public const string EnrollPath = "api/agent/proxies/enroll";

    /// <summary>The agent's program file of the server's package, for its self-update (authenticated with the agent key).</summary>
    public static string ProgramPath(Guid proxyId, string? platform = null) => $"api/agent/proxies/{proxyId:D}/package/{ProxySelfUpdate.ProgramFile(platform)}";

    public static Task SendAsync(WebSocket socket, SemaphoreSlim sendLock, ProxyAgentMessage message, CancellationToken cancellationToken) =>
        AgentSocketFraming.SendAsync(socket, sendLock, message, ReadOnlyMemory<byte>.Empty, Json, cancellationToken);

    public static async Task<ProxyAgentMessage?> ReceiveAsync(WebSocket socket, CancellationToken cancellationToken) =>
        (await AgentSocketFraming.ReceiveAsync<ProxyAgentMessage>(socket, MaxMessage, Json, "proxy agent", cancellationToken).ConfigureAwait(false))?.Header;
}

/// <summary>The types of <see cref="ProxyAgentMessage"/>.</summary>
public static class ProxyMessageTypes
{
    /// <summary>Agent → server, first message: who and where the agent is, what it can do, its devices.</summary>
    public const string Hello = "hello";

    /// <summary>Server → agent: rescan the SCSI hosts (after a disk was hot-added or a LUN presented); reply: the devices.</summary>
    public const string Rescan = "rescan";

    /// <summary>Server → agent: wait until a device with this serial (and size) appears; reply: the device.</summary>
    public const string WaitDevice = "wait-device";

    /// <summary>Server → agent: open a device under a handle (read-only, or writable for restores).</summary>
    public const string Open = "open";

    /// <summary>Server → agent: connect a tunnel for this stream and serve the handle's device as NBD on it.</summary>
    public const string Tunnel = "tunnel";

    /// <summary>Server → agent: close the handle and remove the device from the kernel (before the disk is detached).</summary>
    public const string Release = "release";

    /// <summary>
    /// Server → agent, after the hello when the agent's program differs from the server's package: download it from
    /// <see cref="ProxyAgentMessage.Path"/>, check it, swap it in and exit (the service manager restarts the agent). Refused
    /// while disks are open.
    /// </summary>
    public const string Update = "update";

    /// <summary>Tape on or off for this proxy (<see cref="ProxyAgentMessage.TapeEnabled"/>): on, the agent opens its tape channel; off, it closes it. Sent after the hello and on every change.</summary>
    public const string Tape = "tape";

    /// <summary>Repository connection on or off (<see cref="ProxyAgentMessage.TapeEnabled"/> carries the state): on while the proxy holds repositories.</summary>
    public const string Repositories = "repositories";

    /// <summary>Server → agent: the repository disks and their state now (<see cref="ProxyAgentMessage.RepositoryDisks"/>).</summary>
    public const string DiskList = "disk-list";

    /// <summary>
    /// Server → agent: the machine's addresses and network interfaces now (<see cref="ProxyAgentMessage.Addresses"/>,
    /// <see cref="ProxyAgentMessage.Interfaces"/>), so that a card added or changed while the agent runs is seen.
    /// </summary>
    public const string Network = "network";

    /// <summary>
    /// Server → agent: restart the agent (its service manager starts it again). Refused while disks are open or a repository
    /// on the proxy is in use; the reply comes before the agent ends.
    /// </summary>
    public const string Restart = "restart";

    /// <summary>
    /// Server → agent: log in to the target (<see cref="ProxyAgentMessage.TargetIqn"/> at <see cref="ProxyAgentMessage.Portals"/>)
    /// and list its LUNs (<see cref="ProxyAgentMessage.DiskCandidates"/>), each with why it cannot become a repository disk.
    /// </summary>
    public const string DiskScan = "disk-scan";

    /// <summary>
    /// Server → agent: make the LUN (<see cref="ProxyAgentMessage.Serial"/>, <see cref="ProxyAgentMessage.SizeBytes"/>) of the
    /// target a repository disk named <see cref="ProxyAgentMessage.DiskName"/>, or with <see cref="ProxyAgentMessage.DryRun"/>
    /// only say what would be done. Reply: <see cref="ProxyAgentMessage.Output"/>, <see cref="ProxyAgentMessage.Succeeded"/>, the disk.
    /// Refused while disks are open or a repository is in use; after it, the agent restarts.
    /// </summary>
    public const string DiskPrepare = "disk-prepare";

    /// <summary>
    /// Server → agent: take the repository disk <see cref="ProxyAgentMessage.DiskName"/> out of use (with
    /// <see cref="ProxyAgentMessage.DryRun"/>: only say how). Reply: <see cref="ProxyAgentMessage.Output"/>,
    /// <see cref="ProxyAgentMessage.Succeeded"/>, the disks left. Refused while disks are open or a repository is in use.
    /// </summary>
    public const string DiskRemove = "disk-remove";

    /// <summary>Server → agent: log in to an array's iSCSI target at these portals (once), then rescan its sessions.</summary>
    public const string IscsiLogin = "iscsi-login";

    /// <summary>Server → agent: the targets an iSCSI tape library publishes at <see cref="ProxyAgentMessage.Portal"/> (<see cref="ProxyAgentMessage.TapeTargets"/>).</summary>
    public const string TapeIscsiDiscover = "tape-iscsi-discover";

    /// <summary>
    /// Server → agent: log in to these targets of an iSCSI tape library (<see cref="ProxyAgentMessage.Targets"/>), also at
    /// boot; with <see cref="ProxyAgentMessage.DryRun"/> only say how. Reply: <see cref="ProxyAgentMessage.Output"/>,
    /// <see cref="ProxyAgentMessage.Succeeded"/>, the portal's targets.
    /// </summary>
    public const string TapeIscsiConnect = "tape-iscsi-connect";

    /// <summary>Server → agent: log out of these targets and no longer at boot (or say how); refused while tape devices are open.</summary>
    public const string TapeIscsiDisconnect = "tape-iscsi-disconnect";

    /// <summary>
    /// Server → agent: whether a TCP connection to each portal opens (nothing is logged in to); the reply has
    /// <see cref="ProxyAgentMessage.PortalReach"/> and the agent's own addresses in <see cref="ProxyAgentMessage.Addresses"/>.
    /// </summary>
    public const string IscsiProbe = "iscsi-probe";

    /// <summary>Server → agent: a Hyper-V operation (<see cref="ProxyAgentMessage.HyperV"/>); reply: <see cref="ProxyAgentMessage.HyperVResult"/>.</summary>
    public const string HyperV = "hyperv";

    /// <summary>Agent → server: the answer to a command (same id); <see cref="ProxyAgentMessage.Error"/> when it failed.</summary>
    public const string Reply = "reply";
}

/// <summary>A block device of the proxy, as the agent reports it.</summary>
/// <param name="Name">The kernel name ("sdb").</param>
/// <param name="Serial">The SCSI serial (VPD 0x80/0x83 without the NAA prefix, lower case), e.g. a vSphere disk's UUID without dashes.</param>
public sealed record ProxyDevice(string Name, string Path, long SizeBytes, string? Serial, string? Model);

/// <summary>One message of the control connection; which fields are set depends on <see cref="Type"/>.</summary>
public sealed record ProxyAgentMessage
{
    public required string Type { get; init; }

    /// <summary>Command id; the reply carries the same.</summary>
    public long Id { get; init; }

    public string? Error { get; init; }

    // hello
    public int? ProtocolVersion { get; init; }

    public string? AgentVersion { get; init; }

    /// <summary>The hello's <see cref="Core.Proxies.ProxyPlatforms"/> (absent from agents before it: Linux).</summary>
    public string? Platform { get; init; }

    public string? FilesHash { get; init; }

    /// <summary>update: the SHA-256 of the program file to download (with its size in <see cref="SizeBytes"/>, its version in <see cref="AgentVersion"/>).</summary>
    public string? Sha256 { get; init; }

    public string? HostName { get; init; }

    /// <summary>tape: whether the console has tape on for this proxy.</summary>
    public bool? TapeEnabled { get; init; }

    /// <summary>repositories: also open the data port (the proxy holds repositories; proxy to proxy, stage 5).</summary>
    public bool? Listen { get; init; }

    /// <summary>Reply to repositories: the data port, if open.</summary>
    public int? DataPort { get; init; }

    /// <summary>Reply to repositories: the SHA-256 of the data port's TLS key (pinned by the server for the proxies that connect).</summary>
    public string? DataKey { get; init; }

    public string? SmbiosUuid { get; init; }

    public string? BiosSerial { get; init; }

    public IReadOnlyList<string>? Addresses { get; init; }

    /// <summary>Hello: the agent's network interfaces (name, addresses with prefix, link speed, default route), for the data path view.</summary>
    public IReadOnlyList<Core.Proxies.HostInterface>? Interfaces { get; init; }

    public IReadOnlyList<string>? Capabilities { get; init; }

    public IReadOnlyList<ProxyDevice>? Devices { get; init; }

    /// <summary>hello: the machine's iSCSI initiator name (for the array's host object).</summary>
    public string? InitiatorName { get; init; }

    /// <summary>hello: why the proxy offers no SAN access (the self-check's finding), or null.</summary>
    public string? SanRefusal { get; init; }

    // iscsi-login
    public IReadOnlyList<string>? Portals { get; init; }

    /// <summary>The answer to <see cref="ProxyMessageTypes.IscsiProbe"/>: per portal, whether it answered.</summary>
    public IReadOnlyList<ProxyPortalReach>? PortalReach { get; init; }

    public string? TargetIqn { get; init; }

    // wait-device
    public string? Serial { get; init; }

    public long? SizeBytes { get; init; }

    public int? TimeoutMs { get; init; }

    /// <summary>hello: the Hyper-V host, its cluster (an agent with <see cref="ProxyAgentProtocol.CapabilityHyperV"/>).</summary>
    public Core.HyperV.HyperVHostFacts? HyperVHost { get; init; }

    /// <summary>hyperv: the operation.</summary>
    public Core.HyperV.HyperVCommand? HyperV { get; init; }

    /// <summary>Reply to hyperv.</summary>
    public Core.HyperV.HyperVResult? HyperVResult { get; init; }

    // open, tunnel, release
    public string? Handle { get; init; }

    /// <summary>
    /// Hello: the handles the agent still has open (from before a reconnect). The server releases those no session of its
    /// own holds, such as the disks of sessions that ended with a server restart.
    /// </summary>
    public IReadOnlyList<string>? OpenHandles { get; init; }

    /// <summary>open: "vhdx" opens <see cref="Path"/> as a VHDX file (read-only with its parents, or new with <see cref="Create"/>); null: a block device.</summary>
    public string? Format { get; init; }

    /// <summary>open with format vhdx: create the file with this size and id, writable.</summary>
    public Core.HyperV.VhdxCreateRequest? Create { get; init; }

    /// <summary>open with format vhdx: write into the existing file in place (a quick rollback into the VM's current file).</summary>
    public bool? Update { get; init; }

    public string? Path { get; init; }

    public bool? Writable { get; init; }

    public Guid? StreamId { get; init; }

    public string? Token { get; init; }

    /// <summary>release: also remove the device from the kernel (a hot-added disk before it is detached).</summary>
    public bool? DeleteDevice { get; init; }

    // reply
    public ProxyDevice? Device { get; init; }

    /// <summary>hello, disk-list, disk-prepare: the repository disks of the machine.</summary>
    public IReadOnlyList<ProxyRepositoryDisk>? RepositoryDisks { get; init; }

    /// <summary>disk-scan reply: the target's LUNs.</summary>
    public IReadOnlyList<ProxyDiskCandidate>? DiskCandidates { get; init; }

    /// <summary>disk-prepare: the repository disk's name.</summary>
    public string? DiskName { get; init; }

    /// <summary>disk-prepare: only say what would be done.</summary>
    public bool? DryRun { get; init; }

    /// <summary>disk-prepare reply: what was done (or would be), line by line.</summary>
    public IReadOnlyList<string>? Output { get; init; }

    /// <summary>disk-prepare reply: whether it worked (a refusal or failure has its reason in the last line of <see cref="Output"/>).</summary>
    public bool? Succeeded { get; init; }

    /// <summary>tape-iscsi-*: the iSCSI library's portal (address or address:port).</summary>
    public string? Portal { get; init; }

    /// <summary>tape-iscsi-connect, -disconnect: the targets to log in to or out of.</summary>
    public IReadOnlyList<string>? Targets { get; init; }

    /// <summary>tape-iscsi-* reply: the portal's targets and their state.</summary>
    public IReadOnlyList<ProxyTapeIscsiTarget>? TapeTargets { get; init; }
}

/// <summary>Whether a TCP connection to an iSCSI portal ("address:port") opened; <see cref="Error"/> says why not.</summary>
public sealed record ProxyPortalReach(string Portal, bool Reachable, string? Error);

/// <summary>
/// The enrollment the server copies to a Windows host when it installs the agent there itself (over SMB, on Hyper-V
/// hosts): the service spends the install token at its start, writes its settings and deletes the file.
/// </summary>
/// <param name="PrepareSan">False: the agent leaves the machine's SAN policy alone (a host agent reads no SAN LUNs).</param>
public sealed record PushedEnrollment(string Server, Guid ProxyId, string Token, IReadOnlyList<string> Pins, bool? PrepareSan);
