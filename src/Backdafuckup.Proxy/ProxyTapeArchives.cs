using Backdafuckup.Core.Repository;
using Backdafuckup.Storage.Remote;
using Backdafuckup.Tape.Agent;
using Backdafuckup.Tape.Crypto;
using Backdafuckup.Tape.Devices;
using Backdafuckup.Tape.Format;
using Backdafuckup.Tape.Scsi;

namespace Backdafuckup.Proxy;

/// <summary>
/// Tape on the proxy (spec 2026-11-24-1246): an archive file of a tape set written from a repository this proxy holds
/// to a tape drive the server opened on it, so the chunks go from the proxy's disk to its drive without crossing the
/// network. The server keeps the rest of the job (choosing and labelling tapes, the robot, the restore-point files and
/// the catalog) and waits while the proxy writes; the file is the same as the server would write.
/// </summary>
public sealed class ProxyTapeArchives(LocalTapeDevices devices, Action<string>? log = null, TimeProvider? time = null) : IHostedTapeArchives
{
    /// <summary>How often progress is reported, in stored bytes.</summary>
    private const long ProgressEvery = 64L << 20;

    public async Task<(TapeArchiveAnswer Answer, byte[] Locations)> WriteAsync(
        IChunkLocator repository, TapeArchiveArgs args, IReadOnlyList<ChunkId> chunks, IProgress<string>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(chunks);
        var device = devices.Get(args.DeviceId)
            ?? throw new InvalidOperationException("The tape drive is not open on this proxy for the server (its tape channel closed it); the archive file was not written.");
        var drive = new TapeDrive(new ScsiCommandRunner(device, $"the drive at {device.Path}", time), time) { PipelineBytes = 0 };
        await drive.ReadMediumAsync(cancellationToken).ConfigureAwait(false);
        var start = (await drive.ReadPositionAsync(cancellationToken).ConfigureAwait(false)).Block;
        var clock = new TransferClock();
        using var cipher = args.Key is { } key ? new AesGcmRecordCipher(key, args.SetId) : null;
        var header = TapeJson.Deserialize<TapeFileHeader>(System.Text.Encoding.UTF8.GetBytes(args.HeaderJson));
        var written = new List<ChunkLocation>();
        long chunkBytes = 0;
        long reported = 0;
        var stopped = false;
        try
        {
            var file = await TapeFileWriter.BeginAsync(new DriveBlocks(drive, clock), args.BlockSize, header, cipher, cancellationToken).ConfigureAwait(false);
            var plan = await repository.PlanReadAsync([.. chunks], cancellationToken).ConfigureAwait(false);
            await foreach (var chunk in repository.ReadStoredAsync(plan, cancellationToken).ConfigureAwait(false))
            {
                var body = TapeEntries.EncodeChunk(chunk.Id, chunk.Record.Span);
                var length = TapeFormat.RecordHeaderSize + body.Length + (cipher?.Overhead ?? 0);
                if (file.EarlyWarning || file.BytesWritten + length >= args.Limit)
                {
                    stopped = true;
                    break;
                }

                var position = await file.WriteRecordAsync(TapeFormat.Chunk, body, encrypt: true, cancellationToken).ConfigureAwait(false);
                written.Add(new ChunkLocation(chunk.Id, args.Sequence, args.FileNumber, position.Block, position.Offset, length));
                chunkBytes += chunk.Record.Length;
                if (chunkBytes - reported >= ProgressEvery)
                {
                    reported = chunkBytes;
                    progress?.Report(chunkBytes.ToString(System.Globalization.CultureInfo.InvariantCulture));
                }
            }

            await file.WriteRecordAsync(TapeFormat.ArchiveIndex, ChunkLocations.Encode(written), encrypt: true, cancellationToken).ConfigureAwait(false);
            var summary = await file.FinishAsync(synchronize: false, cancellationToken).ConfigureAwait(false);
            log?.Invoke($"Tape archive file {args.FileNumber} of tape #{args.Sequence} written from the repository to {device.Path}: {written.Count} chunk(s), " +
                        $"{summary.Bytes / (1024.0 * 1024):0.0} MiB in {clock.Elapsed.TotalSeconds:0.0} s at the drive{(stopped || file.EarlyWarning ? "; the tape is nearly full" : "")}.");
            return (new TapeArchiveAnswer(start, summary.FileId, summary.Blocks, summary.Bytes, summary.Records, summary.Sha256, chunkBytes, stopped, file.EarlyWarning, clock.Elapsed.TotalSeconds),
                ChunkLocations.Encode(written));
        }
        catch (TapeFullException ex)
        {
            log?.Invoke($"Tape archive file {args.FileNumber} of tape #{args.Sequence} was cut off at the end of the tape: {ex.Message}");
            return (new TapeArchiveAnswer(start, 0, 0, 0, 0, string.Empty, 0, true, true, clock.Elapsed.TotalSeconds, ex.Message), []);
        }
    }
}
