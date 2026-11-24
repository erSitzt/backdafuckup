using System.Collections.Concurrent;
using System.Security.Claims;
using Backdafuckup.Server.Data;
using Backdafuckup.Server.Security;
using Microsoft.EntityFrameworkCore;

namespace Backdafuckup.Server.Api;

/// <summary>
/// The live hub's connections of users without a global role (spec 2026-11-23-1344, F5): they get the updates of the
/// sessions they may see (<see cref="SessionScope"/>: their own, and those of their groups' VMs and computers) instead of
/// every session's. A user's scope is read again every two minutes, a session's objects every 15 seconds.
/// </summary>
public sealed class LiveAudience(ObjectScope scopes, IDbContextFactory<AppDbContext> dbFactory, TimeProvider time)
{
    private static readonly TimeSpan ScopeFor = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan ObjectsFor = TimeSpan.FromSeconds(15);

    private readonly ConcurrentDictionary<string, Listener> _listeners = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, (DateTimeOffset At, HashSet<string> Objects)> _objects = new();

    public bool IsEmpty => _listeners.IsEmpty;

    public async Task AddAsync(string connectionId, ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        var scope = await scopes.ForAsync(user, cancellationToken).ConfigureAwait(false);
        _listeners[connectionId] = new Listener(user, user.Identity?.Name, scope, time.GetUtcNow());
    }

    public void Remove(string connectionId) => _listeners.TryRemove(connectionId, out _);

    /// <summary>The connections that may see the session's update.</summary>
    public async Task<IReadOnlyList<string>> ForAsync(Guid sessionId, string? triggeredBy, Guid? jobId, CancellationToken cancellationToken)
    {
        if (_listeners.IsEmpty)
        {
            return [];
        }

        HashSet<string>? objects = null;
        var result = new List<string>();
        foreach (var (connectionId, listener) in _listeners)
        {
            if (string.Equals(listener.UserName, triggeredBy, StringComparison.Ordinal))
            {
                result.Add(connectionId);
                continue;
            }

            var current = listener;
            if (time.GetUtcNow() - listener.ScopeAt >= ScopeFor)
            {
                current = listener with { Scope = await scopes.ForAsync(listener.User, cancellationToken).ConfigureAwait(false), ScopeAt = time.GetUtcNow() };
                _listeners.TryUpdate(connectionId, current, listener);
            }

            if (current.Scope.Visible.Count == 0)
            {
                continue;
            }

            objects ??= await ObjectsAsync(sessionId, jobId, cancellationToken).ConfigureAwait(false);
            if (objects.Any(current.Scope.Sees))
            {
                result.Add(connectionId);
            }
        }

        return result;
    }

    /// <summary>The VMs and computers a session touches: its job's objects, its tasks' objects, its instant recovery's restore points.</summary>
    private async Task<HashSet<string>> ObjectsAsync(Guid sessionId, Guid? jobId, CancellationToken cancellationToken)
    {
        if (_objects.TryGetValue(sessionId, out var cached) && time.GetUtcNow() - cached.At < ObjectsFor)
        {
            return cached.Objects;
        }

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var objects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (jobId is { } job)
        {
            objects.UnionWith(await db.JobObjects.AsNoTracking().Where(o => o.JobId == job).Select(o => o.NativeId).ToListAsync(cancellationToken).ConfigureAwait(false));
        }

        objects.UnionWith(await db.SessionTasks.AsNoTracking().Where(t => t.SessionId == sessionId).Select(t => t.ObjectNativeId).ToListAsync(cancellationToken).ConfigureAwait(false));
        objects.UnionWith(await db.InstantRecoveryVms.AsNoTracking().Where(v => v.SessionId == sessionId)
            .Join(db.RestorePoints, v => v.RestorePointId, p => p.Id, (_, p) => p.VmNativeId).ToListAsync(cancellationToken).ConfigureAwait(false));

        // Ended sessions leave the cache with the next sweep; it holds the running ones.
        foreach (var old in _objects.Where(o => time.GetUtcNow() - o.Value.At > TimeSpan.FromMinutes(10)).Select(o => o.Key).ToList())
        {
            _objects.TryRemove(old, out _);
        }

        _objects[sessionId] = (time.GetUtcNow(), objects);
        return objects;
    }

    private sealed record Listener(ClaimsPrincipal User, string? UserName, UserScope Scope, DateTimeOffset ScopeAt);
}
