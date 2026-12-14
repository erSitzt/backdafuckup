using System.Buffers.Binary;
using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using DiscUtils;
using DiscUtils.Fat;
using DiscUtils.Partitions;
using DiscUtils.Streams;

namespace Backdafuckup.Testing;

/// <summary>
/// Synthetic UEFI boot managers (PE files with an Authenticode-like signature by a test CA that carries the name of a
/// Windows boot manager CA) and disks with an EFI system partition holding them (spec 2026-12-14-1553, E).
/// </summary>
public static class TestBootManagers
{
    /// <summary>WIN_CERTIFICATE type of a PKCS#7 SignedData.</summary>
    public const ushort PkcsSignedData = 0x0002;

    /// <summary>WIN_CERTIFICATE type of a bare X.509 certificate.</summary>
    public const ushort X509CertificateEntry = 0x0001;

    /// <summary>Where the synthetic files put their PE signature.</summary>
    public const int PeAt = 0x80;

    /// <summary>A PE32+ EFI application signed by a test CA named <paramref name="issuer"/>.</summary>
    public static byte[] Signed(string issuer) => Pe(true, (PkcsSignedData, Signature(issuer)));

    /// <summary>
    /// A minimal PE file (PE32+ or PE32, an EFI application without sections) whose certificate table holds the given
    /// <c>WIN_CERTIFICATE</c> entries, each 8-byte aligned, at the end of the file.
    /// </summary>
    public static byte[] Pe(bool pe32Plus, params (ushort Type, byte[] Data)[] certificates)
    {
        ArgumentNullException.ThrowIfNull(certificates);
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
    public static byte[] Signature(string issuer, bool embedCertificate = true)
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

    /// <summary>
    /// A GPT disk of <paramref name="size"/> bytes (at least 48 MiB) whose first partition is a 40 MiB EFI system partition
    /// (FAT) holding <paramref name="files"/> ("/"-separated paths).
    /// </summary>
    public static byte[] EfiDisk(long size, params (string Path, byte[] Content)[] files)
    {
        ArgumentNullException.ThrowIfNull(files);
        using var stream = new MemoryStream();
        stream.SetLength(size);
        var disk = DiscUtils.Raw.Disk.Initialize(stream, Ownership.None, size);
        var geometry = disk.Geometry ?? Geometry.FromCapacity(size);
        var gpt = GuidPartitionTable.Initialize(disk);
        var index = gpt.Create(2048, 2048 + (40L << 20) / 512 - 1, GuidPartitionTypes.EfiSystem, 0, "EFI system partition");
        var partition = (GuidPartitionInfo)gpt.Partitions[index];
        using (var content = partition.Open())
        using (var fat = FatFileSystem.FormatPartition(content, "EFI", geometry, (int)partition.FirstSector, (int)partition.SectorCount, 0))
        {
            foreach (var (path, data) in files)
            {
                var fatPath = path.Replace('/', '\\');
                fat.CreateDirectory(fatPath[..fatPath.LastIndexOf('\\')]);
                using var file = fat.OpenFile(fatPath, FileMode.Create, FileAccess.ReadWrite);
                file.Write(data);
            }
        }

        return stream.ToArray();
    }
}
