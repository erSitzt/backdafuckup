using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Backdafuckup.Agent.Core.Machine;

/// <summary>What the previous run saw of a file: it is unchanged when all four are the same now (and its stamp, if compared).</summary>
public struct PreviousTreeFile
{
    public long Size;

    public long MtimeNs;

    public long CtimeNs;

    public ulong Inode;

    /// <summary>Its stamp's 16 bytes, when it has one (<see cref="Stamped"/>).</summary>
    public ulong StampLow;

    public ulong StampHigh;

    public bool Stamped;

    public bool Matches(TreeEntryStat stat) => stat.Size == Size && stat.MtimeNs == MtimeNs && stat.CtimeNs == CtimeNs && stat.Inode == Inode;

    /// <summary>Whether <paramref name="stamp"/> (16 bytes) is the one it had.</summary>
    public bool SameStamp(byte[]? stamp) => Stamped && stamp is { Length: FolderStamps.Length } && BitConverter.ToUInt64(stamp, 0) == StampLow && BitConverter.ToUInt64(stamp, 8) == StampHigh;
}

/// <summary>
/// The files of a volume's previous run whose content can be taken over (the server's <c>BDFUPRV1</c> stream), by their
/// path from the tree's root ("/"-separated, the names' UTF-8). <c>BDFUPRV2</c> adds the tree's stamp kind and volume
/// identity and each file's stamp (spec 2026-12-04-1144-folder-change-detection).
/// </summary>
public sealed class PreviousTree
{
    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("BDFUPRV1");

    private static readonly byte[] StampedMagic = Encoding.ASCII.GetBytes("BDFUPRV2");

    /// <summary>The server sent stamps (v2): <see cref="StampKind"/> and <see cref="StampIdentity"/> say how they were taken.</summary>
    public bool Stamped { get; private set; }

    /// <summary>The kind of the previous run's stamps ("" for none).</summary>
    public string StampKind { get; private set; } = string.Empty;

    public string StampIdentity { get; private set; } = string.Empty;

    private readonly Dictionary<string, PreviousTreeFile> _files = new Dictionary<string, PreviousTreeFile>(StringComparer.Ordinal);

    public int Count => _files.Count;

    public bool TryGet(string path, out PreviousTreeFile file) => _files.TryGetValue(path, out file);

    public static PreviousTree Read(Stream input)
    {
        if (input is null)
        {
            throw new ArgumentNullException(nameof(input));
        }

        var reader = new Reader(input);
        var magic = new byte[Magic.Length];
        for (var i = 0; i < magic.Length; i++)
        {
            magic[i] = reader.Byte();
        }

        var tree = new PreviousTree();
        if (magic.SequenceEqual(StampedMagic))
        {
            tree.Stamped = true;
            tree.StampKind = reader.Name();
            tree.StampIdentity = reader.Name();
        }
        else if (!magic.SequenceEqual(Magic))
        {
            throw new InvalidDataException("The server's previous tree has no BDFUPRV1 or BDFUPRV2 header.");
        }

        var path = new List<string>();
        while (true)
        {
            var kind = reader.Byte();
            switch (kind)
            {
                case (byte)'D':
                    path.Add(reader.Name());
                    break;
                case (byte)'U':
                    if (path.Count == 0)
                    {
                        throw new InvalidDataException("The server's previous tree leaves its root.");
                    }

                    path.RemoveAt(path.Count - 1);
                    break;
                case (byte)'F':
                {
                    var name = reader.Name();
                    var file = new PreviousTreeFile { Size = reader.Int(), MtimeNs = reader.Int(), CtimeNs = reader.Int(), Inode = reader.UInt() };
                    if (tree.Stamped)
                    {
                        var stamp = reader.Bytes();
                        if (stamp.Length == FolderStamps.Length)
                        {
                            file.Stamped = true;
                            file.StampLow = BitConverter.ToUInt64(stamp, 0);
                            file.StampHigh = BitConverter.ToUInt64(stamp, 8);
                        }
                        else if (stamp.Length != 0)
                        {
                            throw new InvalidDataException($"The server's previous tree has a stamp of {stamp.Length} bytes for {name}.");
                        }
                    }

                    tree._files[Join(path, name)] = file;
                    break;
                }

                case (byte)'E':
                    return tree;
                default:
                    throw new InvalidDataException($"The server's previous tree has a record of unknown type {kind}.");
            }
        }
    }

    public static string Join(IReadOnlyList<string> folders, string name)
    {
        var builder = new StringBuilder();
        foreach (var folder in folders)
        {
            builder.Append(folder).Append('/');
        }

        return builder.Append(name).ToString();
    }

    private sealed class Reader
    {
        private readonly Stream _input;

        public Reader(Stream input) => _input = input;

        public byte Byte()
        {
            var value = _input.ReadByte();
            return value < 0 ? throw new EndOfStreamException("The server's previous tree ended early.") : (byte)value;
        }

        public string Name() => Encoding.UTF8.GetString(Bytes());

        public byte[] Bytes()
        {
            var length = checked((int)UInt());
            if (length > 64 * 1024)
            {
                throw new InvalidDataException($"The server's previous tree has a name of {length} bytes.");
            }

            var bytes = new byte[length];
            for (var read = 0; read < length;)
            {
                var n = _input.Read(bytes, read, length - read);
                if (n <= 0)
                {
                    throw new EndOfStreamException("The server's previous tree ended early.");
                }

                read += n;
            }

            return bytes;
        }

        public long Int()
        {
            var value = UInt();
            return (long)(value >> 1) ^ -(long)(value & 1);
        }

        public ulong UInt()
        {
            ulong value = 0;
            for (var shift = 0; shift < 64; shift += 7)
            {
                var b = Byte();
                value |= (ulong)(b & 0x7F) << shift;
                if (b < 0x80)
                {
                    return value;
                }
            }

            throw new InvalidDataException("The server's previous tree has a varint that is too long.");
        }
    }
}
