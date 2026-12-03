using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Backdafuckup.Agent.Protocol;

namespace Backdafuckup.Agent.Core.Machine;

public sealed partial class MachineBackupRunner
{
    /// <summary>
    /// The chunks of a folder backup's files, as the <see cref="TreeChunker"/> cuts them on the walk's thread (spec
    /// 2026-12-03-1937): offered in batches, the requested ones compressed and sent straight to the proxy that holds the
    /// repository (confirmed by the server) or through the server, like a disk's. At most <see cref="WindowBytes"/> of chunk
    /// data wait; the walk waits beyond. A direct connection that fails sends the rest through the server.
    /// </summary>
    private sealed class TreeUploader : ITreeChunkSink, IDisposable
    {
        private const long WindowBytes = 64L << 20;

        private readonly MachineBackupRunner _runner;
        private readonly MachineBackupRequest _request;
        private readonly string _key;
        private readonly string _target;
        private readonly int _chunkSize;
        private readonly MachineDirect? _grant;
        private readonly ConcurrentQueue<Item?> _queue = new ConcurrentQueue<Item?>();
        private readonly SemaphoreSlim _queued = new SemaphoreSlim(0);
        private readonly SemaphoreSlim _window;
        private readonly CancellationTokenSource _stop;
        private readonly Dictionary<long, (byte[] Id, byte[] Record, int Length)> _sentDirect = new Dictionary<long, (byte[] Id, byte[] Record, int Length)>();
        private readonly Stopwatch _throttle = Stopwatch.StartNew();
        private readonly Stopwatch _directTime = new Stopwatch();
        private readonly Stopwatch _reported = Stopwatch.StartNew();
        private ProxyUploadClient? _direct;
        private string? _directEndpoint;
        private double _reportedSeconds;
        private Task _worker = Task.CompletedTask;
        private ExceptionDispatchInfo? _failure;
        private long _offered;
        private long _uploaded;
        private long _directBytes;

        private TreeUploader(MachineBackupRunner runner, MachineBackupRequest request, string key, int chunkSize, MachineDirect? grant, CancellationToken stop)
        {
            _runner = runner;
            _request = request;
            _key = key;
            _target = $"trees/{key}";
            _chunkSize = chunkSize;
            _grant = grant;
            _window = new SemaphoreSlim((int)Math.Max(BatchChunks * 2, WindowBytes / chunkSize));
            _stop = CancellationTokenSource.CreateLinkedTokenSource(stop);
        }

        /// <summary>"1234 chunk(s) offered, 56 MiB sent (directly to proxy01 at 10.0.0.5:9556)".</summary>
        public string Summary =>
            $"{Interlocked.Read(ref _offered)} chunk(s) offered, {Interlocked.Read(ref _uploaded) / (1024 * 1024)} MiB sent" +
            (_directEndpoint is null ? string.Empty : $" ({Interlocked.Read(ref _directBytes) / (1024 * 1024)} MiB directly to proxy {_grant!.ProxyName} at {_directEndpoint})");

        public static async Task<TreeUploader> StartAsync(MachineBackupRunner runner, MachineBackupRequest request, string key, int chunkSize, MachineDirect? grant, CancellationToken stop)
        {
            var uploader = new TreeUploader(runner, request, key, chunkSize, grant, stop);
            if (grant is not null && !runner._directFailed)
            {
                uploader._direct = await runner.ConnectDirectAsync(uploader._target, $"volume {key}", grant, stop).ConfigureAwait(false);
                uploader._directEndpoint = uploader._direct?.Endpoint;
            }

            uploader._worker = Task.Run(uploader.RunAsync);
            return uploader;
        }

        public void Submit(long chunk, byte[] id, byte[] data, int length)
        {
            ThrowIfFailed();
            try
            {
                while (!_window.Wait(TimeSpan.FromSeconds(1), _stop.Token))
                {
                    ThrowIfFailed();
                }
            }
            catch (OperationCanceledException) when (_failure is not null)
            {
                ThrowIfFailed();
            }

            _queue.Enqueue(new Item(chunk, id, data, length));
            _queued.Release();
        }

