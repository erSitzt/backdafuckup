using System.Formats.Asn1;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Backdafuckup.Server.Ldap;

/// <summary>How the connection to a domain controller is encrypted: TLS from the start (LDAPS, 636) or after StartTLS (389). Never plain.</summary>
public enum LdapTransport
{
    Ldaps,
    StartTls,
}

/// <summary>An LDAP result code other than success (RFC 4511 §4.1.9), with the server's message.</summary>
public sealed class LdapResultException(int code, string message, string? diagnostic) : Exception(message + (string.IsNullOrEmpty(diagnostic) ? string.Empty : $" ({diagnostic})"))
{
    public const int InvalidCredentials = 49;

    public int Code { get; } = code;

    public string? Diagnostic { get; } = diagnostic;
}

/// <summary>An entry of a search result: its DN and attributes (values as bytes; names compared ignoring case).</summary>
public sealed class LdapEntry(string dn, Dictionary<string, List<byte[]>> attributes)
{
    public string Dn { get; } = dn;

    public IReadOnlyDictionary<string, List<byte[]>> Attributes { get; } = attributes;

    public string? String(string name) => Attributes.TryGetValue(name, out var values) && values.Count > 0 ? Encoding.UTF8.GetString(values[0]) : null;

    public IEnumerable<string> Strings(string name) => Attributes.TryGetValue(name, out var values) ? values.Select(v => Encoding.UTF8.GetString(v)) : [];

    public byte[]? Bytes(string name) => Attributes.TryGetValue(name, out var values) && values.Count > 0 ? values[0] : null;
}

/// <summary>An LDAP search filter (RFC 4511 §4.5.1), built from parts: values are never parsed from text, so nothing can be injected.</summary>
public abstract class LdapFilter
{
    public static LdapFilter And(params LdapFilter[] parts) => new Set(0, parts);

    public static LdapFilter Or(params LdapFilter[] parts) => new Set(1, parts);

    public static LdapFilter Equal(string attribute, string value) => new Equality(attribute, Encoding.UTF8.GetBytes(value));

    public static LdapFilter Equal(string attribute, byte[] value) => new Equality(attribute, value);

    public static LdapFilter Present(string attribute) => new Presence(attribute);

    /// <summary>An extensible match, e.g. member:1.2.840.113556.1.4.1941:=&lt;DN&gt; (LDAP_MATCHING_RULE_IN_CHAIN: nested groups).</summary>
    public static LdapFilter Extensible(string rule, string attribute, string value) => new Extended(rule, attribute, value);

    internal abstract void Write(AsnWriter writer);

    private sealed class Set(int tag, LdapFilter[] parts) : LdapFilter
    {
        internal override void Write(AsnWriter writer)
        {
            using (writer.PushSetOf(new Asn1Tag(TagClass.ContextSpecific, tag, isConstructed: true)))
            {
                foreach (var part in parts)
                {
                    part.Write(writer);
                }
            }
        }
    }

    private sealed class Equality(string attribute, byte[] value) : LdapFilter
    {
        internal override void Write(AsnWriter writer)
        {
            using (writer.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 3, isConstructed: true)))
            {
                writer.WriteOctetString(Encoding.UTF8.GetBytes(attribute));
                writer.WriteOctetString(value);
            }
        }
    }

    private sealed class Presence(string attribute) : LdapFilter
    {
        internal override void Write(AsnWriter writer) => writer.WriteOctetString(Encoding.UTF8.GetBytes(attribute), new Asn1Tag(TagClass.ContextSpecific, 7));
    }

    private sealed class Extended(string rule, string attribute, string value) : LdapFilter
    {
        internal override void Write(AsnWriter writer)
        {
            using (writer.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 9, isConstructed: true)))
            {
                writer.WriteOctetString(Encoding.UTF8.GetBytes(rule), new Asn1Tag(TagClass.ContextSpecific, 1));
                writer.WriteOctetString(Encoding.UTF8.GetBytes(attribute), new Asn1Tag(TagClass.ContextSpecific, 2));
                writer.WriteOctetString(Encoding.UTF8.GetBytes(value), new Asn1Tag(TagClass.ContextSpecific, 3));
            }
        }
    }
}

