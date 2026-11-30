using System.Security.Cryptography;
using System.Text;
using Backdafuckup.Server.Data;
using Backdafuckup.Server.Security;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.Extensions.Options;

namespace Backdafuckup.Server.Hosting;

/// <summary>
/// <c>backdafuckup export-keys &lt;file&gt;</c> and <c>backdafuckup import-keys &lt;file&gt;</c> on the server host: the key
/// ring as a file encrypted with a passphrase, and back into a key ring folder (on a new machine, before its service
/// starts). The passphrase is asked for on the console, or read as the first line of the standard input.
/// </summary>
public static class KeyRingCli
{
    /// <param name="ask">Asks for a passphrase with the prompt; null: no input.</param>
    /// <param name="confirm">The export asks for the passphrase twice (on a console; not when it is piped in).</param>
    public static async Task<int> RunAsync(IServiceProvider services, string verb, string file, Func<string, string?> ask, bool confirm, TextWriter output, TextWriter error)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(ask);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        var path = Path.GetFullPath(file);
        return verb switch
        {
            "export-keys" => await ExportAsync(services, path, ask, confirm, output, error).ConfigureAwait(false),
            "import-keys" => await ImportAsync(services, path, ask, output, error).ConfigureAwait(false),
            _ => throw new ArgumentOutOfRangeException(nameof(verb), verb, "export-keys or import-keys"),
        };
    }

    private static async Task<int> ExportAsync(IServiceProvider services, string path, Func<string, string?> ask, bool confirm, TextWriter output, TextWriter error)
    {
        if (File.Exists(path))
        {
            await error.WriteLineAsync($"{path} exists already; choose another file name.").ConfigureAwait(false);
            return 2;
        }

        var passphrase = ask($"Passphrase for the key file (at least {KeyRingTransfer.MinPassphraseLength} characters)") ?? string.Empty;
        if (confirm && ask("Repeat the passphrase") != passphrase)
        {
            await error.WriteLineAsync("The two passphrases differ; nothing was exported.").ConfigureAwait(false);
            return 2;
        }

        KeyRingTransfer.Exported exported;
        try
        {
            exported = await services.GetRequiredService<KeyRingBackup>().ExportAsync(passphrase, $"{Environment.UserName} (command line)", CancellationToken.None).ConfigureAwait(false);
        }
        catch (ArgumentException ex)
        {
            await error.WriteLineAsync(ex.Message).ConfigureAwait(false);
            return 2;
        }

        await File.WriteAllBytesAsync(path, exported.File).ConfigureAwait(false);
        await RecordAsync(services, "settings.key-ring.export", path, error).ConfigureAwait(false);
        await output.WriteLineAsync($"{exported.KeyIds.Count} key(s) exported to {path}. Keep the file and its passphrase apart from the server, and apart from each other.").ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> ImportAsync(IServiceProvider services, string path, Func<string, string?> ask, TextWriter output, TextWriter error)
    {
        if (!File.Exists(path))
        {
            await error.WriteLineAsync($"{path} does not exist.").ConfigureAwait(false);
            return 2;
        }

        var folder = new DirectoryInfo(services.GetRequiredService<ServerPaths>().KeyRingDirectory);
        var encryptor = services.GetRequiredService<IOptions<KeyManagementOptions>>().Value.XmlEncryptor;
        int written;
        try
        {
            written = KeyRingTransfer.Import(await File.ReadAllBytesAsync(path).ConfigureAwait(false), ask("Passphrase of the key file") ?? string.Empty, folder, encryptor);
        }
        catch (Exception ex) when (ex is InvalidDataException or CryptographicException)
        {
            await error.WriteLineAsync($"{path}: {ex.Message}").ConfigureAwait(false);
            return 2;
        }

        await RecordAsync(services, "settings.key-ring.import", path, error).ConfigureAwait(false);
        await output.WriteLineAsync(written == 0
            ? $"The key ring in {folder.FullName} has every key of the file already."
            : $"{written} key(s) imported into {folder.FullName}{(encryptor is null ? string.Empty : ", protected for this machine")}. Start (or restart) the service to use them.").ConfigureAwait(false);
        return 0;
    }

    /// <summary>Into the audit log, as reset-admin does; a catalog that cannot be reached only costs the record.</summary>
    private static async Task RecordAsync(IServiceProvider services, string action, string path, TextWriter error)
    {
        try
        {
            await using var scope = services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.AuditEvents.Add(new AuditEventEntity
            {
                TimeUtc = DateTimeOffset.UtcNow, UserName = Environment.UserName, Via = "cli", Action = action, TargetType = "settings",
                TargetName = Path.GetFileName(path), Result = AuditResults.Succeeded, RemoteAddress = Environment.MachineName,
            });
            await db.SaveChangesAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await error.WriteLineAsync($"Not recorded in the audit log: the catalog could not be reached ({ex.GetBaseException().Message}).").ConfigureAwait(false);
        }
    }

    /// <summary>Reads a passphrase without showing it; from a pipe, the next line.</summary>
    public static string? ConsolePrompt(string prompt)
    {
        if (Console.IsInputRedirected)
        {
            return Console.ReadLine();
        }

        Console.Write($"{prompt}: ");
        var text = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                break;
            }

            if (key.Key == ConsoleKey.Backspace)
            {
                text.Length = Math.Max(0, text.Length - 1);
            }
            else if (!char.IsControl(key.KeyChar))
            {
                text.Append(key.KeyChar);
            }
        }

        Console.WriteLine();
        return text.ToString();
    }
}
