using System.Buffers.Binary;
using System.Formats.Asn1;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography.Xml;

namespace Backdafuckup.Core.Hypervisor;

/// <summary>
/// Who signed a UEFI boot manager (spec 2026-12-14-1553, E): reads the Authenticode signature of a PE file such as
/// <c>\EFI\Microsoft\Boot\bootmgfw.efi</c> or <c>\EFI\Boot\bootx64.efi</c> and names the CA that issued the signer's
/// certificate. A boot manager signed by the <see cref="WindowsUefiCa2023"/> starts with Secure Boot only where the db holds
/// that CA, which the default keys of older hypervisors lack. The signature is not verified: the issuer alone tells which
/// CA the firmware needs.
/// </summary>
public static class BootManagerSigner
{
    /// <summary>The CA that signs Windows boot managers since the 2023 Secure Boot update.</summary>
    public const string WindowsUefiCa2023 = "Windows UEFI CA 2023";

    /// <summary>The CA that signed Windows boot managers before; every UEFI db with Microsoft's keys holds it.</summary>
    public const string WindowsProductionPca2011 = "Microsoft Windows Production PCA 2011";

    /// <summary>The data directory of the certificate table (Authenticode signatures) in the optional header.</summary>
    private const int CertificateTableIndex = 4;

    /// <summary><c>WIN_CERT_TYPE_PKCS_SIGNED_DATA</c>: a <c>WIN_CERTIFICATE</c> holding a PKCS#7 SignedData.</summary>
    private const ushort PkcsSignedData = 0x0002;

    /// <summary><c>WIN_CERTIFICATE</c> before its data: <c>dwLength</c>, <c>wRevision</c>, <c>wCertificateType</c>.</summary>
    private const int WinCertificateHeader = 8;

    /// <summary>
    /// The signer of a PE file, from the first PKCS#7 signature in its certificate table; null for anything else: garbage,
    /// a truncated file, an unsigned PE. Never throws.
    /// </summary>
    public static BootManagerSignature? Read(ReadOnlySpan<byte> peFile)
    {
        try
        {
            return SignedData(peFile) is { IsEmpty: false } pkcs7 ? Signer(pkcs7) : null;
        }
        catch (Exception)
        {
            // Whatever the bytes hold, the answer is "no signer we can name".
            return null;
        }
    }

    /// <summary>Whether the PE file is signed by the <see cref="WindowsUefiCa2023"/>; false when it cannot be read.</summary>
    public static bool IsSignedByWindowsUefiCa2023(ReadOnlySpan<byte> peFile) => Read(peFile)?.IsSignedByWindowsUefiCa2023 == true;

    /// <summary>Whether the PE file is signed by the <see cref="WindowsProductionPca2011"/>; false when it cannot be read.</summary>
    public static bool IsSignedByWindowsProductionPca2011(ReadOnlySpan<byte> peFile) => Read(peFile)?.IsSignedByWindowsProductionPca2011 == true;

    /// <summary>The PKCS#7 SignedData of the first signature in the certificate table; empty when there is none.</summary>
    private static ReadOnlySpan<byte> SignedData(ReadOnlySpan<byte> pe)
    {
        // DOS header: "MZ", and at 0x3C the offset of the PE signature.
        if (pe.Length < 0x40 || pe[0] != (byte)'M' || pe[1] != (byte)'Z')
        {
            return default;
        }

        // "PE\0\0", the COFF header (20 bytes) and the optional header's magic.
        var signature = BinaryPrimitives.ReadInt32LittleEndian(pe[0x3C..]);
        if (signature < 0 || signature > pe.Length - 26 || !pe.Slice(signature, 4).SequenceEqual("PE\0\0"u8))
        {
            return default;
        }

        var optionalSize = BinaryPrimitives.ReadUInt16LittleEndian(pe[(signature + 20)..]);
        var optional = signature + 24;
        var (countAt, directoriesAt) = BinaryPrimitives.ReadUInt16LittleEndian(pe[optional..]) switch
        {
            0x10b => (92, 96), // PE32
            0x20b => (108, 112), // PE32+
            _ => (-1, -1),
        };
        var entry = directoriesAt + (CertificateTableIndex * 8);
        if (countAt < 0 || optionalSize < entry + 8 || optional + optionalSize > pe.Length ||
            BinaryPrimitives.ReadUInt32LittleEndian(pe[(optional + countAt)..]) <= CertificateTableIndex)
        {
            return default;
        }

        // The certificate table's address is a file offset, not a virtual address.
        var tableAt = BinaryPrimitives.ReadUInt32LittleEndian(pe[(optional + entry)..]);
        var tableSize = BinaryPrimitives.ReadUInt32LittleEndian(pe[(optional + entry + 4)..]);
        if (tableAt == 0 || tableSize == 0 || tableAt > (uint)pe.Length || tableSize > (uint)pe.Length - tableAt)
        {
            return default;
        }

        var table = pe.Slice((int)tableAt, (int)tableSize);
        while (table.Length >= WinCertificateHeader)
        {
            var length = BinaryPrimitives.ReadUInt32LittleEndian(table);
            if (length <= WinCertificateHeader || length > (uint)table.Length)
            {
                return default;
            }

            if (BinaryPrimitives.ReadUInt16LittleEndian(table[6..]) == PkcsSignedData)
            {
                return table[WinCertificateHeader..(int)length];
            }

            // The entries are 8-byte aligned.
            var next = (length + 7) & ~7u;
            if (next >= (uint)table.Length)
            {
                return default;
            }

            table = table[(int)next..];
        }

        return default;
    }

