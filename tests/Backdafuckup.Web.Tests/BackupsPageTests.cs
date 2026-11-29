using System.Net;
using System.Net.Http.Json;
using AngleSharp.Dom;
using Backdafuckup.Contracts;
using Backdafuckup.Web.Pages;
using Backdafuckup.Web.Services;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using MudBlazor.Services;

namespace Backdafuckup.Web.Tests;

/// <summary>
/// Backups &amp; Restore: the row of a whole-cluster job's cluster-scoped objects restores the whole cluster from that run
/// (not files of a VM), and computers have a kind chip of their own next to VMs and namespaces.
/// </summary>
public sealed class BackupsPageTests : BunitContext
{
    private static readonly Guid JobId = Guid.Parse("01a1f31e-0000-7000-8000-0000000000b1");
    private static readonly Guid ClusterPointId = Guid.Parse("01a1f31e-0000-7000-8000-0000000000c1");
    private static readonly Guid RunId = Guid.Parse("01a1f31e-0000-7000-8000-0000000000d1");
    private readonly FakeApi _api = new();

    public BackupsPageTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
        Services.AddSingleton(new ApiClient(new HttpClient(_api) { BaseAddress = new Uri("https://backup.test/") }));
        Services.AddScoped<HelpState>();
        TestAuth.SignedIn(Services);
        _api.Vms =
        [
            Row("vm-1", "web01", RestorePointObjectKinds.Vm),
            Row("pc-1", "PC-07", RestorePointObjectKinds.Computer),
            Row("cluster-scope", "Cluster-scoped objects", RestorePointObjectKinds.KubernetesCluster, ClusterPointId, hasDisks: false),
        ];
    }

    [Fact]
    public void The_cluster_scoped_objects_of_a_run_restore_the_whole_cluster_from_that_run()
    {
        var cut = RenderPage();
        cut.WaitForAssertion(() => Assert.Contains("Cluster-scoped objects", cut.Markup, StringComparison.Ordinal));

        RestoreButton(cut, "Cluster-scoped objects").Click();

        cut.WaitForAssertion(() => Assert.Contains("Whole cluster from this run", cut.Markup, StringComparison.Ordinal));
        var item = MenuItem(cut, "Whole cluster from this run");
        Assert.Equal($"/restore-cluster/{RunId}", item.GetAttribute("href"));
        Assert.DoesNotContain(cut.FindAll(".mud-menu-item"), i => i.TextContent.Trim() is "Files and folders" or "Entire VM");
        Assert.Contains($"GET api/restore-points/{ClusterPointId}", _api.Calls);
    }

    [Fact]
    public void A_vm_row_still_offers_the_vm_restores()
    {
        var cut = RenderPage();
        cut.WaitForAssertion(() => Assert.Contains("web01", cut.Markup, StringComparison.Ordinal));

        RestoreButton(cut, "web01").Click();

        cut.WaitForAssertion(() => Assert.Contains("Entire VM", cut.Markup, StringComparison.Ordinal));
        Assert.NotNull(MenuItem(cut, "Files and folders"));
        Assert.DoesNotContain("Whole cluster from this run", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void Computers_have_their_own_kind_chip_that_shows_only_them()
    {
        Services.GetRequiredService<NavigationManager>().NavigateTo("/backups?kind=computer");
        var cut = RenderPage();
        cut.WaitForAssertion(() => Assert.Contains("PC-07", cut.Markup, StringComparison.Ordinal));

        var chip = cut.FindAll("button.kind-chip").Single(b => b.TextContent.Contains("Computers", StringComparison.Ordinal));
        Assert.Contains("active", chip.ClassList);
        Assert.Equal("1", chip.QuerySelector(".kind-count")!.TextContent.Trim());
        Assert.DoesNotContain("web01", cut.Markup, StringComparison.Ordinal);
    }

    private IRenderedComponent<IComponent> RenderPage() => Render(builder =>
    {
        builder.OpenComponent<MudPopoverProvider>(0);
        builder.CloseComponent();
        builder.OpenComponent<MudSnackbarProvider>(1);
        builder.CloseComponent();
        builder.OpenComponent<Backups>(2);
        builder.CloseComponent();
    });

    /// <summary>The Restore button of the row whose name cell shows this name.</summary>
    private static IElement RestoreButton(IRenderedComponent<IComponent> cut, string name) =>
        cut.FindAll("tr").First(r => r.QuerySelector(".kind-name")?.TextContent.Contains(name, StringComparison.Ordinal) == true)
            .QuerySelectorAll("button").Single(b => b.TextContent.Trim() == "Restore");

    private static IElement MenuItem(IRenderedComponent<IComponent> cut, string text) =>
        cut.FindAll(".mud-menu-item").Single(i => i.TextContent.Trim() == text);

    private static BackupVmDto Row(string id, string name, string kind, Guid? pointId = null, bool hasDisks = true)
    {
        var point = new BackupVmPointDto(pointId ?? Guid.NewGuid(), JobId, DateTimeOffset.UtcNow.AddHours(-3), "Incremental", "crash", null, 10L << 30, 0, false, null,
            ObjectKind: kind, HasDisks: hasDisks);
        var job = new BackupVmJobDto(JobId, "nightly", true, true, null, 3, 4L << 30, [], point, BackupVmStates.Ok, null);
        return new BackupVmDto(id, name, Guid.NewGuid(), [job], 3, 4L << 30, point, BackupVmStates.Ok);
    }

    /// <summary>The API as the page asks it.</summary>
    private sealed class FakeApi : HttpMessageHandler
    {
        public List<BackupVmDto> Vms { get; set; } = [];

        public List<string> Calls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath.TrimStart('/');
            lock (Calls)
            {
                Calls.Add($"{request.Method} {path}");
            }

            object? result = path switch
            {
                "api/jobs" => new List<JobDto>(),
                "api/repositories" => new List<RepositoryDto>(),
                "api/connections" => new List<ConnectionDto>(),
                "api/restore-points/vms" => Vms,
                _ when path == $"api/restore-points/{ClusterPointId}" => ClusterPoint(),
                _ => null,
            };
            return Task.FromResult(result is null ? new HttpResponseMessage(HttpStatusCode.NotFound) : Json(result));
        }

        private static RestorePointDto ClusterPoint() => new(
            ClusterPointId, Guid.NewGuid(), JobId, "nightly", Guid.NewGuid(), "cluster-scope", "Cluster-scoped objects", DateTimeOffset.UtcNow.AddHours(-3), "Full", "Available",
            1L << 20, 1L << 20, [], [], 0, 0, null, ObjectKind: RestorePointObjectKinds.KubernetesCluster, SessionId: RunId);

        private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value, value.GetType()) };
    }
}
