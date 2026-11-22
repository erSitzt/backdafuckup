using System.Buffers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Backdafuckup.Agent.Protocol;
using Backdafuckup.Server.Agents;
using Backdafuckup.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Backdafuckup.Server.Tests;

/// <summary>
/// The agent of a physical computer with disks in memory: enrolls outside any connected hypervisor (so it becomes a
/// computer of its own), accepts a computer backup and works through the protocol over HTTP like the real agent:
/// reports its "shadow copies", offers every chunk by its hash and uploads what the server asks for.
/// </summary>
internal sealed class FakeComputerAgent : IAsyncDisposable
{
    private readonly IServiceProvider _services;
    private readonly HttpClient _http;
    private readonly CancellationTokenSource _stop = new();
    private readonly List<Task> _work = [];
    private Task? _loop;
    private string _key = string.Empty;

    public FakeComputerAgent(IServiceProvider services, HttpClient http, string hostName = "PC-07")
    {
        _services = services;
        _http = http;
        HostName = hostName;
    }

    public string HostName { get; }

    public string MachineGuid { get; init; } = Guid.NewGuid().ToString("D");

    public Guid AgentId { get; private set; }

    /// <summary>The disks by key: their content (sizes need not be multiples of the chunk size).</summary>
    public Dictionary<string, byte[]> Disks { get; } = new(StringComparer.Ordinal);

    /// <summary>Uploaded chunks per run (index 0: the first backup), audits included.</summary>
    public List<int> Uploads { get; } = [];

    /// <summary>Audit requests per run.</summary>
    public List<int> Audits { get; } = [];

    /// <summary>The last finish the agent sent (null before).</summary>
    public MachineFinish? LastFinish { get; private set; }

