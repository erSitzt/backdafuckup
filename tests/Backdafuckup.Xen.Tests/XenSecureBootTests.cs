using System.Text.Json.Nodes;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Testing.Xapi;

namespace Backdafuckup.Xen.Tests;

/// <summary>The pool's UEFI certificates and the Secure Boot fallback on XCP-ng (spec 2026-12-14-1553, E).</summary>
[Trait("Category", "Unit")]
public sealed class XenSecureBootTests
{
    private static readonly RestoreBootManager Needs2023 = new("Hard disk 1", @"\EFI\Microsoft\Boot\bootmgfw.efi",
        new BootManagerSignature(BootManagerSigner.WindowsUefiCa2023, "Microsoft Windows"));

    private static readonly RestoreBootManager Signed2011 = new("Hard disk 1", @"\EFI\Microsoft\Boot\bootmgfw.efi",
        new BootManagerSignature(BootManagerSigner.WindowsProductionPca2011, "Microsoft Windows"));

    [Fact]
    public void The_db_of_the_pool_certificates_names_the_2023_ca_or_not()
    {
        var with2023 = FakeXenPool.UefiCertificates(BootManagerSigner.WindowsProductionPca2011, BootManagerSigner.WindowsUefiCa2023);
        var only2011 = FakeXenPool.UefiCertificates(BootManagerSigner.WindowsProductionPca2011);
        Assert.True(XenSecureBoot.HoldsWindowsUefiCa2023(with2023));
        Assert.False(XenSecureBoot.HoldsWindowsUefiCa2023(only2011));

        // What cannot be read counts as lacking it.
        Assert.False(XenSecureBoot.HoldsWindowsUefiCa2023(null));
        Assert.False(XenSecureBoot.HoldsWindowsUefiCa2023("not base64!"));
        Assert.False(XenSecureBoot.HoldsWindowsUefiCa2023(Convert.ToBase64String("no tar archive"u8.ToArray())));
    }

    [Fact]
    public void Custom_certificates_come_before_the_pool_defaults_and_decide_the_fallback()
    {
        var with2023 = FakeXenPool.UefiCertificates(BootManagerSigner.WindowsUefiCa2023);
        var only2011 = FakeXenPool.UefiCertificates(BootManagerSigner.WindowsProductionPca2011);
        var pool = new JsonObject { ["uefi_certificates"] = only2011, ["custom_uefi_certificates"] = with2023 };
        Assert.Equal(with2023, XenSecureBoot.PoolCertificates(pool));
        Assert.False(XenSecureBoot.NeedsSecureBootOff(pool, Needs2023));

        pool["custom_uefi_certificates"] = string.Empty;
        Assert.Equal(only2011, XenSecureBoot.PoolCertificates(pool));
        Assert.True(XenSecureBoot.NeedsSecureBootOff(pool, Needs2023));

        // A boot manager the 2011 CA signed, or none found: Secure Boot stays.
        Assert.False(XenSecureBoot.NeedsSecureBootOff(pool, Signed2011));
        Assert.False(XenSecureBoot.NeedsSecureBootOff(pool, null));
        Assert.False(XenSecureBoot.NeedsSecureBootOff(pool, new RestoreBootManager(null, null, null)));

        Assert.Null(XenSecureBoot.PoolCertificates(new JsonObject { ["uefi_certificates"] = string.Empty }));
        Assert.Null(XenSecureBoot.PoolCertificates(null));
    }
}
