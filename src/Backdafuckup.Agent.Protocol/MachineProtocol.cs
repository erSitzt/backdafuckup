using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Backdafuckup.Agent.Protocol;

/// <summary>
/// Backup of a whole computer by its agent ("hash first"; spec 2026-11-22-1608-computer-backup). The server sends
/// <see cref="AgentCommandKinds.MachineBackup"/> with the operation id; the agent then drives everything under
/// <see cref="Path"/>/{operation}, each request with its key:
/// </summary>
/// <remarks>
/// <list type="number">
/// <item><c>GET {op}</c>: the <see cref="MachineBackupRequest"/>.</item>
/// <item><c>POST {op}/snapshot</c>: the agent took the shadow copies and reports the <see cref="MachineSnapshotReport"/>
/// (or the failure).</item>
/// <item><c>POST {op}/next</c>: long poll for the next piece of work (<see cref="MachineNext"/>): a disk to read, wait, done or stop.</item>
/// <item><c>POST {op}/disks/{key}/offers</c>: a batch of chunk offers (<see cref="MachineWire.WriteOffers"/>); the answer lists
/// the chunks to upload (<see cref="MachineWire.ReadRequests"/>).</item>
/// <item><c>PUT {op}/disks/{key}/chunks</c>: requested chunks as stored records (<see cref="MachineWire.WriteChunk"/>).</item>
/// <item>Or, when <see cref="MachineNext.Direct"/> names the proxy that holds the repository (spec 2026-12-03-1937): the
/// records go to that proxy's data port; <c>POST {op}/disks/{key}/direct</c> says which address took them, or why none
/// did (<see cref="MachineDirectReport"/>), and <c>POST {op}/disks/{key}/stored</c> reports what the proxy stored
/// (<see cref="MachineWire.WriteStored"/>); its answer lists chunks to send again, through the server.</item>
/// <item><c>POST {op}/disks/{key}/end</c>: the disk is read (<see cref="MachineDiskEnd"/>).</item>
/// <item><c>POST {op}/finish</c>: the shadow copies are released (<see cref="MachineFinish"/>).</item>
/// </list>
/// The server answers 410 Gone once the operation is over (stopped, failed or timed out): the agent then aborts.
/// </remarks>
public static class MachineProtocol
{
    public const string Path = "api/agent/machine-backups";

    /// <summary>The agent backs up its computer (<see cref="AgentCommandKinds.MachineBackup"/>).</summary>
    public const string Capability = "machine-backup-v1";

    /// <summary>The agent sends a disk's chunks to the proxy that holds the repository when the server names it (<see cref="MachineNext.Direct"/>).</summary>
    public const string DirectCapability = "machine-direct-v1";

    /// <summary>
    /// The agent cuts, hashes and offers the content of the files of a folder backup itself and names the chunks in the tree
    /// stream (spec 2026-12-03-1937); the server says so by a chunk size in <see cref="MachineNext"/> for the tree.
    /// </summary>
    public const string TreeChunksCapability = "machine-tree-chunks-v1";

    /// <summary>
    /// The agent stamps the files of a folder backup with their file record (spec 2026-12-04-1144) and compares stamps, not
    /// only size and times; the server says so by <see cref="MachineNext.Stamps"/> and then serves previous trees as
    /// <c>BDFUPRV2</c> and takes the stream's stamped records.
    /// </summary>
    public const string TreeStampsCapability = "machine-tree-stamps-v1";

    /// <summary>
    /// The agent finds the known folders of every user profile wherever they are redirected (<see cref="MachineBackupRequest.KnownFolders"/>,
    /// spec 2026-12-08-1222), leaves out files that are only online (OneDrive) and reports them (<c>trees/{key}/left-out</c>).
    /// </summary>
    public const string KnownFoldersCapability = "machine-known-folders-v1";

    /// <summary>The known folders a folder backup can name, in the console's order.</summary>
    public static readonly IReadOnlyList<string> KnownFolderNames = new[] { "Desktop", "Documents", "Pictures", "Downloads", "Music", "Videos", "Favorites" };

    /// <summary>Format of the <see cref="MachineDescriptor"/> blob in a restore point.</summary>
    public const string DescriptorFormat = "machine-v1";