    public bool CopyOnlyRequested { get; private set; }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var settings = _services.GetRequiredService<AgentSettingsStore>();
        var agents = _services.GetRequiredService<AgentService>();
        var enrolled = await agents.EnrollAsync(
            new AgentEnrollRequest
            {
                EnrollmentSecret = await settings.GetEnrollmentSecretAsync(cancellationToken),
                Host = Host(),
            },
            "10.0.0.77",
            cancellationToken) ?? throw new InvalidOperationException("Enrollment failed.");
        AgentId = enrolled.AgentId;
        _key = enrolled.AgentKey;
        var registry = _services.GetRequiredService<AgentRegistry>();
        registry.SetCapabilities(AgentId, [MachineProtocol.Capability]);
        _loop = Task.Run(async () =>
        {
            while (!_stop.IsCancellationRequested)
            {
                AgentCommand? command;
                try
                {
                    command = await registry.NextCommandAsync(AgentId, TimeSpan.FromSeconds(1), _stop.Token);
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
                    lock (_work)
                    {
                        _work.Add(Task.Run(() => BackUpAsync(command.OperationId, _stop.Token)));
                    }
                }
            }
        });
    }

    private AgentHostInfo Host() => new()
    {
        HostName = HostName,
        BiosSerial = "CZC1234ABC",
        SmbiosUuid = "4c4c4544-0042-3510-8051-b4c04f4d3533",
        MachineGuid = MachineGuid,
        DomainRole = 1,
        Build = AgentProtocol.BuildNet10,
        AgentVersion = "test",
        OsName = "Windows 11 Pro",
        IpAddresses = ["10.0.0.77"],
        VssProvider = "registered",
    };

    private async Task BackUpAsync(Guid operation, CancellationToken cancellationToken)
    {
        var path = $"{MachineProtocol.Path}/{operation}";
        var request = await SendAsync<MachineBackupRequest>(HttpMethod.Get, path, null, cancellationToken);
        CopyOnlyRequested = request.CopyOnly;
        var uploads = 0;
        var audits = 0;
        await SendAsync(HttpMethod.Post, $"{path}/snapshot", JsonContent.Create(Report(), options: AgentJson.Options), cancellationToken);
        while (true)
        {
            var next = await SendAsync<MachineNext>(HttpMethod.Post, $"{path}/next", null, cancellationToken);
            if (next.Action == MachineProtocol.NextActions.Disk)
            {
                var (up, audit) = await ReadDiskAsync(path, next.Disk!, next.ChunkSize, cancellationToken);
                uploads += up;
                audits += audit;
            }
            else if (next.Action == MachineProtocol.NextActions.Done)
            {
                LastFinish = new MachineFinish { Succeeded = true, Writers = [new MachineVssWriter { Name = "System Writer", State = "Stable" }], BackupComponentsXml = "<BackupComponents/>" };
                await SendAsync(HttpMethod.Post, $"{path}/finish", JsonContent.Create(LastFinish, options: AgentJson.Options), cancellationToken);
                break;
            }
            else if (next.Action == MachineProtocol.NextActions.Stop)
            {
                break;
            }
        }

        lock (Uploads)
        {
            Uploads.Add(uploads);
            Audits.Add(audits);
        }
    }

    private async Task<(int Uploads, int Audits)> ReadDiskAsync(string path, string key, int chunkSize, CancellationToken cancellationToken)
    {
        var content = Disks[key];
        var count = (content.LongLength + chunkSize - 1) / chunkSize;
        var ids = new Dictionary<long, byte[]>();
        var offers = new List<MachineOffer>();
        var uploads = 0;
        var audits = 0;
        for (long chunk = 0; chunk < count; chunk++)
        {
            var data = Chunk(content, chunk, chunkSize);
            if (!data.ContainsAnyExcept((byte)0))
            {
                if (offers.Count > 0 && offers[^1].Id is null && offers[^1].Chunk + offers[^1].Count == chunk)
                {
                    offers[^1] = new MachineOffer(offers[^1].Chunk, null, offers[^1].Count + 1, 0);
                }
                else
                {
                    offers.Add(new MachineOffer(chunk, null, 1, 0));
                }
            }
            else
            {
                ids[chunk] = SHA256.HashData(data);
                offers.Add(new MachineOffer(chunk, ids[chunk], 1, data.Length));
            }

            if (offers.Count >= 8 || chunk == count - 1)
            {
                var answer = await SendRawAsync(HttpMethod.Post, $"{path}/disks/{key}/offers", new ByteArrayContent(MachineWire.WriteOffers(offers)), cancellationToken);
                offers.Clear();
                var requests = MachineWire.ReadRequests(answer);
                if (requests.Count > 0)
                {
                    using var body = new MemoryStream();
                    MachineWire.WriteChunksHeader(body);
                    foreach (var (requested, audit) in requests)
                    {
                        var (buffer, length) = ChunkCodec.Encode(Chunk(content, requested, chunkSize), 3);
                        MachineWire.WriteChunk(body, requested, ids[requested], buffer, length);
                        ArrayPool<byte>.Shared.Return(buffer);
                        uploads++;
                        audits += audit ? 1 : 0;
                    }

                    await SendRawAsync(HttpMethod.Put, $"{path}/disks/{key}/chunks", new ByteArrayContent(body.ToArray()), cancellationToken);
                }
            }
        }

        await SendAsync(HttpMethod.Post, $"{path}/disks/{key}/end", JsonContent.Create(new MachineDiskEnd { ReadBytes = content.LongLength, ReadSeconds = 0.5, HashSeconds = 0.2, Chunks = count }, options: AgentJson.Options), cancellationToken);
        return (uploads, audits);
    }

    private static ReadOnlySpan<byte> Chunk(byte[] content, long chunk, int chunkSize) =>
        content.AsSpan((int)(chunk * chunkSize), (int)Math.Min(chunkSize, content.LongLength - (chunk * chunkSize)));

    private MachineSnapshotReport Report() => new()
    {
        Success = true,
        SnapshotSetId = "{11111111-2222-3333-4444-555555555555}",
        SnapshotMs = 9800,
        Writers = [new MachineVssWriter { Name = "System Writer", State = "Stable" }, new MachineVssWriter { Name = "Registry Writer", State = "Stable" }],
        Descriptor = new MachineDescriptor
        {
            HostName = HostName,
            Hardware = new MachineHardware { Manufacturer = "Dell Inc.", Model = "OptiPlex 7090", SerialNumber = "CZC1234ABC" },
            Firmware = "uefi",
            SecureBoot = true,
            Os = new MachineOs { Name = "Windows 11 Pro", Version = "10.0.26100", ProductType = 1, Architecture = "x64", SystemRoot = @"C:\Windows" },
            LogicalProcessors = 8,
            MemoryBytes = 16L << 30,
            Nics = [new MachineNic { Name = "Ethernet", Mac = "00:11:22:33:44:55", Addresses = ["10.0.0.77"], Dhcp = true }],
            Disks = [.. Disks.Select((d, i) => new MachineDisk
            {
                Key = d.Key,
                Number = i,
                Model = i == 0 ? "NVMe Samsung 980" : "WDC HDD",
                BusType = i == 0 ? "NVMe" : "SATA",
                SizeBytes = d.Value.LongLength,
                PartitionStyle = "gpt",
                IsBoot = i == 0,
                IsSystem = i == 0,
            }), new MachineDisk { Key = "serial-usb", Number = 9, Model = "USB stick", BusType = "USB", SizeBytes = 1L << 30, Skipped = "a USB disk" }],
        },
    };

    private async Task<T> SendAsync<T>(HttpMethod method, string path, HttpContent? content, CancellationToken cancellationToken)
    {
        using var response = await SendCoreAsync(method, path, content, cancellationToken);
        return (await response.Content.ReadFromJsonAsync<T>(AgentJson.Options, cancellationToken))!;
    }

    private async Task SendAsync(HttpMethod method, string path, HttpContent? content, CancellationToken cancellationToken)
    {
        using var response = await SendCoreAsync(method, path, content, cancellationToken);
    }

    private async Task<byte[]> SendRawAsync(HttpMethod method, string path, HttpContent content, CancellationToken cancellationToken)
    {
        using var response = await SendCoreAsync(method, path, content, cancellationToken);
        return await response.Content.ReadAsByteArrayAsync(cancellationToken);
    }

    private async Task<HttpResponseMessage> SendCoreAsync(HttpMethod method, string path, HttpContent? content, CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(method, path) { Content = content };
        message.Headers.Add(AgentProtocol.KeyHeader, _key);
        var response = await _http.SendAsync(message, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            response.Dispose();
            throw new HttpRequestException($"{method} {path}: {(int)response.StatusCode} {text}");
        }

        return response;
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

        try
        {
            await Task.WhenAll(work);
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException)
        {
            // Stopped with the test.
        }

        _stop.Dispose();
    }
}
