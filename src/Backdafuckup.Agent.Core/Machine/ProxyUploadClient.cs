using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Backdafuckup.Agent.Protocol;

namespace Backdafuckup.Agent.Core.Machine;

/// <summary>
/// Sends a disk's chunk records straight to the proxy that holds the repository (spec 2026-12-03-1937), on its data port:
/// TLS with the key the server named (nothing else is accepted), the server's one-time token, then one frame per record;
/// the proxy checks each record against its id, stores it into the restore point and answers. At most
/// <see cref="Window"/> bytes are sent and unanswered; a record is kept here until its answer came, so that it can go
/// through the server when the connection fails. Frames and answers as the proxy's <c>AgentUpload</c> reads and writes them.
/// </summary>
public sealed class ProxyUploadClient : IDisposable
{
    /// <summary>Record bytes sent and not yet answered, at most.</summary>
    public const int Window = 32 << 20;

    /// <summary>How long the agent tries to reach the proxy's addresses (all at once).</summary>
    public static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(3);

    /// <summary>How long the TLS handshake and the proxy's answer to the token may take.</summary>
    public static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(15);

    /// <summary>How long the proxy may leave records unanswered (while the window is full, or at the end) before the connection counts as failed.</summary>
    public static TimeSpan AnswerTimeout { get; set; } = TimeSpan.FromMinutes(5);

    private const int HeaderLength = 4 + 32 + 4;
    private const int AnswerHeaderLength = 4 + 1 + 8 + 2;
    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("BDFUAGU1");

    private readonly TcpClient _tcp;
    private readonly SslStream _tls;
    private readonly object _lock = new object();
    private readonly Dictionary<uint, Pending> _pending = new Dictionary<uint, Pending>();
    private readonly List<MachineStored> _stored = new List<MachineStored>();
    private readonly SemaphoreSlim _answered = new SemaphoreSlim(0);
    private readonly byte[] _header = new byte[HeaderLength];
    private readonly Task _reader;
    private long _unanswered;
    private uint _sequence;
    private string? _failure;
    private bool _ended;

    private ProxyUploadClient(TcpClient tcp, SslStream tls, string endpoint)
    {
        _tcp = tcp;
        _tls = tls;
        Endpoint = endpoint;
        _reader = Task.Run(ReadAnswersAsync);
    }

    /// <summary>The address (host:port) that took the connection.</summary>
    public string Endpoint { get; }

    /// <summary>Why the connection failed (the proxy's reason for a refused record, or the network error); null while it works.</summary>
    public string? Failure
    {
        get
        {
            lock (_lock)
            {
                return _failure;
            }
        }
    }

    /// <summary>Record bytes sent to the proxy and answered as stored or present.</summary>
    public long SentBytes { get; private set; }

    /// <summary>Answered chunks not taken yet.</summary>
    public int StoredCount
    {
        get
        {
            lock (_lock)
            {
                return _stored.Count;
            }
        }
    }

    /// <summary>
    /// Connects to the first of <paramref name="direct"/>'s endpoints that answers (all are tried at once, the order
    /// decides among those that answer), with TLS pinned to its key, and presents the token. Returns the client, or why
    /// none could be used: each address with its error.
    /// </summary>
    public static async Task<(ProxyUploadClient? Client, string? Failure)> ConnectAsync(MachineDirect direct, CancellationToken cancellationToken)
    {
        if (direct is null)
        {
            throw new ArgumentNullException(nameof(direct));
        }

        if (direct.Endpoints.Count == 0)
        {
            return (null, "the server named no address of the proxy");
        }

        var failures = new List<string>();
        var probes = direct.Endpoints.Select(e => ProbeAsync(e, cancellationToken)).ToList();
        try
        {
            await Task.WhenAll(probes).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            foreach (var probe in probes.Where(p => p.Status == TaskStatus.RanToCompletion))
            {
                probe.Result.Client?.Dispose();
            }

            throw;
        }

        ProxyUploadClient? chosen = null;
        for (var i = 0; i < probes.Count; i++)
        {
            var (tcp, error) = probes[i].Result;
            if (tcp is null)
            {
                failures.Add($"{direct.Endpoints[i]}: {error}");
                continue;
            }

            if (chosen is not null)
            {
                tcp.Dispose();
                continue;
            }

            try
            {
                chosen = await HandshakeAsync(tcp, direct, direct.Endpoints[i], cancellationToken).ConfigureAwait(false);
            }
            catch (Refused refused)
            {
                tcp.Dispose();
                failures.Add($"{direct.Endpoints[i]}: {refused.Message}");
                foreach (var rest in probes.Skip(i + 1).Select(p => p.Result.Client))
                {
                    rest?.Dispose();
                }

                break;
            }
            catch (Exception ex) when (ex is IOException or SocketException or AuthenticationException or TimeoutException or ObjectDisposedException or InvalidDataException)
            {
                tcp.Dispose();
                failures.Add($"{direct.Endpoints[i]}: {Describe(ex)}");
            }
        }

        return chosen is not null ? (chosen, null) : (null, string.Join("; ", failures));
    }

