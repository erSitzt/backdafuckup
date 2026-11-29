using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Backdafuckup.Contracts;
using Backdafuckup.Web.Components;
using Backdafuckup.Web.Services;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor.Services;

namespace Backdafuckup.Web.Tests;

/// <summary>Repository disks of a proxy in the console: scan, only blank LUNs choosable, dry run first, prepare only with the serial's tail typed.</summary>
public sealed class ProxyRepositoryDisksPanelTests : BunitContext
{
    private static readonly ProxyDto Proxy = new(
        Guid.Parse("01a1efcd-0000-7000-8000-0000000000a1"), "proxy01", true, true, "proxy01.corp.example", "0.3.0", null, ["10.26.16.91"],
        ["nbd-v1", "repository-v1", "repository-disks-v1"], 1, DateTimeOffset.UtcNow, null, DateTimeOffset.UtcNow, null, RepositoryDisksEnabled: true);

    private readonly FakeApi _api = new();

    public ProxyRepositoryDisksPanelTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
        Services.AddSingleton(new ApiClient(new HttpClient(_api) { BaseAddress = new Uri("https://backup.test/") }));
        Services.AddScoped<HelpState>();
        TestAuth.SignedIn(Services);
    }

    [Fact]
    public void A_blank_LUN_is_prepared_after_the_dry_run_and_the_serials_last_six_characters()
    {
        Render<MudBlazor.MudPopoverProvider>();
        var cut = Render<ProxyRepositoryDisksPanel>(p => p.Add(x => x.Proxy, Proxy));
        cut.WaitForAssertion(() => Assert.Contains("/srv/backdafuckup/old1", cut.Markup, StringComparison.Ordinal));

        cut.Find("input[placeholder^='iqn.']").Change("iqn.2000-01.com.example:nas01.t1");
        cut.FindAll("input").First(i => i.ParentElement?.ParentElement?.TextContent.Contains("Portal(s)", StringComparison.Ordinal) == true).Change("192.0.2.8");
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "List the target's LUNs").Click();
        cut.WaitForAssertion(() => Assert.Contains("Yes, it is blank", cut.Markup, StringComparison.Ordinal));
        Assert.Contains("No: it carries a ext4 signature", cut.Markup, StringComparison.Ordinal);
        var radios = cut.FindAll("input[type=radio]");
        Assert.True(radios[1].HasAttribute("disabled"));
        radios[0].Change(true);

        cut.WaitForAssertion(() => Assert.Contains("Show what it will do", cut.Markup, StringComparison.Ordinal));
        cut.FindAll("input").Last().Change("nas1");
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Show what it will do").Click();
        cut.WaitForAssertion(() => Assert.Contains("would run: parted", cut.Markup, StringComparison.Ordinal));
        Assert.True(_api.Requests[^1].GetProperty("dryRun").GetBoolean());
        var prepare = cut.FindAll("button").Single(b => b.TextContent.Trim() == "Prepare the disk");
        Assert.True(prepare.HasAttribute("disabled"));

        cut.FindAll("input").Last().Change("d0e1f2");
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Prepare the disk").Click();
        cut.WaitForAssertion(() => Assert.False(_api.Requests[^1].GetProperty("dryRun").GetBoolean()));
        Assert.Equal("d0e1f2", _api.Requests[^1].GetProperty("confirmSerial").GetString());
        Assert.Equal("nas1", _api.Requests[^1].GetProperty("name").GetString());
    }

    private sealed class FakeApi : HttpMessageHandler
    {
        public List<JsonElement> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath.TrimStart('/');
            var id = Proxy.Id;
            if (request.Method == HttpMethod.Post && path == $"api/proxies/{id}/repository-disks")
            {
                Requests.Add(JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)).RootElement.Clone());
            }

            object? answer = (request.Method.Method, path) switch
            {
                ("GET", var p) when p == $"api/proxies/{id}/repository-disks" =>
                    new List<ProxyRepositoryDiskDto> { new("old1", "6001405aa1b2c3d4e5f6a7b8c9d0e100", "iqn.2000-01.com.example:nas01.t1", "/srv/backdafuckup/old1", "xfs", true, 1L << 40, 1L << 39, null) },
                ("POST", var p) when p == $"api/proxies/{id}/repository-disks/scan" => new List<ProxyDiskCandidateDto>
                {
                    new("sdb", "6001405aa1b2c3d4e5f6a7b8c9d0e1f2", 1L << 40, "Storage", null),
                    new("sdc", "6001405aa1b2c3d4e5f6a7b8c9d0e1f3", 1L << 40, "Storage", "it carries a ext4 signature"),
                },
                ("POST", var p) when p == $"api/proxies/{id}/repository-disks" => Requests[^1].GetProperty("dryRun").GetBoolean()
                    ? new PrepareProxyDiskResultDto(true, ["would run: parted -s -a optimal /dev/sdb mklabel gpt …"], null)
                    : new PrepareProxyDiskResultDto(true, ["Repository disk nas1 is ready."],
                        new ProxyRepositoryDiskDto("nas1", "6001405aa1b2c3d4e5f6a7b8c9d0e1f2", "iqn.2000-01.com.example:nas01.t1", "/srv/backdafuckup/nas1", "xfs", true, 1L << 40, 1L << 40, null)),
                _ => null,
            };
            return answer is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(answer, answer.GetType()) };
        }
    }
}
