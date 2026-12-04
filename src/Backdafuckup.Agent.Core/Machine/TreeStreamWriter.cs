using System;
using System.IO;
using System.Text;

namespace Backdafuckup.Agent.Core.Machine;

/// <summary>What the stat of an entry says (times in nanoseconds since 1970), as the tree stream carries it.</summary>
public struct TreeEntryStat
{
    public const int DirectoryMode = 0x41ED; // 040755

    public const int FileMode = 0x81A4; // 0100644

    public const int SymlinkMode = 0xA1FF; // 0120777

    public int Mode;

    public long MtimeNs;

    public long CtimeNs;

    public ulong Inode;

    public long Links;

    public long Size;
}

/// <summary>Why a file is read (the server's <c>TreeReadReason</c>), sent with each stamped file.</summary>
public enum TreeReadReason : byte
{
    None = 0,

    /// <summary>Not in the previous run (or there is none).</summary>
    New = 1,

    /// <summary>Its size, times or id differ.</summary>
    Changed = 2,

    /// <summary>Size, times and id are the same, but its file record changed.</summary>
    Record = 3,

    /// <summary>On the always-read list.</summary>
    Always = 4,

    /// <summary>The previous run's stamps cannot be compared (none, another kind, another volume).</summary>
    Uncompared = 5,

    /// <summary>Its stamp could not be read now.</summary>
    Unstamped = 6,
}

/// <summary>How a file's content ended.</summary>
public enum TreeFileEndKind : byte
{
    Complete = 0,
    Changed = 1,
    Short = 2,
}

/// <summary>
/// Writes the <c>BDFUTRE1</c> stream of a volume read file by file (the format of the server's <c>MoverTree</c>, spec
/// 2026-11-12-1952-kubernetes-file-level-volumes): the root folder's stat, then records depth first, each folder's entries
/// sorted by their name bytes. Integers are varints (signed ones zig-zag). Thread-safe per record.
/// </summary>
public sealed class TreeStreamWriter
{
    public const int MaxPiece = 4 * 1024 * 1024;

    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("BDFUTRE1");

    private readonly Stream _output;
    private readonly object _lock = new object();
    private readonly byte[] _scratch = new byte[16];

    public TreeStreamWriter(Stream output)
    {
        _output = output ?? throw new ArgumentNullException(nameof(output));
    }

    public void Header(TreeEntryStat root)
    {
        lock (_lock)
        {
            _output.Write(Magic, 0, Magic.Length);
            WriteStat(root);
        }
    }

    public void Enter(byte[] name, TreeEntryStat stat) => Named((byte)'D', name, stat);

    public void Leave()
    {
        lock (_lock)
        {
            _output.WriteByte((byte)'U');
        }
    }

    public void FileStart(byte[] name, TreeEntryStat stat) => Named((byte)'F', name, stat);

    /// <summary>A file read by an agent that stamps files (<c>G</c>): why, and its stamp (null: none).</summary>
    public void FileStart(byte[] name, TreeEntryStat stat, byte[]? stamp, TreeReadReason reason)
    {
        lock (_lock)
        {
            _output.WriteByte((byte)'G');
            Bytes(name);
            WriteStat(stat);
            _output.WriteByte((byte)reason);
            Bytes(stamp ?? Array.Empty<byte>());
        }
    }

    /// <summary>How the agent compares files with the previous run (<c>N</c>), once before the entries.</summary>
    public void ChangeDetection(string kind, string identity, string warning, string note)
    {
        lock (_lock)
        {
            _output.WriteByte((byte)'N');
            Bytes(Encoding.UTF8.GetBytes(kind));
            Bytes(Encoding.UTF8.GetBytes(identity));
            Bytes(Encoding.UTF8.GetBytes(warning));
            Bytes(Encoding.UTF8.GetBytes(note));
        }
    }

    public void Piece(byte[] data, int offset, int count)
    {
        if (count > MaxPiece)
        {
            throw new ArgumentException($"A piece has at most {MaxPiece} bytes.", nameof(count));
        }

        lock (_lock)
        {
            _output.WriteByte((byte)'C');
            UInt((ulong)count);
            _output.Write(data, offset, count);
        }
    }

