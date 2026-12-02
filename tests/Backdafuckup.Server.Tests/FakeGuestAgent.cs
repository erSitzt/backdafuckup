using Backdafuckup.Agent.Protocol;
using Backdafuckup.Server.Agents;
using Microsoft.Extensions.DependencyInjection;

namespace Backdafuckup.Server.Tests;

/// <summary>
/// An agent in a simulated Windows guest: enrolls with the server's enrollment secret, polls the registry and answers
/// prepare/freeze/thaw like the real agent with its VSS provider would.
/// </summary>
internal sealed class FakeGuestAgent : IAsyncDisposable
{
    private readonly IServiceProvider _services;
    private readonly string _vmUuid;
    private readonly CancellationTokenSource _stop = new();
    private Task? _loop;

    public FakeGuestAgent(IServiceProvider services, string vmUuid)
    {
        _services = services;
        _vmUuid = vmUuid;
    }

    public Guid AgentId { get; private set; }

    public List<string> Commands { get; } = [];

    /// <summary>Also reports a database that the SQL writer did not include in the VSS backup.</summary>
    public bool IncludeUnselectedDatabase { get; set; }

    /// <summary>
    /// Also reports a database on Z:, an iSCSI disk that the guest connects itself: VSS left that volume and the
    /// database out, as the agent's DLL does.
    /// </summary>
    public bool IncludeIscsiDatabase { get; set; }

    /// <summary>The databases the server told the last snapshot-suspend job to leave alone.</summary>
    public Dictionary<string, string>? LastSqlNotInBackup { get; private set; }

    /// <summary>
    /// Also reports a database "archive" on E:, a volume on the VM's disk with this id: when the server names the disk as
    /// left out, VSS leaves the volume and the database out, as the agent's DLL does.
    /// </summary>
    public string? ArchiveDiskId { get; set; }

    /// <summary>The disk of E: gives the guest no id (vSphere without disk.EnableUUID).</summary>
    public bool ArchiveDiskWithoutId { get; set; }

    /// <summary>An agent from before the disks left out (it does not look for them).</summary>
    public bool IgnoresLeftOutDisks { get; set; }

    /// <summary>The disk ids the last prepare named as left out.</summary>
    public List<string>? LastLeaveOutDisks { get; private set; }

    /// <summary>The SQL databases to report instead of the default "shop".</summary>
    public List<GuestSqlDatabase>? SqlDatabases { get; set; }

    public bool Frozen { get; private set; }

    /// <summary>Thaw answer: by default consistent; VSS_E_HOLD_WRITES_TIMEOUT simulates a snapshot over 10 s.</summary>
    public int ThawVssResult { get; set; }

    public string? FailCommand { get; set; }

    /// <summary>The agent can suspend SQL Server for a snapshot (and runs snapshot-suspend jobs).</summary>
    public bool SqlSnapshotCapable { get; set; }

    /// <summary>The suspend first waits this long, as for a running log backup (the instance lock), and reports it.</summary>
    public TimeSpan SqlSnapshotWait { get; set; }

    /// <summary>SQL Server snapshot: true while the simulated databases' writes are suspended.</summary>
    public bool SqlSuspended { get; private set; }

    /// <summary>SQL Server snapshot: true if a VM snapshot happened while the databases were suspended (set by the test).</summary>
    public string? LastSignal { get; private set; }

    /// <summary>The account the server sent with the last SQL job (the test checks it, never logs it).</summary>
    public SqlAccount? LastSqlAccount { get; private set; }

    /// <summary>The guest's SQL Server is older than 2022: the snapshot job suspends nothing.</summary>
    public bool SqlOlderThan2022 { get; set; }

    /// <summary>The CopyOnly the server sent with the last snapshot-suspend job.</summary>
    public bool? LastSqlCopyOnly { get; private set; }

    /// <summary>The simulated databases' recovery model, whether they had a log chain, and the age of their last log backup.</summary>
    public (string Model, bool HadChain, int? LogAgeMinutes) SqlLogFacts { get; set; } = ("SIMPLE", false, null);

    /// <summary>The guest is a domain controller of bdfu-lab.local: domain role 5, the NTDS writer and the directory facts.</summary>
    public bool DomainController { get; set; }

    /// <summary>The DC's prepare could not copy its directory with ntdsutil (IFM), for this reason.</summary>
    public string? IfmError { get; set; }

    /// <summary>The CopyOnly the server sent with the last VSS prepare.</summary>
    public bool? LastPrepareCopyOnly { get; private set; }