    /// <summary>The transport name of disks read this way.</summary>
    public const string Transport = "agent-vss";

    /// <summary>The reader of a folder backup's trees (the file tree sources' Reader).</summary>
    public const string TreeReader = "agent-vss-files";

    public static class NextActions
    {
        public const string Disk = "disk";

        /// <summary>Read the folders of a volume (<see cref="MachineNext.Tree"/>) file by file and PUT its tree stream.</summary>
        public const string Tree = "tree";
        public const string Wait = "wait";
        public const string Done = "done";
        public const string Stop = "stop";
    }

    public static class VolumeReads
    {
        /// <summary>From the volume's shadow copy.</summary>
        public const string Snapshot = "snapshot";

        /// <summary>From the disk while it runs (no shadow copy: partition table, gaps, MSR, a volume the provider refused).</summary>
        public const string Live = "live";

        /// <summary>Not read: its area is stored as zeros.</summary>
        public const string Skipped = "skipped";
    }
}

/// <summary>What to back up and how.</summary>
public sealed class MachineBackupRequest
{
    public Guid OperationId { get; set; }

    /// <summary>The computer's native id (<c>computer-…</c>), for messages.</summary>
    public string ComputerId { get; set; } = string.Empty;

    /// <summary>zstd level of the stored records (the repository's).</summary>
    public int CompressionLevel { get; set; }

    /// <summary>VSS_BT_COPY: leaves the backup history of other tools and SQL Server log chains untouched.</summary>
    public bool CopyOnly { get; set; } = true;

    /// <summary>Leave out disks on USB.</summary>
    public bool ExcludeUsbDisks { get; set; } = true;

    /// <summary>Read and hash at background priority.</summary>
    public bool LowPriority { get; set; }

    /// <summary>Upload limit in bytes per second (0: none).</summary>
    public long MaxBytesPerSecond { get; set; }

    /// <summary>
    /// A folder backup: these folders (absolute, e.g. <c>C:\Users</c>) file by file instead of the whole computer as disk
    /// images. Empty: the whole computer.
    /// </summary>
    public List<string> Folders { get; set; } = new List<string>();

    /// <summary>Names or paths left out of a folder backup (wildcards * and ?, e.g. <c>*.tmp</c> or <c>AppData\Local\Temp</c>).</summary>
    public List<string> ExcludeMasks { get; set; } = new List<string>();

    /// <summary>
    /// Names or paths of a folder backup read on every run, whatever their times and stamps say (masks as
    /// <see cref="ExcludeMasks"/>, e.g. <c>*.pst</c>); the loaded registry hives are read so without being named.
    /// </summary>
    public List<string> AlwaysReadMasks { get; set; } = new List<string>();

    /// <summary>
    /// A folder backup: these known folders (<see cref="MachineProtocol.KnownFolderNames"/>) of every user profile, wherever
    /// each profile keeps them (OneDrive included); they join <see cref="Folders"/>.
    /// </summary>
    public List<string> KnownFolders { get; set; } = new List<string>();

    /// <summary>Chunks per offer batch.</summary>
    public int OfferBatch { get; set; } = 64;

    /// <summary>Bytes per upload request at most.</summary>
    public int UploadBytes { get; set; } = 16 * 1024 * 1024;
}

/// <summary>The shadow copies are taken: what the computer looks like and how VSS went.</summary>
public sealed class MachineSnapshotReport
{
    public bool Success { get; set; }

    public string? Error { get; set; }

    public MachineDescriptor? Descriptor { get; set; }

    public List<MachineVssWriter> Writers { get; set; } = new List<MachineVssWriter>();

    public string? SnapshotSetId { get; set; }

    /// <summary>How long taking the shadow copies took.</summary>
    public int SnapshotMs { get; set; }

    public List<string> Warnings { get; set; } = new List<string>();

    /// <summary>A folder backup: the volumes whose folders are read file by file (no disks then).</summary>
    public List<MachineTree> Trees { get; set; } = new List<MachineTree>();

    /// <summary>A folder backup with known folders: where each profile keeps them.</summary>
    public List<MachineProfileFolders> KnownFolders { get; set; } = new List<MachineProfileFolders>();
}

