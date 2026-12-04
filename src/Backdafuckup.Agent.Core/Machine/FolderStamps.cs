namespace Backdafuckup.Agent.Core.Machine;

/// <summary>
/// Stamps of the files of a folder backup (spec 2026-12-04-1144-folder-change-detection): a value from the file system that
/// changes with every write it records, even when the file's times and size stay the same (registry hives are written so).
/// A file is taken over from the previous run only when its size, times, id and stamp are all the same.
/// </summary>
public static class FolderStamps
{
    /// <summary>Bytes of a stamp.</summary>
    public const int Length = 16;

    /// <summary>A digest of the file's NTFS file record (with its extension records), access times and log fields masked.</summary>
    public const string NtfsRecord = "ntfs-record-v1";

    /// <summary>The file's change journal number (ReFS), with the journal's id in the volume identity.</summary>
    public const string Usn = "usn-v1";
}

/// <summary>How a volume's files are stamped.</summary>
public sealed class FolderStampInfo
{
    /// <summary><see cref="FolderStamps.NtfsRecord"/>, <see cref="FolderStamps.Usn"/>, or "" when the files get no stamps.</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>The volume the stamps hold for (serial number, journal id): stamps of another identity are not compared.</summary>
    public string Identity { get; set; } = string.Empty;

    /// <summary>Why the files get no stamps (the file system, or what failed), for the warning.</summary>
    public string? Missing { get; set; }

    /// <summary>
    /// With no stamps: read every file (the file system has records, but they cannot be read now) instead of comparing size
    /// and times only (a file system without them, such as FAT).
    /// </summary>
    public bool ReadAll { get; set; }

    /// <summary>A remark for the log when stamps are taken (e.g. the volume's change journal is off).</summary>
    public string? Remark { get; set; }
}

/// <summary>A folder source that stamps its files.</summary>
public interface IFolderStamps
{
    FolderStampInfo Stamps { get; }

    /// <summary>The stamp of a file (<see cref="FolderStamps.Length"/> bytes), or null when it cannot be read: the file is read then.</summary>
    byte[]? Stamp(string path, FolderEntry entry);
}

/// <summary>For a source that cannot stamp its files.</summary>
public sealed class NoFolderStamps : IFolderStamps
{
    public NoFolderStamps(string missing, bool readAll)
    {
        Stamps = new FolderStampInfo { Missing = missing, ReadAll = readAll };
    }

    public FolderStampInfo Stamps { get; }

    public byte[]? Stamp(string path, FolderEntry entry) => null;
}
