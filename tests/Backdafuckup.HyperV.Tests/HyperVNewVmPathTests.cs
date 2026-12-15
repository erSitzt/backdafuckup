namespace Backdafuckup.HyperV.Tests;

/// <summary>
/// The path a restore or an instant recovery gives New-VM, which adds a folder named after the VM. A restore onto a drive's
/// root (storage "HOST|C:") put the configuration of hv-win01-q10 into C:\WINDOWS\system32\hv-win01-q10 (lab, 2026-12-15):
/// "C:" alone is the current folder on drive C:.
/// </summary>
public sealed class HyperVNewVmPathTests
{
    [Theory]
    [InlineData(@"C:\app01", "app01", @"C:\")]
    [InlineData(@"D:\app01\", "app01", @"D:\")]
    [InlineData(@"C:\ClusterStorage\Volume1\app01", "app01", @"C:\ClusterStorage\Volume1")]
    [InlineData(@"\\fs01\vms\app01", "app01", @"\\fs01\vms")]
    [InlineData("/tmp/storage/app01", "app01", "/tmp/storage")]
    public void A_folder_named_after_the_vm_gives_its_parent_and_a_drive_root_keeps_its_separator(string folder, string name, string expected)
    {
        Assert.Equal(expected, HyperVStorage.NewVmPath(folder, name));
    }

    [Theory]
    [InlineData(@"C:\app01_1", "app01")]
    [InlineData(@"C:\ClusterStorage\Volume1\other", "app01")]
    [InlineData("app01", "app01")]
    public void Another_folder_is_used_as_it_is(string folder, string name)
    {
        Assert.Equal(folder, HyperVStorage.NewVmPath(folder, name));
    }
}
