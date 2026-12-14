using Backdafuckup.Contracts;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Server.Data;
using Backdafuckup.Server.Engine;

namespace Backdafuckup.Server.Api;

internal static class ApiMapping
{
    public static CertificateDto ToDto(this CertificateProbe p) =>
        new(p.HostAddress, p.Subject, p.Issuer, p.NotBefore, p.NotAfter, p.SpkiSha256, p.Sha256Thumbprint, p.ValidAgainstSystemCa);

    public static ConnectionDto ToDto(this HypervisorConnection c) => new(
        c.Id, c.Kind.ToString(), c.DisplayName, c.Address, c.Port, c.CurrentMasterAddress, c.PlatformName, c.ProductName, c.ProductVersion,
        c.Status.ToString(), c.LastConnectedUtc, c.LastError, c.Credential?.Username ?? string.Empty, c.AllowInsecureNbd,
        c.Hosts.OrderBy(h => h.Address).Select(h => new ConnectionHostDto(h.Address, h.SpkiSha256, h.TrustedUtc)).ToList(),
        Platforms: KubernetesPlatformMapping.Platforms(c),
        UsageSource: c.UsageSource is { } usage ? usage.ToDto(c.UsageSecret is not null) : null);

    public static KubernetesUsageSourceDto ToDto(this Backdafuckup.Kubernetes.KubernetesUsageConfig u, bool hasSecret) => new(
        u.Url, u.Username, hasSecret, u.CaPem, u.PinnedSpkiSha256, u.Filter, u.PodVolumesQuery, u.ContainerLayersQuery, u.ClaimsQuery, u.ContainerWritesQuery);

    public static InventoryItemDto ToDto(this InventoryEntry e) => new(e.Kind.ToString(), e.NativeId, e.Name, e.ParentNativeId, e.Properties);

    /// <param name="format">Format version from the repository's repo.json (0 = unknown).</param>
    /// <param name="packSize">Pack size of a format 2 repository.</param>
    /// <param name="packingUnfinished">Format 2 with loose chunks left from format 1.</param>
    public static RepositoryDto ToDto(this BackupRepositoryEntity r, int restorePoints, long logicalBytes, int format = 0, long packSize = 0, bool packingUnfinished = false, int chains = 0, int extents = 0) => new(
        r.Id, r.Name, r.Kind.ToString(), r.Path, r.RepositoryUuid, r.ChunkSize, r.CompressionLevel, r.MaxConcurrentTasks,
        r.State.ToString(), r.TotalBytes, r.FreeBytes, restorePoints, logicalBytes, r.LastError, format, packSize, packingUnfinished,
        r.ScaleOutId, r.ScaleOutId is null ? null : r.ExtentState.ToString(), r.Maintenance, r.MaintenanceSinceUtc, chains, extents,
        r.Kind == RepositoryKind.ScaleOut ? (r.ScaleOutSettings ?? new ScaleOutSettings()).ToDto() : null, r.HostProxyId,
        r.ObjectStore is { } o
            ? new ObjectStoreInfoDto(o.Endpoint, o.Region, o.Bucket, o.Prefix, o.PathStyle, o.ChecksumsWhenRequired, o.TrustMode.ToString(), o.PinnedSpkiSha256,
                r.Credential?.Username ?? string.Empty, o.QuotaBytes is { } q ? q >> 30 : null, o.MinRepackAgeDays, o.RepackUnusedPercent)
            {
                ObjectLockMode = o.ObjectLockMode,
                ImmutableDays = o.ImmutableDays,
            }
            : null)
    {
        EncryptionKeyId = r.EncryptionKeyId,
        EncryptionFingerprint = r.EncryptionFingerprint,
    };

