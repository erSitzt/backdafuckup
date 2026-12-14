using Backdafuckup.Core.DataMover;

namespace Backdafuckup.Core.Proxies;

/// <summary>A connected backup proxy: who it is and where it runs (the SMBIOS UUID finds its VM in the hypervisor).</summary>
/// <param name="InitiatorName">The proxy's iSCSI initiator name (for the array's host object), if it has one.</param>
/// <param name="SanRefusal">Why the proxy offers no SAN access (its self-check), one reason per line, or null.</param>
/// <param name="Platform">Where the agent runs, <see cref="ProxyPlatforms"/> (null: an agent from before, Linux).</param>
/// <param name="Automatic">Whether automatic proxy selection may pick it; false: only jobs that name it use it.</param>
/// <param name="Interfaces">Its network interfaces as its agent reported them (null: an agent that does not report them).</param>
/// <param name="Addresses">Its addresses as its agent reported them.</param>
/// <param name="RemoteAddress">Its address as this server sees its control connection.</param>
/// <param name="ServerAddress">This server's address the proxy's control connection came in on.</param>
/// <param name="Managed">A managed proxy VM, which the server deployed: it is never chosen automatically, only handed out by its broker.</param>
public sealed record ProxyInfo(
    Guid Id, string Name, string? HostName, string? SmbiosUuid, string? BiosSerial, IReadOnlyList<string> Capabilities, string? InitiatorName = null, string? SanRefusal = null,
    string? Platform = null, bool Automatic = true, IReadOnlyList<HostInterface>? Interfaces = null, IReadOnlyList<string>? Addresses = null, string? RemoteAddress = null,
    string? ServerAddress = null, bool Managed = false)
{
    /// <summary>Whether a job or restore may use it: one with its own list when the list names it, one without when it is automatic.</summary>
    public bool UsableFor(IReadOnlyCollection<Guid>? allowed) => allowed is { Count: > 0 } ? allowed.Contains(Id) : Automatic;
}

/// <summary>What a proxy agent can do, as its hello names it.</summary>
public static class ProxyCapabilities
{
    /// <summary>Serves a disk hot-added to its VM (vSphere HotAdd): only a Linux agent in a VM.</summary>
    public const string HotAdd = "hotadd-v1";

    /// <summary>Serves opened devices as NBD over tunnels.</summary>
    public const string Nbd = "nbd-v1";

    /// <summary>Reads array snapshot LUNs presented to its host object (the SAN self-check passed).</summary>
    public const string San = "san-v1";

    /// <summary>Can serve the tape drives and changers of its machine when the console turns that on (a tape channel like a tape agent's).</summary>
    public const string Tape = "tape-v1";

    /// <summary>Can hold repositories on its machine and serve them to the server (spec 2026-11-24-1246).</summary>
    public const string Repository = "repository-v1";

    /// <summary>
    /// Runs on a Hyper-V host and drives it for the server: inventory, recovery checkpoints, RCT queries, reference
    /// points, VMs, and VHDX files opened for reading or writing (spec 2026-12-13-2014).
    /// </summary>
    public const string HyperV = "hyperv-v1";

    /// <summary>
    /// A Hyper-V host agent that backs up its host's checkpoint files itself (direct source kind
    /// <see cref="Repository.DirectSourceKinds.HyperVVhdx"/>): into a repository it holds, or, with
    /// <see cref="ProxyToProxy"/>, into another proxy's (spec 2026-12-13-2014, C).
    /// </summary>
    public const string HyperVVhdx = "hyperv-vhdx-v1";

    /// <summary>
    /// A Hyper-V host agent that reads a recovery checkpoint's guest state files (UEFI variables, vTPM) and restores them
    /// into a new VM, or imports the VM from them to keep its vTPM (spec 2026-12-14-1553, D): the operations
    /// <see cref="HyperV.HyperVOps.GuestState"/> to <see cref="HyperV.HyperVOps.DropStaging"/>.
    /// </summary>
    public const string HyperVGuestState = "hyperv-guest-state-v1";

    /// <summary>Can make a blank LUN of a target into a repository disk (iSCSI login at boot, file system, mount; spec 2026-11-24-1246, stage 2).</summary>
    public const string RepositoryDisks = "repository-disks-v1";

    /// <summary>
    /// Backs up disks it reads itself into a repository it holds: the disks of an array snapshot LUN open there (LVHD, VMFS)
    /// and the hypervisor's NBD exports (spec 2026-11-24-1246, stage 4).
    /// </summary>
    public const string DirectSources = "direct-sources-v1";

    /// <summary>
    /// Proxy to proxy (stage 5): backs up a disk it reads into a repository another proxy holds, through that proxy's data
    /// port (TCP 9556), and opens such a port while it holds repositories.
    /// </summary>
    public const string ProxyToProxy = "proxy-to-proxy-v1";

    /// <summary>Connects the targets of an iSCSI tape library itself, also at boot (a VTL or an iSCSI bridge), so they become its tape devices.</summary>
    public const string TapeIscsi = "tape-iscsi-v1";

    /// <summary>Copies restore points and SQL Server backups between two repositories it holds, on its machine (backup copy jobs, spec 2026-11-26-1108).</summary>
    public const string CopyLocal = "copy-local-v1";

    /// <summary>
    /// Copies between its repositories and another proxy's straight through that proxy's data port: it pushes chunks into
    /// an import another proxy lends, and lends its own imports (backup copy jobs, spec 2026-11-26-1108).
    /// </summary>
    public const string CopyPush = "copy-push-v1";

