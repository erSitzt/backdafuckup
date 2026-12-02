using Backdafuckup.Contracts;

namespace Backdafuckup.Server.Tests;

/// <summary>A VM's settings in its job: the job's values with the VM's own on top (spec 2026-12-02-1238).</summary>
public sealed class EffectiveVmSettingsTests
{
    private static readonly Guid JobCredential = Guid.Parse("01a10000-0000-7000-8000-000000000001");
    private static readonly Guid VmCredential = Guid.Parse("01a10000-0000-7000-8000-000000000002");

    private static JobVmDefaults Job(bool guest = true, bool sqlLogs = true) => new(
        guest, GuestFailurePolicies.CrashConsistentWithWarning, GuestProcessingModes.Vss, JobCredential, JobCredential, false, sqlLogs, 60, ["scratch"]);

    [Fact]
    public void Without_settings_of_its_own_a_vm_follows_the_job()
    {
        var job = Job();
        var vm = EffectiveVmSettings.For(job, null);

        Assert.True(vm.GuestProcessing);
        Assert.Null(vm.GuestOff);
        Assert.Equal(GuestFailurePolicies.CrashConsistentWithWarning, vm.GuestFailurePolicy);
        Assert.Equal(GuestProcessingModes.Vss, vm.GuestProcessingMode);
        Assert.Equal(JobCredential, vm.GuestCredentialId);
        Assert.Equal(JobCredential, vm.SqlCredentialId);
        Assert.False(vm.SqlSnapshotCopyOnly);
        Assert.True(vm.SqlLogBackup);
        Assert.Equal(60, vm.SqlLogIntervalMinutes);
        Assert.Equal(["scratch"], vm.SqlExcludedDatabases);
        Assert.Empty(EffectiveVmSettings.Deviations(job, null));
        Assert.Empty(EffectiveVmSettings.Deviations(job, new JobObjectSettingsDto()));
        Assert.True(new JobObjectSettingsDto().IsEmpty);
    }

    [Fact]
    public void A_vm_s_own_values_replace_the_job_s_and_add_to_its_excluded_databases()
    {
        var job = Job();
        var own = new JobObjectSettingsDto
        {
            GuestFailurePolicy = GuestFailurePolicies.FailVm,
            GuestProcessingMode = GuestProcessingModes.SqlSnapshot,
            GuestCredentialId = VmCredential,
            SqlCredentialId = VmCredential,
            SqlSnapshotCopyOnly = true,
            SqlLogIntervalMinutes = 15,
            SqlExcludedDatabases = ["archive", "SCRATCH"],
        };
        var vm = EffectiveVmSettings.For(job, own);

        Assert.Equal(GuestFailurePolicies.FailVm, vm.GuestFailurePolicy);
        Assert.Equal(GuestProcessingModes.SqlSnapshot, vm.GuestProcessingMode);
        Assert.True(vm.SqlSnapshotBase);
        Assert.Equal(VmCredential, vm.GuestCredentialId);
        Assert.Equal(VmCredential, vm.SqlCredentialId);
        Assert.True(vm.SqlSnapshotCopyOnly);
        Assert.Equal(15, vm.SqlLogIntervalMinutes);
        Assert.Equal(["scratch", "archive"], vm.SqlExcludedDatabases);
        Assert.False(own.IsEmpty);
        Assert.Equal(
            [
                EffectiveVmSettings.Settings.GuestFailurePolicy, EffectiveVmSettings.Settings.GuestProcessingMode, EffectiveVmSettings.Settings.GuestCredential,
                EffectiveVmSettings.Settings.SqlCredential, EffectiveVmSettings.Settings.SqlSnapshotCopyOnly, EffectiveVmSettings.Settings.SqlLogInterval,
                EffectiveVmSettings.Settings.SqlExcludedDatabases,
            ],
            EffectiveVmSettings.Deviations(job, own).Select(d => d.Setting));
        Assert.Equal("archive", EffectiveVmSettings.Deviations(job, own).Single(d => d.Setting == EffectiveVmSettings.Settings.SqlExcludedDatabases).Value);
    }

    [Fact]
    public void A_value_set_for_the_vm_that_equals_the_job_s_is_no_deviation()
    {
        var job = Job();
        var own = new JobObjectSettingsDto { GuestFailurePolicy = GuestFailurePolicies.CrashConsistentWithWarning, SqlLogIntervalMinutes = 60, SqlLogBackup = true, SqlExcludedDatabases = ["Scratch"] };

        Assert.Empty(EffectiveVmSettings.Deviations(job, own));
    }

    [Fact]
    public void A_vm_can_turn_guest_processing_off_but_not_on()
    {
        var off = EffectiveVmSettings.For(Job(), new JobObjectSettingsDto { GuestProcessing = false });
        Assert.False(off.GuestProcessing);
        Assert.Equal(EffectiveVmSettings.OffForVm, off.GuestOff);
        Assert.Equal("off", EffectiveVmSettings.Deviations(Job(), new JobObjectSettingsDto { GuestProcessing = false }).Single().Value);

        var on = EffectiveVmSettings.For(Job(guest: false), new JobObjectSettingsDto { GuestProcessing = true });
        Assert.False(on.GuestProcessing);
        Assert.Null(on.GuestOff);
        Assert.True(new JobObjectSettingsDto { GuestProcessing = true }.IsEmpty);
        Assert.Empty(EffectiveVmSettings.Deviations(Job(guest: false), new JobObjectSettingsDto { GuestProcessing = false }));
    }

    [Fact]
    public void A_vm_backed_up_with_memory_has_no_guest_processing_and_no_sql_snapshot_base_unless_the_checkpoint_keeps_vss()
    {
        var job = Job() with { GuestProcessingMode = GuestProcessingModes.SqlSnapshot };

        var memory = EffectiveVmSettings.For(job, null, withMemory: true);
        Assert.False(memory.GuestProcessing);
        Assert.Equal(EffectiveVmSettings.OffForMemory, memory.GuestOff);
        Assert.False(memory.SqlSnapshotBase);

        var keeps = EffectiveVmSettings.For(job, null, withMemory: true, memoryKeepsGuest: true);
        Assert.True(keeps.GuestProcessing);
        Assert.True(keeps.SqlSnapshotBase);
    }

    [Fact]
    public void A_vm_can_turn_sql_log_backups_on_when_the_job_has_them_off()
    {
        var job = Job(sqlLogs: false);

        Assert.False(EffectiveVmSettings.For(job, null).SqlLogBackup);
        Assert.True(EffectiveVmSettings.For(job, new JobObjectSettingsDto { SqlLogBackup = true }).SqlLogBackup);
        Assert.Equal(new VmDeviation(EffectiveVmSettings.Settings.SqlLogBackup, "on"), EffectiveVmSettings.Deviations(job, new JobObjectSettingsDto { SqlLogBackup = true }).Single());
    }
}
