namespace Backdafuckup.Demo;

/// <summary>
/// The fictional company of the demo. Names and addresses follow the manual's rules (documentation names and
/// addresses only), so pictures of the demo can be published.
/// </summary>
internal static class DemoCompany
{
    public const string AdminUser = "admin";

    public const string Password = "demo-password-1";

    public const string Domain = "corp.example";

    public const string TimeZone = "Europe/Berlin";

    public const long GiB = 1L << 30;

    public const long TiB = 1L << 40;

    /// <summary>The people who use the console, by role.</summary>
    public static readonly IReadOnlyList<DemoUser> Users =
    [
        new("m.keller", "Mara Keller", Contracts.UserRoles.Operator),
        new("t.berger", "Tom Berger", Contracts.UserRoles.RestoreOperator),
        new("helpdesk", "Helpdesk", Contracts.UserRoles.ReadOnly),
        new("j.novak", "Jana Novak", Contracts.UserRoles.None),
    ];

    /// <summary>The XCP-ng pool's hosts.</summary>
    public static readonly IReadOnlyList<string> Hosts = ["xcp-01", "xcp-02", "xcp-03"];

    public static readonly IReadOnlyList<DemoVm> Vms =
    [
        new("dc-01", Win2022, 2, 8, [80], "192.0.2.10", Jobs.DomainControllers, 0, "windows,ad"),
        new("dc-02", Win2022, 2, 8, [80], "192.0.2.11", Jobs.DomainControllers, 1, "windows,ad"),
        new("sql-01", Win2022, 8, 64, [100, 500, 200], "192.0.2.20", Jobs.Sql, 0, "windows,sql"),
        new("sql-02", Win2022, 4, 32, [100, 300, 100], "192.0.2.21", Jobs.Sql, 2, "windows,sql"),
        new("erp-app-01", Win2022, 8, 32, [120, 200], "192.0.2.30", Jobs.Business, 1, "windows,erp"),
        new("erp-app-02", Win2022, 8, 32, [120, 200], "192.0.2.31", Jobs.Business, 2, "windows,erp"),
        new("rds-01", Win2022, 8, 48, [150], "192.0.2.50", Jobs.Business, 0, "windows"),
        new("rds-02", Win2022, 8, 48, [150], "192.0.2.51", Jobs.Business, 1, "windows"),
        new("file-01", Win2022, 4, 16, [80, 2048], "192.0.2.40", Jobs.Files, 2, "windows,files"),
        new("print-01", Win2019, 2, 8, [80], "192.0.2.41", Jobs.Files, 0, "windows"),
        new("web-01", Ubuntu2404, 4, 8, [40, 100], "192.0.2.60", Jobs.Linux, 1, "linux,web"),
        new("web-02", Ubuntu2404, 4, 8, [40, 100], "192.0.2.61", Jobs.Linux, 2, "linux,web"),
        new("web-03", Ubuntu2404, 4, 8, [40, 100], "192.0.2.62", Jobs.Linux, 0, "linux,web"),
        new("git-01", Debian12, 4, 16, [60, 500], "192.0.2.70", Jobs.Linux, 1, "linux"),
        new("mail-01", Rocky9, 4, 16, [60, 400], "192.0.2.71", Jobs.Linux, 2, "linux"),
        new("monitoring-01", Ubuntu2204, 4, 16, [60, 250], "192.0.2.72", Jobs.Linux, 0, "linux"),
        new("jump-01", Win2022, 2, 8, [80], "192.0.2.80", null, 1, "windows"),
        new("test-build-01", Ubuntu2404, 4, 8, [60], "192.0.2.90", null, 2, "linux", PoweredOff: true),
    ];

    public const string Win2022 = "Microsoft Windows Server 2022 Standard";

    public const string Win2019 = "Microsoft Windows Server 2019 Standard";

    public const string Ubuntu2404 = "Ubuntu 24.04.1 LTS";

    public const string Ubuntu2204 = "Ubuntu 22.04.5 LTS";

    public const string Debian12 = "Debian GNU/Linux 12 (bookworm)";

    public const string Rocky9 = "Rocky Linux 9.5 (Blue Onyx)";

    /// <summary>The backup jobs, by name; the time is when they start each night.</summary>
    public static class Jobs
    {
        public const string DomainControllers = "Domain controllers";
        public const string Sql = "SQL Server";
        public const string Business = "Business applications";
        public const string Files = "File and print";
        public const string Linux = "Linux servers";

        public static readonly IReadOnlyList<DemoJob> All =
        [
            new(DomainControllers, "Both domain controllers, application-aware (VSS).", "00:30", GuestProcessing: true, Weekly: 8, Monthly: 12),
            new(Sql, "SQL Server VMs with a T-SQL snapshot backup, and log backups every 15 minutes.", "01:00", GuestProcessing: true, Weekly: 4, Monthly: 12, Sql: true),
            new(Business, "ERP application servers and the remote desktop hosts.", "01:30", GuestProcessing: true, Weekly: 4, Monthly: 6),
            new(Files, "The file server with its 2 TB data disk, and the print server.", "02:30", GuestProcessing: true, Weekly: 4, Monthly: 12),
            new(Linux, "Web servers, Git, mail and monitoring.", "03:30", GuestProcessing: false, Weekly: 4, Monthly: 3),
        ];
    }
}

internal sealed record DemoUser(string UserName, string DisplayName, string Role);

internal sealed record DemoVm(string Name, string Os, int VCpus, int MemoryGiB, long[] DiskGiB, string Address, string? Job, int Host, string Tags, bool PoweredOff = false)
{
    public long DiskBytes => DiskGiB.Sum() * DemoCompany.GiB;

    public bool Windows => Os.StartsWith("Microsoft", StringComparison.Ordinal);
}

internal sealed record DemoJob(string Name, string Description, string Time, bool GuestProcessing, int Weekly, int Monthly, bool Sql = false);