/// <summary>The known folders of one user profile.</summary>
public sealed class MachineProfileFolders
{
    /// <summary>The profile's name: its folder's (<c>alice</c>).</summary>
    public string User { get; set; } = string.Empty;

    /// <summary>The profile folder (<c>C:\Users\alice</c>).</summary>
    public string Profile { get; set; } = string.Empty;

    /// <summary>Why the default folders are taken: its settings could not be read.</summary>
    public string? Note { get; set; }

    public List<MachineKnownFolder> Folders { get; set; } = new List<MachineKnownFolder>();
}

/// <summary>Where a profile keeps a known folder (<see cref="KnownFolderPlaces"/>).</summary>
public sealed class MachineKnownFolder
{
    /// <summary>One of <see cref="MachineProtocol.KnownFolderNames"/>.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>The folder as found (expanded); empty when it cannot be resolved.</summary>
    public string Path { get; set; } = string.Empty;

    public string Place { get; set; } = KnownFolderPlaces.Local;

    /// <summary>Why it is left out, for <see cref="KnownFolderPlaces.Share"/> and <see cref="KnownFolderPlaces.Unresolved"/>.</summary>
    public string? Note { get; set; }
}

/// <summary>Where a known folder is.</summary>
public static class KnownFolderPlaces
{
    /// <summary>On this computer; backed up.</summary>
    public const string Local = "local";

    /// <summary>In one of the profile's OneDrive folders on this computer; backed up (files only online are left out).</summary>
    public const string OneDrive = "onedrive";

    /// <summary>Redirected to a share: not on this computer, left out.</summary>
    public const string Share = "share";

    /// <summary>The profile does not have it.</summary>
    public const string Missing = "missing";

    /// <summary>Its location could not be read or expanded; left out.</summary>
    public const string Unresolved = "unresolved";
}

/// <summary>Files of a tree left out because their content is only online (OneDrive Files On-Demand): never downloaded.</summary>
public sealed class MachineTreeLeftOut
{
    public long OnlineOnlyFiles { get; set; }

    public long OnlineOnlyBytes { get; set; }

    /// <summary>Up to three of them, absolute (<c>C:\Users\alice\OneDrive - Contoso\Documents\big.pptx</c>).</summary>
    public List<string> Examples { get; set; } = new List<string>();
}

/// <summary>The folders of one volume in a folder backup.</summary>
public sealed class MachineTree
{
    /// <summary>The tree's key in the restore point: the drive letter (<c>C</c>), or the volume's GUID for a volume without one.</summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>For the console: <c>C:</c>.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>The folders on it, absolute as asked.</summary>
    public List<string> Folders { get; set; } = new List<string>();

    /// <summary>Bytes in use on the volume (an upper bound for the estimate).</summary>
    public long UsedBytes { get; set; }
}

public sealed class MachineVssWriter
{
    public string Name { get; set; } = string.Empty;

    public string? WriterId { get; set; }

    public string State { get; set; } = string.Empty;

    public string? Failure { get; set; }
}

/// <summary>The next piece of work for the agent (<see cref="MachineProtocol.NextActions"/>).</summary>
public sealed class MachineNext
{
    public string Action { get; set; } = MachineProtocol.NextActions.Wait;

    /// <summary>The disk key to read.</summary>
    public string? Disk { get; set; }

    /// <summary>The tree key to read (<see cref="MachineTree.Key"/>).</summary>
    public string? Tree { get; set; }

    /// <summary>The repository's chunk size for this disk: chunks are cut at its fixed offsets.</summary>
    public int ChunkSize { get; set; }

    /// <summary>A tree: the server takes stamped files (<see cref="MachineProtocol.TreeStampsCapability"/>).</summary>
    public bool Stamps { get; set; }

    public string? Reason { get; set; }

    /// <summary>The proxy that holds the repository takes this disk's chunks on its data port; null: send them to the server.</summary>
    public MachineDirect? Direct { get; set; }
}

/// <summary>Where to send a disk's chunks directly (spec 2026-12-03-1937): the proxy's data port, its TLS key and a one-time token.</summary>
public sealed class MachineDirect
{
    /// <summary>The proxy's name, for messages.</summary>
    public string ProxyName { get; set; } = string.Empty;