    /// <summary>
    /// Takes the chunks of a computer backup straight from the computer's agent on its data port (TCP 9556) into a
    /// repository it holds (spec 2026-12-03-1937).
    /// </summary>
    public const string AgentUpload = "agent-upload-v1";

    /// <summary>Holds repositories on S3-compatible object storage, which it reaches itself (spec 2026-11-27-0924).</summary>
    public const string RepositoryObjectStore = "repository-s3-v1";

    /// <summary>
    /// Holds encrypted repositories (spec 2026-12-09-2316): it creates and opens them with the repository key the server
    /// sends. An agent without it would create a repository unencrypted, so the server refuses to ask it.
    /// </summary>
    public const string RepositoryEncryption = "repository-encryption-v1";

    /// <summary>
    /// Holds repositories on object storage with S3 Object Lock (spec 2026-12-09-2316): it locks what it writes and keeps
    /// what is locked. An agent without it would write such a repository unlocked, so the server refuses to ask it.
    /// </summary>
    public const string RepositoryObjectLock = "repository-object-lock-v1";
}

/// <summary>Where a proxy agent runs: the .NET runtime identifier of its build.</summary>
public static class ProxyPlatforms
{
    public const string Linux = "linux-x64";

    public const string Windows = "win-x64";

    /// <summary>The platform a hello names; an agent from before the field is Linux.</summary>
    public static string Of(string? platform) => string.Equals(platform, Windows, StringComparison.OrdinalIgnoreCase) ? Windows : Linux;

    public static bool IsWindows(string? platform) => Of(platform) == Windows;

    /// <summary>The platform of this process.</summary>
    public static string Current => OperatingSystem.IsWindows() ? Windows : Linux;
}

/// <summary>
/// The backup proxies as a provider uses them: which are connected, and a disk the hypervisor attached to one of them
/// (HotAdd, or a LUN presented to it) opened for reading or writing.
/// </summary>
public interface IProxyPool
{
    IReadOnlyList<ProxyInfo> Connected();

    /// <summary>
    /// Waits until the proxy sees a disk with <paramref name="serial"/> (and <paramref name="sizeBytes"/>), and opens it.
    /// Read-only disks are also set read-only in the proxy's kernel.
    /// </summary>
    Task<IProxyDisk> AttachAsync(Guid proxyId, string serial, long sizeBytes, bool writable, CancellationToken cancellationToken);

    /// <summary>
    /// The proxy logs in to an array's iSCSI target at the portals (once) and rescans, so a snapshot LUN presented to its
    /// host object appears; then <see cref="AttachAsync"/> with the LUN's WWN as serial opens it.
    /// </summary>
    Task LoginIscsiAsync(Guid proxyId, IReadOnlyList<string> portals, string targetIqn, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This proxy pool has no SAN access.");

    /// <summary>
    /// Whether the proxy opens a TCP connection to each iSCSI portal, within seconds, without logging in; null when the
    /// proxy cannot say (not connected, an older agent).
    /// </summary>
    Task<ProxyIscsiReach?> ProbeIscsiAsync(Guid proxyId, IReadOnlyList<string> portals, CancellationToken cancellationToken) =>
        Task.FromResult<ProxyIscsiReach?>(null);

    /// <summary>
    /// The proxy asks its storage for added and removed LUNs, e.g. after snapshots were unpresented (Windows keeps a
    /// vanished disk until the next rescan; Linux has deleted it already).
    /// </summary>
    Task RescanAsync(Guid proxyId, CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>
    /// The iSCSI LUN under the proxy's repository disk that <paramref name="path"/> lies on, as the proxy last reported its
    /// disks (the target and its portals); null: not on such a disk, or not known.
    /// </summary>
    ProxyRepositoryLun? RepositoryLunOf(Guid proxyId, string path) => null;
}

/// <summary>The iSCSI LUN a repository disk of a proxy lies on: the disk's name, the target and the portals the proxy logs in to.</summary>
public sealed record ProxyRepositoryLun(string Disk, string TargetIqn, IReadOnlyList<string> Portals);

/// <summary>
/// The answer of <see cref="IProxyPool.ProbeIscsiAsync"/>: the portals that answered, the ones that did not (with why),
/// and the proxy's own IPv4 addresses ("192.0.2.91/24 (ens192)").
/// </summary>
public sealed record ProxyIscsiReach(IReadOnlyList<string> Reached, IReadOnlyList<string> Unreached, IReadOnlyList<string> Addresses);

/// <summary>Where a disk is open on a proxy: the proxy and its agent's handle (a repository on that proxy can read it there directly).</summary>
public sealed record ProxyDiskLocation(Guid ProxyId, string ProxyName, string Handle);

/// <summary>
/// A disk opened on a proxy. Disposing closes it and removes it from the proxy's kernel, which must happen before the
/// hypervisor detaches the disk.
/// </summary>
public interface IProxyDisk : IAsyncDisposable
{
    /// <summary>Where it is open (null: a pool that cannot say).</summary>
    ProxyDiskLocation? Location => null;

    /// <summary>"proxy p1 (host proxy01) /dev/sdb", for messages.</summary>
    string Description { get; }

    long SizeBytes { get; }

    /// <summary>Reads the disk over <paramref name="connections"/> NBD streams through the proxy's tunnels.</summary>
    Task<IDiskReader> OpenReaderAsync(int connections, int maxInFlightPerConnection, CancellationToken cancellationToken);

    /// <summary>Writes the disk (attached writable) over <paramref name="connections"/> NBD streams through the proxy's tunnels.</summary>
    Task<IDiskBlockWriter> OpenWriterAsync(int connections, int maxInFlightPerConnection, CancellationToken cancellationToken);
}
