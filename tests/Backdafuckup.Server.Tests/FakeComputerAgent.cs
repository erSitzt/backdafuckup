using System.Security.Cryptography;
using Backdafuckup.Agent.Core;
using Backdafuckup.Agent.Core.Machine;
using Backdafuckup.Agent.Protocol;
using Backdafuckup.Server.Agents;
using Microsoft.Extensions.DependencyInjection;

namespace Backdafuckup.Server.Tests;

/// <summary>
/// The agent of a physical computer with disks in memory: enrolls outside any connected hypervisor (so it becomes a
/// computer of its own) and runs the real agent code (<see cref="MachineBackupRunner"/>) over HTTP against the server, on a
/// platform in memory. Each disk has a partition table area read "live" and a volume read from its "shadow copy", whose
/// free clusters (listed in <see cref="FreeRanges"/>) hold garbage that must come back as zeros.
/// </summary>
internal sealed class FakeComputerAgent : IAsyncDisposable
{
    private readonly IServiceProvider _services;
    private readonly HttpClient _http;
    private readonly string _logPath;
    private readonly CancellationTokenSource _stop = new();
    private readonly List<Task> _work = [];
    private CancellationTokenSource? _poll;
    private Task? _loop;

    public FakeComputerAgent(IServiceProvider services, HttpClient http, string logPath, string hostName = "PC-07")
    {
        _services = services;
        _http = http;
        _logPath = logPath;
        HostName = hostName;
        Platform = new MemoryPlatform(this);
    }

    public string HostName { get; }

    public string MachineGuid { get; init; } = Guid.NewGuid().ToString("D");

    /// <summary>The computer's memory as its facts say (an instant recovery's swap file is as big).</summary>
    public long MemoryBytes { get; init; } = 16L << 30;

    public Guid AgentId { get; private set; }

    public MemoryPlatform Platform { get; }

    /// <summary>The disks by key.</summary>
    public Dictionary<string, byte[]> Disks { get; } = new(StringComparer.Ordinal);