    /// <summary>host:port (IPv6 in brackets), the most likely reachable first (an address in one of this computer's subnets).</summary>
    public List<string> Endpoints { get; set; } = new List<string>();

    /// <summary>SHA-256 of the data port's TLS key (SubjectPublicKeyInfo, hex): nothing else is accepted.</summary>
    public string Pin { get; set; } = string.Empty;

    /// <summary>Lets one connection store chunk records into this restore point (claimed within minutes, void when the backup ends).</summary>
    public string Token { get; set; } = string.Empty;
}

/// <summary>How the agent sends a disk's chunks: the proxy address that took them, or why the proxy could not be reached.</summary>
public sealed class MachineDirectReport
{
    /// <summary>The address (host:port) that took the chunks.</summary>
    public string? Endpoint { get; set; }

    /// <summary>Why the chunks go through the server (from here on): each address tried and its error.</summary>
    public string? Failure { get; set; }
}

/// <summary>A chunk the proxy stored (or held already) for this disk, as its answer said.</summary>
public sealed class MachineStored
{
    public MachineStored(long chunk, byte[] id, bool stored, long storedBytes)
    {
        Chunk = chunk;
        Id = id;
        Stored = stored;
        StoredBytes = storedBytes;
    }

    public long Chunk { get; }

    public byte[] Id { get; }

    /// <summary>Stored now (false: the repository held it already).</summary>
    public bool Stored { get; }

    public long StoredBytes { get; }
}

/// <summary>A disk was read: the agent's counts and timings.</summary>
public sealed class MachineDiskEnd
{
    public long ReadBytes { get; set; }

    public double ReadSeconds { get; set; }

    public double HashSeconds { get; set; }

    public double CompressSeconds { get; set; }

    public long Chunks { get; set; }

    public long UploadedBytes { get; set; }
}

/// <summary>The backup is over on the agent: the VSS result.</summary>
public sealed class MachineFinish
{
    public bool Succeeded { get; set; }

    public string? Error { get; set; }

    public List<MachineVssWriter> Writers { get; set; } = new List<MachineVssWriter>();

    public string? BackupComponentsXml { get; set; }
}

/// <summary>
/// A computer as backed up (format <see cref="MachineProtocol.DescriptorFormat"/>): hardware, firmware, operating system,
/// disks with their partitions and volumes, network adapters and the drivers needed to boot. Restores (as a VM, to bare
/// metal) read it.
/// </summary>
public sealed class MachineDescriptor
{
    public int Version { get; set; } = 1;

    public string HostName { get; set; } = string.Empty;

    public string? Domain { get; set; }

    public MachineHardware Hardware { get; set; } = new MachineHardware();

    /// <summary>"uefi" or "bios".</summary>
    public string Firmware { get; set; } = "bios";

    public bool SecureBoot { get; set; }

    public MachineOs Os { get; set; } = new MachineOs();

    public int LogicalProcessors { get; set; }

    public long MemoryBytes { get; set; }

    public List<MachineDisk> Disks { get; set; } = new List<MachineDisk>();

    public List<MachineNic> Nics { get; set; } = new List<MachineNic>();

    /// <summary>Storage and network drivers the computer boots with.</summary>
    public List<MachineDriver> BootDrivers { get; set; } = new List<MachineDriver>();

    /// <summary>Where Windows RE lives (<c>reagentc /info</c>).</summary>
    public string? WinRePath { get; set; }
}

public sealed class MachineHardware
{
    public string? Manufacturer { get; set; }

    public string? Model { get; set; }

    public string? SerialNumber { get; set; }

    public string? SmbiosUuid { get; set; }

    /// <summary>The computer is a VM itself (a hypervisor we do not back up directly).</summary>
    public bool IsVirtual { get; set; }
}

public sealed class MachineOs
{
    public string Family { get; set; } = "windows";

    public string? Name { get; set; }

    public string? Version { get; set; }

    public string? Build { get; set; }

    /// <summary><c>Win32_OperatingSystem.ProductType</c>: 1 workstation, 2 domain controller, 3 server.</summary>
    public int ProductType { get; set; }

    public string? Architecture { get; set; }