/// <summary>
/// A small LDAP v3 client (RFC 4511) for signing in against Active Directory: simple bind, search and StartTLS, always over
/// TLS through <see cref="SslStream"/>, so that the certificate check is ours on every platform (the host's trust store
/// and the host name, or a pinned public key). BER through System.Formats.Asn1; no referrals are followed.
/// </summary>
public sealed class LdapClient : IAsyncDisposable
{
    private const string StartTlsOid = "1.3.6.1.4.1.1466.20037";

    private readonly TcpClient _tcp;
    private Stream _stream;
    private int _messageId;

    private LdapClient(TcpClient tcp)
    {
        _tcp = tcp;
        _stream = Stream.Null; // set once connected
    }

    /// <summary>The certificate the server presented.</summary>
    public X509Certificate2 Certificate { get; private set; } = null!;

    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Connects and starts TLS. <paramref name="validate"/> decides about the server's certificate (with the platform's
    /// verdict on chain and name); the connection fails when it says no.
    /// </summary>
    public static async Task<LdapClient> ConnectAsync(
        string host, int port, LdapTransport transport, Func<X509Certificate2, SslPolicyErrors, bool> validate, TimeSpan connectTimeout, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(validate);
        var tcp = new TcpClient { NoDelay = true };
        var client = new LdapClient(tcp);
        try
        {
            using (var connect = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                connect.CancelAfter(connectTimeout);
                try
                {
                    await tcp.ConnectAsync(host, port, connect.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new TimeoutException($"no connection within {connectTimeout.TotalSeconds:0} s");
                }
            }

            client._stream = tcp.GetStream();
            if (transport == LdapTransport.StartTls)
            {
                await client.ExtendedAsync(StartTlsOid, cancellationToken).ConfigureAwait(false);
            }

            X509Certificate2? seen = null;
            var ssl = new SslStream(client._stream, leaveInnerStreamOpen: false, (_, certificate, _, errors) =>
            {
                if (certificate is null)
                {
                    return false;
                }

                seen = certificate as X509Certificate2 ?? new X509Certificate2(certificate);
                return validate(seen, errors);
            });
            using (var handshake = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                handshake.CancelAfter(connectTimeout + TimeSpan.FromSeconds(10));
                await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = host }, handshake.Token).ConfigureAwait(false);
            }

            client._stream = ssl;
            client.Certificate = seen!;
            return client;
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    /// <summary>A simple bind (name and password over the encrypted connection). Wrong credentials throw <see cref="LdapResultException"/> with code 49.</summary>
    public async Task BindAsync(string name, string password, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(password); // an empty password is an unauthenticated bind (RFC 4513 §5.1.2), never a sign-in
        var writer = new AsnWriter(AsnEncodingRules.BER);
        using (writer.PushSequence(new Asn1Tag(TagClass.Application, 0, isConstructed: true)))
        {
            writer.WriteInteger(3);
            writer.WriteOctetString(Encoding.UTF8.GetBytes(name ?? string.Empty));
            writer.WriteOctetString(Encoding.UTF8.GetBytes(password), new Asn1Tag(TagClass.ContextSpecific, 0));
        }

        var id = await SendAsync(writer, cancellationToken).ConfigureAwait(false);
        var (tag, op) = await ReceiveAsync(id, cancellationToken).ConfigureAwait(false);
        Expect(tag, 1);
        ThrowOnError(op);
    }

    /// <summary>Searches below <paramref name="baseDn"/> (subtree, or the base object only) and returns the entries; references are skipped.</summary>
    public async Task<List<LdapEntry>> SearchAsync(string baseDn, bool subtree, LdapFilter filter, IReadOnlyList<string> attributes, int sizeLimit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentNullException.ThrowIfNull(attributes);
        var writer = new AsnWriter(AsnEncodingRules.BER);
        using (writer.PushSequence(new Asn1Tag(TagClass.Application, 3, isConstructed: true)))
        {
            writer.WriteOctetString(Encoding.UTF8.GetBytes(baseDn ?? string.Empty));
            writer.WriteEnumeratedValue(subtree ? Scope.WholeSubtree : Scope.BaseObject);
            writer.WriteEnumeratedValue(Deref.Never);
            writer.WriteInteger(sizeLimit);
            writer.WriteInteger((long)Timeout.TotalSeconds);
            writer.WriteBoolean(false);
            filter.Write(writer);
            using (writer.PushSequence())
            {
                foreach (var attribute in attributes)
                {
                    writer.WriteOctetString(Encoding.UTF8.GetBytes(attribute));
                }
            }
        }

        var id = await SendAsync(writer, cancellationToken).ConfigureAwait(false);
        var entries = new List<LdapEntry>();
        while (true)
        {
            var (tag, op) = await ReceiveAsync(id, cancellationToken).ConfigureAwait(false);
            switch (tag)
            {
                case 4:
                    entries.Add(ReadEntry(op));
                    break;
                case 19:
                    break; // a reference to another server: not followed
                case 5:
                    ThrowOnError(op);
                    return entries;
                default:
                    throw new InvalidDataException($"The server answered a search with LDAP operation {tag}.");
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            // Unbind: [APPLICATION 2] NULL; no answer.
            var writer = new AsnWriter(AsnEncodingRules.BER);
            writer.WriteNull(new Asn1Tag(TagClass.Application, 2));
            using var quick = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await SendAsync(writer, quick.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or SocketException)
        {
            // The connection is going anyway.
        }

        await _stream.DisposeAsync().ConfigureAwait(false);
        _tcp.Dispose();
    }

    private async Task ExtendedAsync(string oid, CancellationToken cancellationToken)
    {
        var writer = new AsnWriter(AsnEncodingRules.BER);
        using (writer.PushSequence(new Asn1Tag(TagClass.Application, 23, isConstructed: true)))
        {
            writer.WriteOctetString(Encoding.ASCII.GetBytes(oid), new Asn1Tag(TagClass.ContextSpecific, 0));
        }

        var id = await SendAsync(writer, cancellationToken).ConfigureAwait(false);
        var (tag, op) = await ReceiveAsync(id, cancellationToken).ConfigureAwait(false);
        Expect(tag, 24);
        ThrowOnError(op);
    }

    private async Task<int> SendAsync(AsnWriter operation, CancellationToken cancellationToken)
    {
        var id = Interlocked.Increment(ref _messageId);
        var message = new AsnWriter(AsnEncodingRules.BER);
        using (message.PushSequence())
        {
            message.WriteInteger(id);
            message.WriteEncodedValue(operation.Encode());
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);
        await _stream.WriteAsync(message.Encode(), timeout.Token).ConfigureAwait(false);
        await _stream.FlushAsync(timeout.Token).ConfigureAwait(false);
        return id;
    }

    /// <summary>Reads the next message for <paramref name="id"/> and returns its operation's application tag and content.</summary>
    private async Task<(int Tag, ReadOnlyMemory<byte> Operation)> ReceiveAsync(int id, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);
        while (true)
        {
            var bytes = await ReadMessageAsync(timeout.Token).ConfigureAwait(false);
            var reader = new AsnReader(bytes, AsnEncodingRules.BER).ReadSequence();
            var messageId = (int)reader.ReadInteger();
            var operationTag = reader.PeekTag();
            var operation = reader.ReadEncodedValue();
            if (messageId == 0)
            {
                // An unsolicited notification (e.g. notice of disconnection, RFC 4511 §4.4).
                throw new IOException("The domain controller ended the connection.");
            }

            if (messageId == id && operationTag.TagClass == TagClass.Application)
            {
                return (operationTag.TagValue, operation);
            }
        }
    }

    private async Task<byte[]> ReadMessageAsync(CancellationToken cancellationToken)
    {
        var head = new byte[2];
        await _stream.ReadExactlyAsync(head, cancellationToken).ConfigureAwait(false);
        if (head[0] != 0x30)
        {
            throw new InvalidDataException($"Not an LDAP message (first byte 0x{head[0]:x2}).");
        }

        int length;
        byte[] lengthBytes = [];
        if (head[1] < 0x80)
        {
            length = head[1];
        }
        else
        {
            var count = head[1] & 0x7f;
            if (count is 0 or > 4)
            {
                throw new InvalidDataException("An LDAP message with an unsupported length.");
            }

            lengthBytes = new byte[count];
            await _stream.ReadExactlyAsync(lengthBytes, cancellationToken).ConfigureAwait(false);
            length = lengthBytes.Aggregate(0, (n, b) => checked((n << 8) | b));
            if (length > 64 << 20)
            {
                throw new InvalidDataException("An LDAP message larger than 64 MiB.");
            }
        }

        var message = new byte[2 + lengthBytes.Length + length];
        head.CopyTo(message, 0);
        lengthBytes.CopyTo(message, 2);
        await _stream.ReadExactlyAsync(message.AsMemory(2 + lengthBytes.Length), cancellationToken).ConfigureAwait(false);
        return message;
    }

    private static LdapEntry ReadEntry(ReadOnlyMemory<byte> operation)
    {
        var entry = new AsnReader(operation, AsnEncodingRules.BER).ReadSequence(new Asn1Tag(TagClass.Application, 4, isConstructed: true));
        var dn = Encoding.UTF8.GetString(entry.ReadOctetString());
        var attributes = new Dictionary<string, List<byte[]>>(StringComparer.OrdinalIgnoreCase);
        var list = entry.ReadSequence();
        while (list.HasData)
        {
            var attribute = list.ReadSequence();
            var name = Encoding.UTF8.GetString(attribute.ReadOctetString());
            var values = attribute.ReadSetOf(skipSortOrderValidation: true);
            var collected = new List<byte[]>();
            while (values.HasData)
            {
                collected.Add(values.ReadOctetString());
            }

            attributes[name] = collected;
        }

        return new LdapEntry(dn, attributes);
    }

    private static void ThrowOnError(ReadOnlyMemory<byte> operation)
    {
        var tag = new AsnReader(operation, AsnEncodingRules.BER).PeekTag();
        var result = new AsnReader(operation, AsnEncodingRules.BER).ReadSequence(tag);
        var code = result.ReadEnumeratedBytes().Span.ToArray().Aggregate(0, (n, b) => (n << 8) | b);
        result.ReadOctetString(); // matchedDN
        var diagnostic = Encoding.UTF8.GetString(result.ReadOctetString());
        if (code != 0)
        {
            throw new LdapResultException(code, Describe(code), diagnostic);
        }
    }

    private static void Expect(int tag, int expected)
    {
        if (tag != expected)
        {
            throw new InvalidDataException($"The server answered with LDAP operation {tag}, not {expected}.");
        }
    }

    internal static string Describe(int code) => code switch
    {
        1 => "operations error",
        2 => "protocol error",
        3 => "time limit exceeded",
        4 => "size limit exceeded",
        8 => "stronger authentication required",
        10 => "referral",
        13 => "confidentiality required",
        32 => "no such object",
        34 => "invalid DN syntax",
        48 => "inappropriate authentication",
        49 => "invalid credentials",
        50 => "insufficient access rights",
        51 => "busy",
        52 => "unavailable",
        53 => "unwilling to perform",
        _ => $"LDAP result {code}",
    };

    private enum Scope
    {
        BaseObject = 0,
        WholeSubtree = 2,
    }

    private enum Deref
    {
        Never = 0,
    }
}