    public static ScaleOutSettingsDto ToDto(this ScaleOutSettings s) => new()
    {
        NewChainMinFreePercent = s.NewChainMinFreePercent,
        FullWhenExtentUnavailable = s.FullWhenExtentUnavailable,
        AutoRebalance = s.AutoRebalance,
        WindowDays = s.Window.Days,
        WindowStart = s.Window.Start,
        WindowEnd = s.Window.End,
        TimeZoneId = s.Window.TimeZoneId,
        LowFreePercent = s.LowFreePercent,
        ImbalancePercent = s.ImbalancePercent,
        MaxBytesPerRun = s.MaxBytesPerRun,
        CooldownDays = s.CooldownDays,
        MaxMoveMBps = s.MaxMoveMBps,
        MoveSwitchWaitMinutes = s.MoveSwitchWaitMinutes,
    };

    public static ScheduleDto ToDto(this JobSchedule s) => new(
        s.Kind.ToString(),
        s.TimeOfDay.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture),
        Enum.GetValues<DayOfWeek>().Where(d => (s.DaysOfWeek & (1 << (int)d)) != 0).ToList(),
        s.TimeZoneId);

    public static JobSchedule FromDto(this ScheduleDto s) => new()
    {
        Kind = Enum.TryParse<ScheduleKind>(s.Kind, true, out var kind) ? kind : ScheduleKind.None,
        TimeOfDay = TimeOnly.TryParse(s.TimeOfDay, System.Globalization.CultureInfo.InvariantCulture, out var t) ? t : new TimeOnly(22, 0),
        DaysOfWeek = s.Days.Aggregate(0, (mask, day) => mask | (1 << (int)day)),
        TimeZoneId = string.IsNullOrWhiteSpace(s.TimeZoneId) ? "UTC" : s.TimeZoneId,
    };

    public static JobDto ToDto(this BackupJob j, bool running, DateTimeOffset? sqlNext = null) => new(
        j.Id, j.Name, j.Description, j.Enabled, j.ConnectionId, j.Connection?.DisplayName ?? string.Empty, j.RepositoryId,
        j.Repository?.Name ?? string.Empty, j.RetentionPoints, j.Schedule.ToDto(),
        j.Objects.OrderBy(o => o.Order).Select(o => new JobObjectDto(o.NativeId, o.CachedName, o.WithMemory, o.Settings.ToDto())).ToList(),
        j.NextRunUtc, j.LastRunUtc, j.LastResult?.ToString(), running, j.MaxParallelVms, j.NbdConnectionsPerDisk, j.RetryCount, j.TransportMode.ToString(), j.MaxParallelDisks,
        j.GuestProcessing, j.GuestFailurePolicy.ToString(), j.GuestCredentialId, j.GuestProcessingMode.ToString(), j.SqlCredentialId, j.SqlSnapshotCopyOnly,
        j.SqlBackup.ToDto(), j.KubernetesPodVolumes, j.AnySqlLogBackup() ? sqlNext : null, j.FromStorageSnapshots, j.MaxVmsPerArraySnapshot, j.FailoverToStandardBackup,
        new ComputerBackupSettingsDto(j.Computer.ExcludeUsbDisks, j.Computer.CopyOnly, j.Computer.LowPriority, j.Computer.MaxMbps, j.Computer.WaitOnlineMinutes, j.Computer.CatchUp,
            Lines(j.Computer.Folders), Lines(j.Computer.ExcludeMasks), Lines(j.Computer.AlwaysReadMasks), j.Computer.FullReadDays, j.Computer.CatchUpAfterFailures, Lines(j.Computer.KnownFolders)), ProxyIds: j.ProxyIds,
        RetentionWeekly: j.RetentionWeekly, RetentionMonthly: j.RetentionMonthly, RetentionYearly: j.RetentionYearly);

    /// <summary>The lines of a multi-line setting, trimmed, without empty ones.</summary>
    public static IReadOnlyList<string> Lines(string? text) =>
        [.. (text ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];

    public static SqlBackupSettingsDto ToDto(this SqlBackupSettings s) => new(
        s.Enabled, s.LogIntervalMinutes, s.FullSchedule.ToDto(), s.SystemSchedule.ToDto(), s.FullForAllDatabases, s.FullOnChainBreak, [.. s.ExcludedDatabases], s.StagingFolder);

    /// <summary>The settings of a request; the schedules run in the job's time zone.</summary>
    public static SqlBackupSettings FromDto(this SqlBackupSettingsDto? s, string timeZoneId)
    {
        var settings = new SqlBackupSettings();
        if (s is null)
        {
            return settings;
        }

        settings.Enabled = s.Enabled;
        settings.LogIntervalMinutes = s.LogIntervalMinutes;
        if (s.FullSchedule is { } full)
        {
            settings.FullSchedule = full.FromDto();
        }

        if (s.SystemSchedule is { } system)
        {
            settings.SystemSchedule = system.FromDto();
        }

        settings.FullSchedule.TimeZoneId = timeZoneId;
        settings.SystemSchedule.TimeZoneId = timeZoneId;
        settings.FullForAllDatabases = s.FullForAllDatabases;
        settings.FullOnChainBreak = s.FullOnChainBreak;
        settings.ExcludedDatabases = [.. (s.ExcludedDatabases ?? []).Select(d => d.Trim()).Where(d => d.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)];
        settings.StagingFolder = string.IsNullOrWhiteSpace(s.StagingFolder) ? null : s.StagingFolder.Trim();
        return settings;
    }

    public static RestorePointDto ToDto(this RestorePointEntity r) => new(
        r.Id, r.RepositoryId, r.JobId, r.JobName, r.ConnectionId, r.VmNativeId, r.VmName, r.CreatedUtc, r.Kind.ToString(), r.State.ToString(),
        r.LogicalBytes, r.NewStoredBytes,
        r.Disks.OrderBy(d => d.DiskKey, StringComparer.Ordinal).Select(d => new RestorePointDiskDto(
            d.DiskKey, d.Name, d.CapacityBytes, d.StorageId, d.StorageName, d.Mode.ToString(), d.FullReason, d.ReadBytes, d.NewStoredBytes, d.Kind, d.FileCount, d.IssueCount)).ToList(),
        (r.Vm?.Nics ?? []).Select(n => new RestorePointNicDto(n.Device, n.Mac, n.NetworkId, n.NetworkName)).ToList(),
        r.Vm?.VCpus ?? 0,
        r.Vm?.MemoryBytes ?? 0,
        r.Vm?.Firmware,
        r.Consistency,
        r.ConsistencyReason,
        r.SqlDatabaseCount,
        r.DomainController == true,
        r.AdDomain,
        VmGenerationIds.IsSet(r.Vm?.GenerationId),
        r.MemoryImageBytes,
        SqlConsistentCount: r.SqlConsistentCount,
        ConsistencyWarning: r.ConsistencyWarning,
        SqlUserDatabaseCount: r.SqlUserDatabaseCount,
        ObjectKind: r.ObjectKind,
        SessionId: r.SessionId,
        CopyJobId: r.CopyJobId,
        CopiedFromId: r.CopiedFromId)
    {
        ImmutableUntilUtc = r.ImmutableUntilUtc,
    };

    /// <summary>
    /// The firmware state of a VM's or computer's restore point, from the catalog's description of the VM (the summary the
    /// backup recorded), so the details need no read of the metadata in the repository; null for other restore points.
    /// </summary>
    /// <param name="metadataCarriesNvram">
    /// The VM's metadata carries its UEFI variables whether or not the catalog names them (XCP-ng: VM.NVRAM is part of every
    /// restore point's metadata, also of those from before the catalog recorded it): without a summary, null (not known
    /// here) instead of "not saved".
    /// </param>
    public static RestorePointFirmwareStateDto? FirmwareStateDto(this RestorePointEntity r, bool metadataCarriesNvram = false) =>
        r.ObjectKind is not (RestorePointObjectKinds.Vm or RestorePointObjectKinds.Computer) || r.Vm is not { } vm ? null
        : vm.FirmwareState is { } saved ? new RestorePointFirmwareStateDto(true, saved.Kind, saved.SizeBytes, saved.Encrypted, saved.HasVtpm || vm.HasVtpm, saved.KeyProviderId)
        : metadataCarriesNvram && r.ObjectKind == RestorePointObjectKinds.Vm ? null
        : new RestorePointFirmwareStateDto(false, null, 0, false, vm.HasVtpm, null);
}