    public string? SystemRoot { get; set; }
}

public sealed class MachineDisk
{
    /// <summary>Stable across boots: <c>gpt-{disk guid}</c>, <c>mbr-{signature}</c> or <c>serial-{serial}</c>.</summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>The disk number at backup time (<c>PhysicalDriveN</c>; changes between boots).</summary>
    public int Number { get; set; }

    public string? Model { get; set; }

    public string? Serial { get; set; }

    public string? BusType { get; set; }

    public long SizeBytes { get; set; }

    public int LogicalSectorSize { get; set; } = 512;

    public int PhysicalSectorSize { get; set; } = 512;

    /// <summary>"gpt", "mbr" or "raw".</summary>
    public string PartitionStyle { get; set; } = "raw";

    /// <summary>The GPT disk GUID or the MBR signature (hex).</summary>
    public string? DiskId { get; set; }

    public bool IsBoot { get; set; }

    public bool IsSystem { get; set; }

    /// <summary>Why the disk is not backed up (USB, dynamic, Storage Spaces …); null: backed up.</summary>
    public string? Skipped { get; set; }

    public List<MachinePartition> Partitions { get; set; } = new List<MachinePartition>();
}

public sealed class MachinePartition
{
    public int Number { get; set; }

    public long Offset { get; set; }

    public long Length { get; set; }

    /// <summary>GPT partition type GUID, or the MBR partition type as two hex digits.</summary>
    public string Type { get; set; } = string.Empty;

    /// <summary>GPT partition GUID.</summary>
    public string? Guid { get; set; }

    public string? Name { get; set; }

    /// <summary>GPT attributes.</summary>
    public ulong Attributes { get; set; }

    /// <summary>MBR: the active (boot) partition.</summary>
    public bool Active { get; set; }

    public MachineVolume? Volume { get; set; }
}

public sealed class MachineVolume
{
    /// <summary><c>\\?\Volume{…}\</c>.</summary>
    public string Path { get; set; } = string.Empty;

    public List<string> MountPoints { get; set; } = new List<string>();

    public string? FileSystem { get; set; }

    public string? Label { get; set; }

    public int ClusterSize { get; set; }

    public long UsedBytes { get; set; }

    /// <summary>"off", "on" (read decrypted from the shadow copy) or "locked" (read as it lies on the disk).</summary>
    public string? BitLocker { get; set; }

    public bool IsBoot { get; set; }

    public bool IsSystem { get; set; }

    /// <summary>One of <see cref="MachineProtocol.VolumeReads"/>.</summary>
    public string Read { get; set; } = MachineProtocol.VolumeReads.Snapshot;

    public string? Note { get; set; }

    /// <summary>
    /// FAT and exFAT volumes read from a shadow copy with their bitmap of clusters in use: the byte offset of the data area,
    /// where that bitmap starts. Agents before 2026-12-15 did not set it: they laid the bitmap over the volume from its
    /// start, so part of the volume's data (on an EFI system partition, boot files) came into the backup as zeros.
    /// </summary>
    public long? DataAreaOffset { get; set; }
}

public sealed class MachineNic
{
    public string? Name { get; set; }

    public string? Mac { get; set; }

    public List<string> Addresses { get; set; } = new List<string>();

    public bool Dhcp { get; set; }

    public List<string> Gateways { get; set; } = new List<string>();

    public List<string> DnsServers { get; set; } = new List<string>();

    public string? Driver { get; set; }

    /// <summary>The link speed in bits per second, when the card reports one (for the data path view).</summary>
    public long? SpeedBitsPerSecond { get; set; }
}

public sealed class MachineDriver
{
    public string Service { get; set; } = string.Empty;

    /// <summary>"storage" or "net".</summary>
    public string Class { get; set; } = string.Empty;

    public string? Inf { get; set; }

    public List<string> HardwareIds { get; set; } = new List<string>();
}

/// <summary>A chunk the agent read and hashed (the wire form of the server's chunk offer).</summary>
/// <param name="Id">SHA-256 of the chunk's content; null for <paramref name="Count"/> all-zero chunks from <paramref name="Chunk"/> on.</param>
public sealed class MachineOffer
{
    public MachineOffer(long chunk, byte[]? id, int count, long readBytes)
    {
        Chunk = chunk;
        Id = id;
        Count = count;
        ReadBytes = readBytes;
    }

