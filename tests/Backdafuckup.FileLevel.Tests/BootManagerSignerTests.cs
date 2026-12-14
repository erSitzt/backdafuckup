using System.Buffers.Binary;
using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using Backdafuckup.Core.Hypervisor;

namespace Backdafuckup.FileLevel.Tests;

/// <summary>
/// The signer of a boot manager from its Authenticode signature (spec 2026-12-14-1553, E), on synthetic PE files signed at
/// run time by test CAs that carry the common names of the two Windows boot manager CAs; anything else gives no signer.
/// </summary>
public sealed class BootManagerSignerTests
{
    private const ushort PkcsSignedData = 0x0002;
    private const ushort X509Certificate = 0x0001;

    /// <summary>Where the synthetic files put their PE signature.</summary>
    private const int PeAt = 0x80;

    private static readonly Lazy<byte[]> SignedBy2023 = new(() => Sign(BootManagerSigner.WindowsUefiCa2023));
    private static readonly Lazy<byte[]> SignedBy2011 = new(() => Sign(BootManagerSigner.WindowsProductionPca2011));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_boot_manager_signed_by_the_2023_CA_names_it(bool pe32Plus)
    {
        var file = Pe(pe32Plus, (PkcsSignedData, SignedBy2023.Value));

        var signer = BootManagerSigner.Read(file);

        Assert.NotNull(signer);
        Assert.Equal("Windows UEFI CA 2023", signer.IssuerCommonName);
        Assert.Equal("Microsoft Windows", signer.SubjectCommonName);
        Assert.True(signer.IsSignedByWindowsUefiCa2023);
        Assert.False(signer.IsSignedByWindowsProductionPca2011);
        Assert.True(BootManagerSigner.IsSignedByWindowsUefiCa2023(file));
        Assert.False(BootManagerSigner.IsSignedByWindowsProductionPca2011(file));
    }

    [Fact]
    public void A_boot_manager_signed_by_the_2011_CA_names_it()
    {
        var file = Pe(true, (PkcsSignedData, SignedBy2011.Value));

        var signer = BootManagerSigner.Read(file);

        Assert.NotNull(signer);
        Assert.Equal("Microsoft Windows Production PCA 2011", signer.IssuerCommonName);
        Assert.Equal("Microsoft Windows", signer.SubjectCommonName);
        Assert.True(signer.IsSignedByWindowsProductionPca2011);
        Assert.False(signer.IsSignedByWindowsUefiCa2023);
        Assert.True(BootManagerSigner.IsSignedByWindowsProductionPca2011(file));
        Assert.False(BootManagerSigner.IsSignedByWindowsUefiCa2023(file));
    }

    [Fact]
    public void Entries_of_another_type_before_the_signature_are_skipped()
    {
        var file = Pe(true, (X509Certificate, [0x30, 0x03, 0x02, 0x01, 0x01]), (PkcsSignedData, SignedBy2023.Value));

        Assert.True(BootManagerSigner.Read(file)?.IsSignedByWindowsUefiCa2023);
    }

    [Fact]
    public void Without_the_signers_certificate_in_the_signature_its_identifier_still_names_the_issuer()
    {
        var file = Pe(true, (PkcsSignedData, Sign(BootManagerSigner.WindowsUefiCa2023, embedCertificate: false)));

        var signer = BootManagerSigner.Read(file);

        Assert.NotNull(signer);
        Assert.Equal("Windows UEFI CA 2023", signer.IssuerCommonName);
        Assert.Null(signer.SubjectCommonName);
        Assert.True(signer.IsSignedByWindowsUefiCa2023);
    }

    [Fact]
    public void An_unsigned_PE_file_has_no_signer()
    {
        Assert.Null(BootManagerSigner.Read(Pe(true)));
        Assert.Null(BootManagerSigner.Read(Pe(false)));
        Assert.Null(BootManagerSigner.Read(Pe(true, (X509Certificate, [0x30, 0x03, 0x02, 0x01, 0x01]))));
        Assert.False(BootManagerSigner.IsSignedByWindowsUefiCa2023(Pe(true)));
    }

    [Fact]
    public void Every_truncation_of_a_signed_file_gives_no_signer_and_never_throws()
    {
        var file = Pe(true, (PkcsSignedData, SignedBy2023.Value));

        for (var length = 0; length < file.Length; length += length < 0x400 ? 1 : 13)
        {
            Assert.Null(BootManagerSigner.Read(file.AsSpan(0, length)));
        }
    }

    [Fact]
    public void Garbage_gives_no_signer_and_never_throws()
    {
        var random = new Random(20261214);
        for (var i = 0; i < 200; i++)
        {
            var garbage = new byte[random.Next(0, 4096)];
            random.NextBytes(garbage);
            if (garbage.Length >= 2 && i % 2 == 0)
            {
                garbage[0] = (byte)'M';
                garbage[1] = (byte)'Z';
            }

            Assert.Null(BootManagerSigner.Read(garbage));
        }

        Assert.Null(BootManagerSigner.Read([]));
        Assert.Null(BootManagerSigner.Read("MZ"u8));
    }

