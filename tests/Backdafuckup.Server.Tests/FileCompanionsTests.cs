using Backdafuckup.Contracts;

namespace Backdafuckup.Server.Tests;

/// <summary>Files offered with a restored one (spec 2026-12-04-1144-folder-change-detection).</summary>
public sealed class FileCompanionsTests
{
    [Fact]
    public void Restoring_NTUSER_DAT_offers_its_logs_and_transaction_files_and_a_database_its_journal()
    {
        string[] profile =
        [
            "NTUSER.DAT", "ntuser.dat.LOG1", "ntuser.dat.LOG2", "NTUSER.DAT{53b39e88-18c4-11ea-a811-000d3aa4692b}.TM.blf",
            "NTUSER.DAT{53b39e88-18c4-11ea-a811-000d3aa4692b}.TMContainer00000000000000000001.regtrans-ms", "ntuser.ini", "NTUSER.DAT.bak",
        ];

        Assert.Equal(
            new[] { "ntuser.dat.LOG1", "ntuser.dat.LOG2", "NTUSER.DAT{53b39e88-18c4-11ea-a811-000d3aa4692b}.TM.blf", "NTUSER.DAT{53b39e88-18c4-11ea-a811-000d3aa4692b}.TMContainer00000000000000000001.regtrans-ms" },
            FileCompanions.Of("NTUSER.DAT", profile));
        Assert.Equal(new[] { "places.sqlite-wal", "places.sqlite-shm" }, FileCompanions.Of("places.sqlite", ["places.sqlite", "places.sqlite-wal", "places.sqlite-shm", "places.sqlite.bak"]));
        Assert.Empty(FileCompanions.Of("ntuser.ini", profile));
        Assert.Empty(FileCompanions.Of(string.Empty, profile));
    }
}
