using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Backdafuckup.Agent.Protocol;

namespace Backdafuckup.Agent.Core.Machine;

/// <summary>
/// The agent's side of a computer backup (<see cref="MachineProtocol"/>): takes the shadow copies, reads the disks the server
/// hands out chunk by chunk, offers each by its SHA-256, compresses and uploads only the chunks the server asks for, and
/// completes the VSS backup once the server says done. A 410 from the server (the run ended) drops the shadow copies.
/// </summary>
public sealed class MachineBackupRunner
{
    /// <summary>Chunks read, hashed and offered together (their buffers are kept until the server answered).</summary>
    public const int BatchChunks = 32;

    private readonly HttpClient _http;
    private readonly Guid _operation;
    private readonly IMachinePlatform _platform;
    private readonly AgentLog _log;
    private readonly string _path;

    public MachineBackupRunner(HttpClient http, Guid operation, IMachinePlatform platform, AgentLog log)
    {
        _http = http;
        _operation = operation;
        _platform = platform;
        _log = log;
        _path = $"{MachineProtocol.Path}/{operation:D}";
    }

    /// <summary>True while the backup runs (the agent takes no self-update meanwhile).</summary>
    public bool Running { get; private set; } = true;

    public async Task RunAsync(CancellationToken stop)
    {
        try
        {
            var request = await GetJsonAsync<MachineBackupRequest>(HttpMethod.Get, _path, null, stop).ConfigureAwait(false);
            _log.Write($"Computer backup {_operation}: taking the shadow copies (copy-only {request.CopyOnly}).");
            MachineSnapshot snapshot;
            var watch = Stopwatch.StartNew();
            try
            {
                snapshot = await Task.Run(() => _platform.TakeSnapshot(request), stop).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.Write($"Computer backup {_operation}: the shadow copies failed: {ex.Message}");
                await SendJsonAsync($"{_path}/snapshot", new MachineSnapshotReport { Success = false, Error = ex.Message }, stop).ConfigureAwait(false);
                return;
            }

            snapshot.Report.Success = true;
            snapshot.Report.SnapshotMs = snapshot.Report.SnapshotMs > 0 ? snapshot.Report.SnapshotMs : (int)watch.ElapsedMilliseconds;
            try
            {
                await SendJsonAsync($"{_path}/snapshot", snapshot.Report, stop).ConfigureAwait(false);
                using (_platform.KeepAwake())
                {
                    await WorkAsync(request, snapshot, stop).ConfigureAwait(false);
                }
            }
            catch
            {
                _platform.Abort();
                throw;
            }
        }
        catch (Gone)
        {
            _log.Write($"Computer backup {_operation}: the server ended it; the shadow copies are dropped.");
        }
        catch (OperationCanceledException)
        {
            _log.Write($"Computer backup {_operation}: stopped.");
        }
        catch (Exception ex)
        {
            _log.Write($"Computer backup {_operation} failed: {ex.Message}");
        }
        finally
        {
            Running = false;
        }
    }

