using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Security.Cryptography;
using Backdafuckup.Contracts;
using Backdafuckup.Server.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Backdafuckup.Server.Tests;

/// <summary>
/// Backup copy jobs and proxies (spec 2026-11-26-1108, P3 and P4): a copy between two repositories that one proxy holds
/// runs on that proxy; between two proxies the source's proxy pushes the chunks into the target's through its data port.
/// Only commands, indexes and the manifest cross their connections to the server. Stopped midway, the next run reuses
/// what arrived; a target proxy that cannot be reached leaves the copy to the server for an hour.
/// </summary>
public sealed partial class ApiIntegrationTests
{
    [Fact]
    public async Task A_copy_between_two_repositories_of_one_proxy_runs_on_the_proxy_and_its_data_does_not_pass_the_server()
    {
        var client = await SignedInClientAsync();
        long crossed = 0;
        var proxy = await StartPeerProxyAsync(client, "copy-proxy", ["127.0.0.1"], wrapLane: socket => new CountingWebSocket(socket, n => Interlocked.Add(ref crossed, n)));
        try
        {
            var first = await Read<RepositoryDto>(client.PostAsJsonAsync("/api/repositories",
                new CreateRepositoryDto { Name = "First on the proxy", Path = Path.Combine(_root, "proxy-first"), HostProxyId = proxy.Id }, Ct));
            var second = await Read<RepositoryDto>(client.PostAsJsonAsync("/api/repositories",
                new CreateRepositoryDto { Name = "Second on the proxy", Path = Path.Combine(_root, "proxy-second"), HostProxyId = proxy.Id }, Ct));
            var image = RandomNumberGenerator.GetBytes(12 << 20);
            Array.Clear(image, 4 << 20, 1 << 20);
            var point = await BackUpImageAsync(client, "pc01", image, configureJob: j => j with { RepositoryId = first.Id });

            // At 2 MB/s the copy takes a while: stopped once it runs, the item is interrupted.
            var job = await Read<CopyJobDto>(client.PostAsJsonAsync("/api/copy-jobs", new CopyJobRequestDto("On the proxy", [point.JobId!.Value], second.Id, MaxMBps: 2), Ct));
            var dbFactory = _factory!.Services.GetRequiredService<IDbContextFactory<AppDbContext>>();
            var stopped = (await Read<StartedDto>(client.PostAsync($"/api/copy-jobs/{job.Id}/run", null, Ct))).SessionId;
            await WaitAsync(async () =>
            {
                await using var db = await dbFactory.CreateDbContextAsync(Ct);
                return await db.CopyJobItems.AnyAsync(i => i.CopyJobId == job.Id && i.State == CopyItemState.Copying, Ct) ? (object)true : null;
            });
            await Task.Delay(1500, Ct);
            await client.PostAsync($"/api/sessions/{stopped}/stop", null, Ct);
            Assert.Equal("Stopped", (await WaitForSessionAsync(client, stopped)).Session.State);
            await using (var db = await dbFactory.CreateDbContextAsync(Ct))
            {
                Assert.Equal(CopyItemState.Interrupted, (await db.CopyJobItems.SingleAsync(i => i.CopyJobId == job.Id, Ct)).State);
            }

            // Without the limit: the copy runs on the proxy, and only commands cross the connection.
            await Read<CopyJobDto>(client.PutAsJsonAsync($"/api/copy-jobs/{job.Id}", new CopyJobRequestDto("On the proxy", [point.JobId!.Value], second.Id), Ct));
            Interlocked.Exchange(ref crossed, 0);
            var run = await WaitForSessionAsync(client, (await Read<StartedDto>(client.PostAsync($"/api/copy-jobs/{job.Id}/run", null, Ct))).SessionId);
            var lines = (await client.GetFromJsonAsync<List<LogEntryDto>>($"/api/sessions/{run.Session.Id}/log", Ct))!.Select(l => l.Message).ToList();
            Assert.True(run.Session.State == "Succeeded", run.Session.Summary + "\n" + string.Join("\n", lines));
            Assert.Contains(lines, l => l.Contains("Copies from First on the proxy into Second on the proxy go on proxy copy-proxy, which holds both: the data does not pass this server", StringComparison.Ordinal));
            Assert.True(Volatile.Read(ref crossed) < 512 << 10, $"{Volatile.Read(ref crossed)} bytes crossed the proxy's repository connection during the copy");
            Assert.Contains(proxy.Log, l => l.StartsWith("Copy of the restore point of pc01", StringComparison.Ordinal) && l.Contains(" stopped after ", StringComparison.Ordinal));
            var copied = Assert.Single(proxy.Log, l => l.StartsWith("Copied the restore point of pc01", StringComparison.Ordinal) && l.Contains(" here: ", StringComparison.Ordinal));
            var reused = System.Text.RegularExpressions.Regex.Match(copied, @"(\d+) of (\d+) chunk\(s\) were there already");
            Assert.True(reused.Success && int.Parse(reused.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) > 0, copied);

            // The copy is the backup, a copy job's restore point of no backup job, and verifies.
            var copy = Assert.Single((await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?copyJobId={job.Id}", Ct))!);
            Assert.Equal((second.Id, (Guid?)null, point.Id), (copy.RepositoryId, copy.JobId, copy.CopiedFromId));
            Assert.Equal(image, await ReadDiskAsync(copy.Id));
            Assert.True((await Read<VerifyResultDto>(client.PostAsync($"/api/restore-points/{copy.Id}/verify?full=true", null, Ct))).Ok);
            await using (var db = await dbFactory.CreateDbContextAsync(Ct))
            {
                var item = await db.CopyJobItems.SingleAsync(i => i.CopyJobId == job.Id, Ct);
                Assert.Equal((CopyItemState.Copied, 2), (item.State, item.Attempts));
            }
        }
        finally
        {
            await proxy.StopAsync();
        }
    }

    [Fact]
    public async Task A_copy_from_one_proxys_repository_into_anothers_goes_from_proxy_to_proxy()
    {
        var client = await SignedInClientAsync();
        long crossed = 0;
        Func<WebSocket, WebSocket> counted = socket => new CountingWebSocket(socket, n => Interlocked.Add(ref crossed, n));
        var sender = await StartPeerProxyAsync(client, "copy-src", ["127.0.0.1"], wrapLane: counted);
        var holder = await StartPeerProxyAsync(client, "copy-dst", ["127.0.0.1"], wrapLane: counted);
        try
        {
            var from = await Read<RepositoryDto>(client.PostAsJsonAsync("/api/repositories",
                new CreateRepositoryDto { Name = "Source on copy-src", Path = Path.Combine(_root, "p2p-src"), HostProxyId = sender.Id }, Ct));
            var into = await Read<RepositoryDto>(client.PostAsJsonAsync("/api/repositories",
                new CreateRepositoryDto { Name = "Copies on copy-dst", Path = Path.Combine(_root, "p2p-dst"), HostProxyId = holder.Id }, Ct));
            var image = RandomNumberGenerator.GetBytes(10 << 20);
            Array.Clear(image, 2 << 20, 1 << 20);
            var point = await BackUpImageAsync(client, "pc02", image, configureJob: j => j with { RepositoryId = from.Id });
            var job = await Read<CopyJobDto>(client.PostAsJsonAsync("/api/copy-jobs", new CopyJobRequestDto("Proxy to proxy", [point.JobId!.Value], into.Id), Ct));

            Interlocked.Exchange(ref crossed, 0);
            var run = await WaitForSessionAsync(client, (await Read<StartedDto>(client.PostAsync($"/api/copy-jobs/{job.Id}/run", null, Ct))).SessionId);
            var lines = (await client.GetFromJsonAsync<List<LogEntryDto>>($"/api/sessions/{run.Session.Id}/log", Ct))!.Select(l => l.Message).ToList();
            Assert.True(run.Session.State == "Succeeded", run.Session.Summary + "\n" + string.Join("\n", lines));
            Assert.Contains(lines, l => l.Contains(
                "Copies from Source on copy-src into Copies on copy-dst go from proxy copy-src straight to proxy copy-dst, through its data port: the data does not pass this server", StringComparison.Ordinal));
            Assert.True(Volatile.Read(ref crossed) < 512 << 10, $"{Volatile.Read(ref crossed)} bytes crossed the proxies' repository connections during the copy");
            Assert.Contains(sender.Log, l => l.StartsWith("Pushed ", StringComparison.Ordinal) && l.Contains("of the restore point of pc02", StringComparison.Ordinal) && l.Contains("to proxy copy-dst", StringComparison.Ordinal));
            Assert.Contains(holder.Log, l => l.StartsWith("Proxy to proxy: a connection writes into the copy ", StringComparison.Ordinal));

            // The data path: the source repository read on copy-src, sent through the data port into the copies on copy-dst.
            var path = (await client.GetFromJsonAsync<DataPathDto>($"/api/sessions/{run.Session.Id}/data-path", Ct))!;
            var copySrc = Assert.Single(path.Nodes, n => n.Kind == DataPathNodeKinds.Proxy);
            Assert.Equal("copy-src", copySrc.Name);
            var port = Assert.Single(path.Edges, e => e.Transport == "data port");
            Assert.Equal((copySrc.Id, "Copies on copy-dst"), (port.From, path.Nodes.Single(n => n.Id == port.To).Name));
            Assert.True(port.Bytes > 0 && port.AverageBytesPerSecond > 0, port.ToString());
            Assert.Equal(port.Bytes, Assert.Single(path.Edges, e => e.To == copySrc.Id).Bytes);
            Assert.DoesNotContain(path.Nodes, n => n.Kind == DataPathNodeKinds.Server && path.Edges.Any(e => e.Kind == DataPathEdgeKinds.Data && (e.From == n.Id || e.To == n.Id)));

            var copy = Assert.Single((await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?copyJobId={job.Id}", Ct))!);
            Assert.Equal((into.Id, (Guid?)null, point.Id), (copy.RepositoryId, copy.JobId, copy.CopiedFromId));
            Assert.Equal(image, await ReadDiskAsync(copy.Id));
            Assert.True((await Read<VerifyResultDto>(client.PostAsync($"/api/restore-points/{copy.Id}/verify?full=true", null, Ct))).Ok);
        }
        finally
        {
            await sender.StopAsync();
            await holder.StopAsync();
        }
    }

    [Fact]
    public async Task A_copy_whose_target_proxy_cannot_be_reached_goes_through_the_server_and_the_pair_is_remembered()
    {
        var client = await SignedInClientAsync();

        // The target's proxy says it is at 127.0.0.2, where its port does not listen.
        var sender = await StartPeerProxyAsync(client, "near-src", ["127.0.0.1"]);
        var holder = await StartPeerProxyAsync(client, "far-dst", ["127.0.0.2"]);
        try
        {
            var from = await Read<RepositoryDto>(client.PostAsJsonAsync("/api/repositories",
                new CreateRepositoryDto { Name = "Source on near-src", Path = Path.Combine(_root, "far-src"), HostProxyId = sender.Id }, Ct));
            var into = await Read<RepositoryDto>(client.PostAsJsonAsync("/api/repositories",
                new CreateRepositoryDto { Name = "Copies on far-dst", Path = Path.Combine(_root, "far-dst"), HostProxyId = holder.Id }, Ct));
            var image = RandomNumberGenerator.GetBytes(4 << 20);
            var point = await BackUpImageAsync(client, "pc03", image, configureJob: j => j with { RepositoryId = from.Id });
            var job = await Read<CopyJobDto>(client.PostAsJsonAsync("/api/copy-jobs", new CopyJobRequestDto("Far away", [point.JobId!.Value], into.Id), Ct));

            var run = await WaitForSessionAsync(client, (await Read<StartedDto>(client.PostAsync($"/api/copy-jobs/{job.Id}/run", null, Ct))).SessionId);
            var lines = (await client.GetFromJsonAsync<List<LogEntryDto>>($"/api/sessions/{run.Session.Id}/log", Ct))!.Select(l => $"{l.Severity}: {l.Message}").ToList();
            Assert.True(run.Session.State == "Warning", run.Session.Summary + "\n" + string.Join("\n", lines));
            Assert.True(lines.Any(l => l.StartsWith("Warning: ", StringComparison.Ordinal) &&
                                       l.Contains("proxy near-src cannot send it to proxy far-dst directly: proxy far-dst cannot be reached on its data port from this proxy", StringComparison.Ordinal) &&
                                       l.Contains("127.0.0.2:", StringComparison.Ordinal) &&
                                       l.Contains("It is sent through this server instead; until ", StringComparison.Ordinal)), string.Join("\n", lines));
            var copy = Assert.Single((await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?copyJobId={job.Id}", Ct))!);
            Assert.Equal(image, await ReadDiskAsync(copy.Id));

            // The next run does not try again.
            Assert.Equal("Succeeded", (await WaitForSessionAsync(client, (await Read<StartedDto>(client.PostAsJsonAsync($"/api/jobs/{point.JobId}/run", new RunJobDto(), Ct))).SessionId)).Session.State);
            var next = await WaitForSessionAsync(client, (await Read<StartedDto>(client.PostAsync($"/api/copy-jobs/{job.Id}/run", null, Ct))).SessionId);
            var nextLines = (await client.GetFromJsonAsync<List<LogEntryDto>>($"/api/sessions/{next.Session.Id}/log", Ct))!.Select(l => l.Message).ToList();
            Assert.True(next.Session.State == "Succeeded", next.Session.Summary + "\n" + string.Join("\n", nextLines));
            Assert.Contains(nextLines, l => l.Contains("go through this server: proxy near-src could not reach proxy far-dst directly at its last try", StringComparison.Ordinal));
        }
        finally
        {
            await sender.StopAsync();
            await holder.StopAsync();
        }
    }

    /// <summary>A lane that counts the bytes it sends and receives.</summary>
    private sealed class CountingWebSocket(WebSocket inner, Action<long> count) : WebSocket
    {
        public override WebSocketCloseStatus? CloseStatus => inner.CloseStatus;

        public override string? CloseStatusDescription => inner.CloseStatusDescription;

        public override WebSocketState State => inner.State;

        public override string? SubProtocol => inner.SubProtocol;

        public override void Abort() => inner.Abort();

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) =>
            inner.CloseAsync(closeStatus, statusDescription, cancellationToken);

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) =>
            inner.CloseOutputAsync(closeStatus, statusDescription, cancellationToken);

        public override void Dispose() => inner.Dispose();

        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            var result = await inner.ReceiveAsync(buffer, cancellationToken);
            count(result.Count);
            return result;
        }

        public override async ValueTask<ValueWebSocketReceiveResult> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            var result = await inner.ReceiveAsync(buffer, cancellationToken);
            count(result.Count);
            return result;
        }

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            count(buffer.Count);
            return inner.SendAsync(buffer, messageType, endOfMessage, cancellationToken);
        }

        public override ValueTask SendAsync(ReadOnlyMemory<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            count(buffer.Length);
            return inner.SendAsync(buffer, messageType, endOfMessage, cancellationToken);
        }
    }
}