    /// <summary>The databases the SQL snapshot fails to suspend (reported as failed).</summary>
    public HashSet<string> SqlDatabasesFailingSuspend { get; } = new(StringComparer.OrdinalIgnoreCase);

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var settings = _services.GetRequiredService<AgentSettingsStore>();
        var agents = _services.GetRequiredService<AgentService>();
        var enrolled = await agents.EnrollAsync(
            new AgentEnrollRequest
            {
                EnrollmentSecret = await settings.GetEnrollmentSecretAsync(cancellationToken),
                Host = new AgentHostInfo
                {
                    HostName = DomainController ? "DC01" : "SQL01",
                    BiosSerial = _vmUuid,
                    DomainRole = DomainController ? 5 : 3,
                    Domain = DomainController ? "bdfu-lab.local" : "expert.test",
                    Build = AgentProtocol.BuildNet10,
                    AgentVersion = "test",
                    OsName = "Windows Server 2022 Standard",
                    IpAddresses = ["10.0.0.5"],
                    VssProvider = "registered",
                },
            },
            "10.0.0.5",
            cancellationToken) ?? throw new InvalidOperationException("Enrollment failed.");
        AgentId = enrolled.AgentId;
        var registry = _services.GetRequiredService<AgentRegistry>();
        var capabilities = new List<string>();
        if (SqlSnapshotCapable)
        {
            capabilities.Add(AgentProtocol.CapabilitySqlSnapshot);
        }

        if (DomainController)
        {
            capabilities.Add(AgentProtocol.CapabilityAdIfm);
        }

        if (capabilities.Count > 0)
        {
            registry.SetCapabilities(AgentId, capabilities);
        }

