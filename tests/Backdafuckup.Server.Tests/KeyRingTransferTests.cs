using System.Security.Cryptography;
using System.Text;
using Backdafuckup.Server.Hosting;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.XmlEncryption;
using Microsoft.Extensions.DependencyInjection;

namespace Backdafuckup.Server.Tests;

/// <summary>The key ring as a file for another machine: export, import, and a secret read on the other side.</summary>
public sealed class KeyRingTransferTests : IDisposable
{
    private const string Passphrase = "correct horse battery";

    /// <summary>Argon2id at its cheapest: the tests check the file, not the cost of guessing.</summary>
    private static readonly KeyRingTransfer.KdfParameters Cheap = new("argon2id", 1024, 1, 1, Convert.ToBase64String(new byte[16]));

    private readonly string _root = Directory.CreateTempSubdirectory("bdfu-keyring-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static ServiceProvider Server(string keys) =>
        new ServiceCollection().AddDataProtection().SetApplicationName("backdafuckup").PersistKeysToFileSystem(new DirectoryInfo(keys)).Services.BuildServiceProvider();

    private static IDataProtector Credentials(IServiceProvider server) => server.GetRequiredService<IDataProtectionProvider>().CreateProtector("Backdafuckup.Credentials.v1");

    [Fact]
    public void A_secret_stored_by_one_server_is_read_by_another_after_export_and_import_once()
    {
        using var old = Server(Path.Combine(_root, "old"));
        var stored = Credentials(old).Protect("pool password");
        var exported = KeyRingTransfer.Export(old.GetRequiredService<IKeyManager>(), Passphrase, DateTimeOffset.UtcNow, Cheap);
        Assert.Single(exported.KeyIds);
        var text = Encoding.UTF8.GetString(exported.File);
        Assert.Contains("\"format\": \"backdafuckup-key-ring\"", text, StringComparison.Ordinal);
        Assert.DoesNotContain("masterKey", text, StringComparison.Ordinal); // the keys' material is encrypted

        var keys = new DirectoryInfo(Path.Combine(_root, "new"));
        Assert.Equal(1, KeyRingTransfer.Import(exported.File, Passphrase, keys, encryptor: null));
        Assert.Equal(0, KeyRingTransfer.Import(exported.File, Passphrase, keys, encryptor: null));
        Assert.Equal($"key-{exported.KeyIds[0]:D}.xml", Assert.Single(keys.GetFiles()).Name);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(keys.GetFiles()[0].FullName));
        }

        using var replacement = Server(keys.FullName);
        Assert.Equal("pool password", Credentials(replacement).Unprotect(stored));
    }

    [Fact]
    public void Imported_keys_are_protected_with_the_machine_s_encryptor_as_its_own_keys_are()
    {
        using var old = Server(Path.Combine(_root, "old"));
        var stored = Credentials(old).Protect("S3 secret key");
        var exported = KeyRingTransfer.Export(old.GetRequiredService<IKeyManager>(), Passphrase, DateTimeOffset.UtcNow, Cheap);

        var keys = new DirectoryInfo(Path.Combine(_root, "new"));
        KeyRingTransfer.Import(exported.File, Passphrase, keys, new NullXmlEncryptor());
        var xml = File.ReadAllText(keys.GetFiles()[0].FullName);
        var secret = Assert.Single(System.Xml.Linq.XElement.Parse(xml).Descendants(System.Xml.Linq.XName.Get("encryptedSecret", "http://schemas.asp.net/2015/03/dataProtection")));
        Assert.Equal(typeof(NullXmlDecryptor).AssemblyQualifiedName, (string?)secret.Attribute("decryptorType"));
        Assert.Equal("unencryptedKey", Assert.Single(secret.Elements()).Name.LocalName); // what the null encryptor makes of the master key

        using var replacement = Server(keys.FullName);
        Assert.Equal("S3 secret key", Credentials(replacement).Unprotect(stored));
    }

    [Fact]
    public void A_wrong_passphrase_another_file_or_a_short_passphrase_are_refused()
    {
        using var old = Server(Path.Combine(_root, "old"));
        _ = Credentials(old).Protect("x");
        var keyManager = old.GetRequiredService<IKeyManager>();
        var exported = KeyRingTransfer.Export(keyManager, Passphrase, DateTimeOffset.UtcNow, Cheap);
        var keys = new DirectoryInfo(Path.Combine(_root, "new"));

        Assert.Equal("The passphrase is wrong, or the file is damaged.",
            Assert.Throws<CryptographicException>(() => KeyRingTransfer.Import(exported.File, "correct horse battery!", keys, null)).Message);
        Assert.Throws<InvalidDataException>(() => KeyRingTransfer.Import("{\"format\":\"tape\"}"u8.ToArray(), Passphrase, keys, null));
        Assert.Throws<InvalidDataException>(() => KeyRingTransfer.Import("not json"u8.ToArray(), Passphrase, keys, null));
        Assert.False(keys.Exists);
        Assert.Contains("at least 12 characters", Assert.Throws<ArgumentException>(() => KeyRingTransfer.Export(keyManager, "short", DateTimeOffset.UtcNow, Cheap)).Message, StringComparison.Ordinal);
    }
}
