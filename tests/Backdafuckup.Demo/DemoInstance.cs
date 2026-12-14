using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Server.Data;
using Backdafuckup.Testing.Xapi;
using Backdafuckup.Xen;
using Backdafuckup.Xen.Xapi;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Testcontainers.PostgreSql;

namespace Backdafuckup.Demo;

/// <summary>
/// The real server and console on a real port, with the test fakes in place of every external system: an XCP-ng pool,
/// a vCenter, a Hyper-V failover cluster with its host agents, a Kubernetes cluster, a tape library and the volumes of
/// the repositories. Its catalog is a PostgreSQL container of its own.
/// </summary>
internal sealed class DemoInstance : IAsyncDisposable
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:17").Build();
    private WebApplicationFactory<Program>? _factory;

    private DemoInstance(int port)
    {
        Url = $"http://localhost:{port}";
        Root = Path.Combine(Path.GetTempPath(), "bdfu-demo", Guid.NewGuid().ToString("N"));
    }

    public string Url { get; }

    /// <summary>Configuration, data, logs and the repositories' directories.</summary>
    public string Root { get; }

    public FakeXenPool Pool { get; } = new();

    public DemoVolumes Volumes { get; } = new();

    /// <summary>The tape library on the backup server (an LTO-9 library with two drives).</summary>
    public Testing.Tape.FakeTapeLibrary TapeLibrary { get; } = new(drives: 2, slots: 24, mailSlots: 4);

    public Testing.Tape.FakeTapeHost TapeHost { get; private set; } = null!;

    /// <summary>The vCenter (made in <see cref="StartAsync"/>, its disks are sparse files under <see cref="Root"/>).</summary>
    public Testing.Vim.FakeVsphereLab Vsphere { get; private set; } = null!;

    public Testing.Kubernetes.FakeKubernetesApi Cluster { get; } = new();

    /// <summary>The Hyper-V failover cluster (made in <see cref="StartAsync"/>, its host agents started by the setup).</summary>
    public DemoHyperVCluster HyperV { get; private set; } = null!;

    public IServiceProvider Services => _factory!.Services;

    public static async Task<DemoInstance> StartAsync(int port, CancellationToken ct)
    {
        var demo = new DemoInstance(port);
        await demo._postgres.StartAsync(ct);
        Directory.CreateDirectory(demo.Root);
        demo.Vsphere = new Testing.Vim.FakeVsphereLab(Path.Combine(demo.Root, "vsphere"));
        demo.HyperV = new DemoHyperVCluster(Path.Combine(demo.Root, "hyperv"));
        demo.TapeHost = new Testing.Tape.FakeTapeHost(demo.TapeLibrary) { Name = "backup01" };
        demo._factory = demo.CreateFactory();
        demo._factory.UseKestrel();
        demo._factory.StartServer();
        return demo;
    }

    public async Task<AppDbContext> CatalogAsync(CancellationToken ct) =>
        await Services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync(ct);

    private WebApplicationFactory<Program> CreateFactory() => new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
    {
        // Development: the console's files come from the build output of the Web project, as with dotnet run.
        builder.UseEnvironment("Development");
        builder.UseSetting("Kestrel:Endpoints:Http:Url", Url);
        builder.UseSetting("ConnectionStrings:Catalog", _postgres.GetConnectionString());
        builder.UseSetting("Paths:ConfigDirectory", Root);
        builder.UseSetting("Paths:DataDirectory", Path.Combine(Root, "data"));
        builder.UseSetting("Paths:LogDirectory", Path.Combine(Root, "logs"));
        builder.UseSetting("Agent:PackageDirectory", Path.Combine(Root, "agent"));
        builder.UseSetting("Proxy:PackageDirectory", Path.Combine(Root, "proxy"));
        // Nothing runs on its own: the history is written, not made. The first tick of the scheduler runs on an empty
        // catalog; the next one would come after 30 days.
        builder.UseSetting("Engine:SchedulerInterval", "30.00:00:00");
        builder.UseSetting("SqlBackup:TickInterval", "30.00:00:00");
        builder.UseSetting("ScaleOut:AllowSameVolume", "true");
        builder.UseSetting("ScaleOut:BalancerInterval", "00:00:00");
        builder.UseSetting("Tape:MailSlotPoll", "00:00:00");
        builder.UseSetting("Tape:KdfMemoryKiB", "65536");
        builder.UseSetting("InstantRecovery:Enabled", "false");
        builder.UseSetting("Auth:LoginsPerMinutePerAddress", "100000");
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<Server.ScaleOut.IVolumeSpace>();
            services.AddSingleton<Server.ScaleOut.IVolumeSpace>(Volumes);
            services.RemoveAll<Tape.Devices.ITapeHost>();
            services.AddSingleton<Tape.Devices.ITapeHost>(TapeHost);
            services.RemoveAll<IHypervisorProvider>();
            services.AddSingleton<IHypervisorProvider>(new XenProvider(
                new XenOptions { XapiRetryAttempts = 1, XapiRetryDelay = TimeSpan.FromMilliseconds(10) },
                (_, host) => new XapiTransport(new Uri($"https://{host}/"), Pool.CreateHandler())));
            services.AddSingleton<IHypervisorProvider>(sp => new VSphere.VSphereProvider(
                new VSphere.VSphereOptions(), _ => Vsphere.Vcenter.CreateHandler(), sp.GetRequiredService<Core.Proxies.IProxyPool>()));
            services.AddSingleton<IHypervisorProvider>(new Kubernetes.KubernetesProvider(() => Cluster.CreateHandler()));
            services.AddSingleton<IHypervisorProvider>(sp => new Backdafuckup.HyperV.HyperVProvider(sp.GetRequiredService<Core.HyperV.IHyperVHosts>()));
        });
    });

    public async ValueTask DisposeAsync()
    {
        // The host agents first: they would only connect again while the server stops.
        if (HyperV is not null)
        {
            await HyperV.DisposeAsync();
        }

        if (_factory is not null)
        {
            await _factory.DisposeAsync();
        }

        await Pool.DisposeAsync();
        await _postgres.DisposeAsync();
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
            // A file still open: the next start uses a new folder.
        }
    }
}

/// <summary>Total and free bytes of the repositories' volumes as the demo says (the directories are small and empty).</summary>
internal sealed class DemoVolumes : Server.ScaleOut.IVolumeSpace
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long Total, long Free)> _space = new(StringComparer.Ordinal);

    public void Set(string path, long total, long free) => _space[Key(path)] = (total, free);

    /// <summary>A volume the demo named, whether or not its directory exists; any other existing one with 16 TiB.</summary>
    public (long Total, long Free)? Probe(string path) =>
        _space.TryGetValue(Key(path), out var space) ? space : Directory.Exists(path) ? (16L << 40, 9L << 40) : null;

    public string? VolumeOf(string path) => Key(path);

    private static string Key(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
}