    /// <summary>Free clusters per disk (offset, length; 4 KiB aligned, inside the volume): their content is not backed up.</summary>
    public Dictionary<string, List<(long Offset, long Length)>> FreeRanges { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// The files of a folder backup by absolute path (<c>C:\Users\Alice\a.txt</c>): content, last write and change time
    /// (ns since 1970), file id. Folders exist through the files in them.
    /// </summary>
    public Dictionary<string, (byte[] Content, long MtimeNs, long CtimeNs, ulong FileId)> Files { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The partitions (with their volumes) the descriptor lists per disk; none when not set.</summary>
    public Dictionary<string, List<MachinePartition>> Partitions { get; } = new(StringComparer.Ordinal);

    /// <summary>Chunks the server asked for per run (index 0: the first backup), and how many of them only for an audit.</summary>
    public List<(int Requested, int Audits)> Requests { get; } = [];

    public MachineBackupRequest? LastRequest { get; private set; }

    /// <summary>The agent sends chunks straight to the repository's proxy when the server names it (an older agent cannot).</summary>
    public bool SendsDirectly { get; init; } = true;

    /// <summary>The agent cuts, offers and stores the content of a folder backup itself (an older agent sends it as pieces).</summary>
    public bool CutsTreeChunks { get; init; } = true;

    /// <summary>The agent stamps the files of a folder backup (an older agent compares size and times only); takes effect on the next check-in.</summary>
    public bool StampsFiles
    {
        get;
        set
        {
            field = value;
            if (AgentId != Guid.Empty)
            {
                Announce();
            }
        }
    } = true;

    /// <summary>
    /// A file's change journal number by absolute path (0 when not set): its stamp follows it, as an NTFS file record's
    /// digest follows the number the file system keeps in it. Content changed with the same size and times needs a new one.
    /// </summary>
    public Dictionary<string, long> Usns { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The stamp kind the volumes report ("" for a file system without file records).</summary>
    public string StampKind { get; set; } = FolderStamps.NtfsRecord;

    /// <summary>The volumes' identity for the stamps (another one makes the next run read every file once).</summary>
    public string StampIdentity { get; set; } = "0123456789ABCDEF/00000000000000AA";

    /// <summary>The agent finds the known folders of the user profiles (an older agent cannot).</summary>
    public bool FindsKnownFolders { get; init; } = true;

    /// <summary>The user profiles with all their known folders, as the agent finds them on the computer.</summary>
    public List<MachineProfileFolders> Profiles { get; } = [];

    /// <summary>Files whose content is only online (cloud placeholders), by absolute path: the agent never reads them.</summary>
    public HashSet<string> OnlineOnly { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The addresses the agent reports for the computer.</summary>
    public IReadOnlyList<string> Addresses { get; init; } = ["10.0.0.77"];

    /// <summary>The loaded registry hives (absolute paths), as the system's hive list names them.</summary>
    public List<string> LoadedHives { get; } = [];

    /// <summary>When set, taking the snapshot fails with this message (a computer that is on but cannot be backed up).</summary>
    public string? SnapshotFails { get; set; }

    /// <summary>Chunk records sent through the server (its chunk uploads), over all runs.</summary>
    public int ChunksThroughServer => Volatile.Read(ref _chunksThroughServer);

    private int _chunksThroughServer;

    /// <summary>The disk as the backup must hold it: free clusters as zeros.</summary>
    public byte[] Expected(string key)
    {
        var image = (byte[])Disks[key].Clone();
        foreach (var (offset, length) in FreeRanges.GetValueOrDefault(key) ?? [])
        {
            image.AsSpan((int)offset, (int)length).Clear();
        }

        return image;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var settings = _services.GetRequiredService<AgentSettingsStore>();
        var agents = _services.GetRequiredService<AgentService>();
        var enrolled = await agents.EnrollAsync(
            new AgentEnrollRequest
            {
                EnrollmentSecret = await settings.GetEnrollmentSecretAsync(cancellationToken),
                Host = new AgentHostInfo
                {
                    HostName = HostName,
                    BiosSerial = "CZC1234ABC",
                    SmbiosUuid = "4c4c4544-0042-3510-8051-b4c04f4d3533",
                    MachineGuid = MachineGuid,
                    DomainRole = 1,
                    Build = AgentProtocol.BuildNet10,
                    AgentVersion = "test",
                    OsName = "Windows 11 Pro",
                    IpAddresses = [.. Addresses],
                    VssProvider = "registered",
                },
            },
            Addresses[0],
            cancellationToken) ?? throw new InvalidOperationException("Enrollment failed.");
        AgentId = enrolled.AgentId;
        _http.DefaultRequestHeaders.Add(AgentProtocol.KeyHeader, enrolled.AgentKey);
        Announce();
        ResumePolling();
    }

    private void Announce() =>
        _services.GetRequiredService<AgentRegistry>().SetCapabilities(AgentId, [
            MachineProtocol.Capability, .. SendsDirectly ? [MachineProtocol.DirectCapability] : Array.Empty<string>(),
            .. CutsTreeChunks ? [MachineProtocol.TreeChunksCapability] : Array.Empty<string>(),
            .. StampsFiles ? [MachineProtocol.TreeStampsCapability] : Array.Empty<string>(),
            .. FindsKnownFolders ? [MachineProtocol.KnownFoldersCapability] : Array.Empty<string>()]);

    /// <summary>The computer is switched off right after it reported: it stays "online" for the online window, but takes no command.</summary>
    public async Task StopPollingAsync()
    {
        await _poll!.CancelAsync();
        await _loop!;
    }

    /// <summary>The computer is on: the agent polls for commands.</summary>
    public void ResumePolling()
    {
        var registry = _services.GetRequiredService<AgentRegistry>();
        _poll = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        var poll = _poll.Token;
        _loop = Task.Run(async () =>
        {
            while (!poll.IsCancellationRequested)
            {
                AgentCommand? command;
                try
                {
                    command = await registry.NextCommandAsync(AgentId, TimeSpan.FromSeconds(1), poll);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                if (command is null)
                {
                    continue;
                }

                registry.Complete(AgentId, new AgentCommandResult { CommandId = command.Id, Success = true });
                if (command.Kind == AgentCommandKinds.MachineBackup)
                {
                    var runner = new MachineBackupRunner(new HttpClient(new CountingHandler(this, _http)) { BaseAddress = _http.BaseAddress }, command.OperationId, Platform, new AgentLog(_logPath));
                    lock (_work)
                    {
                        Requests.Add((0, 0));
                        _work.Add(Task.Run(() => runner.RunAsync(_stop.Token)));
                    }
                }
            }
        });
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        if (_loop is not null)
        {
            await _loop;
        }

        Task[] work;
        lock (_work)
        {
            work = [.. _work];
        }

        await Task.WhenAll(work);
        _stop.Dispose();
    }

    /// <summary>Counts the chunks the server asks for (and the audits among them) from its answers to the offers.</summary>
    private sealed class CountingHandler(FakeComputerAgent agent, HttpClient inner) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var copy = new HttpRequestMessage(request.Method, request.RequestUri);
            if (request.Content is not null)
            {
                copy.Content = new ByteArrayContent(await request.Content.ReadAsByteArrayAsync(cancellationToken));
                foreach (var header in request.Content.Headers)
                {
                    copy.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }
            }

            if (request.Method == HttpMethod.Put && request.RequestUri!.OriginalString.EndsWith("/chunks", StringComparison.Ordinal) && copy.Content is ByteArrayContent)
            {
                var uploaded = MachineWire.ReadChunks(new MemoryStream(await copy.Content.ReadAsByteArrayAsync(cancellationToken)), 64 << 20).Count();
                Interlocked.Add(ref agent._chunksThroughServer, uploaded);
            }

            var response = await inner.SendAsync(copy, cancellationToken);
            if (request.RequestUri!.OriginalString.EndsWith("/offers", StringComparison.Ordinal) && response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsByteArrayAsync(cancellationToken);
                var requests = MachineWire.ReadRequests(body);
                lock (agent._work)
                {
                    var (requested, audits) = agent.Requests[^1];
                    agent.Requests[^1] = (requested + requests.Count, audits + requests.Count(r => r.Value));
                }

                response.Content = new ByteArrayContent(body);
            }

            return response;
        }
    }

    /// <summary>The computer's "operating system" in memory.</summary>
    internal sealed class MemoryPlatform(FakeComputerAgent agent) : IMachinePlatform
    {
        private const long PartitionOffset = 1 << 20;
        private const int ClusterSize = 4096;

        public bool Aborted { get; private set; }

        public MachineSnapshot TakeSnapshot(MachineBackupRequest request)
        {
            agent.LastRequest = request;
            Aborted = false;
            if (agent.SnapshotFails is { } failure)
            {
                throw new InvalidOperationException(failure);
            }

            if (request.Folders.Count > 0 || request.KnownFolders.Count > 0)
            {
                // A folder backup: the known folders of every profile where they are found, then one tree per drive letter.
                List<MachineProfileFolders> known = [.. agent.Profiles.Select(p => new MachineProfileFolders
                {
                    User = p.User, Profile = p.Profile, Note = p.Note,
                    Folders = [.. p.Folders.Where(f => request.KnownFolders.Contains(f.Name, StringComparer.OrdinalIgnoreCase))],
                })];
                List<string> folders = [.. request.Folders, .. known.SelectMany(p => p.Folders).Where(f => f.Place is KnownFolderPlaces.Local or KnownFolderPlaces.OneDrive).Select(f => f.Path)];
                if (folders.Count == 0)
                {
                    throw new InvalidOperationException("no profile has any of the known folders " + string.Join(", ", request.KnownFolders));
                }

                var treesReport = new List<MachineTree>();
                var treePlans = new Dictionary<string, TreePlan>(StringComparer.Ordinal);
                foreach (var drive in folders.GroupBy(f => char.ToUpperInvariant(f[0]).ToString()))
                {
                    treesReport.Add(new MachineTree { Key = drive.Key, Name = drive.Key + ":", Folders = [.. drive], UsedBytes = agent.Files.Where(f => f.Key.StartsWith(drive.Key, StringComparison.OrdinalIgnoreCase)).Sum(f => (long)f.Value.Content.Length) });
                    treePlans[drive.Key] = new TreePlan(drive.Key, [.. drive.Select(f => f.Length > 3 ? f[3..].TrimEnd('\\') : string.Empty)]);
                }

                return new MachineSnapshot(
                    new MachineSnapshotReport
                    {
                        SnapshotSetId = "{11111111-2222-3333-4444-555555555555}",
                        SnapshotMs = 1200,
                        Writers = [new MachineVssWriter { Name = "System Writer", State = "Stable" }],
                        Descriptor = new MachineDescriptor
                        {
                            HostName = agent.HostName,
                            Firmware = "uefi",
                            Os = new MachineOs { Name = "Windows 11 Pro", Version = "10.0.26100", ProductType = 1, Architecture = "x64", SystemRoot = @"C:\Windows" },
                            LogicalProcessors = 8,
                            MemoryBytes = agent.MemoryBytes,
                        },
                        Trees = treesReport,
                        KnownFolders = request.KnownFolders.Count > 0 ? known : [],
                    },
                    new Dictionary<string, DiskPlan>(StringComparer.Ordinal),
                    treePlans);
            }

            var plans = new Dictionary<string, DiskPlan>(StringComparer.Ordinal);
            foreach (var (key, content) in agent.Disks)
            {
                // The volume's bitmap: every cluster in use except the free ranges.
                var clusters = (content.LongLength - PartitionOffset + ClusterSize - 1) / ClusterSize;
                var used = new byte[(clusters + 7) / 8];
                Array.Fill(used, (byte)0xFF);
                foreach (var (offset, length) in agent.FreeRanges.GetValueOrDefault(key) ?? [])
                {
                    for (var cluster = (offset - PartitionOffset) / ClusterSize; cluster < (offset + length - PartitionOffset) / ClusterSize; cluster++)
                    {
                        used[cluster >> 3] &= (byte)~(1 << (int)(cluster & 7));
                    }
                }

                plans[key] = new DiskPlan(key, content.LongLength,
                [
                    new DiskRegion(0, PartitionOffset, DiskRegionKind.Live, $"disk:{key}", 0),
                    new DiskRegion(PartitionOffset, content.LongLength - PartitionOffset, DiskRegionKind.Snapshot, $"shadow:{key}", 0, ClusterSize, used),
                ]);
            }

            var report = new MachineSnapshotReport
            {
                SnapshotSetId = "{11111111-2222-3333-4444-555555555555}",
                SnapshotMs = 9800,
                Writers = [new MachineVssWriter { Name = "System Writer", State = "Stable" }, new MachineVssWriter { Name = "Registry Writer", State = "Stable" }],
                Descriptor = new MachineDescriptor
                {
                    HostName = agent.HostName,
                    Hardware = new MachineHardware { Manufacturer = "Dell Inc.", Model = "OptiPlex 7090", SerialNumber = "CZC1234ABC" },
                    Firmware = "uefi",
                    SecureBoot = true,
                    Os = new MachineOs { Name = "Windows 11 Pro", Version = "10.0.26100", ProductType = 1, Architecture = "x64", SystemRoot = @"C:\Windows" },
                    LogicalProcessors = 8,
                    MemoryBytes = agent.MemoryBytes,
                    Nics = [new MachineNic { Name = "Ethernet", Mac = "00:11:22:33:44:55", Addresses = ["10.0.0.77"], Dhcp = true }],
                    Disks = [.. agent.Disks.Select((d, i) => new MachineDisk
                    {
                        Key = d.Key,
                        Number = i,
                        Model = i == 0 ? "NVMe Samsung 980" : "WDC HDD",
                        BusType = i == 0 ? "NVMe" : "SATA",
                        SizeBytes = d.Value.LongLength,
                        PartitionStyle = "gpt",
                        IsBoot = i == 0,
                        IsSystem = i == 0,
                        Partitions = agent.Partitions.GetValueOrDefault(d.Key) ?? [],
                    }), new MachineDisk { Key = "serial-usb", Number = 9, Model = "USB stick", BusType = "USB", SizeBytes = 1L << 30, Skipped = "a USB disk" },
                    new MachineDisk { Key = "disk-10", Number = 10, BusType = "unknown", SizeBytes = 0, Skipped = "it has no medium (a size of 0, for example an empty card reader slot)" }],
                },
            };
            return new MachineSnapshot(report, plans);
        }

        public MachineFinish Finish(bool succeeded) => new()
        {
            Succeeded = succeeded,
            Writers = [new MachineVssWriter { Name = "System Writer", State = "Stable" }],
            BackupComponentsXml = "<BackupComponents/>",
        };

        public void Abort() => Aborted = true;

        public IFolderSource OpenFolders(string treeKey) => new MemoryFolders(agent, treeKey);

        /// <summary>The files of one drive in memory, as the shadow copy would show them.</summary>
        private sealed class MemoryFolders(FakeComputerAgent agent, string drive) : IFolderSource, IFolderStamps, IFolderAlwaysRead
        {
            private string Prefix => drive + ":\\";

            public FolderAlwaysRead AlwaysRead => new()
            {
                Hives = [.. agent.LoadedHives.Where(h => h.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)).Select(h => h[Prefix.Length..])],
            };

            public FolderStampInfo Stamps => agent.StampKind.Length == 0
                ? new FolderStampInfo { Missing = "the file system of the volume is FAT32, which keeps no file records to compare" }
                : new FolderStampInfo { Kind = agent.StampKind, Identity = agent.StampIdentity };

            public byte[]? Stamp(string path, FolderEntry entry)
            {
                var usn = agent.Usns.TryGetValue(Prefix + path, out var number) ? number : 0;
                return SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{Prefix + path}|{entry.FileId}|{usn}"))[..FolderStamps.Length];
            }

            public FolderEntry Root() => new() { Name = string.Empty, Kind = FolderEntryKind.Directory, MtimeNs = 1_700_000_000_000_000_000 };

            public IReadOnlyList<FolderEntry> List(string path)
            {
                var folder = Prefix + (path.Length == 0 ? string.Empty : path + "\\");
                var entries = new Dictionary<string, FolderEntry>(StringComparer.OrdinalIgnoreCase);
                foreach (var (full, file) in agent.Files.Where(f => f.Key.StartsWith(folder, StringComparison.OrdinalIgnoreCase)))
                {
                    var rest = full[folder.Length..];
                    var slash = rest.IndexOf('\\', StringComparison.Ordinal);
                    if (slash >= 0)
                    {
                        entries.TryAdd(rest[..slash], new FolderEntry { Name = rest[..slash], Kind = FolderEntryKind.Directory, MtimeNs = 1_700_000_000_000_000_000 });
                    }
                    else
                    {
                        entries[rest] = new FolderEntry { Name = rest, Kind = FolderEntryKind.File, Size = file.Content.Length, MtimeNs = file.MtimeNs, CtimeNs = file.CtimeNs, FileId = file.FileId, OnlineOnly = agent.OnlineOnly.Contains(full) };
                    }
                }

                return [.. entries.Values];
            }

            public Stream OpenRead(string path) => new MemoryStream(agent.Files[Prefix + path].Content, writable: false);

            public void Dispose()
            {
            }
        }

        public IRawDevice OpenDevice(string path)
        {
            var key = path[(path.IndexOf(':', StringComparison.Ordinal) + 1)..];
            return new MemoryDevice(agent.Disks[key], path.StartsWith("shadow:", StringComparison.Ordinal) ? PartitionOffset : 0);
        }

        public HashAlgorithm CreateSha256() => SHA256.Create();

        public IDisposable Background() => new Nothing();

        public IDisposable KeepAwake() => new Nothing();

        private sealed class Nothing : IDisposable
        {
            public void Dispose()
            {
            }
        }

        /// <summary>A disk, or a volume on it starting at <paramref name="start"/>; reads must be sector-aligned.</summary>
        private sealed class MemoryDevice(byte[] disk, long start) : IRawDevice
        {
            public void Read(long offset, byte[] buffer, int bufferOffset, int count)
            {
                if (offset % 512 != 0 || count % 512 != 0)
                {
                    throw new IOException($"An unaligned read ({offset}, {count}).");
                }

                Buffer.BlockCopy(disk, (int)(start + offset), buffer, bufferOffset, count);
            }

            public void Dispose()
            {
            }
        }
    }
}