    [Fact]
    public void Broken_headers_and_a_broken_signature_give_no_signer()
    {
        var good = Pe(true, (PkcsSignedData, SignedBy2023.Value));
        Assert.NotNull(BootManagerSigner.Read(good));

        // The PE signature's offset points past the end, or is negative.
        Assert.Null(BootManagerSigner.Read(Changed(good, b => BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(0x3C), b.Length))));
        Assert.Null(BootManagerSigner.Read(Changed(good, b => BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(0x3C), -8))));

        // No "PE\0\0", an unknown optional header, too few data directories.
        Assert.Null(BootManagerSigner.Read(Changed(good, b => b[PeAt + 1] = (byte)'X')));
        Assert.Null(BootManagerSigner.Read(Changed(good, b => BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(PeAt + 24), 0x0107))));
        Assert.Null(BootManagerSigner.Read(Changed(good, b => BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(PeAt + 24 + 108), 4))));

        // The certificate table lies outside the file, or claims more than the file holds.
        var entry = PeAt + 24 + 112 + (4 * 8);
        Assert.Null(BootManagerSigner.Read(Changed(good, b => BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(entry), b.Length + 8))));
        Assert.Null(BootManagerSigner.Read(Changed(good, b => BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(entry + 4), int.MaxValue))));

        // The WIN_CERTIFICATE claims more than the table, or holds garbage instead of PKCS#7.
        var tableAt = BinaryPrimitives.ReadInt32LittleEndian(good.AsSpan(entry));
        Assert.Null(BootManagerSigner.Read(Changed(good, b => BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(tableAt), b.Length))));
        Assert.Null(BootManagerSigner.Read(Changed(good, b => b.AsSpan(tableAt + 8, 64).Fill(0x5A))));
        Assert.Null(BootManagerSigner.Read(Pe(true, (PkcsSignedData, [0x30, 0x03, 0x02, 0x01, 0x01]))));
    }

    /// <summary>
    /// A minimal PE file (PE32+ or PE32, an EFI application without sections) whose certificate table holds the given
    /// <c>WIN_CERTIFICATE</c> entries, each 8-byte aligned, at the end of the file.
    /// </summary>
    private static byte[] Pe(bool pe32Plus, params (ushort Type, byte[] Data)[] certificates)
    {
        var optionalSize = pe32Plus ? 240 : 224;
        var tableAt = (PeAt + 24 + optionalSize + 0x1FF) & ~0x1FF;
        var tableSize = certificates.Sum(c => (8 + c.Data.Length + 7) & ~7);
        var file = new byte[tableAt + tableSize];
        file[0] = (byte)'M';
        file[1] = (byte)'Z';
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(0x3C), PeAt);
        "PE\0\0"u8.CopyTo(file.AsSpan(PeAt));
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(PeAt + 4), pe32Plus ? (ushort)0x8664 : (ushort)0x014C);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(PeAt + 20), (ushort)optionalSize);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(PeAt + 22), 0x0022);
        var optional = PeAt + 24;
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(optional), pe32Plus ? (ushort)0x020B : (ushort)0x010B);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(optional + 68), 10); // subsystem: EFI application
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(optional + (pe32Plus ? 108 : 92)), 16);
        if (tableSize == 0)
        {
            return file;
        }

        var entry = optional + (pe32Plus ? 112 : 96) + (4 * 8);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(entry), tableAt);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(entry + 4), tableSize);
        var at = tableAt;
        foreach (var (type, data) in certificates)
        {
            BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(at), 8 + data.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(at + 4), 0x0200);
            BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(at + 6), type);
            data.CopyTo(file, at + 8);
            at += (8 + data.Length + 7) & ~7;
        }

        return file;
    }

    /// <summary>
    /// An Authenticode-like PKCS#7 SignedData: a signer certificate "Microsoft Windows" issued by a test CA named
    /// <paramref name="issuer"/>, over SPC indirect data content.
    /// </summary>
    private static byte[] Sign(string issuer, bool embedCertificate = true)
    {
        var now = DateTimeOffset.UtcNow;
        using var caKey = RSA.Create(2048);
        var caRequest = new CertificateRequest($"CN={issuer}, O=Test CA", caKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        caRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using var ca = caRequest.CreateSelfSigned(now.AddDays(-1), now.AddYears(1));

        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Microsoft Windows, O=Test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var issued = request.Create(ca, now.AddDays(-1), now.AddDays(30), [0x01, 0x23, 0x45, 0x67]);
        using var signing = issued.CopyWithPrivateKey(key);

        var content = new AsnWriter(AsnEncodingRules.DER);
        using (content.PushSequence())
        {
            content.WriteOctetString(SHA256.HashData("a boot manager"u8));
        }

        var cms = new SignedCms(new ContentInfo(new Oid("1.3.6.1.4.1.311.2.1.4"), content.Encode()));
        cms.ComputeSignature(new CmsSigner(SubjectIdentifierType.IssuerAndSerialNumber, signing)
        {
            IncludeOption = embedCertificate ? X509IncludeOption.EndCertOnly : X509IncludeOption.None,
        });
        return cms.Encode();
    }

    private static byte[] Changed(byte[] file, Action<byte[]> change)
    {
        var copy = (byte[])file.Clone();
        change(copy);
        return copy;
    }
}