    private static async Task<(TcpClient? Client, string? Error)> ProbeAsync(string endpoint, CancellationToken cancellationToken)
    {
        if (!TrySplit(endpoint, out var host, out var port))
        {
            return (null, "not an address with a port");
        }

        var tcp = new TcpClient(host.Contains(':') ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork) { NoDelay = true };
        try
        {
            var connect = tcp.ConnectAsync(host, port);
            var finished = await Task.WhenAny(connect, Task.Delay(ProbeTimeout, cancellationToken)).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (finished != connect)
            {
                tcp.Dispose();
                _ = connect.ContinueWith(t => t.Exception, TaskScheduler.Default);
                return (null, $"no answer within {ProbeTimeout.TotalSeconds:0} s");
            }

            await connect.ConfigureAwait(false);
            return (tcp, null);
        }
        catch (Exception ex) when (ex is SocketException or IOException or ObjectDisposedException)
        {
            tcp.Dispose();
            return (null, Describe(ex));
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    private static async Task<ProxyUploadClient> HandshakeAsync(TcpClient tcp, MachineDirect direct, string endpoint, CancellationToken cancellationToken)
    {
        var pin = direct.Pin.Trim().ToLowerInvariant();
        string? seen = null;
        var tls = new SslStream(tcp.GetStream(), false, (_, certificate, _, _) =>
        {
            if (certificate is null)
            {
                return false;
            }

            seen = ServerCertificatePin.SpkiSha256(certificate.GetRawCertData());
            return string.Equals(seen, pin, StringComparison.Ordinal);
        });
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(HandshakeTimeout);
        using (timeout.Token.Register(tcp.Dispose))
        {
            try
            {
                await tls.AuthenticateAsClientAsync(TrySplit(endpoint, out var host, out _) ? host : endpoint, null, SslProtocols.None, false).ConfigureAwait(false);
            }
            catch (AuthenticationException) when (seen is not null && seen != pin)
            {
                tls.Dispose();
                throw new Refused($"its TLS key ({seen.Substring(0, 16)}…) is not the one the server named ({pin.Substring(0, Math.Min(16, pin.Length))}…)");
            }
            catch (Exception) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                tls.Dispose();
                throw new TimeoutException($"the TLS handshake took longer than {HandshakeTimeout.TotalSeconds:0} s");
            }

            var token = Encoding.ASCII.GetBytes(direct.Token);
            var hello = new byte[Magic.Length + 16 + 2 + 2 + token.Length];
            Buffer.BlockCopy(Magic, 0, hello, 0, Magic.Length);
            Buffer.BlockCopy(Guid.NewGuid().ToByteArray(), 0, hello, 8, 16);
            hello[24] = 0;
            hello[25] = 1;
            hello[26] = (byte)(token.Length >> 8);
            hello[27] = (byte)token.Length;
            Buffer.BlockCopy(token, 0, hello, 28, token.Length);
            try
            {
                await tls.WriteAsync(hello, 0, hello.Length, timeout.Token).ConfigureAwait(false);
                await tls.FlushAsync(timeout.Token).ConfigureAwait(false);
                var head = await ReadExactlyAsync(tls, 3, timeout.Token).ConfigureAwait(false) ?? throw new IOException("the proxy closed the connection after the token");
                var reason = await ReadExactlyAsync(tls, (head[1] << 8) | head[2], timeout.Token).ConfigureAwait(false) ?? throw new IOException("the proxy's answer ended early");
                if (head[0] != 0)
                {
                    tls.Dispose();
                    throw new Refused($"the proxy refused the token: {Encoding.UTF8.GetString(reason)}");
                }
            }
            catch (Exception) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                tls.Dispose();
                throw new TimeoutException($"the proxy did not answer the token within {HandshakeTimeout.TotalSeconds:0} s");
            }
        }

        return new ProxyUploadClient(tcp, tls, endpoint);
    }