    private async Task WorkAsync(MachineBackupRequest request, MachineSnapshot snapshot, CancellationToken stop)
    {
        while (true)
        {
            stop.ThrowIfCancellationRequested();
            var next = await GetJsonAsync<MachineNext>(HttpMethod.Post, $"{_path}/next", null, stop).ConfigureAwait(false);
            switch (next.Action)
            {
                case MachineProtocol.NextActions.Disk:
                    if (next.Disk is null || !snapshot.Disks.TryGetValue(next.Disk, out var plan))
                    {
                        await SendJsonAsync($"{_path}/disks/{next.Disk}/error", new MachineError { Error = $"The agent has no disk {next.Disk}." }, stop).ConfigureAwait(false);
                        continue;
                    }

                    try
                    {
                        var end = await ReadDiskAsync(request, plan, next.ChunkSize, stop).ConfigureAwait(false);
                        await SendJsonAsync($"{_path}/disks/{plan.Key}/end", end, stop).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
                    {
                        _log.Write($"Computer backup {_operation}: disk {plan.Key} failed: {ex.Message}");
                        await SendJsonAsync($"{_path}/disks/{plan.Key}/error", new MachineError { Error = $"Reading disk {plan.Key} failed: {ex.Message}" }, stop).ConfigureAwait(false);
                    }

                    break;
                case MachineProtocol.NextActions.Done:
                    var finish = await Task.Run(() => _platform.Finish(true), stop).ConfigureAwait(false);
                    await SendJsonAsync($"{_path}/finish", finish, stop).ConfigureAwait(false);
                    _log.Write($"Computer backup {_operation}: done; VSS backup completed ({(finish.Succeeded ? "ok" : finish.Error)}).");
                    return;
                case MachineProtocol.NextActions.Stop:
                    _platform.Abort();
                    _log.Write($"Computer backup {_operation}: the server stopped it ({next.Reason ?? "no reason given"}).");
                    return;
                default:
                    break;
            }
        }
    }

    private async Task<MachineDiskEnd> ReadDiskAsync(MachineBackupRequest request, DiskPlan plan, int chunkSize, CancellationToken stop)
    {
        if (chunkSize <= 0)
        {
            throw new InvalidOperationException($"The server named no chunk size for disk {plan.Key}.");
        }

        var end = new MachineDiskEnd();
        var readTime = new Stopwatch();
        var hashTime = new Stopwatch();
        var compressTime = new Stopwatch();
        var workers = Math.Max(1, Math.Min(4, Environment.ProcessorCount / 2));
        var buffers = new byte[BatchChunks][];
        for (var i = 0; i < buffers.Length; i++)
        {
            buffers[i] = new byte[chunkSize];
        }

        var hashes = new byte[]?[BatchChunks];
        var lengths = new int[BatchChunks];
        var records = new byte[]?[BatchChunks];
        var throttle = Stopwatch.StartNew();
        long uploaded = 0;
        using var reader = new DiskChunkReader(plan, _platform.OpenDevice);
        var count = reader.ChunkCount(chunkSize);
        _log.Write($"Computer backup {_operation}: reading disk {plan.Key} ({plan.Size / (1024 * 1024)} MiB, {count} chunks of {chunkSize / 1024} KiB).");
        for (long first = 0; first < count; first += BatchChunks)
        {
            stop.ThrowIfCancellationRequested();
            var batch = (int)Math.Min(BatchChunks, count - first);
            readTime.Start();
            using (request.LowPriority ? _platform.Background() : null)
            {
                for (var i = 0; i < batch; i++)
                {
                    lengths[i] = reader.Read(first + i, chunkSize, buffers[i]);
                }
            }

            readTime.Stop();
            hashTime.Start();
            Parallel.For(0, batch, new ParallelOptions { MaxDegreeOfParallelism = workers }, () => _platform.CreateSha256(), (i, _, sha) =>
            {
                hashes[i] = IsZero(buffers[i], lengths[i]) ? null : sha.ComputeHash(buffers[i], 0, lengths[i]);
                return sha;
            }, sha => sha.Dispose());
            hashTime.Stop();

            var offers = new List<MachineOffer>();
            for (var i = 0; i < batch; i++)
            {
                var chunk = first + i;
                if (hashes[i] is null)
                {
                    if (offers.Count > 0 && offers[offers.Count - 1].Id is null && offers[offers.Count - 1].Chunk + offers[offers.Count - 1].Count == chunk)
                    {
                        var last = offers[offers.Count - 1];
                        offers[offers.Count - 1] = new MachineOffer(last.Chunk, null, last.Count + 1, last.ReadBytes);
                    }
                    else
                    {
                        offers.Add(new MachineOffer(chunk, null, 1, 0));
                    }
                }
                else
                {
                    offers.Add(new MachineOffer(chunk, hashes[i], 1, lengths[i]));
                }
            }

            var answer = await SendBytesAsync(HttpMethod.Post, $"{_path}/disks/{plan.Key}/offers", MachineWire.WriteOffers(offers), stop).ConfigureAwait(false);
            var requested = MachineWire.ReadRequests(answer);
            if (requested.Count == 0)
            {
                continue;
            }

            // Compress what the server asks for, in parallel, then send it in requests of at most the configured size.
            var wanted = requested.Select(r => (int)(r.Key - first)).Where(i => i >= 0 && i < batch && hashes[i] is not null).ToList();
            var recordLengths = new int[BatchChunks];
            compressTime.Start();
            Parallel.ForEach(wanted, new ParallelOptions { MaxDegreeOfParallelism = workers }, () => new ChunkRecord(request.CompressionLevel), (i, _, encoder) =>
            {
                var record = records[i] ??= new byte[ChunkRecord.MaxLength(chunkSize)];
                recordLengths[i] = encoder.Encode(buffers[i], lengths[i], record);
                return encoder;
            }, encoder => encoder.Dispose());
            compressTime.Stop();

            using var body = new MemoryStream();
            MachineWire.WriteChunksHeader(body);
            foreach (var i in wanted)
            {
                if (body.Length + recordLengths[i] + 44 > request.UploadBytes && body.Length > 4)
                {
                    uploaded += await UploadAsync(plan.Key, body, stop).ConfigureAwait(false);
                    body.SetLength(0);
                    MachineWire.WriteChunksHeader(body);
                }

                MachineWire.WriteChunk(body, first + i, hashes[i]!, records[i]!, recordLengths[i]);
            }

            uploaded += await UploadAsync(plan.Key, body, stop).ConfigureAwait(false);
            await ThrottleAsync(request.MaxBytesPerSecond, uploaded, throttle, stop).ConfigureAwait(false);
        }

        end.ReadBytes = reader.BytesRead;
        end.Chunks = count;
        end.ReadSeconds = readTime.Elapsed.TotalSeconds;
        end.HashSeconds = hashTime.Elapsed.TotalSeconds;
        end.CompressSeconds = compressTime.Elapsed.TotalSeconds;
        end.UploadedBytes = uploaded;
        _log.Write($"Computer backup {_operation}: disk {plan.Key} read ({reader.BytesRead / (1024 * 1024)} MiB in {end.ReadSeconds:0.0} s, hashing {end.HashSeconds:0.0} s), {uploaded / (1024 * 1024)} MiB sent.");
        return end;
    }

    private async Task<long> UploadAsync(string disk, MemoryStream body, CancellationToken stop)
    {
        if (body.Length <= 4)
        {
            return 0;
        }

        await SendBytesAsync(HttpMethod.Put, $"{_path}/disks/{disk}/chunks", body.ToArray(), stop).ConfigureAwait(false);
        return body.Length;
    }

    private static async Task ThrottleAsync(long maxBytesPerSecond, long sent, Stopwatch since, CancellationToken stop)
    {
        if (maxBytesPerSecond <= 0)
        {
            return;
        }

        var due = TimeSpan.FromSeconds(sent / (double)maxBytesPerSecond);
        if (due > since.Elapsed)
        {
            await Task.Delay(due - since.Elapsed, stop).ConfigureAwait(false);
        }
    }

    private static bool IsZero(byte[] buffer, int length)
    {
        for (var i = 0; i < length; i++)
        {
            if (buffer[i] != 0)
            {
                return false;
            }
        }

        return true;
    }

    private async Task<T> GetJsonAsync<T>(HttpMethod method, string path, object? body, CancellationToken stop)
    {
        using var message = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            message.Content = new StringContent(JsonSerializer.Serialize(body, AgentJson.Options), Encoding.UTF8, "application/json");
        }

        using var response = await SendAsync(message, stop).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        return JsonSerializer.Deserialize<T>(text, AgentJson.Options) ?? throw new InvalidDataException($"{path}: empty answer.");
    }

