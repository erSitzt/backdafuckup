using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Core.Repository;
using Backdafuckup.Core.Tls;
using Backdafuckup.Storage.Remote;

namespace Backdafuckup.Proxy;

/// <summary>
/// The data port of a proxy that holds repositories (proxy to proxy, spec 2026-11-24-1246, stage 5): another proxy that
/// reads a disk writes it here, into the restore point the server lent it with a one-time token, so its data passes
/// neither the server nor a second network hop. A computer's agent sends the chunks of its backup here the same way
/// (spec 2026-12-03-1937, <see cref="AgentUpload"/>). TLS with a key made at each start (the server pins it from the
/// agent's answer); open only while the proxy holds repositories.
/// </summary>
public sealed class ProxyDataPort : IAsyncDisposable
{
    public const int DefaultPort = 9556;

    /// <summary>Parallel lanes of one connection.</summary>
    public const int Lanes = 4;

    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan GatherTimeout = TimeSpan.FromSeconds(30);

    private readonly RepositoryHost _host;
    private readonly Action<string> _log;
    private readonly TcpListener _listener;
    private readonly X509Certificate2 _certificate;
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<Guid, Gathering> _gathering = new();
    private readonly Task _accepting;

    private ProxyDataPort(RepositoryHost host, Action<string> log, TcpListener listener, X509Certificate2 certificate)
    {
        _host = host;
        _log = log;
        _listener = listener;
        _certificate = certificate;
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Pin = CertificatePinning.SpkiSha256(certificate);
        _accepting = Task.Run(AcceptAsync);
    }

    /// <summary>The port it listens on.</summary>
    public int Port { get; }

    /// <summary>The SHA-256 of its TLS key, as the server pins it.</summary>
    public string Pin { get; }

    /// <summary>Opens the port (all addresses; <paramref name="port"/> 0: any free one, for tests).</summary>
    public static ProxyDataPort Open(RepositoryHost host, Action<string> log, int port = DefaultPort, IPAddress? address = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(log);
        var listener = new TcpListener(address ?? IPAddress.IPv6Any, port);
        if (address is null)
        {
            listener.Server.DualMode = true;
        }

        listener.Start();
        var certificate = Certificate();
        log($"Data port {((IPEndPoint)listener.LocalEndpoint).Port}/tcp open (other proxies and computer agents), TLS key {CertificatePinning.SpkiSha256(certificate)}.");
        return new ProxyDataPort(host, log, listener, certificate);
    }

