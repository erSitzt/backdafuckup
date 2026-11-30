using System.Text.Json;
using Backdafuckup.Contracts;
using Backdafuckup.Server.Data;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.EntityFrameworkCore;

namespace Backdafuckup.Server.Hosting;

/// <summary>
/// Exports of the server's key ring (see <see cref="KeyRingTransfer"/>) and whether the last one still holds every key.
/// The last export (when, by whom, which keys) is a setting of the catalog, so the console and the getting-started card
/// can say when a new key needs a new export.
/// </summary>
public sealed class KeyRingBackup(IKeyManager keys, IDbContextFactory<AppDbContext> dbFactory, TimeProvider time)
{
    public const string SettingKey = "server.key-ring-export";

    private sealed record LastExport(DateTimeOffset ExportedUtc, string By, Guid[] KeyIds);

    public async Task<KeyRingStatusDto> StatusAsync(CancellationToken cancellationToken)
    {
        var all = keys.GetAllKeys().Where(k => !k.IsRevoked).ToList();
        var last = await ReadAsync(cancellationToken).ConfigureAwait(false);
        var current = last is not null && all.Count > 0 && all.All(k => last.KeyIds.Contains(k.KeyId));
        return new KeyRingStatusDto(all.Count, all.Count == 0 ? null : all.Max(k => k.CreationDate), OperatingSystem.IsWindows(),
            last?.ExportedUtc, last?.By, last?.KeyIds.Length ?? 0, current, KeyRingTransfer.MinPassphraseLength);
    }

    /// <summary>Whether the last export holds every key: the getting-started step "Back up the server's key ring".</summary>
    public async Task<bool> CurrentAsync(CancellationToken cancellationToken) => (await StatusAsync(cancellationToken).ConfigureAwait(false)).Current;

    /// <summary>The key ring as a file encrypted with the passphrase; records the export.</summary>
    /// <exception cref="ArgumentException">The passphrase is too short.</exception>
    public async Task<KeyRingTransfer.Exported> ExportAsync(string passphrase, string by, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        // Argon2id takes a few seconds and 256 MiB: off the request's thread.
        var exported = await Task.Run(() => KeyRingTransfer.Export(keys, passphrase, now), cancellationToken).ConfigureAwait(false);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var value = JsonSerializer.Serialize(new LastExport(now, by, [.. exported.KeyIds]), JsonSerializerOptions.Web);
        var stored = await db.Settings.FirstOrDefaultAsync(s => s.Key == SettingKey, cancellationToken).ConfigureAwait(false);
        if (stored is null)
        {
            db.Settings.Add(new AppSetting { Key = SettingKey, Value = value });
        }
        else
        {
            stored.Value = value;
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return exported;
    }

    /// <summary>The file name of an export: <c>backdafuckup-keys-20261130.bdfukeys</c>.</summary>
    public string FileName() => $"backdafuckup-keys-{time.GetUtcNow():yyyyMMdd}{KeyRingTransfer.FileExtension}";

    private async Task<LastExport?> ReadAsync(CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var value = await db.Settings.AsNoTracking().Where(s => s.Key == SettingKey).Select(s => s.Value).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return value is null ? null : JsonSerializer.Deserialize<LastExport>(value, JsonSerializerOptions.Web);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