    public void Hole(long length)
    {
        lock (_lock)
        {
            _output.WriteByte((byte)'0');
            UInt((ulong)length);
        }
    }

    /// <summary>A chunk of the current file the agent offered and stores itself (its number, SHA-256, length; an all-zero id for zeros).</summary>
    public void ChunkRef(long chunk, byte[] id, int length)
    {
        if (id is null || id.Length != 32)
        {
            throw new ArgumentException("A chunk id has 32 bytes.", nameof(id));
        }

        lock (_lock)
        {
            _output.WriteByte((byte)'K');
            UInt((ulong)chunk);
            _output.Write(id, 0, id.Length);
            UInt((ulong)length);
        }
    }

    public void FileEnd(TreeFileEndKind end, long length, bool holes, bool racy)
    {
        lock (_lock)
        {
            _output.WriteByte((byte)'Z');
            _output.WriteByte((byte)end);
            UInt((ulong)length);
            _output.WriteByte((byte)((holes ? 1 : 0) | (racy ? 2 : 0)));
        }
    }

    public void FileAbort(string reason)
    {
        lock (_lock)
        {
            _output.WriteByte((byte)'X');
            Bytes(Encoding.UTF8.GetBytes(reason));
        }
    }

    public void Unchanged(byte[] name, TreeEntryStat stat) => Named((byte)'S', name, stat);

    /// <summary>An unchanged file with its stamp (<c>T</c>).</summary>
    public void Unchanged(byte[] name, TreeEntryStat stat, byte[] stamp)
    {
        lock (_lock)
        {
            _output.WriteByte((byte)'T');
            Bytes(name);
            WriteStat(stat);
            Bytes(stamp);
        }
    }

    public void HardLink(byte[] name, TreeEntryStat stat) => Named((byte)'H', name, stat);

    public void Symlink(byte[] name, TreeEntryStat stat, byte[] target)
    {
        lock (_lock)
        {
            _output.WriteByte((byte)'L');
            Bytes(name);
            WriteStat(stat);
            Bytes(target);
        }
    }

    public void Issue(byte[] name, string reason)
    {
        lock (_lock)
        {
            _output.WriteByte((byte)'I');
            Bytes(name);
            Bytes(Encoding.UTF8.GetBytes(reason));
        }
    }

    public void Heartbeat(long entries, long bytes, string path)
    {
        lock (_lock)
        {
            _output.WriteByte((byte)'B');
            UInt((ulong)entries);
            UInt((ulong)bytes);
            Bytes(Encoding.UTF8.GetBytes(path));
            _output.Flush();
        }
    }

    public void End(long entries, long bytes)
    {
        lock (_lock)
        {
            _output.WriteByte((byte)'E');
            UInt((ulong)entries);
            UInt((ulong)bytes);
            _output.Flush();
        }
    }

    private void Named(byte type, byte[] name, TreeEntryStat stat)
    {
        lock (_lock)
        {
            _output.WriteByte(type);
            Bytes(name);
            WriteStat(stat);
        }
    }

    private void WriteStat(TreeEntryStat s)
    {
        UInt((ulong)s.Mode);
        Int(0); // uid
        Int(0); // gid
        Int(s.MtimeNs);
        Int(s.CtimeNs);
        UInt(s.Inode);
        Int(s.Links);
        Int(s.Size);
    }

    private void Bytes(byte[] value)
    {
        UInt((ulong)value.Length);
        _output.Write(value, 0, value.Length);
    }

    private void Int(long value) => UInt((ulong)((value << 1) ^ (value >> 63)));

    private void UInt(ulong value)
    {
        var n = 0;
        while (value >= 0x80)
        {
            _scratch[n++] = (byte)(value | 0x80);
            value >>= 7;
        }

        _scratch[n++] = (byte)value;
        _output.Write(_scratch, 0, n);
    }
}