    public long Chunk { get; }

    public byte[]? Id { get; }

    public int Count { get; }

    public long ReadBytes { get; }
}

/// <summary>A disk could not be read on the agent.</summary>
public sealed class MachineError
{
    public string Error { get; set; } = string.Empty;
}

/// <summary>The binary records of the protocol (little-endian; magic first): offers, requests and chunk uploads.</summary>
public static class MachineWire
{
    public const string ContentType = "application/octet-stream";

    private static readonly byte[] OffersMagic = Encoding.ASCII.GetBytes("BDFO");
    private static readonly byte[] RequestsMagic = Encoding.ASCII.GetBytes("BDFN");
    private static readonly byte[] ChunksMagic = Encoding.ASCII.GetBytes("BDFC");
    private static readonly byte[] StoredMagic = Encoding.ASCII.GetBytes("BDFS");

    /// <summary>What the proxy stored since the last report, and the time the agent spent sending it.</summary>
    public static byte[] WriteStored(IReadOnlyList<MachineStored> stored, double uploadSeconds)
    {
        using var memory = new MemoryStream();
        using (var writer = new BinaryWriter(memory))
        {
            writer.Write(StoredMagic);
            writer.Write(stored.Count);
            writer.Write(uploadSeconds);
            foreach (var chunk in stored)
            {
                if (chunk.Id.Length != 32)
                {
                    throw new ArgumentException("A chunk id has 32 bytes.");
                }

                writer.Write(chunk.Chunk);
                writer.Write(chunk.Id);
                writer.Write(chunk.Stored ? (byte)1 : (byte)0);
                writer.Write(chunk.StoredBytes);
            }
        }

        return memory.ToArray();
    }

    public static (List<MachineStored> Stored, double UploadSeconds) ReadStored(byte[] body)
    {
        using var reader = new BinaryReader(new MemoryStream(body));
        Expect(reader, StoredMagic, "stored chunks");
        var count = reader.ReadInt32();
        if (count < 0 || count > 1_000_000)
        {
            throw new InvalidDataException($"A report of {count} stored chunks is not accepted.");
        }

        var seconds = reader.ReadDouble();
        var stored = new List<MachineStored>(count);
        for (var i = 0; i < count; i++)
        {
            stored.Add(new MachineStored(reader.ReadInt64(), reader.ReadBytes(32), reader.ReadByte() != 0, reader.ReadInt64()));
        }

        return (stored, seconds);
    }

    public static byte[] WriteOffers(IReadOnlyList<MachineOffer> offers)
    {
        using var memory = new MemoryStream();
        using (var writer = new BinaryWriter(memory))
        {
            writer.Write(OffersMagic);
            writer.Write(offers.Count);
            foreach (var offer in offers)
            {
                writer.Write(offer.Chunk);
                if (offer.Id is null)
                {
                    writer.Write((byte)1);
                    writer.Write(offer.Count);
                }
                else
                {
                    if (offer.Id.Length != 32)
                    {
                        throw new ArgumentException("A chunk id has 32 bytes.");
                    }

                    writer.Write((byte)0);
                    writer.Write(offer.Id);
                }

                writer.Write(offer.ReadBytes);
            }
        }

        return memory.ToArray();
    }

    public static List<MachineOffer> ReadOffers(byte[] body)
    {
        using var reader = new BinaryReader(new MemoryStream(body));
        Expect(reader, OffersMagic, "offers");
        var count = reader.ReadInt32();
        if (count < 0 || count > 100_000)
        {
            throw new InvalidDataException($"An offer batch of {count} chunks is not accepted.");
        }

        var offers = new List<MachineOffer>(count);
        for (var i = 0; i < count; i++)
        {
            var chunk = reader.ReadInt64();
            var kind = reader.ReadByte();
            byte[]? id = null;
            var run = 1;
            switch (kind)
            {
                case 0:
                    id = reader.ReadBytes(32);
                    break;
                case 1:
                    run = reader.ReadInt32();
                    break;
                default:
                    throw new InvalidDataException($"Unknown offer kind {kind}.");
            }

            offers.Add(new MachineOffer(chunk, id, run, reader.ReadInt64()));
        }

        return offers;
    }

