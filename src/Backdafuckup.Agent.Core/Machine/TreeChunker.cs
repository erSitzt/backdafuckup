using System;
using System.Buffers;
using System.Security.Cryptography;

namespace Backdafuckup.Agent.Core.Machine;

/// <summary>Where the walker puts a file's content, between its start and its end in the tree stream.</summary>
public interface ITreeContent
{
    /// <summary>A file's content begins.</summary>
    void Start();

    /// <summary>Read bytes of the file (the buffer can be reused at once).</summary>
    void Data(byte[] buffer, int count);

    /// <summary>A run of zeros (read as such; sent as a hole).</summary>
    void Hole(long length);

    /// <summary>The file is read (in full, or shorter): what is left of it goes out before its end.</summary>
    void End();

    /// <summary>Reading the file failed: what is left of it is dropped.</summary>
    void Abort();

    /// <summary>The walk is over: everything sent is stored before the stream's end.</summary>
    void Finish();
}

/// <summary>Content as the server cuts it: pieces and holes in the stream.</summary>
public sealed class PieceContent : ITreeContent
{
    private readonly TreeStreamWriter _writer;

    public PieceContent(TreeStreamWriter writer) => _writer = writer ?? throw new ArgumentNullException(nameof(writer));

    public void Start()
    {
    }

    public void Data(byte[] buffer, int count) => _writer.Piece(buffer, 0, count);

    public void Hole(long length) => _writer.Hole(length);

    public void End()
    {
    }

    public void Abort()
    {
    }

    public void Finish()
    {
    }
}

/// <summary>Takes the chunks the agent cut: offers them, uploads what the repository lacks, and has them confirmed.</summary>
public interface ITreeChunkSink
{
    /// <summary>
    /// A chunk to offer; <paramref name="data"/> (rented from <see cref="ArrayPool{T}.Shared"/>) is the sink's now, to return when
    /// done. Blocks while too many chunks are on their way; throws once the sink failed.
    /// </summary>
    void Submit(long chunk, byte[] id, byte[] data, int length);

    /// <summary>Waits until every chunk submitted is in the repository; throws when one could not be stored.</summary>
    void Finish();
}

/// <summary>
/// Cuts each file's content into chunks of the repository's chunk size, from the file's start, the way the server would
/// (spec 2026-12-03-1937): a whole chunk of a hole, and a chunk of zeros, is the zero id (not offered); a file of at most
/// <see cref="InlineLimit"/> bytes without a chunk goes as a piece (kept inline in the listing). Each chunk is named in the
/// stream right away and handed to the sink, which offers and stores it; the stream ends only once all are stored.
/// </summary>
public sealed class TreeChunker : ITreeContent
{
    /// <summary>Content up to this size is kept inside the listing (the server's <c>ChunkStreams.InlineLimit</c>).</summary>
    public const int InlineLimit = 512;

    private static readonly byte[] ZeroId = new byte[32];

    private readonly TreeStreamWriter _writer;
    private readonly ITreeChunkSink _sink;
    private readonly HashAlgorithm _sha;
    private readonly int _chunkSize;
    private byte[] _piece;
    private int _filled;
    private bool _named;
    private long _next;

    public TreeChunker(TreeStreamWriter writer, int chunkSize, ITreeChunkSink sink, HashAlgorithm sha)
    {
        if (chunkSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(chunkSize), "The server named no chunk size.");
        }

        _writer = writer ?? throw new ArgumentNullException(nameof(writer));
        _sink = sink ?? throw new ArgumentNullException(nameof(sink));
        _sha = sha ?? throw new ArgumentNullException(nameof(sha));
        _chunkSize = chunkSize;
        _piece = ArrayPool<byte>.Shared.Rent(chunkSize);
    }

    /// <summary>Chunks named with data (not zeros) so far: they are numbered 0, 1, … in the stream.</summary>
    public long Chunks => _next;

    public void Start()
    {
        _filled = 0;
        _named = false;
    }

    public void Data(byte[] buffer, int count)
    {
        var offset = 0;
        while (offset < count)
        {
            var n = Math.Min(count - offset, _chunkSize - _filled);
            Buffer.BlockCopy(buffer, offset, _piece, _filled, n);
            _filled += n;
            offset += n;
            if (_filled == _chunkSize)
            {
                Flush();
            }
        }
    }

    public void Hole(long length)
    {
        while (length > 0)
        {
            if (_filled == 0 && length >= _chunkSize)
            {
                // A whole chunk of zeros: not hashed, not stored.
                _writer.ChunkRef(0, ZeroId, _chunkSize);
                _named = true;
                length -= _chunkSize;
                continue;
            }

            var n = (int)Math.Min(length, _chunkSize - _filled);
            Array.Clear(_piece, _filled, n);
            _filled += n;
            length -= n;
            if (_filled == _chunkSize)
            {
                Flush();
            }
        }
    }

    public void End()
    {
        if (_filled == 0)
        {
            return;
        }

        if (!_named && _filled <= InlineLimit)
        {
            _writer.Piece(_piece, 0, _filled);
            _filled = 0;
            return;
        }

        Flush();
    }

    public void Abort() => _filled = 0;

    public void Finish() => _sink.Finish();

    private void Flush()
    {
        var length = _filled;
        _filled = 0;
        _named = true;
        if (IsZero(_piece, length))
        {
            _writer.ChunkRef(0, ZeroId, length);
            return;
        }

        var id = _sha.ComputeHash(_piece, 0, length);
        var chunk = _next++;
        _writer.ChunkRef(chunk, id, length);

        // The sink owns the buffer now; the next chunk is cut into another one.
        var piece = _piece;
        _piece = ArrayPool<byte>.Shared.Rent(_chunkSize);
        _sink.Submit(chunk, id, piece, length);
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
}
