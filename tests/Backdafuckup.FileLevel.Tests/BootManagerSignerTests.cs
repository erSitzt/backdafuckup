using System.Buffers.Binary;
using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using Backdafuckup.Core.Hypervisor;
using static Backdafuckup.Testing.TestBootManagers;

namespace Backdafuckup.FileLevel.Tests;

/// <summary>
/// The signer of a boot manager from its Authenticode signature (spec 2026-12-14-1553, E), on synthetic PE files signed at
/// run time by test CAs that carry the common names of the two Windows boot manager CAs; anything else gives no signer.
/// </summary>
public sealed class BootManagerSignerTests
{
    private static readonly Lazy<byte[]> SignedBy2023 = new(() => Signature(BootManagerSigner.WindowsUefiCa2023));
    private static readonly Lazy<byte[]> SignedBy2011 = new(() => Signature(BootManagerSigner.WindowsProductionPca2011));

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
        var file = Pe(true, (X509CertificateEntry, [0x30, 0x03, 0x02, 0x01, 0x01]), (PkcsSignedData, SignedBy2023.Value));

        Assert.True(BootManagerSigner.Read(file)?.IsSignedByWindowsUefiCa2023);
    }

    [Fact]
    public void Without_the_signers_certificate_in_the_signature_its_identifier_still_names_the_issuer()
    {
        var file = Pe(true, (PkcsSignedData, Signature(BootManagerSigner.WindowsUefiCa2023, embedCertificate: false)));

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
        Assert.Null(BootManagerSigner.Read(Pe(true, (X509CertificateEntry, [0x30, 0x03, 0x02, 0x01, 0x01]))));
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

    private static byte[] Changed(byte[] file, Action<byte[]> change)
    {
        var copy = (byte[])file.Clone();
        change(copy);
        return copy;
    }
}
