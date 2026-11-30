using System.Text.Json;
using Backdafuckup.Contracts;
using Backdafuckup.Server.Data;
using Backdafuckup.Server.Security;
using Microsoft.EntityFrameworkCore;

namespace Backdafuckup.Server.Help;

/// <summary>
/// The first steps of a new installation (spec 2026-11-29-1617), for the getting-started card on Home. A step is done when
/// the catalog shows it (a repository exists, a backup succeeded …); a step without such a sign is marked by hand. The
/// marks and "hidden" are one setting for the whole installation, because its setup is shared by its administrators.
/// </summary>
public sealed class GettingStarted(IDbContextFactory<AppDbContext> dbFactory, AdSettingsStore directory, OidcSettingsStore identityProvider, Hosting.KeyRingBackup keyRing)
{
    public const string SettingKey = "help.getting-started";

    /// <summary>The ids of the steps in their order; the ones without a sign in the catalog are marked by hand.</summary>
    public static IReadOnlyList<string> StepIds => [.. Steps.Select(s => s.Id)];

    private static readonly SessionKind[] RestoreKinds =
    [
        SessionKind.Restore, SessionKind.FileRestore, SessionKind.FileBrowse, SessionKind.SqlRestore, SessionKind.SqlPublish,
        SessionKind.SqlExport, SessionKind.AdExplore, SessionKind.AdRestore, SessionKind.InstantRecovery, SessionKind.TapeRestore,
    ];

    public async Task<GettingStartedDto> GetAsync(CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var state = await ReadAsync(db, cancellationToken).ConfigureAwait(false);
        var succeeded = new[] { SessionState.Succeeded, SessionState.Warning };
        var repository = await db.Repositories.AnyAsync(cancellationToken).ConfigureAwait(false);
        var source = await db.Connections.AnyAsync(cancellationToken).ConfigureAwait(false) || await db.Computers.AnyAsync(cancellationToken).ConfigureAwait(false);
        var credentials = await db.Credentials.AnyAsync(c => c.Kind == CredentialKind.Windows || c.Kind == CredentialKind.SqlServer, cancellationToken).ConfigureAwait(false);
        var job = await db.Jobs.AnyAsync(cancellationToken).ConfigureAwait(false);
        var backup = await db.Sessions.AnyAsync(s => s.Kind == SessionKind.Backup && succeeded.Contains(s.State), cancellationToken).ConfigureAwait(false);
        var restore = await db.Sessions.AnyAsync(s => RestoreKinds.Contains(s.Kind) && succeeded.Contains(s.State), cancellationToken).ConfigureAwait(false);
        var users = await db.Users.CountAsync(cancellationToken).ConfigureAwait(false) > 1 || directory.Current.Usable || identityProvider.Current.Usable;
        var key = await keyRing.CurrentAsync(cancellationToken).ConfigureAwait(false);

        var done = new Dictionary<string, bool?>(StringComparer.Ordinal)
        {
            ["repository"] = repository, ["source"] = source, ["credentials"] = credentials, ["job"] = job,
            ["backup"] = backup, ["restore"] = restore, ["users"] = users, ["key"] = key,
        };
        return new GettingStartedDto(
            [.. Steps.Select(s =>
            {
                var marked = state.Marked.Contains(s.Id);
                var signal = done[s.Id];
                return new GettingStartedStepDto(s.Id, s.Title, s.Text, s.Href, s.Manual, signal == true || marked, s.Optional, signal is not null, marked);
            })],
            state.Hidden);
    }

    /// <summary>A step of the card: what to do, where, and the manual section that explains it.</summary>
    public sealed record Step(string Id, string Title, string Text, string Href, string Manual, bool Optional = false);

    /// <summary>The steps in their order (a content test checks their manual sections).</summary>
    public static IReadOnlyList<Step> Steps { get; } =
    [
        new("repository", "Add a repository", "Where the backups are stored: a directory on the server or a proxy, or an S3 bucket.",
            "/infrastructure/repositories", "repositories#add-a-directory-repository"),
        new("source", "Connect a source", "An XCP-ng pool or a vCenter, a Kubernetes cluster, or physical computers with the agent.",
            "/infrastructure/pools", "getting-started"),
        new("credentials", "Store credentials for the guest agent", "For application-consistent backups and SQL Server log backups.",
            "/infrastructure/credentials", "credentials", Optional: true),
        new("job", "Create a backup job", "What is backed up, where to and when.", "/jobs/new", "backup-jobs#create-a-backup-job"),
        new("backup", "Run the first backup", "Start the job with its play button and watch its session.", "/jobs", "backup-jobs#run-a-job-now"),
        new("restore", "Test a restore", "Restore a few files or a VM as a new VM: a backup is proven only by a restore.", "/backups", "restore"),
        new("users", "Add users or connect a directory", "Give your colleagues roles, or let them sign in with Active Directory or an identity provider.",
            "/administration/users", "users-and-roles", Optional: true),
        new("key", "Export the server's key ring", "Without it, every stored password must be entered again after a loss of the server. A new key needs a new export.",
            "/administration/settings?tab=key-ring", "server#export-the-key-ring"),
    ];

    public async Task<GettingStartedDto> UpdateAsync(GettingStartedUpdateDto update, CancellationToken cancellationToken)
    {
        if (update.Step is { } step && !StepIds.Contains(step))
        {
            throw new ArgumentException($"There is no getting-started step '{step}'; the steps are {string.Join(", ", StepIds)}.", nameof(update));
        }

        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
        {
            var state = await ReadAsync(db, cancellationToken).ConfigureAwait(false);
            var marked = new SortedSet<string>(state.Marked, StringComparer.Ordinal);
            if (update.Step is { } id && update.Marked is { } mark)
            {
                _ = mark ? marked.Add(id) : marked.Remove(id);
            }

            var next = new State(update.Hidden ?? state.Hidden, [.. marked]);
            var value = JsonSerializer.Serialize(next, JsonSerializerOptions.Web);
            var row = await db.Settings.FirstOrDefaultAsync(s => s.Key == SettingKey, cancellationToken).ConfigureAwait(false);
            if (row is null)
            {
                db.Settings.Add(new AppSetting { Key = SettingKey, Value = value });
            }
            else
            {
                row.Value = value;
            }

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        return await GetAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<State> ReadAsync(AppDbContext db, CancellationToken cancellationToken)
    {
        var value = await db.Settings.AsNoTracking().Where(s => s.Key == SettingKey).Select(s => s.Value).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return value is null ? new State(false, []) : JsonSerializer.Deserialize<State>(value, JsonSerializerOptions.Web) ?? new State(false, []);
        }
        catch (JsonException)
        {
            return new State(false, []);
        }
    }

    private sealed record State(bool Hidden, IReadOnlyList<string> Marked);
}