    private static BootManagerSignature? Signer(ReadOnlySpan<byte> pkcs7)
    {
        // The entry is padded to 8 bytes: decode the SignedData's own length only.
        AsnDecoder.ReadEncodedValue(pkcs7, AsnEncodingRules.BER, out _, out _, out var length);
        var cms = new SignedCms();
        cms.Decode(pkcs7[..length]);
        if (cms.SignerInfos.Count == 0)
        {
            return null;
        }

        var signer = cms.SignerInfos[0];
        if (signer.Certificate is { } certificate)
        {
            return new BootManagerSignature(CommonName(certificate.IssuerName), CommonName(certificate.SubjectName));
        }

        // The signer's certificate is not in the message: its identifier still names the issuer.
        return signer.SignerIdentifier.Value is X509IssuerSerial issuer
            ? new BootManagerSignature(CommonName(new X500DistinguishedName(issuer.IssuerName)), null)
            : null;
    }

    private static string? CommonName(X500DistinguishedName name)
    {
        foreach (var part in name.EnumerateRelativeDistinguishedNames())
        {
            if (!part.HasMultipleElements && part.GetSingleElementType().Value == "2.5.4.3")
            {
                return part.GetSingleElementValue();
            }
        }

        return null;
    }
}

/// <summary>The signer of a boot manager (<see cref="BootManagerSigner.Read"/>).</summary>
/// <param name="IssuerCommonName">The common name of the CA that issued the signer's certificate; null if it has none.</param>
/// <param name="SubjectCommonName">The common name of the signer's certificate; null if the signature does not carry the certificate.</param>
public sealed record BootManagerSignature(string? IssuerCommonName, string? SubjectCommonName)
{
    /// <summary>Signed by the <see cref="BootManagerSigner.WindowsUefiCa2023"/>: Secure Boot starts it only where the db holds that CA.</summary>
    public bool IsSignedByWindowsUefiCa2023 => string.Equals(IssuerCommonName, BootManagerSigner.WindowsUefiCa2023, StringComparison.Ordinal);

    /// <summary>Signed by the <see cref="BootManagerSigner.WindowsProductionPca2011"/>, which the default keys hold.</summary>
    public bool IsSignedByWindowsProductionPca2011 => string.Equals(IssuerCommonName, BootManagerSigner.WindowsProductionPca2011, StringComparison.Ordinal);
}

/// <summary>
/// The UEFI boot manager of the restore point a restore comes from (spec 2026-12-14-1553, E), read from its EFI system
/// partition before the VM is created. A restore that cannot give the VM its backed-up UEFI variables turns Secure Boot off
/// when the target's default keys lack the certificate authority that signed it.
/// </summary>
/// <param name="Disk">The disk it is on, as the log names it; null when none was found.</param>
/// <param name="Path">Its path on the EFI system partition; null when none was found.</param>
/// <param name="Signature">Its signer; null when it is unsigned, or none was found or could be read.</param>
/// <param name="Problem">Why the restore point's EFI system partition could not be read; null when it could.</param>
public sealed record RestoreBootManager(string? Disk, string? Path, BootManagerSignature? Signature, string? Problem = null)
{
    /// <summary>Signed by the Windows UEFI CA 2023: default Secure Boot keys without that certificate refuse to start it.</summary>
    public bool NeedsWindowsUefiCa2023 => Signature?.IsSignedByWindowsUefiCa2023 == true;
}

/// <summary>The Secure Boot fallback of restores (spec 2026-12-14-1553, E): its warning, the same on every platform.</summary>
public static class SecureBootFallback
{
    /// <summary>The manual section that shows how to add the certificate and turn Secure Boot on again.</summary>
    public const string ManualSection = "\"Secure Boot, UEFI variables and vTPM\" on the manual's page about restoring VMs";

    /// <param name="vmName">The restored VM.</param>
    /// <param name="boot">The restore point's boot manager, signed by the Windows UEFI CA 2023.</param>
    /// <param name="defaults">The default Secure Boot keys the VM starts with, e.g. "the default Secure Boot keys of a new ESXi VM".</param>
    public static string Warning(string vmName, RestoreBootManager boot, string defaults)
    {
        ArgumentNullException.ThrowIfNull(boot);
        return $"{vmName} gets Secure Boot off: its boot manager {boot.Path} (disk {boot.Disk}) is signed by the {BootManagerSigner.WindowsUefiCa2023}, which " +
               $"{defaults} lack. The VM starts with those keys, without UEFI variables of its own from the restore point, so with Secure Boot on it would " +
               $"not start. To turn Secure Boot on again, first add the certificate to the VM's Secure Boot database (db): see {ManualSection}.";
    }
}
