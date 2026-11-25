using System.Collections.Concurrent;

namespace Backdafuckup.Server.Engine;

/// <summary>
/// Remembers for a while that a proxy could not read a hypervisor's NBD exports itself (spec 2026-11-24-1246, stage 4):
/// each try costs the connect timeouts of every endpoint, so the next disks of that pool are read by the server at once.
/// </summary>
public sealed class DirectSourceMemory(TimeProvider time)
{
    /// <summary>How long a failure is remembered.</summary>
    public static readonly TimeSpan Remember = TimeSpan.FromHours(1);

    private readonly ConcurrentDictionary<(Guid Proxy, Guid Connection), (DateTimeOffset Until, string Reason)> _failed = new();

    /// <summary>Why the proxy is not asked to read the connection's NBD exports now, and until when; null: it is asked.</summary>
    public (DateTimeOffset Until, string Reason)? Failed(Guid proxyId, Guid connectionId)
    {
        if (_failed.TryGetValue((proxyId, connectionId), out var failed))
        {
            if (failed.Until > time.GetUtcNow())
            {
                return failed;
            }

            _failed.TryRemove(KeyValuePair.Create((proxyId, connectionId), failed));
        }

        return null;
    }

    public DateTimeOffset Fail(Guid proxyId, Guid connectionId, string reason)
    {
        var until = time.GetUtcNow() + Remember;
        _failed[(proxyId, connectionId)] = (until, reason);
        return until;
    }
}