    /// <summary>A self-signed certificate for this run of the agent (the key never leaves the process).</summary>
    private static X509Certificate2 Certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=backdafuckup proxy data port", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], critical: false));
        using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(10));

        // Windows' TLS needs the key in a key container; a PKCS #12 import without persisting it gives one that goes with the certificate.
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pkcs12), null);
    }

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                if (_stop.IsCancellationRequested)
                {
                    return;
                }

                continue;
            }

            _ = Task.Run(() => LaneAsync(client));
        }
    }

    /// <summary>One lane: TLS, the preamble, the token; then it waits for the connection's other lanes.</summary>
    private async Task LaneAsync(TcpClient client)
    {
        var remote = client.Client.RemoteEndPoint?.ToString() ?? "?";
        SslStream? tls = null;
        try
        {
            client.NoDelay = true;
            tls = new SslStream(client.GetStream(), leaveInnerStreamOpen: false);
            using var handshake = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            handshake.CancelAfter(HandshakeTimeout);
            await tls.AuthenticateAsServerAsync(
                new SslServerAuthenticationOptions { ServerCertificate = _certificate, EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13 }, handshake.Token).ConfigureAwait(false);
            var hello = await ProxyDataPreamble.ReadHelloAsync(tls, handshake.Token).ConfigureAwait(false);
            var refusal = hello.Lanes > 16 ? "too many lanes" : _host.Claim(hello.Token, hello.Connection);
            await ProxyDataPreamble.WriteAnswerAsync(tls, refusal, handshake.Token).ConfigureAwait(false);
            if (refusal is not null)
            {
                _log($"Data port: a connection from {remote} was refused: {refusal}.");
                tls.Dispose();
                client.Dispose();
                return;
            }

            if (hello.AgentUpload)
            {
                // A computer's agent: one stream of chunk records into the lent restore point, no lanes.
                try
                {
                    _log($"Data port: the agent at {remote} sends its chunks into a lent restore point.");
                    _log($"Data port: the agent upload from {remote} ended: {await _host.ServeAgentUploadAsync(hello.Token, tls, _stop.Token).ConfigureAwait(false)}.");
                }
                finally
                {
                    await tls.DisposeAsync().ConfigureAwait(false);
                    client.Dispose();
                }

                return;
            }

            var lane = new RepositoryLane(WebSocket.CreateFromStream(tls, new WebSocketCreationOptions { IsServer = true, KeepAliveInterval = TimeSpan.FromSeconds(30) }));
            var gathering = _gathering.GetOrAdd(hello.Connection, _ => new Gathering(hello.Token, hello.Lanes));
            if (gathering.Add(hello.Lane, lane) is { } lanes)
            {
                _gathering.TryRemove(hello.Connection, out _);
                _log($"Data port: {lanes.Count} lane(s) from {remote} write into a lent restore point.");
                await _host.ServeGrantedAsync(gathering.Token, lanes, _stop.Token).ConfigureAwait(false);
            }
            else
            {
                _ = ExpireAsync(hello.Connection, gathering);
            }
        }
        catch (Exception ex) when (ex is IOException or AuthenticationException or InvalidDataException or OperationCanceledException or ObjectDisposedException or SocketException
                                       or UnauthorizedAccessException or WebSocketException)
        {
            if (!_stop.IsCancellationRequested)
            {
                _log($"Data port: a connection from {remote} ended: {ex.Message}");
            }

            tls?.Dispose();
            client.Dispose();
        }
    }

    /// <summary>Lanes of a connection that never completes are dropped.</summary>
    private async Task ExpireAsync(Guid connection, Gathering gathering)
    {
        try
        {
            await Task.Delay(GatherTimeout, _stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        if (_gathering.TryRemove(KeyValuePair.Create(connection, gathering)))
        {
            await gathering.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        _listener.Stop();
        try
        {
            await _accepting.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Stopped.
        }

        foreach (var (_, gathering) in _gathering)
        {
            await gathering.DisposeAsync().ConfigureAwait(false);
        }

        _certificate.Dispose();
        _stop.Dispose();
        _log("Data port closed.");
    }

    /// <summary>
    /// Connects to another proxy's data port (from a proxy that reads a disk): every lane to the first endpoint that
    /// answers, its key pinned; <see cref="DirectSourceUnavailableException"/> when none can be used (nothing is written then).
    /// </summary>
    public static async Task<IReadOnlyList<RepositoryLane>> ConnectAsync(AttachArgs args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(args);
        var failures = new List<string>();
        foreach (var endpoint in args.Endpoints)
        {
            var connection = Guid.NewGuid();
            var lanes = new List<RepositoryLane>();
            try
            {
                for (var i = 0; i < Lanes; i++)
                {
                    lanes.Add(await ConnectLaneAsync(endpoint, args, connection, i, cancellationToken).ConfigureAwait(false));
                }

                return lanes;
            }
            catch (Exception ex) when (ex is IOException or SocketException or AuthenticationException or TimeoutException or InvalidDataException or ArgumentException
                                           && !cancellationToken.IsCancellationRequested)
            {
                foreach (var lane in lanes)
                {
                    await lane.DisposeAsync().ConfigureAwait(false);
                }

                failures.Add($"{endpoint}: {Reason(ex)}");
                if (ex is RefusedException)
                {
                    break;
                }
            }
        }

        throw new DirectSourceUnavailableException(
            $"{args.HostName} cannot be reached on its data port from this proxy ({Environment.MachineName}): {string.Join("; ", failures)}");
    }

    private static async Task<RepositoryLane> ConnectLaneAsync(string endpoint, AttachArgs args, Guid connection, int lane, CancellationToken cancellationToken)
    {
        var (host, port) = Split(endpoint);
        var client = new TcpClient { NoDelay = true };
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(HandshakeTimeout);
            try
            {
                await client.ConnectAsync(host, port, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"no answer to the TCP connection within {HandshakeTimeout.TotalSeconds:0} s (a firewall drops it, or there is no route)");
            }

            var tls = new SslStream(client.GetStream(), leaveInnerStreamOpen: false);
            try
            {
                await tls.AuthenticateAsClientAsync(
                    new SslClientAuthenticationOptions
                    {
                        TargetHost = host,
                        EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                        RemoteCertificateValidationCallback = CertificatePinning.CreateValidator(TlsTrustMode.Pinned, [args.Pin]),
                    },
                    timeout.Token).ConfigureAwait(false);
                await ProxyDataPreamble.WriteHelloAsync(tls, new ProxyDataPreamble.Hello(connection, lane, Lanes, args.Token), timeout.Token).ConfigureAwait(false);
                if (await ProxyDataPreamble.ReadAnswerAsync(tls, timeout.Token).ConfigureAwait(false) is { } refusal)
                {
                    throw new RefusedException(refusal);
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"connected, but the TLS handshake and the token's answer did not complete within {HandshakeTimeout.TotalSeconds:0} s");
            }

            return new RepositoryLane(WebSocket.CreateFromStream(tls, new WebSocketCreationOptions { IsServer = false, KeepAliveInterval = TimeSpan.FromSeconds(30) }));
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private static (string Host, int Port) Split(string endpoint)
    {
        var colon = endpoint.LastIndexOf(':');
        if (colon <= 0 || !int.TryParse(endpoint.AsSpan(colon + 1), out var port))
        {
            throw new ArgumentException($"'{endpoint}' is no address:port.");
        }

        return (endpoint[..colon].Trim('[', ']'), port);
    }

    private static string Reason(Exception ex) => ex switch
    {
        RefusedException => $"refused: {ex.Message}",
        AuthenticationException => $"the TLS handshake failed, the key is not the one the server knows for that proxy ({ex.Message})",
        SocketException socket => $"{socket.Message} ({socket.SocketErrorCode})",
        _ => ex.Message,
    };

    /// <summary>The host refused the token.</summary>
    private sealed class RefusedException(string message) : IOException(message);

    /// <summary>The lanes of one connection as they arrive.</summary>
    private sealed class Gathering(string token, int count) : IAsyncDisposable
    {
        private readonly RepositoryLane?[] _lanes = new RepositoryLane?[count];

        public string Token => token;

        /// <summary>Adds a lane; all lanes once complete, else null.</summary>
        public IReadOnlyList<RepositoryLane>? Add(int index, RepositoryLane lane)
        {
            lock (_lanes)
            {
                _lanes[index] = lane;
                return _lanes.All(l => l is not null) ? [.. _lanes!] : null;
            }
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var lane in _lanes.OfType<RepositoryLane>())
            {
                await lane.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}
