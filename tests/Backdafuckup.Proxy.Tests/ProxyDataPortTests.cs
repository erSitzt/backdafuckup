using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using Backdafuckup.Core.Repository;
using Backdafuckup.Core.Tls;
using Backdafuckup.Storage;
using Backdafuckup.Storage.Remote;
using Backdafuckup.Testing.Tape;

namespace Backdafuckup.Proxy.Tests;

/// <summary>
/// The data port of a proxy that holds a repository (spec 2026-11-24-1246, stage 5), over TLS on loopback: a proxy with
/// the server's token and the port's pinned key gets lanes into the lent restore point; a wrong key or token gets none,
/// and the reason.
/// </summary>
public sealed class ProxyDataPortTests : IAsyncDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bdfu-dataport-" + Guid.NewGuid().ToString("N"));
    private readonly CancellationTokenSource _stop = new();
    private readonly List<string> _log = [];
    private readonly RepositoryHost _host = new();
    private RepositoryCaller? _server;
    private Task? _serving;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        if (_server is not null)
        {
            await _server.DisposeAsync();
        }

        await _stop.CancelAsync();
        try
        {
            await (_serving ?? Task.CompletedTask);
        }
        catch (Exception)
        {
            // Stopped.
        }

        await _host.DisposeAsync();
        _stop.Dispose();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    /// <summary>The server's connection, a repository on the host and a restore point being written; its writer lent with a token.</summary>
    private async Task<(RemoteRepository Repository, IRepositoryWriter Writer, ProxyWriterGrant Grant)> LendAsync()
    {
        var (hostSide, callerSide) = InMemoryWebSockets.Create();
        _serving = _host.ServeAsync([new RepositoryLane(hostSide)], _stop.Token);
        _server = new RepositoryCaller([new RepositoryLane(callerSide)], "proxy repo01");
        var id = Guid.NewGuid();
        var created = await _server.CallAsync<OpenedRepository>(RepoOp.Create, new CreateArgs(id, _root, 64 * 1024, 3, 4L << 20), Ct);
        var repository = new RemoteRepository(id, _root, created.RepositoryUuid, () => _server, "proxy repo01", hostProxyId: Guid.NewGuid());
        await repository.EnsureOpenAsync(Ct);
        var writer = await repository.BeginWriteAsync(Guid.CreateVersion7(), "vm-1", null, Ct);
        return (repository, writer, await ((IProxyHostedWriter)writer).GrantAsync(null, Ct));
    }

    private static AttachArgs Attach(RemoteRepository repository, IRepositoryWriter writer, ProxyDataPort port, string? pin = null, string? token = null, ProxyWriterGrant? grant = null) =>
        new(repository.RepositoryId, writer.RestorePointId, [$"127.0.0.1:{port.Port}"], pin ?? port.Pin, token ?? grant!.Token, grant?.WriterHandle ?? 1, "proxy repo01", Guid.NewGuid());

    [Fact]
    public async Task A_proxy_with_the_token_and_the_pinned_key_writes_into_the_lent_restore_point()
    {
        var (repository, writer, grant) = await LendAsync();
        await using var port = ProxyDataPort.Open(_host, _log.Add, 0, IPAddress.Loopback);

        var lanes = await ProxyDataPort.ConnectAsync(Attach(repository, writer, port, grant: grant), Ct);
        Assert.Equal(ProxyDataPort.Lanes, lanes.Count);
        await using var caller = new RepositoryCaller(lanes, "proxy repo01 (data port)");
        var lent = new RemoteRepository(repository.RepositoryId, string.Empty, Guid.Empty, () => caller, "proxy repo01");
        await lent.EnsureOpenAsync(Ct);
        var chunk = new byte[64 * 1024];
        chunk[7] = 7;
        var put = await lent.AttachWriter(grant.WriterHandle, writer.RestorePointId).PutChunkAsync(ChunkId.Compute(chunk), chunk, Ct);
        Assert.Equal(ChunkPutOutcome.Stored, put.Outcome);
        Assert.Contains(_log, l => l.Contains("lane(s) from 127.0.0.1:", StringComparison.Ordinal) && l.Contains("write into a lent restore point", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Another_key_or_a_wrong_token_gets_no_lanes_and_the_reason()
    {
        var (repository, writer, grant) = await LendAsync();
        await using var port = ProxyDataPort.Open(_host, _log.Add, 0, IPAddress.Loopback);

        // A key other than the one the server knows: the TLS handshake fails, and the token is not even sent.
        var wrongKey = await Assert.ThrowsAsync<DirectSourceUnavailableException>(() =>
            ProxyDataPort.ConnectAsync(Attach(repository, writer, port, pin: "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=", grant: grant), Ct));
        Assert.Contains("proxy repo01 cannot be reached on its data port from this proxy", wrongKey.Message, StringComparison.Ordinal);
        Assert.Contains("the TLS handshake failed, the key is not the one the server knows for that proxy", wrongKey.Message, StringComparison.Ordinal);
        Assert.Null(_host.Claim(grant.Token, Guid.NewGuid()));

        // The token is spent now (claimed above): refused, with the host's reason.
        var spent = await Assert.ThrowsAsync<DirectSourceUnavailableException>(() => ProxyDataPort.ConnectAsync(Attach(repository, writer, port, grant: grant), Ct));
        Assert.Contains($"127.0.0.1:{port.Port}: refused: the token was used already", spent.Message, StringComparison.Ordinal);

        // Nobody listening there: named with the socket's error.
        var closed = Attach(repository, writer, port, token: "x") with { Endpoints = ["127.0.0.1:1"] };
        Assert.Contains("127.0.0.1:1: ", (await Assert.ThrowsAsync<DirectSourceUnavailableException>(() => ProxyDataPort.ConnectAsync(closed, Ct))).Message, StringComparison.Ordinal);
    }

    /// <summary>A computer agent's upload connection: TLS with the port's key pinned, the preamble with the token; the host's answer.</summary>
    private static async Task<(SslStream Tls, string? Refusal)> UploadAsync(ProxyDataPort port, string token)
    {
        var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port.Port, Ct);
        var tls = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false, (_, certificate, _, _) => certificate is not null && CertificatePinning.SpkiSha256(certificate) == port.Pin);
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "proxy repo01", EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13 }, Ct);
        await ProxyDataPreamble.WriteHelloAsync(tls, new ProxyDataPreamble.Hello(Guid.NewGuid(), 0, 1, token, AgentUpload: true), Ct);
        return (tls, await ProxyDataPreamble.ReadAnswerAsync(tls, Ct));
    }

    private static (ChunkId Id, byte[] Record) Record(byte fill)
    {
        var chunk = new byte[64 * 1024];
        Array.Fill(chunk, fill, 0, 4096);
        var (buffer, length) = ChunkCodec.Encode(chunk, 3);
        return (ChunkId.Compute(chunk), buffer.AsSpan(0, length).ToArray());
    }

    [Fact]
    public async Task A_computer_agent_with_the_token_stores_its_records_in_the_lent_restore_point_and_gets_each_answered()
    {
        var (repository, writer, grant) = await LendAsync();
        await using var port = ProxyDataPort.Open(_host, _log.Add, 0, IPAddress.Loopback);

        var (tls, refusal) = await UploadAsync(port, grant.Token);
        await using (tls)
        {
            Assert.Null(refusal);
            var (first, firstRecord) = Record(1);
            var (second, secondRecord) = Record(2);
            await AgentUpload.WriteFrameAsync(tls, 7, first, firstRecord, Ct);
            await AgentUpload.WriteFrameAsync(tls, 8, second, secondRecord, Ct);
            var answers = new[] { await AgentUpload.ReadAnswerAsync(tls, Ct), await AgentUpload.ReadAnswerAsync(tls, Ct) }.Select(a => a!.Value).ToList();

            // Each frame answered once (in any order), with what it took on disk.
            Assert.Equal([7u, 8u], answers.Select(a => a.Sequence).Order());
            Assert.All(answers, a => Assert.Equal(AgentUpload.Status.Stored, a.Status));
            Assert.All(answers, a => Assert.True(a.StoredBytes > 0));

            // The same chunk again: there already.
            await AgentUpload.WriteFrameAsync(tls, 9, first, firstRecord, Ct);
            var repeat = await AgentUpload.ReadAnswerAsync(tls, Ct);
            Assert.Equal(new AgentUpload.Answer(9, AgentUpload.Status.Present, 0, null), repeat);

            // Nothing more: the proxy closes.
            await AgentUpload.WriteEndAsync(tls, Ct);
            Assert.Null(await AgentUpload.ReadAnswerAsync(tls, Ct));

            // The server's own writer finds them: the restore point being written holds them.
            Assert.True(writer.TryReuseChunk(first));
            Assert.True(writer.TryReuseChunk(second));
        }

        await Until(() => _log.Any(l => l.Contains("ended: 3 chunk(s)", StringComparison.Ordinal)));
        Assert.Contains(_log, l => l.StartsWith("Data port: the agent upload from 127.0.0.1:", StringComparison.Ordinal) && l.Contains($"restore point {writer.RestorePointId}", StringComparison.Ordinal));
        Assert.NotNull(repository);
    }

    [Fact]
    public async Task A_record_that_does_not_match_its_id_is_refused_with_the_reason_and_ends_the_upload()
    {
        var (_, writer, grant) = await LendAsync();
        await using var port = ProxyDataPort.Open(_host, _log.Add, 0, IPAddress.Loopback);

        var (tls, refusal) = await UploadAsync(port, grant.Token);
        await using (tls)
        {
            Assert.Null(refusal);
            var (id, _) = Record(1);
            var (_, otherRecord) = Record(2);
            await AgentUpload.WriteFrameAsync(tls, 1, id, otherRecord, Ct);
            var answer = await AgentUpload.ReadAnswerAsync(tls, Ct);
            Assert.Equal(AgentUpload.Status.Refused, answer!.Value.Status);
            Assert.Contains($"chunk {id.Prefix}", answer.Value.Reason, StringComparison.Ordinal);

            // Nothing else is taken on this connection; the chunk is not in the repository.
            Assert.Null(await AgentUpload.ReadAnswerAsync(tls, Ct));
            Assert.False(writer.TryReuseChunk(id));
        }
    }

    [Fact]
    public async Task An_agent_with_a_spent_or_unknown_token_is_refused_and_an_upload_ends_when_the_servers_writer_ends()
    {
        var (_, writer, grant) = await LendAsync();
        await using var port = ProxyDataPort.Open(_host, _log.Add, 0, IPAddress.Loopback);

        var (unknown, unknownRefusal) = await UploadAsync(port, "not-a-token");
        await unknown.DisposeAsync();
        Assert.Contains("the token is unknown here", unknownRefusal, StringComparison.Ordinal);

        var (tls, refusal) = await UploadAsync(port, grant.Token);
        await using (tls)
        {
            Assert.Null(refusal);

            // Another connection with the same token: spent.
            var (second, secondRefusal) = await UploadAsync(port, grant.Token);
            await second.DisposeAsync();
            Assert.Equal("the token was used already", secondRefusal);

            // The server ends its writer: the token is void and the upload ends.
            await writer.DisposeAsync();
            Assert.Null(await AgentUpload.ReadAnswerAsync(tls, Ct).WaitAsync(TimeSpan.FromSeconds(30), Ct));
        }

        await Until(() => _log.Any(l => l.Contains("(the server's writer ended)", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_writer_that_ends_between_the_claim_and_the_upload_ends_it_with_that_reason()
    {
        // The data port answers the claim, then serves the upload: the server's writer can end in between (seen on a slow
        // CI runner, where the upload then ended as "the token is unknown here").
        var (_, writer, grant) = await LendAsync();
        Assert.Null(_host.Claim(grant.Token, Guid.NewGuid()));
        await writer.DisposeAsync();
        await using var agent = new MemoryStream();
        var summary = await _host.ServeAgentUploadAsync(grant.Token, agent, Ct).WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.Contains("(the server's writer ended)", summary, StringComparison.Ordinal);
    }

    private static async Task Until(Func<bool> condition)
    {
        for (var i = 0; i < 300 && !condition(); i++)
        {
            await Task.Delay(100, Ct);
        }

        Assert.True(condition());
    }
}
