using System.Globalization;
using System.Net;
using System.Text;
using Backdafuckup.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Backdafuckup.Server.Hosting;

/// <summary>
/// What a restart of the server would interrupt, for the setup before an update (spec 2026-12-08-1342): sessions that
/// run, wait in the queue or stop, and instant recoveries whose VMs run from this server (a restart only pauses their
/// disks). The setup asks the running service on <c>/health/busy</c>, from this machine only; the installed version
/// answers, so the setup never needs to start a program of its own for it.
/// </summary>
public static class ServerBusy
{
    public const string Path = "/health/busy";

    /// <summary>
    /// Plain text, one item a line, so that a setup script reads it without a JSON parser:
    /// <code>
    /// sessions: 1
    /// instant-recoveries: 1
    /// session: Backup job "nightly" (Running)
    /// instant-recovery: app01 on esx1 (Running)
    /// </code>
    /// </summary>
    public static async Task<string> DescribeAsync(AppDbContext db, CancellationToken cancellationToken)
    {
        var sessions = await db.Sessions.AsNoTracking()
            .Where(s => (s.State == SessionState.Running || s.State == SessionState.Queued || s.State == SessionState.Stopping) && s.Kind != SessionKind.InstantRecovery)
            .OrderBy(s => s.CreatedUtc)
            .Select(s => new { s.Name, s.Kind, s.State })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var instant = await db.InstantRecoveries.AsNoTracking()
            .Where(r => r.State == InstantRecoveryState.Starting || r.State == InstantRecoveryState.Running || r.State == InstantRecoveryState.Migrating || r.State == InstantRecoveryState.Stopping)
            .SelectMany(r => r.Vms.Select(v => new { v.Name, Host = r.HostName ?? r.HostId, r.State }))
            .OrderBy(v => v.Name)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"sessions: {sessions.Count}\n");
        text.Append(CultureInfo.InvariantCulture, $"instant-recoveries: {instant.Count}\n");
        foreach (var session in sessions)
        {
            text.Append(CultureInfo.InvariantCulture, $"session: {session.Kind} \"{OneLine(session.Name)}\" ({session.State})\n");
        }

        foreach (var vm in instant)
        {
            text.Append(CultureInfo.InvariantCulture, $"instant-recovery: {OneLine(vm.Name)} on {OneLine(vm.Host)} ({vm.State})\n");
        }

        return text.ToString();
    }

    public static void Map(WebApplication app) =>
        app.MapGet(Path, async (HttpContext context, AppDbContext db, CancellationToken ct) =>
        {
            // The names of sessions and VMs are for this machine's administrators only.
            if (context.Connection.RemoteIpAddress is not { } remote || !IPAddress.IsLoopback(remote))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            return Results.Text(await DescribeAsync(db, ct), "text/plain; charset=utf-8");
        }).AllowAnonymous().ExcludeFromDescription();

    private static string OneLine(string text) => text.Replace('\r', ' ').Replace('\n', ' ');
}
