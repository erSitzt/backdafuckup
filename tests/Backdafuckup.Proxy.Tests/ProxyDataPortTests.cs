using System.Net;
using Backdafuckup.Core.Repository;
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
}