        public void Finish()
        {
            _queue.Enqueue(null);
            _queued.Release();
            try
            {
                _worker.GetAwaiter().GetResult();
            }
            catch (OperationCanceledException) when (_failure is not null)
            {
                // The worker's own failure goes up below.
            }

            ThrowIfFailed();
        }

        public void Dispose()
        {
            _stop.Cancel();
            try
            {
                _worker.GetAwaiter().GetResult();
            }
            catch
            {
                // Reported by Finish or by the walk already.
            }

            _direct?.Dispose();
            while (_queue.TryDequeue(out var left))
            {
                if (left is not null)
                {
                    ArrayPool<byte>.Shared.Return(left.Data);
                }
            }

            _stop.Dispose();
        }

        private void ThrowIfFailed() => _failure?.Throw();

        private async Task RunAsync()
        {
            var token = _stop.Token;
            try
            {
                var batch = new List<Item>();
                var ending = false;
                while (!ending)
                {
                    await _queued.WaitAsync(token).ConfigureAwait(false);
                    batch.Clear();
                    do
                    {
                        _queue.TryDequeue(out var item);
                        if (item is null)
                        {
                            ending = true;
                            break;
                        }

                        batch.Add(item);
                    }
                    while (batch.Count < BatchChunks && _queued.Wait(0));

                    try
                    {
                        if (batch.Count > 0)
                        {
                            await SendBatchAsync(batch, token).ConfigureAwait(false);
                        }
                    }
                    finally
                    {
                        foreach (var item in batch)
                        {
                            ArrayPool<byte>.Shared.Return(item.Data);
                        }

                        if (batch.Count > 0)
                        {
                            _window.Release(batch.Count);
                        }
                    }
                }

                await CompleteDirectAsync(token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _failure ??= ExceptionDispatchInfo.Capture(ex);

                // The walk may wait for room: it sees the failure on its next try.
                _stop.Cancel();
                throw;
            }
        }

        private async Task SendBatchAsync(List<Item> batch, CancellationToken token)
        {
            Interlocked.Add(ref _offered, batch.Count);
            var offers = batch.Select(i => new MachineOffer(i.Chunk, i.Id, 1, i.Length)).ToList();
            var answer = await _runner.SendBytesAsync(HttpMethod.Post, $"{_runner._path}/{_target}/offers", MachineWire.WriteOffers(offers), token).ConfigureAwait(false);
            var requested = new HashSet<long>(MachineWire.ReadRequests(answer).Select(r => r.Key));
            var wanted = batch.Where(i => requested.Contains(i.Chunk)).ToList();
            if (wanted.Count == 0)
            {
                return;
            }

            // Compress what the server asks for, in parallel.
            var records = new (byte[] Record, int Length)[wanted.Count];
            var workers = Math.Max(1, Math.Min(4, Environment.ProcessorCount / 2));
            Parallel.For(0, wanted.Count, new ParallelOptions { MaxDegreeOfParallelism = workers }, () => new ChunkRecord(_request.CompressionLevel), (i, _, encoder) =>
            {
                var record = new byte[ChunkRecord.MaxLength(_chunkSize)];
                records[i] = (record, encoder.Encode(wanted[i].Data, wanted[i].Length, record));
                return encoder;
            }, encoder => encoder.Dispose());

            var sent = 0;
            if (_direct is not null)
            {
                _directTime.Start();
                try
                {
                    for (; sent < wanted.Count; sent++)
                    {
                        var item = wanted[sent];
                        await _direct.SendAsync(item.Chunk, item.Id, records[sent].Record, records[sent].Length, token).ConfigureAwait(false);
                        _sentDirect[item.Chunk] = (item.Id, records[sent].Record, records[sent].Length);
                        Interlocked.Add(ref _uploaded, records[sent].Length);
                        Interlocked.Add(ref _directBytes, records[sent].Length);
                    }
                }
                catch (IOException)
                {
                    // The record that failed is among the unanswered ones (sent through the server now), unless it failed before it was sent.
                    _directTime.Stop();
                    var held = await FallBackAsync(token).ConfigureAwait(false);
                    if (sent < wanted.Count && held.Contains(wanted[sent].Chunk))
                    {
                        sent++;
                    }
                }
                finally
                {
                    _directTime.Stop();
                }

                if (_direct is not null && (_direct.StoredCount >= StoredReportChunks || _reported.Elapsed >= StoredReportInterval))
                {
                    await ReportStoredAsync(token).ConfigureAwait(false);
                }
            }

            var rest = wanted.Skip(sent).Select((item, i) => (item.Chunk, item.Id, records[sent + i].Record, records[sent + i].Length)).ToList();
            Interlocked.Add(ref _uploaded, await _runner.UploadRecordsAsync(_target, rest, _request.UploadBytes, token).ConfigureAwait(false));
            await ThrottleAsync(_request.MaxBytesPerSecond, Interlocked.Read(ref _uploaded), _throttle, token).ConfigureAwait(false);
        }

        /// <summary>Has the server confirm what the proxy answered; what it does not find in the repository goes through the server.</summary>
        private async Task ReportStoredAsync(CancellationToken token)
        {
            var stored = _direct!.TakeStored();
            var seconds = _directTime.Elapsed.TotalSeconds - _reportedSeconds;
            _reportedSeconds += seconds;
            _reported.Restart();
            if (stored.Count == 0)
            {
                return;
            }

            var answer = await _runner.SendBytesAsync(HttpMethod.Post, $"{_runner._path}/{_target}/stored", MachineWire.WriteStored(stored, seconds), token).ConfigureAwait(false);
            var missing = new HashSet<long>(MachineWire.ReadRequests(answer).Select(r => r.Key));
            var again = new List<(long, byte[], byte[], int)>();
            foreach (var chunk in stored.Select(s => s.Chunk))
            {
                if (_sentDirect.TryGetValue(chunk, out var record) && missing.Contains(chunk))
                {
                    again.Add((chunk, record.Id, record.Record, record.Length));
                }

                _sentDirect.Remove(chunk);
            }

            if (again.Count > 0)
            {
                _runner._log.Write($"Computer backup {_runner._operation}: volume {_key}: {again.Count} chunk(s) the proxy stored are not in the repository; sending them through the server.");
                Interlocked.Add(ref _uploaded, await _runner.UploadRecordsAsync(_target, again, _request.UploadBytes, token).ConfigureAwait(false));
            }
        }

        /// <summary>The direct connection failed: what the proxy answered is reported, the rest goes through the server, as do the following trees and disks.</summary>
        private async Task<HashSet<long>> FallBackAsync(CancellationToken token)
        {
            var failure = _direct!.Failure ?? "the connection failed";
            _runner._directFailed = true;
            _runner._log.Write($"Computer backup {_runner._operation}: volume {_key}: the connection to proxy {_grant!.ProxyName} at {_direct.Endpoint} failed ({failure}); the rest goes through the server.");
            await _runner.SendJsonAsync($"{_runner._path}/{_target}/direct", new MachineDirectReport { Endpoint = _direct.Endpoint, Failure = failure }, token).ConfigureAwait(false);
            await ReportStoredAsync(token).ConfigureAwait(false);
            var unanswered = _direct.TakeUnanswered();
            Interlocked.Add(ref _uploaded, await _runner.UploadRecordsAsync(_target, unanswered, _request.UploadBytes, token).ConfigureAwait(false));
            _sentDirect.Clear();
            _direct.Dispose();
            _direct = null;
            return new HashSet<long>(unanswered.Select(u => u.Chunk));
        }

        /// <summary>The walk is over: the proxy answers the last records, and the server confirms them.</summary>
        private async Task CompleteDirectAsync(CancellationToken token)
        {
            if (_direct is null)
            {
                return;
            }

            _directTime.Start();
            try
            {
                await _direct.CompleteAsync(token).ConfigureAwait(false);
            }
            catch (IOException)
            {
                _directTime.Stop();
                await FallBackAsync(token).ConfigureAwait(false);
            }
            finally
            {
                _directTime.Stop();
            }

            if (_direct is not null)
            {
                await ReportStoredAsync(token).ConfigureAwait(false);
            }
        }

        private sealed class Item
        {
            public Item(long chunk, byte[] id, byte[] data, int length)
            {
                Chunk = chunk;
                Id = id;
                Data = data;
                Length = length;
            }

            public long Chunk { get; }

            public byte[] Id { get; }

            public byte[] Data { get; }

            public int Length { get; }
        }
    }
}
