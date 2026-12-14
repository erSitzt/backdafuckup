using DiscUtils.Registry;
using DiscUtils.Streams;

namespace Backdafuckup.FileLevel;

/// <summary>
/// Opens a Windows registry hive of a backup. A hive that is not clean (its two sequence numbers differ: changes still
/// in <c>.LOG1</c>/<c>.LOG2</c>, as in a crash-consistent backup of a running Windows) is read with those logs replayed in
/// memory, as Windows replays them at its next start; without usable logs, as it was last written. Nothing in the
/// backup changes.
/// </summary>
public static class GuestRegistry
{
    /// <summary>The largest hive read into memory (a SOFTWARE hive is some 100 MiB).</summary>
    private const long MaxHiveBytes = 1L << 30;

    /// <summary>The hive at <paramref name="hivePath"/> (such as <c>Windows/System32/config/SYSTEM</c>), owned by the caller.</summary>
    public static RegistryHive Open(IGuestFileSystem fs, string hivePath)
    {
        ArgumentNullException.ThrowIfNull(fs);
        var stream = fs.OpenRead(GuestPath.Parse(hivePath));
        byte[] hive;
        try
        {
            var baseBlock = new byte[4096];
            var read = stream.ReadAtLeast(baseBlock, baseBlock.Length, throwOnEndOfStream: false);
            if (read < baseBlock.Length || IsClean(baseBlock))
            {
                // Clean (or too short for a hive, which the parser reports): read in place, as needed.
                stream.Position = 0;
                return new RegistryHive(stream, Ownership.Dispose);
            }

            hive = ReadAll(stream, hivePath);
        }
        catch
        {
            stream.Dispose();
            throw;
        }

        stream.Dispose();
        var copy = new MemoryStream();
        copy.Write(hive);
        copy.Position = 0;

        // Not clean: the logs that are there are replayed (in memory: the stream is a copy).
        var logs = new List<Stream>();
        foreach (var suffix in (string[])[".LOG1", ".LOG2"])
        {
            if (ReadIfThere(fs, hivePath + suffix) is { } log)
            {
                logs.Add(new MemoryStream(log, writable: false));
            }
        }

        try
        {
            if (logs.Count > 0)
            {
                try
                {
                    return new RegistryHive(copy, Ownership.Dispose, [.. logs]);
                }
                catch (Exception ex) when (ex is RegistryCorruptException or InvalidDataException or IOException or ArgumentException)
                {
                    // Logs that do not fit: the hive as last written, below.
                }
            }
        }
        finally
        {
            foreach (var log in logs)
            {
                log.Dispose();
            }
        }

        // No usable logs: the hive as it was last written (what Windows has when its logs are lost).
        copy.Dispose();
        return new RegistryHive(new MemoryStream(MarkClean(hive)), Ownership.Dispose);
    }

    /// <summary>A copy whose second sequence number equals the first, with the base block's checksum (XOR of its first 127 double words) set again.</summary>
    private static byte[] MarkClean(byte[] hive)
    {
        var copy = (byte[])hive.Clone();
        BitConverter.GetBytes(BitConverter.ToUInt32(copy, 4)).CopyTo(copy, 8);
        var checksum = 0u;
        for (var i = 0; i < 508; i += 4)
        {
            checksum ^= BitConverter.ToUInt32(copy, i);
        }

        BitConverter.GetBytes(checksum).CopyTo(copy, 508);
        return copy;
    }

    /// <summary>Whether the hive's two sequence numbers in its base block agree (no changes left in its logs).</summary>
    public static bool IsClean(ReadOnlySpan<byte> hive) =>
        hive.Length >= 4096 && BitConverter.ToUInt32(hive[4..8]) == BitConverter.ToUInt32(hive[8..12]);

    private static byte[]? ReadIfThere(IGuestFileSystem fs, string path)
    {
        var guestPath = GuestPath.Parse(path);
        try
        {
            if (fs.Stat(guestPath).Kind != GuestEntryKind.File)
            {
                return null;
            }
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }

        using var stream = fs.OpenRead(guestPath);
        return ReadAll(stream, path);
    }

    private static byte[] ReadAll(Stream stream, string path)
    {
        if (stream.Length > MaxHiveBytes)
        {
            throw new InvalidDataException($"{path} has {stream.Length} bytes; a registry hive of more than {MaxHiveBytes >> 20} MiB is not read.");
        }

        var bytes = new byte[stream.Length];
        stream.Position = 0;
        stream.ReadExactly(bytes);
        return bytes;
    }
}