        _loop = Task.Run(async () =>
        {
            while (!_stop.IsCancellationRequested)
            {
                var command = await registry.NextCommandAsync(AgentId, TimeSpan.FromSeconds(1), _stop.Token);
                if (command is not null)
                {
                    registry.Complete(AgentId, Answer(command));
                }
            }
        });
    }

    private AgentCommandResult Answer(AgentCommand command)
    {
        lock (Commands)
        {
            Commands.Add(command.Kind);
        }

        if (command.Kind == FailCommand)
        {
            return new AgentCommandResult { CommandId = command.Id, Error = "VSS_E_WRITERERROR_TIMEOUT: a writer did not respond", ErrorCode = unchecked((int)0x80042319) };
        }

        var result = new AgentCommandResult { CommandId = command.Id, Success = true };
        switch (command.Kind)
        {
            case AgentCommandKinds.PrepareBackup:
                result.Prepare = new GuestBackupInfo
                {
                    Volumes = [new GuestVolume { Name = @"\\?\Volume{1}\", MountPoints = [@"C:\"], FileSystem = "NTFS", SizeBytes = 64L << 30 }],
                    Writers = [new GuestWriter { Name = "SqlServerWriter", WriterId = "a65faa63-5ea8-4ebc-9dbd-a0c4db26912a", State = "Stable", Components = [@"SQL01\shop", @"SQL01\model"] }],
                    SqlDatabases =
                    [
                        new GuestSqlDatabase
                        {
                            Instance = "MSSQLSERVER", Server = "SQL01", Database = "shop", Files = [@"D:\SQL\shop.mdf", @"D:\SQL\shop_log.ldf"],
                            DataFiles = [new GuestSqlFile { Path = @"D:\SQL\", Spec = "shop.mdf" }],
                            LogFiles = [new GuestSqlFile { Path = @"D:\SQL\", Spec = "shop_log.ldf" }],
                            InBackup = true,
                        },
                    ],
                    SqlWriterMetadataXml = "<WRITER_METADATA writerId=\"a65faa63\"/>",
                };
                if (SqlDatabases is not null)
                {
                    result.Prepare.SqlDatabases = SqlDatabases;
                }

                LastPrepareCopyOnly = command.CopyOnly;
                if (DomainController)
                {
                    result.Prepare.Writers.Add(new GuestWriter { Name = "NTDS", WriterId = "b2014c9e-8711-4c5c-a5a9-3cf384484757", State = "Stable", Components = ["ntds"] });
                    result.Prepare.ActiveDirectory = new GuestAdDatabase
                    {
                        DitPath = @"C:\Windows\NTDS\ntds.dit",
                        LogPath = @"C:\Windows\NTDS",
                        SysvolPath = @"C:\Windows\SYSVOL\sysvol",
                        DomainDns = "bdfu-lab.local",
                        DomainNetbios = "BDFU-LAB",
                        Forest = "bdfu-lab.local",
                        DomainDn = "DC=bdfu-lab,DC=local",
                        DsaDn = "CN=NTDS Settings,CN=DC01,CN=Servers,CN=Default-First-Site-Name,CN=Sites,CN=Configuration,DC=bdfu-lab,DC=local",
                        InvocationId = "6f1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d",
                        HighestCommittedUsn = 20480,
                        DomainFunctionalLevel = 10,
                        ForestFunctionalLevel = 10,
                        RecycleBin = true,
                        TombstoneLifetimeDays = 180,
                        DeletedObjectLifetimeDays = 180,
                        IfmPath = IfmError is null ? @"C:\ProgramData\backdafuckup\ad-ifm" : null,
                        IfmCreatedUtc = IfmError is null ? DateTime.UtcNow : null,
                        IfmSeconds = IfmError is null ? 2.5 : null,
                        IfmBytes = IfmError is null ? 96L << 20 : null,
                        IfmError = IfmError,
                    };
                }

                if (IncludeIscsiDatabase)
                {
                    result.Prepare.Volumes.Add(new GuestVolume
                    {
                        Name = @"\\?\Volume{2}\", MountPoints = [@"Z:\"], FileSystem = "NTFS", SizeBytes = 8L << 30,
                        LeftOut = "an iSCSI disk that the guest connects itself, not a disk of the VM",
                    });
                    result.Prepare.SqlDatabases.Add(new GuestSqlDatabase
                    {
                        Instance = "MSSQLSERVER", Server = "SQL01", Database = "remote", Files = [@"Z:\SQL\remote.mdf"],
                        DataFiles = [new GuestSqlFile { Path = @"Z:\SQL\", Spec = "remote.mdf" }],
                        InBackup = false, LeftOutVolume = @"Z:\",
                    });
                }

                LastLeaveOutDisks = command.LeaveOutDisks;
                if (!IgnoresLeftOutDisks)
                {
                    result.Prepare.LeftOutDisksChecked = true;
                    result.Prepare.UnidentifiedVolumes = ArchiveDiskId is not null && ArchiveDiskWithoutId && command.LeaveOutDisks is { Count: > 0 } ? [@"E:\"] : [];
                }

                if (ArchiveDiskId is { } archiveDisk)
                {
                    var leftOut = !IgnoresLeftOutDisks && !ArchiveDiskWithoutId && command.LeaveOutDisks?.Contains(archiveDisk, StringComparer.OrdinalIgnoreCase) == true;
                    result.Prepare.Volumes.Add(new GuestVolume
                    {
                        Name = @"\\?\Volume{3}\", MountPoints = [@"E:\"], FileSystem = "NTFS", SizeBytes = 16L << 30,
                        LeftOut = leftOut ? "on a disk left out of the VM's backup" : null,
                    });
                    result.Prepare.SqlDatabases.Add(new GuestSqlDatabase
                    {
                        Instance = "MSSQLSERVER", Server = "SQL01", Database = "archive", Files = [@"E:\SQL\archive.mdf"],
                        DataFiles = [new GuestSqlFile { Path = @"E:\SQL\", Spec = "archive.mdf" }],
                        InBackup = !leftOut, LeftOutVolume = leftOut ? @"E:\" : null,
                    });
                }

                if (IncludeUnselectedDatabase)
                {
                    result.Prepare.SqlDatabases.Add(new GuestSqlDatabase
                    {
                        Instance = "MSSQLSERVER", Server = "SQL01", Database = "notselected", Files = [@"D:\SQL\ns.mdf"],
                        DataFiles = [new GuestSqlFile { Path = @"D:\SQL\", Spec = "ns.mdf" }],
                        InBackup = false,
                    });
                }

                break;
            case AgentCommandKinds.Freeze:
                Frozen = true;
                result.Freeze = new FreezeReport { FreezeMs = 400 };
                break;
            case AgentCommandKinds.Thaw:
                Frozen = false;
                result.Thaw = new ThawReport
                {
                    HeldMs = 1500,
                    Consistent = ThawVssResult == 0,
                    VssResult = ThawVssResult,
                    Writers = [new GuestWriter { Name = "SqlServerWriter", WriterId = "a65faa63-5ea8-4ebc-9dbd-a0c4db26912a", State = ThawVssResult == 0 ? "Stable" : "FailedAtFreeze" }],
                    BackupComponentsXml = ThawVssResult == 0 ? "<BACKUP_COMPONENTS/>" : null,
                };
                if (DomainController)
                {
                    result.Thaw.Writers.Add(new GuestWriter { Name = "NTDS", WriterId = "b2014c9e-8711-4c5c-a5a9-3cf384484757", State = ThawVssResult == 0 ? "Stable" : "FailedAtFreeze" });
                }

                break;
            case AgentCommandKinds.Abort:
                Frozen = false;
                break;
            case AgentCommandKinds.SqlJob:
                _ = Task.Run(() => RunSqlJobAsync(command.JobId));
                break;
        }

        return result;
    }

    /// <summary>Like the real agent's snapshot-suspend job, over the server's in-memory job channel.</summary>
    private async Task RunSqlJobAsync(Guid jobId)
    {
        var jobs = _services.GetRequiredService<Sql.SqlJobs>();
        var request = jobs.Get(jobId, AgentId) ?? throw new InvalidOperationException("no job");
        LastSqlAccount = request.Account;
        if (request.Kind != SqlJobKinds.SnapshotSuspend)
        {
            jobs.Complete(jobId, AgentId, new SqlJobResult { JobId = jobId, Error = "not simulated" });
            return;
        }

        LastSqlCopyOnly = request.CopyOnly;
        LastSqlNotInBackup = request.NotInBackup;
        var copyOnly = request.CopyOnly ?? true;
        var instance = new SqlSnapshotInstance { Name = "MSSQLSERVER", ProductVersion = SqlOlderThan2022 ? "15.0.4382.1" : "16.0.4135.4" };
        if (SqlOlderThan2022)
        {
            instance.Error = "SQL Server 15.0.4382.1 has no T-SQL snapshot backup (SQL Server 2022 or later)";
        }

        // Like the agent: the databases the VM snapshot does not contain are left alone.
        var names = new[] { "shop", "notselected" }.Concat(IncludeIscsiDatabase ? ["remote"] : Array.Empty<string>())
            .Where(n => request.NotInBackup?.ContainsKey($"MSSQLSERVER\\{n}") != true);
        foreach (var name in SqlOlderThan2022 ? [] : names)
        {
            instance.Databases.Add(SqlDatabasesFailingSuspend.Contains(name)
                ? new SqlSnapshotDatabase { Name = name, State = SqlSnapshotStates.Failed, Reason = "suspending failed: permission denied" }
                : new SqlSnapshotDatabase { Name = name, State = SqlSnapshotStates.Suspended });
            var database = instance.Databases[^1];
            (database.RecoveryModel, database.HadLogChain, database.LogBackupAgeMinutes) = SqlLogFacts;
        }

        await Task.Delay(SqlSnapshotWait);
        SqlSuspended = true;
        jobs.Progress(jobId, AgentId, new SqlSnapshotProgress { Instances = [instance], WaitedMs = (long)SqlSnapshotWait.TotalMilliseconds });
        string? signal;
        while ((signal = jobs.Signal(jobId, AgentId)) == SqlJobSignals.Wait)
        {
            await Task.Delay(20);
        }

        LastSignal = signal;
        foreach (var database in instance.Databases.Where(d => d.State == SqlSnapshotStates.Suspended))
        {
            database.State = signal == SqlJobSignals.SnapshotTaken ? SqlSnapshotStates.Recorded : SqlSnapshotStates.Failed;
            database.Reason = signal == SqlJobSignals.SnapshotTaken ? null : "the server took no VM snapshot";
            if (signal == SqlJobSignals.SnapshotTaken)
            {
                database.CopyOnly = copyOnly;
                database.StartedLogChain = !copyOnly && database.RecoveryModel != "SIMPLE" && !database.HadLogChain;
            }
        }

        if (signal == SqlJobSignals.SnapshotTaken)
        {
            instance.Metadata = [0x54, 0x41, 0x50, 0x45];
            instance.MetadataPath = @"C:\SQLBackup\backdafuckup.bkm";
        }

        SqlSuspended = false;
        jobs.Complete(jobId, AgentId, new SqlJobResult { JobId = jobId, Success = true, Snapshot = [instance], SuspendedMs = 2500 });
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        if (_loop is not null)
        {
            try
            {
                await _loop;
            }
            catch (OperationCanceledException)
            {
            }
        }

        _stop.Dispose();
    }
}
