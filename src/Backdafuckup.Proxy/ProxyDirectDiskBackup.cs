using System.Net.Sockets;
using System.Security.Authentication;
using Backdafuckup.Core.Arrays;
using Backdafuckup.Core.DataMover;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Core.Repository;
using Backdafuckup.Core.Tls;
using Backdafuckup.DataMover;
using Backdafuckup.Lvhd;
using Backdafuckup.Nbd;
using Backdafuckup.Storage.Remote;
using Backdafuckup.Vhdx;

namespace Backdafuckup.Proxy;

/// <summary>
/// Disk backups on this proxy into a repository it holds (spec 2026-11-24-1246, stages 3 and 4): a disk the server had
/// the agent open (a hot-added snapshot disk), a disk on an array snapshot LUN open here (its VHD chain in an LVM SR, or
/// its VMDK in a VMFS6 datastore), the hypervisor's NBD export of the snapshot disk, which this proxy connects to
/// itself, or (on a Hyper-V host) a recovery checkpoint's frozen VHDX files. Only the restore point's index reference,
/// counters and checks go back to the server; the data never passes it.
/// </summary>
/// <param name="device">The agent's open device by handle (<see cref="ProxyAgentClient.Device"/>), or null.</param>
/// <param name="vmfs">The VMFS reader; null: disks on VMFS datastores are refused here (and read by the server).</param>
/// <param name="connectNbd">Connects to an NBD export (tests); default <see cref="NbdClient.ConnectAsync(NbdConnectOptions, CancellationToken)"/>.</param>
public sealed class ProxyDirectDiskBackup(
    Func<string, IOpenDevice?> device, Action<string>? log = null, IVmfsReader? vmfs = null, Func<NbdConnectOptions, CancellationToken, Task<NbdClient>>? connectNbd = null)
    : IDirectDiskBackup
{
    private readonly Dictionary<IOpenDevice, VolumeShare> _volumes = new(ReferenceEqualityComparer.Instance);
    private readonly Lock _lock = new();

    public bool ReadsSources => true;

    public async Task<ReadOnlyMemory<byte>> BackupAsync(
        DirectDiskRequest request, ReadOnlyMemory<byte> changes, IBackupRepository repository, IRepositoryWriter writer, IProgress<string> progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(repository);
        var reader = await OpenAsync(request, repository, cancellationToken).ConfigureAwait(false);
        await using (reader.ConfigureAwait(false))
        {
            return await HostedDiskBackup.RunAsync(request, changes, reader, repository, writer, progress, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>The disk as the request names it; <see cref="DirectSourceUnavailableException"/> when it cannot be read here (nothing is written then).</summary>
    private async Task<IDiskReader> OpenAsync(DirectDiskRequest request, IBackupRepository repository, CancellationToken cancellationToken)
    {
        if (request.Source is not { } source)
        {
            var open = Open(request.DeviceHandle);
            log?.Invoke($"Backing up {open.Device.Path} ({request.DiskKey}) directly into {repository.Info.Location}.");
            return new OpenDeviceReader(open, "hotadd-direct", owns: null);
        }

        return source.Kind switch
        {
            DirectSourceKinds.Lvhd => await OpenLvhdAsync(request, source, repository, cancellationToken).ConfigureAwait(false),
            DirectSourceKinds.Vmfs => await OpenVmfsAsync(request, source, repository, cancellationToken).ConfigureAwait(false),
            DirectSourceKinds.Nbd => await OpenNbdAsync(request, source, repository, cancellationToken).ConfigureAwait(false),
            DirectSourceKinds.HyperVVhdx => await OpenVhdxAsync(request, source, repository, cancellationToken).ConfigureAwait(false),
            _ => throw new DirectSourceUnavailableException($"This proxy agent does not read sources of kind '{source.Kind}'."),
        };
    }

    /// <summary>
    /// A Hyper-V checkpoint's frozen VHDX with its differencing parents on this host, read with our VHDX reader while the
    /// VM runs (spec 2026-12-13-2014, C), checked against what the checkpoint reported.
    /// </summary>
    private async Task<IDiskReader> OpenVhdxAsync(DirectDiskRequest request, DirectDiskSource source, IBackupRepository repository, CancellationToken cancellationToken)
    {
        var where = $"{source.Where ?? "this host"} ({Environment.MachineName})";
        var path = source.Path is { Length: > 0 } named ? named : throw new DirectSourceUnavailableException($"The request for disk {request.DiskKey} names no VHDX file.");
        if (!HyperV.VhdxDevices.IsVirtualDisk(path) || !System.IO.Path.IsPathFullyQualified(path))
        {
            throw new DirectSourceUnavailableException($"{path} (disk {request.DiskKey}) is not the full path of a VHDX file on {where}.");
        }

        VhdxChain chain;
        try
        {
            chain = await VhdxChain.OpenFilesAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or VhdxFormatException or InvalidDataException)
        {
            throw new DirectSourceUnavailableException($"The frozen file {path} of disk {request.DiskKey} cannot be read on {where}: {ex.Message}", ex);
        }

        var problem = chain.Capacity != request.CapacityBytes
            ? $"disk {request.DiskKey} is {request.CapacityBytes} bytes at the checkpoint, {path} on {where} {chain.Capacity}"
            : source.DiskId is { } id && id != chain.VirtualDiskId
                ? $"{path} on {where} is the virtual disk {chain.VirtualDiskId:D}, disk {request.DiskKey} the virtual disk {id:D}"
                : null;
        if (problem is not null)
        {
            await chain.DisposeAsync().ConfigureAwait(false);
            throw new DirectSourceUnavailableException(char.ToUpperInvariant(problem[0]) + problem[1..] + ".");
        }

        var parents = chain.Members.Count > 1 ? $" with its {chain.Members.Count - 1} parent file(s) ({string.Join(", ", chain.Members.Skip(1).Select(m => m.Name))})" : string.Empty;
        log?.Invoke($"Backing up disk {request.DiskKey} from {path}{parents} on {where} directly into {repository.Info.Location}.");
        return new Renamed(chain, "vhdx-direct", null);
    }

    private IOpenDevice Open(string? handle) =>
        device(handle ?? string.Empty) ?? throw new InvalidOperationException($"No disk is open under handle {handle} on this proxy (was it released?).");

    /// <summary>The disk's VHD chain in the SR's volume group on the LUN, checked against what XAPI reported (as the server did).</summary>
    private async Task<IDiskReader> OpenLvhdAsync(DirectDiskRequest request, DirectDiskSource source, IBackupRepository repository, CancellationToken cancellationToken)
    {
        var facts = source.Array ?? throw new InvalidDataException("An LVHD source names no chain.");
        var open = Open(source.Handle);
        var lun = new OpenDeviceReader(open, "lun", owns: null);
        VhdChainReader chain;
        try
        {
            chain = await LvhdSnapshot.OpenAsync(
                new DiskReaderBlockSource(lun), facts.StorageId, [.. facts.Chain.Select(m => new ExpectedVdi(m.Id, m.VirtualSize, m.PhysicalUtilisation))], cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is LvhdRefusedException or VhdFormatException or InvalidDataException or IOException && ex is not DirectSourceUnavailableException)
        {
            throw new DirectSourceUnavailableException($"The VHD chain of disk {request.DiskKey} cannot be read from {source.Where ?? open.Device.Path} on this proxy: {ex.Message}", ex);
        }

        if (chain.Capacity != request.CapacityBytes)
        {
            throw new DirectSourceUnavailableException($"Disk {request.DiskKey} is {request.CapacityBytes} bytes, its chain on {source.Where ?? open.Device.Path} {chain.Capacity}.");
        }

        log?.Invoke($"Backing up disk {request.DiskKey} from its VHD chain on {source.Where ?? open.Device.Path} ({open.Device.Path}) directly into {repository.Info.Location}.");
        return new Renamed(new LvhdDiskReader(chain, lun), "array-lvhd-direct", null);
    }

    /// <summary>The VMDK in the datastore on the LUN; the volume is opened once per LUN while disks of it are backed up.</summary>
    private async Task<IDiskReader> OpenVmfsAsync(DirectDiskRequest request, DirectDiskSource source, IBackupRepository repository, CancellationToken cancellationToken)
    {
        var facts = source.Array ?? throw new InvalidDataException("A VMFS source names no disk.");
        var reader = vmfs ?? throw new DirectSourceUnavailableException("This proxy agent has no VMFS reader.");
        var open = Open(source.Handle);
        var where = source.Where ?? open.Device.Path;
        var share = Acquire(open, reader, where);
        try
        {
            var volume = await share.Opening.WaitAsync(cancellationToken).ConfigureAwait(false);
            var path = facts.Chain[0].Id;
            var disk = await volume.OpenDiskAsync(path, cancellationToken).ConfigureAwait(false);
            if (disk.Capacity != request.CapacityBytes)
            {
                await disk.DisposeAsync().ConfigureAwait(false);
                throw new DirectSourceUnavailableException($"Disk {request.DiskKey} ({path}) is {request.CapacityBytes} bytes in vCenter, {disk.Capacity} on {where}.");
            }

            log?.Invoke($"Backing up disk {request.DiskKey} ({path}) from {where} ({open.Device.Path}, {volume.FormatVersion}) directly into {repository.Info.Location}.");
            return new Renamed(disk, "array-vmfs-direct", () => Release(open, share));
        }
        catch (Exception ex) when (ex is not DirectSourceUnavailableException and not OperationCanceledException)
        {
            Release(open, share);
            throw ex is VmfsRefusedException or IOException or InvalidDataException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException
                ? new DirectSourceUnavailableException($"Disk {request.DiskKey} cannot be read from the VMFS datastore on {where} on this proxy: {ex.Message}", ex)
                : ex;
        }
        catch
        {
            Release(open, share);
            throw;
        }
    }

    /// <summary>The platform's NBD export, connected from here: the endpoints in the order the server gave, the first that answers.</summary>
    private async Task<IDiskReader> OpenNbdAsync(DirectDiskRequest request, DirectDiskSource source, IBackupRepository repository, CancellationToken cancellationToken)
    {
        var endpoints = source.Endpoints is { Count: > 0 } list ? list : throw new DirectSourceUnavailableException("The request names no NBD endpoint.");
        var connect = connectNbd ?? NbdClient.ConnectAsync;
        var connections = Math.Clamp(source.Connections, 1, 16);
        var failures = new List<string>();
        foreach (var endpoint in endpoints)
        {
            var options = new NbdConnectOptions
            {
                Host = endpoint.Host,
                Port = endpoint.Port,
                ExportName = endpoint.ExportName,
                TlsMode = endpoint.PinnedKey is null ? NbdTlsMode.Disabled : NbdTlsMode.Required,
                TlsTargetHost = endpoint.TlsHost ?? endpoint.Host,
                ServerCertificateValidation = endpoint.PinnedKey is { } pin ? CertificatePinning.CreateValidator(TlsTrustMode.Pinned, [pin]) : null,
                MaxInFlight = Math.Max(1, source.MaxInFlightPerConnection),
            };
            NbdConnectionPool pool;
            try
            {
                pool = await NbdConnectionPool.CreateAsync(ct => connect(options, ct), connections, options.MaxInFlight, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or SocketException or AuthenticationException && !cancellationToken.IsCancellationRequested)
            {
                failures.Add($"{endpoint.Description}: {Reason(ex)}");
                continue;
            }

            if (pool.Size != request.CapacityBytes)
            {
                await pool.DisposeAsync().ConfigureAwait(false);
                throw new DirectSourceUnavailableException($"The NBD export at {endpoint.Description} has {pool.Size} bytes, the disk {request.CapacityBytes}.");
            }

            log?.Invoke($"Backing up disk {request.DiskKey} over NBD from {endpoint.Description} ({pool.OpenConnections} of {connections} connection(s)) directly into {repository.Info.Location}.");
            return new NbdReader(pool, connections * options.MaxInFlight);
        }

        throw new DirectSourceUnavailableException(
            $"None of the NBD endpoints the platform offers answers from this proxy ({Environment.MachineName}): {string.Join("; ", failures)}.");
    }

    private static string Reason(Exception ex) => ex switch
    {
        NbdException { InnerException: SocketException socket } => $"{socket.Message} ({socket.SocketErrorCode})",
        SocketException socket => $"{socket.Message} ({socket.SocketErrorCode})",
        AuthenticationException => $"the TLS handshake failed, the server's certificate is not the one the platform reported ({ex.Message})",
        _ => ex.Message,
    };

    private VolumeShare Acquire(IOpenDevice open, IVmfsReader reader, string where)
    {
        lock (_lock)
        {
            if (!_volumes.TryGetValue(open, out var share))
            {
                share = new VolumeShare(reader.OpenVolumeAsync(new OpenDeviceReader(open, "lun", owns: null), where, CancellationToken.None));
                _volumes[open] = share;
            }

            share.Users++;
            return share;
        }
    }

    private void Release(IOpenDevice open, VolumeShare share)
    {
        lock (_lock)
        {
            if (--share.Users > 0 || !_volumes.Remove(open))
            {
                return;
            }
        }

        _ = share.Opening.ContinueWith(
            t => t.IsCompletedSuccessfully ? t.Result.DisposeAsync().AsTask() : Task.CompletedTask, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
    }

    /// <summary>A VMFS datastore opened on a LUN, shared by the disks of it being backed up.</summary>
    private sealed class VolumeShare(Task<IVmfsVolume> opening)
    {
        public Task<IVmfsVolume> Opening { get; } = opening;

        public int Users { get; set; }
    }

    /// <summary>An open device as the pipeline's random-access reader (the device stays open: the server releases it).</summary>
    private sealed class OpenDeviceReader(IOpenDevice open, string transport, Action? owns) : IDiskReader
    {
        public long Capacity => open.Size;

        public string TransportName => transport;

        public int MaxRequestBytes => 8 << 20;

        public int MaxConcurrentRequests => 16;

        public ValueTask ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken) => open.ReadAsync(offset, destination, cancellationToken);

        public ValueTask DisposeAsync()
        {
            owns?.Invoke();
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>A reader under the name the restore point records ("array-lvhd-direct"); disposing it runs <paramref name="released"/> after.</summary>
    private sealed class Renamed(IDiskReader inner, string transport, Action? released) : IDiskReader
    {
        public long Capacity => inner.Capacity;

        public string TransportName => transport;

        public int MaxRequestBytes => inner.MaxRequestBytes;

        public int MaxConcurrentRequests => inner.MaxConcurrentRequests;

        public ValueTask ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken) => inner.ReadAsync(offset, destination, cancellationToken);

        public async ValueTask DisposeAsync()
        {
            try
            {
                await inner.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                released?.Invoke();
            }
        }
    }

    /// <summary>An NBD connection pool as the pipeline's reader.</summary>
    private sealed class NbdReader(NbdConnectionPool pool, int maxConcurrentRequests) : IDiskReader
    {
        public long Capacity => pool.Size;

        public string TransportName => "nbd-direct";

        public int MaxRequestBytes => pool.MaxPayload;

        public int MaxConcurrentRequests => Math.Max(1, maxConcurrentRequests);

        public ValueTask ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken) => pool.ReadAsync(offset, destination, cancellationToken);

        public ValueTask DisposeAsync() => pool.DisposeAsync();
    }
}
