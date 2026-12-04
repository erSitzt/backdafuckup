using Backdafuckup.Agent.Core.Machine;

namespace Backdafuckup.Agent.Tests;

/// <summary>The loaded registry hives on the always-read list (spec 2026-12-04-1144-folder-change-detection).</summary>
public sealed class RegistryHivesTests
{
    [Fact]
    public void A_hive_covers_its_logs_and_transaction_files_but_not_other_files_beside_it()
    {
        var hives = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { @"Users\Alice\NTUSER.DAT", @"Users\Alice\AppData\Local\Microsoft\Windows\UsrClass.dat" };

        Assert.True(RegistryHives.Covers(hives, @"Users\Alice\NTUSER.DAT"));
        Assert.True(RegistryHives.Covers(hives, @"users\alice\ntuser.dat.LOG1"));
        Assert.True(RegistryHives.Covers(hives, @"Users\Alice\ntuser.dat.LOG2"));
        Assert.True(RegistryHives.Covers(hives, @"Users\Alice\NTUSER.DAT{53b39e88-18c4-11ea-a811-000d3aa4692b}.TM.blf"));
        Assert.True(RegistryHives.Covers(hives, @"Users\Alice\NTUSER.DAT{53b39e88-18c4-11ea-a811-000d3aa4692b}.TMContainer00000000000000000001.regtrans-ms"));
        Assert.True(RegistryHives.Covers(hives, @"Users\Alice\AppData\Local\Microsoft\Windows\UsrClass.dat.LOG1"));

        Assert.False(RegistryHives.Covers(hives, @"Users\Alice\ntuser.ini"));
        Assert.False(RegistryHives.Covers(hives, @"Users\Bob\NTUSER.DAT"));
        Assert.False(RegistryHives.Covers(hives, @"Users\Alice\NTUSER.DAT.bak"));
        Assert.False(RegistryHives.Covers(hives, @"Users\Alice\NTUSER.DAT{53b39e88}.txt"));
        Assert.False(RegistryHives.Covers(new HashSet<string>(), @"Users\Alice\NTUSER.DAT"));
    }

    [Fact]
    public void The_hive_list_is_mapped_to_the_volume_whose_device_holds_each_hive()
    {
        string[] list =
        [
            @"\Device\HarddiskVolume3\Windows\System32\config\SOFTWARE", @"\Device\HarddiskVolume3\Users\Alice\NTUSER.DAT", string.Empty,
            @"\Device\HarddiskVolume31\Users\Bob\NTUSER.DAT", @"\Device\HarddiskVolume4\Data\NTUSER.DAT",
        ];

        Assert.Equal(new[] { @"Windows\System32\config\SOFTWARE", @"Users\Alice\NTUSER.DAT" }, RegistryHives.OnVolume(list, @"\Device\HarddiskVolume3"));
        Assert.Equal(new[] { @"Data\NTUSER.DAT" }, RegistryHives.OnVolume(list, @"\Device\HarddiskVolume4\"));
        Assert.Empty(RegistryHives.OnVolume(list, string.Empty));
    }
}