    private async Task SendJsonAsync(string path, object body, CancellationToken stop)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(JsonSerializer.Serialize(body, AgentJson.Options), Encoding.UTF8, "application/json"),
        };
        using var response = await SendAsync(message, stop).ConfigureAwait(false);
    }

    private async Task<byte[]> SendBytesAsync(HttpMethod method, string path, byte[] body, CancellationToken stop)
    {
        using var message = new HttpRequestMessage(method, path) { Content = new ByteArrayContent(body) };
        message.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(MachineWire.ContentType);
        using var response = await SendAsync(message, stop).ConfigureAwait(false);
        return await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
    }

    /// <summary>Sends with up to 3 tries on network errors (the server takes a repeated offer or upload); 410 ends the backup.</summary>
    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken stop)
    {
        var content = message.Content is null ? null : await message.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
        var contentType = message.Content?.Headers.ContentType;
        for (var attempt = 1; ; attempt++)
        {
            using var copy = new HttpRequestMessage(message.Method, message.RequestUri);
            if (content is not null)
            {
                copy.Content = new ByteArrayContent(content);
                copy.Content.Headers.ContentType = contentType;
            }

            HttpResponseMessage response;
            try
            {
                response = await _http.SendAsync(copy, stop).ConfigureAwait(false);
            }
            catch (HttpRequestException) when (attempt < 3 && !stop.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(5 * attempt), stop).ConfigureAwait(false);
                continue;
            }

            if (response.StatusCode == (HttpStatusCode)410 || response.StatusCode == HttpStatusCode.NotFound)
            {
                response.Dispose();
                throw new Gone();
            }

            if (!response.IsSuccessStatusCode)
            {
                var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                response.Dispose();
                if ((int)response.StatusCode >= 500 && attempt < 3)
                {
                    await Task.Delay(TimeSpan.FromSeconds(5 * attempt), stop).ConfigureAwait(false);
                    continue;
                }

                throw new InvalidOperationException($"{message.Method} {message.RequestUri}: {(int)response.StatusCode} {text}");
            }

            return response;
        }
    }

    /// <summary>The server ended the operation (410).</summary>
    private sealed class Gone : Exception
    {
    }
}