    /// <summary>The chunks to upload: (chunk, audit).</summary>
    public static byte[] WriteRequests(IReadOnlyList<KeyValuePair<long, bool>> requests)
    {
        using var memory = new MemoryStream();
        using (var writer = new BinaryWriter(memory))
        {
            writer.Write(RequestsMagic);
            writer.Write(requests.Count);
            foreach (var request in requests)
            {
                writer.Write(request.Key);
                writer.Write(request.Value ? (byte)1 : (byte)0);
            }
        }

        return memory.ToArray();
    }

    public static List<KeyValuePair<long, bool>> ReadRequests(byte[] body)
    {
        using var reader = new BinaryReader(new MemoryStream(body));
        Expect(reader, RequestsMagic, "requests");
        var count = reader.ReadInt32();
        var requests = new List<KeyValuePair<long, bool>>(Math.Max(0, count));
        for (var i = 0; i < count; i++)
        {
            requests.Add(new KeyValuePair<long, bool>(reader.ReadInt64(), reader.ReadByte() != 0));
        }

        return requests;
    }

    /// <summary>Starts an upload body.</summary>
    public static void WriteChunksHeader(Stream stream) => stream.Write(ChunksMagic, 0, ChunksMagic.Length);

    /// <summary>One chunk of an upload: its index, id and stored record (<c>BDCK</c>).</summary>
    public static void WriteChunk(Stream stream, long chunk, byte[] id, byte[] record, int recordLength)
    {
        var header = new byte[8 + 32 + 4];
        BitConverter.GetBytes(chunk).CopyTo(header, 0);
        Buffer.BlockCopy(id, 0, header, 8, 32);
        BitConverter.GetBytes(recordLength).CopyTo(header, 40);
        if (!BitConverter.IsLittleEndian)
        {
            throw new PlatformNotSupportedException("The protocol is little-endian.");
        }

        stream.Write(header, 0, header.Length);
        stream.Write(record, 0, recordLength);
    }

    /// <summary>Reads the chunks of an upload body; <paramref name="maxRecord"/> bounds a record's length.</summary>
    public static IEnumerable<(long Chunk, byte[] Id, byte[] Record)> ReadChunks(Stream stream, int maxRecord)
    {
        var magic = ReadExactly(stream, 4) ?? throw new InvalidDataException("An empty upload.");
        if (!Same(magic, ChunksMagic))
        {
            throw new InvalidDataException("Not a chunk upload (magic).");
        }

        while (true)
        {
            var header = ReadExactly(stream, 44);
            if (header is null)
            {
                yield break;
            }

            var chunk = BitConverter.ToInt64(header, 0);
            var id = new byte[32];
            Buffer.BlockCopy(header, 8, id, 0, 32);
            var length = BitConverter.ToInt32(header, 40);
            if (length <= 0 || length > maxRecord)
            {
                throw new InvalidDataException($"Chunk {chunk}: a record of {length} bytes is not accepted.");
            }

            var record = ReadExactly(stream, length) ?? throw new InvalidDataException($"Chunk {chunk}: the upload ends inside its record.");
            yield return (chunk, id, record);
        }
    }

    private static byte[]? ReadExactly(Stream stream, int length)
    {
        var buffer = new byte[length];
        var read = 0;
        while (read < length)
        {
            var n = stream.Read(buffer, read, length - read);
            if (n == 0)
            {
                return read == 0 ? null : throw new InvalidDataException("The upload ends inside a record header.");
            }

            read += n;
        }

        return buffer;
    }

    private static void Expect(BinaryReader reader, byte[] magic, string what)
    {
        if (!Same(reader.ReadBytes(4), magic))
        {
            throw new InvalidDataException($"Not a {what} record (magic).");
        }
    }

    private static bool Same(byte[] a, byte[] b)
    {
        if (a.Length != b.Length)
        {
            return false;
        }

        for (var i = 0; i < a.Length; i++)
        {
            if (a[i] != b[i])
            {
                return false;
            }
        }

        return true;
    }
}
