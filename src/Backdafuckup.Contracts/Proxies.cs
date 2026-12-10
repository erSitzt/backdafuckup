namespace Backdafuckup.Contracts;

/// <summary>
/// A backup proxy: the Linux agent (vSphere HotAdd in a VM, SAN reads) or the Windows agent on a physical server (SAN reads).
/// <c>Platform</c> is "linux-x64" or "win-x64" (null: it never connected).
/// </summary>
/// <param name="Enrolled">The agent exchanged its install token for its key.</param>
/// <param name="InstallTokenExpiresUtc">Until when the install command works (null once enrolled).</param>
/// <param name="InitiatorName">The proxy machine's iSCSI initiator name: its array host object must list it.</param>
/// <param name="SanRefusal">Why the proxy offers no SAN access (its self-check), or null.</param>
/// <param name="TapeEnabled">The console lets the proxy serve its tape drives and changers (off by default).</param>
/// <param name="TapeConnected">Its tape channel is connected (tape on, and the agent can do it).</param>
/// <param name="ManagedConnectionId">A managed proxy VM: the vCenter connection that deployed it and removes it; null for one set up by hand.</param>
/// <param name="ManagedState">A managed proxy VM's state: deploying, starting, ready or removing.</param>
public sealed record ProxyDto(
    Guid Id,
    string Name,
    bool Online,
    bool Enrolled,
    string? HostName,
    string? Version,
    string? SmbiosUuid,
    IReadOnlyList<string> Addresses,
    IReadOnlyList<string> Capabilities,
    int Devices,
    DateTimeOffset? LastSeenUtc,
    string? LastAddress,
    DateTimeOffset CreatedUtc,
    DateTimeOffset? InstallTokenExpiresUtc,
    string? InitiatorName = null,
    string? SanRefusal = null,
    string? Platform = null,
    bool TapeEnabled = false,
    bool TapeConnected = false,
    bool RepositoryDisksEnabled = false,
    IReadOnlyList<ProxyRepositoryDiskDto>? RepositoryDisks = null,
    bool ExcludeFromAutomatic = false,
    Guid? ManagedConnectionId = null,
    string? ManagedState = null);

public sealed record CreateProxyDto(string Name);

/// <summary>Tape on or off for a proxy: on, its machine's tape devices can be scanned and used like a tape agent's.</summary>
public sealed record SetProxyTapeDto(bool Enabled);

/// <summary>Whether the proxy may prepare repository disks (log in to a target, partition, format and mount a blank LUN); off by default.</summary>
public sealed record SetProxyRepositoryDisksDto(bool Enabled);

/// <summary>Whether jobs and restores that choose their proxies automatically leave the proxy out (it serves only those that name it).</summary>
public sealed record SetProxyAutomaticDto(bool ExcludeFromAutomatic);

/// <summary>A repository disk of a proxy: a LUN with one file system, mounted at <paramref name="MountPath"/> for repositories.</summary>
/// <param name="Problem">Why it cannot be used now (not mounted, another file system there, no answer), or null.</param>
/// <param name="Portals">The target's portals the proxy logs in to; null when its agent does not say.</param>
public sealed record ProxyRepositoryDiskDto(
    string Name, string Serial, string TargetIqn, string MountPath, string FileSystem, bool Mounted, long TotalBytes, long FreeBytes, string? Problem,
    IReadOnlyList<string>? Portals = null);

/// <summary>A LUN of the target as the proxy sees it; <paramref name="Refusal"/> says why it cannot become a repository disk.</summary>
public sealed record ProxyDiskCandidateDto(string Device, string? Serial, long SizeBytes, string? Model, string? Refusal);

/// <summary>The target whose LUNs to list: its IQN and portal(s) ("address" or "address:port").</summary>
public sealed record ScanProxyDisksDto(string TargetIqn, IReadOnlyList<string> Portals);

/// <summary>Make a LUN (as the scan showed it) a repository disk, or only show what that would do.</summary>
/// <param name="ConfirmSerial">The last 6 characters of the LUN's serial, typed by the admin; needed unless <paramref name="DryRun"/>.</param>
public sealed record PrepareProxyDiskDto(string Name, string TargetIqn, IReadOnlyList<string> Portals, string Serial, long SizeBytes, bool DryRun, string? ConfirmSerial = null);

/// <summary>What preparing (or the dry run) did, line by line; the last line has the reason when it did not work.</summary>
public sealed record PrepareProxyDiskResultDto(bool Succeeded, IReadOnlyList<string> Output, ProxyRepositoryDiskDto? Disk);

/// <summary>The portal of an iSCSI tape library (address, or address:port) whose targets the proxy lists.</summary>
public sealed record ProxyTapeIscsiDiscoverDto(string Portal);

/// <summary>Connect (or disconnect) these targets of an iSCSI tape library on the proxy, or only show how.</summary>
public sealed record ProxyTapeIscsiDto(string Portal, IReadOnlyList<string> Targets, bool DryRun);

/// <summary>A target of an iSCSI tape library: whether the proxy has a session to it, and whether it logs in at boot.</summary>
public sealed record ProxyTapeIscsiTargetDto(string Iqn, bool LoggedIn, bool AtBoot);

/// <summary>What connecting or disconnecting did (or would do), line by line, and the portal's targets afterwards.</summary>
public sealed record ProxyTapeIscsiResultDto(bool Succeeded, IReadOnlyList<string> Output, IReadOnlyList<ProxyTapeIscsiTargetDto> Targets);

/// <summary>Take a repository disk out of use (or with <paramref name="DryRun"/> only list how); confirmed by typing the disk's name.</summary>
public sealed record RemoveProxyDiskDto(bool DryRun, string? ConfirmName = null);

/// <summary>The proxy agent the server offers for download (built by scripts/build-proxy.sh); empty if it has none.</summary>
public sealed record ProxyPackageDto(string? Version, IReadOnlyList<ProxyPackageFileDto> Files);

public sealed record ProxyPackageFileDto(string Name, long SizeBytes);

/// <summary>A new proxy, or a renewed install token: the token is shown only here.</summary>
/// <param name="Command">What to run on the proxy machine (as root) with the agent installed.</param>
/// <param name="Command">The enroll command, for installing by hand.</param>
/// <param name="InstallCommand">One line to paste on a Linux proxy as root (<c>curl … | sudo bash</c>); null without an agent package.</param>
/// <param name="InstallScript">The same installer as a script file; null without an agent package.</param>
/// <param name="WindowsInstallCommand">One line to paste in a PowerShell started as administrator on a Windows server; null without the Windows agent.</param>
/// <param name="WindowsInstallScript">The same as a .ps1 file; null without the Windows agent.</param>
/// <param name="WindowsCommand">The install command for the downloaded <c>backdafuckup-proxy.exe</c>, by hand.</param>
public sealed record ProxyInstallDto(
    ProxyDto Proxy, string InstallToken, string Command, string? InstallCommand = null, string? InstallScript = null, string? WindowsInstallCommand = null,
    string? WindowsInstallScript = null, string? WindowsCommand = null);

/// <summary>The agent's enrollment: its one-time install token for its own key.</summary>
public sealed record EnrollProxyRequestDto(Guid ProxyId, string Token, string? HostName);

public sealed record EnrollProxyResponseDto(string AgentKey);
