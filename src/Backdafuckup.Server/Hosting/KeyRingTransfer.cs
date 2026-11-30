using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Konscious.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.XmlEncryption;

namespace Backdafuckup.Server.Hosting;

/// <summary>
/// The server's key ring (the keys that protect every stored password and secret) as a file that another machine can
/// read: the keys' material, encrypted with a passphrase (Argon2id, AES-256-GCM). On Windows the key ring on disk is
/// bound to the machine (DPAPI), so a copy of the folder is of no use after a loss of the server; this file is.
/// <see cref="Import"/> writes the keys into a key ring folder, protected as that machine protects its own.
/// </summary>
public static class KeyRingTransfer
{
    public const string FileExtension = ".bdfukeys";

    public const int MinPassphraseLength = 12;

    private const string FormatName = "backdafuckup-key-ring";

    private const int FormatVersion = 1;

    private const string DataProtectionNamespace = "http://schemas.asp.net/2015/03/dataProtection";

    private static readonly XName RequiresEncryption = XName.Get("requiresEncryption", DataProtectionNamespace);

    private static readonly XName EncryptedSecret = XName.Get("encryptedSecret", DataProtectionNamespace);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <summary>Argon2id cost: like the tape keys, expensive to guess.</summary>
    /// <param name="Salt">Base64.</param>
    public sealed record KdfParameters(string Algorithm, int MemoryKiB, int Iterations, int Parallelism, string Salt)
    {
        public static KdfParameters CreateDefault() => new("argon2id", 256 * 1024, 3, 4, Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)));
    }

    private sealed record Envelope(string Format, int Version, DateTimeOffset CreatedUtc, int Keys, KdfParameters Kdf, string Nonce, string Tag, string Ciphertext);

    /// <summary>An exported key ring: the file, and the ids of the keys in it.</summary>
    public sealed record Exported(byte[] File, IReadOnlyList<Guid> KeyIds);

    private sealed record ExportedKey(Guid Id, DateTimeOffset CreatedUtc, DateTimeOffset ActivatedUtc, DateTimeOffset ExpiresUtc, string DeserializerType, string Descriptor);

    /// <summary>The key ring's keys (not the revoked ones) as an encrypted file.</summary>
    public static Exported Export(IKeyManager keys, string passphrase, DateTimeOffset now, KdfParameters? kdf = null)
    {
        ArgumentNullException.ThrowIfNull(keys);
        CheckPassphrase(passphrase);
        var exported = keys.GetAllKeys().Where(k => !k.IsRevoked).Select(k =>
        {
            var info = k.Descriptor.ExportToXml();
            return new ExportedKey(k.KeyId, k.CreationDate, k.ActivationDate, k.ExpirationDate, info.DeserializerType.AssemblyQualifiedName!,
                info.SerializedDescriptorElement.ToString(SaveOptions.DisableFormatting));
        }).ToList();
        if (exported.Count == 0)
        {
            throw new InvalidOperationException("The key ring has no keys yet.");
        }

        kdf ??= KdfParameters.CreateDefault();
        var payload = JsonSerializer.SerializeToUtf8Bytes(exported, Json);
        var key = DeriveKey(passphrase, kdf);
        try
        {
            var nonce = RandomNumberGenerator.GetBytes(12);
            var ciphertext = new byte[payload.Length];
            var tag = new byte[16];
            using (var aes = new AesGcm(key, tag.Length))
            {
                aes.Encrypt(nonce, payload, ciphertext, tag, Header());
            }

            var file = JsonSerializer.SerializeToUtf8Bytes(
                new Envelope(FormatName, FormatVersion, now, exported.Count, kdf, Convert.ToBase64String(nonce), Convert.ToBase64String(tag), Convert.ToBase64String(ciphertext)), Json);
            return new Exported(file, [.. exported.Select(k => k.Id)]);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(payload);
        }
    }

    /// <summary>
    /// Writes the file's keys into <paramref name="keyRing"/>, each protected with <paramref name="encryptor"/> (null:
    /// unprotected, as on Linux). Keys the folder has already are left alone. Returns how many were written.
    /// </summary>
    /// <exception cref="InvalidDataException">The file is not an exported key ring.</exception>
    /// <exception cref="CryptographicException">Wrong passphrase, or a damaged file.</exception>
    public static int Import(byte[] file, string passphrase, DirectoryInfo keyRing, IXmlEncryptor? encryptor)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(keyRing);
        Envelope? envelope;
        try
        {
            envelope = JsonSerializer.Deserialize<Envelope>(file, Json);
        }
        catch (JsonException)
        {
            envelope = null;
        }

        if (envelope is not { Format: FormatName } || envelope.Version != FormatVersion)
        {
            throw new InvalidDataException("This is not a key ring exported by backdafuckup (version 1).");
        }

        var key = DeriveKey(passphrase, envelope.Kdf);
        var ciphertext = Convert.FromBase64String(envelope.Ciphertext);
        var payload = new byte[ciphertext.Length];
        try
        {
            using (var aes = new AesGcm(key, 16))
            {
                try
                {
                    aes.Decrypt(Convert.FromBase64String(envelope.Nonce), ciphertext, Convert.FromBase64String(envelope.Tag), payload, Header());
                }
                catch (AuthenticationTagMismatchException ex)
                {
                    throw new CryptographicException("The passphrase is wrong, or the file is damaged.", ex);
                }
            }

            var keys = JsonSerializer.Deserialize<List<ExportedKey>>(payload, Json) ?? [];
            keyRing.Create();
            var written = 0;
            foreach (var exported in keys)
            {
                var path = Path.Combine(keyRing.FullName, $"key-{exported.Id:D}.xml");
                if (File.Exists(path))
                {
                    continue;
                }

                var descriptor = XElement.Parse(exported.Descriptor);
                var element = new XElement(
                    "key",
                    new XAttribute("id", exported.Id),
                    new XAttribute("version", 1),
                    new XElement("creationDate", exported.CreatedUtc),
                    new XElement("activationDate", exported.ActivatedUtc),
                    new XElement("expirationDate", exported.ExpiresUtc),
                    new XElement("descriptor", new XAttribute("deserializerType", exported.DeserializerType), encryptor is null ? descriptor : EncryptSecrets(descriptor, encryptor)));
                Write(path, element.ToString());
                written++;
            }

            return written;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(payload);
        }
    }

    /// <summary>A new key file, readable only by its owner where the system has modes (the key is unencrypted there).</summary>
    private static void Write(string path, string text)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using var stream = new FileStream(path, options);
        stream.Write(new UTF8Encoding(false).GetBytes(text));
    }

    private static void CheckPassphrase(string passphrase)
    {
        if (string.IsNullOrEmpty(passphrase) || passphrase.Length < MinPassphraseLength)
        {
            throw new ArgumentException($"The passphrase needs at least {MinPassphraseLength} characters.", nameof(passphrase));
        }
    }

    /// <summary>What the ciphertext is bound to: the format and its version.</summary>
    private static byte[] Header() => Encoding.ASCII.GetBytes($"{FormatName} v{FormatVersion}");

    private static byte[] DeriveKey(string passphrase, KdfParameters kdf)
    {
        if (kdf.Algorithm != "argon2id")
        {
            throw new InvalidDataException($"Unknown key derivation '{kdf.Algorithm}'.");
        }

        var bytes = Encoding.UTF8.GetBytes(passphrase ?? string.Empty);
        try
        {
            using var argon = new Argon2id(bytes)
            {
                Salt = Convert.FromBase64String(kdf.Salt),
                MemorySize = kdf.MemoryKiB,
                Iterations = kdf.Iterations,
                DegreeOfParallelism = kdf.Parallelism,
            };
            return argon.GetBytes(32);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    /// <summary>
    /// The descriptor with each element marked "requires encryption" (the master key) encrypted, as the key manager
    /// itself stores a new key: in an encryptedSecret element (of the data protection namespace) that names its decryptor.
    /// </summary>
    private static XElement EncryptSecrets(XElement descriptor, IXmlEncryptor encryptor)
    {
        var copy = new XElement(descriptor);
        var marked = copy.DescendantsAndSelf().Where(e => string.Equals((string?)e.Attribute(RequiresEncryption), "true", StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var element in marked.Where(e => !e.Ancestors().Any(marked.Contains)))
        {
            var info = encryptor.Encrypt(element);
            var secret = new XElement(EncryptedSecret, new XAttribute("decryptorType", info.DecryptorType.AssemblyQualifiedName!), info.EncryptedElement);
            if (element == copy)
            {
                return secret;
            }

            element.ReplaceWith(secret);
        }

        return copy;
    }
}
