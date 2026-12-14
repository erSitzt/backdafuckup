namespace Backdafuckup.VSphere.Tests;

/// <summary>
/// Where a vSphere VM's <c>.nvram</c> lies, and the <c>.vmx</c> lines an encrypted VM home moves into a new VM with
/// (spec 2026-12-14-1553, B; spikes V1 and V2b).
/// </summary>
public sealed class VSphereFirmwareTests
{
    private const string EncryptedVmx = """
        .encoding = "UTF-8"
        displayName = "app01"
        firmware = "efi"
        nvram = "app01.nvram"
        encryption.keySafe = "vmware:key/list/(pair/(fqid/<VMWARE-NULL>/provider/key-1,HMAC-SHA-256,abc))"
        encryption.data = "ZW5jcnlwdGVk"
        vtpm.present = "TRUE"
        vtpm.ekCSR = "csr"
        vtpm.ekCRT = "crt"
        encryption.required = "TRUE"

        """;

    [Theory]
    [InlineData("[ds1] app01/app01.vmx", null, "ds1", "app01/app01.nvram")]
    [InlineData("[ds1] app01/app01.vmx", "", "ds1", "app01/app01.nvram")]
    [InlineData("[ds1] app01/app01.vmx", "app01_1.nvram", "ds1", "app01/app01_1.nvram")]
    [InlineData("[ds1] app01/app01.vmx", "[ds2] elsewhere/app01.nvram", "ds2", "elsewhere/app01.nvram")]
    [InlineData("[ds1] app01/app01.vmx", "/vmfs/volumes/ds3/app01/app01.nvram", "ds3", "app01/app01.nvram")]
    [InlineData("[ds 1] my vm/my vm.vmx", null, "ds 1", "my vm/my vm.nvram")]
    [InlineData("[ds1] app01.vmx", null, "ds1", "app01.nvram")]
    public void The_nvram_is_where_the_nvram_option_says_else_beside_the_vmx(string vmx, string? option, string datastore, string path) =>
        Assert.Equal((datastore, path), VSphereFirmware.NvramPath(vmx, option));

    [Theory]
    [InlineData(null)]
    [InlineData("app01/app01.vmx")]
    [InlineData("[] app01/app01.vmx")]
    [InlineData("[ds1] ")]
    public void Without_a_datastore_path_there_is_no_nvram_path(string? vmx) => Assert.Null(VSphereFirmware.NvramPath(vmx, null));

    [Fact]
    public void Only_the_encryption_and_vtpm_lines_of_spike_v2b_are_kept_in_the_files_order()
    {
        var lines = VSphereFirmware.ReadVmxLines(EncryptedVmx.Replace("\n", "\r\n", StringComparison.Ordinal));
        Assert.Equal(["encryption.keySafe", "encryption.data", "vtpm.present", "vtpm.ekCSR", "vtpm.ekCRT"], lines.Select(l => l.Key));
        Assert.Equal("vmware:key/list/(pair/(fqid/<VMWARE-NULL>/provider/key-1,HMAC-SHA-256,abc))", lines[0].Value);
        Assert.Equal("TRUE", lines[2].Value);
    }

    [Fact]
    public void A_new_vms_vmx_loses_its_own_encryption_and_vtpm_lines_and_ends_with_the_saved_ones()
    {
        var saved = VSphereFirmware.ReadVmxLines(EncryptedVmx);
        const string Created = """
            .encoding = "UTF-8"
            displayName = "app01-copy"
            firmware = "efi"
            nvram = "app01-copy.nvram"
            vtpm.present = "FALSE"
            Encryption.Required = "FALSE"
            uuid.bios = "42 00"


            """;

        var merged = VSphereFirmware.MergeVmx(Created, saved);
        Assert.Equal("""
            .encoding = "UTF-8"
            displayName = "app01-copy"
            firmware = "efi"
            nvram = "app01-copy.nvram"
            uuid.bios = "42 00"
            encryption.keySafe = "vmware:key/list/(pair/(fqid/<VMWARE-NULL>/provider/key-1,HMAC-SHA-256,abc))"
            encryption.data = "ZW5jcnlwdGVk"
            vtpm.present = "TRUE"
            vtpm.ekCSR = "csr"
            vtpm.ekCRT = "crt"

            """, merged);
        Assert.Equal(saved, VSphereFirmware.ReadVmxLines(merged));

        // A .vmx with Windows line ends keeps them.
        Assert.Contains("uuid.bios = \"42 00\"\r\nencryption.keySafe", VSphereFirmware.MergeVmx(Created.Replace("\n", "\r\n", StringComparison.Ordinal), saved), StringComparison.Ordinal);
    }
}