    /// <summary>
    /// Sends one record (copied; <paramref name="record"/> can be reused at once). Waits while the window is full; throws
    /// <see cref="IOException"/> once the connection failed (<see cref="Failure"/> says why).
    /// </summary>
    public async Task SendAsync(long chunk, byte[] id, byte[] record, int length, CancellationToken cancellationToken)
    {
        if (id is null || id.Length != 32)
        {
            throw new ArgumentException("A chunk id has 32 bytes.", nameof(id));
        }

        uint sequence;
        while (true)
        {
            lock (_lock)
            {
                if (_failure is not null)
                {
                    throw new IOException(_failure);
                }

                if (_unanswered == 0 || _unanswered + length <= Window)
                {
                    sequence = ++_sequence;
                    var copy = ArrayPool<byte>.Shared.Rent(length);
                    Buffer.BlockCopy(record, 0, copy, 0, length);
                    _pending[sequence] = new Pending(chunk, id, copy, length);
                    _unanswered += length;
                    break;
                }
            }

            if (!await _answered.WaitAsync(AnswerTimeout, cancellationToken).ConfigureAwait(false))
            {
                Abort($"the proxy answered nothing for {AnswerTimeout.TotalMinutes:0.#} minutes");
            }
        }

        WriteLittleEndian(_header, 0, sequence);
        Buffer.BlockCopy(id, 0, _header, 4, 32);
        WriteLittleEndian(_header, 36, (uint)length);
        try
        {
            await _tls.WriteAsync(_header, 0, HeaderLength, cancellationToken).ConfigureAwait(false);
            await _tls.WriteAsync(record, 0, length, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            throw new IOException(Fail(Describe(ex)), ex);
        }
    }

    /// <summary>Says that no more records follow and waits for the proxy's answers to all of them; throws <see cref="IOException"/> when some stay unanswered.</summary>
    public async Task CompleteAsync(CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            if (_failure is not null)
            {
                throw new IOException(_failure);
            }

            _ended = true;
        }

        try
        {
            await _tls.WriteAsync(new byte[HeaderLength], 0, HeaderLength, cancellationToken).ConfigureAwait(false);
            await _tls.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            throw new IOException(Fail(Describe(ex)), ex);
        }

        using (cancellationToken.Register(() => Abort("stopped")))
        {
            if (await Task.WhenAny(_reader, Task.Delay(AnswerTimeout, cancellationToken)).ConfigureAwait(false) != _reader)
            {
                Abort($"the proxy did not answer the last records within {AnswerTimeout.TotalMinutes:0.#} minutes");
            }

            await _reader.ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        lock (_lock)
        {
            if (_failure is not null)
            {
                throw new IOException(_failure);
            }
        }
    }

    /// <summary>The chunks answered as stored (or present) since the last call.</summary>
    public List<MachineStored> TakeStored()
    {
        lock (_lock)
        {
            var taken = new List<MachineStored>(_stored);
            _stored.Clear();
            return taken;
        }
    }

    /// <summary>After a failure: the records sent and not answered, to go through the server (the client stays failed).</summary>
    public List<(long Chunk, byte[] Id, byte[] Record, int Length)> TakeUnanswered()
    {
        lock (_lock)
        {
            var taken = _pending.OrderBy(p => p.Key).Select(p => (p.Value.Chunk, p.Value.Id, p.Value.Record, p.Value.Length)).ToList();
            _pending.Clear();
            _unanswered = 0;
            return taken;
        }
    }

    public void Dispose() => Abort("closed");

    /// <summary>Fails the connection with <paramref name="why"/> (unless it failed already) and closes it, which ends the answer reader.</summary>
    private void Abort(string why)
    {
        Fail(why);
        _tls.Dispose();
        _tcp.Dispose();
    }

    private async Task ReadAnswersAsync()
    {
        try
        {
            while (true)
            {
                var head = await ReadExactlyAsync(_tls, AnswerHeaderLength, CancellationToken.None).ConfigureAwait(false);
                if (head is null)
                {
                    lock (_lock)
                    {
                        if (!_ended || _pending.Count > 0)
                        {
                            Fail(_pending.Count > 0 ? $"the proxy closed the connection with {_pending.Count} chunk(s) unanswered" : "the proxy closed the connection");
                        }
                    }

                    return;
                }

                var sequence = ReadUInt32(head, 0);
                var status = head[4];
                var storedBytes = (long)ReadUInt32(head, 5) | ((long)ReadUInt32(head, 9) << 32);
                var reasonLength = head[13] | (head[14] << 8);
                var reason = reasonLength == 0 ? null : await ReadExactlyAsync(_tls, reasonLength, CancellationToken.None).ConfigureAwait(false);
                lock (_lock)
                {
                    if (!_pending.TryGetValue(sequence, out var pending))
                    {
                        Fail($"the proxy answered record {sequence}, which it was not sent");
                        return;
                    }

                    if (status > 1)
                    {
                        Fail($"the proxy refused chunk {pending.Chunk}: {(reason is null ? "no reason given" : Encoding.UTF8.GetString(reason))}");
                        return;
                    }

                    _pending.Remove(sequence);
                    _unanswered -= pending.Length;
                    SentBytes += pending.Length;
                    _stored.Add(new MachineStored(pending.Chunk, pending.Id, status == 0, storedBytes));
                    ArrayPool<byte>.Shared.Return(pending.Record);
                }

                _answered.Release();
            }
        }
        catch (Exception ex)
        {
            Fail(Describe(ex));
        }
    }

    private string Fail(string why)
    {
        string failure;
        lock (_lock)
        {
            failure = _failure ??= why;
        }

        _answered.Release();
        return failure;
    }

    private static async Task<byte[]?> ReadExactlyAsync(Stream stream, int length, CancellationToken cancellationToken)
    {
        var buffer = new byte[length];
        var read = 0;
        while (read < length)
        {
            var n = await stream.ReadAsync(buffer, read, length - read, cancellationToken).ConfigureAwait(false);
            if (n == 0)
            {
                return read == 0 ? null : throw new IOException("the connection ended inside an answer");
            }

            read += n;
        }

        return buffer;
    }

    private static bool TrySplit(string endpoint, out string host, out int port)
    {
        host = string.Empty;
        port = 0;
        var colon = endpoint.LastIndexOf(':');
        if (colon <= 0 || !int.TryParse(endpoint.Substring(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out port) || port is <= 0 or > 65535)
        {
            return false;
        }

        host = endpoint.Substring(0, colon);
        if (host.StartsWith("[", StringComparison.Ordinal) && host.EndsWith("]", StringComparison.Ordinal))
        {
            host = host.Substring(1, host.Length - 2);
        }

        return host.Length > 0;
    }

    private static string Describe(Exception ex) => ex switch
    {
        SocketException socket => $"{socket.SocketErrorCode} ({socket.Message})",
        IOException { InnerException: SocketException inner } => $"{inner.SocketErrorCode} ({inner.Message})",
        _ => ex.Message,
    };

    private static void WriteLittleEndian(byte[] buffer, int offset, uint value)
    {
        buffer[offset] = (byte)value;
        buffer[offset + 1] = (byte)(value >> 8);
        buffer[offset + 2] = (byte)(value >> 16);
        buffer[offset + 3] = (byte)(value >> 24);
    }

    private static uint ReadUInt32(byte[] buffer, int offset) =>
        buffer[offset] | ((uint)buffer[offset + 1] << 8) | ((uint)buffer[offset + 2] << 16) | ((uint)buffer[offset + 3] << 24);

    private sealed class Pending
    {
        public Pending(long chunk, byte[] id, byte[] record, int length)
        {
            Chunk = chunk;
            Id = id;
            Record = record;
            Length = length;
        }

        public long Chunk { get; }

        public byte[] Id { get; }

        public byte[] Record { get; }

        public int Length { get; }
    }

    /// <summary>The proxy is reachable, but refuses: its key is another, or the token is not taken; no other address helps.</summary>
    private sealed class Refused : Exception
    {
        public Refused(string message)
            : base(message)
        {
        }
    }
}
