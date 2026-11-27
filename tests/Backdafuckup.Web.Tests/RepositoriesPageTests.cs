using System.Net;
using System.Net.Http.Json;
using Backdafuckup.Contracts;
using Backdafuckup.Web.Pages;
using Backdafuckup.Web.Services;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using MudBlazor.Services;

namespace Backdafuckup.Web.Tests;

/// <summary>
/// Repositories on S3-compatible object storage in the console (spec 2026-11-27-0924): the list marks them and says that
/// their data lies at the provider unencrypted; adding one tests the bucket, shows the endpoint's certificate and pins
/// its key with one click.
/// </summary>
public sealed class RepositoriesPageTests : BunitContext
{
    private const string Key = "4f1a0c2b9d8e7f6a5b4c3d2e1f0a9b8c7d6e5f4a3b2c1d0e9f8a7b6c5d4e3f2a";
    private readonly FakeApi _api = new();

    public RepositoriesPageTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
        Services.AddSingleton(new ApiClient(new HttpClient(_api) { BaseAddress = new Uri("https://backup.test/") }));
        _api.Answers["api/proxies"] = new List<ProxyDto>();
        _api.Answers["api/repositories"] = new List<RepositoryDto>
        {
            new(Guid.NewGuid(), "Offsite", "ObjectStore", "s3://backups/site1", Guid.NewGuid(), 1 << 20, 3, 4, "Online", 0, null, 12, 48L << 30, null, 2, 64L << 20,
                ObjectStore: new ObjectStoreInfoDto("https://s3.example.test", "eu-central-1", "backups", "site1", true, true, "SystemCa", [], "AKIDEXAMPLE", null, 90, 50)),
        };
    }

    [Fact]
    public void A_repository_on_object_storage_is_marked_and_its_certificate_is_pinned_with_one_click()
    {
        TestAuth.SignedIn(Services, UserRoles.Administrator);
        Render<MudPopoverProvider>();
        var cut = Render<Repositories>();
        cut.WaitForAssertion(() => Assert.Contains("Offsite", cut.Markup, StringComparison.Ordinal));
        Assert.Contains("unencrypted at the provider", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("no limit (object storage)", cut.Markup, StringComparison.Ordinal);

        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Add repository").Click();
        var radio = cut.FindAll("label").Single(l => l.TextContent.Contains("S3-compatible object storage", StringComparison.Ordinal));
        var target = radio.QuerySelectorAll("*").First(e => e.HasAttribute("blazor:onclick") || e.HasAttribute("blazor:onchange"));
        if (target.HasAttribute("blazor:onclick"))
        {
            target.Click();
        }
        else
        {
            target.Change(true);
        }
        cut.WaitForAssertion(() => Assert.Contains("Its data lies at the provider unencrypted", cut.Markup, StringComparison.Ordinal));

        _api.Answers["api/repositories/object-store/probe"] = new ObjectStoreProbeDto(
            "Untrusted", "The certificate of nas.example.test:9000 (CN=nas) is not trusted by the system's certificate authorities. Pin its key to use it.",
            new CertificateDto("nas.example.test:9000", "CN=nas", "CN=nas", DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1), Key, "ab", false));
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Test").Click();
        cut.WaitForAssertion(() => Assert.Contains(Key, cut.Markup, StringComparison.Ordinal));
        Assert.Equal("SystemCa", Assert.Single(_api.Probes).TrustMode);

        _api.Answers["api/repositories/object-store/probe"] = new ObjectStoreProbeDto("Empty", "s3://backups/site2 at https://nas.example.test:9000 is empty and writable.", null);
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Pin this key").Click();
        cut.WaitForAssertion(() => Assert.Equal(2, _api.Probes.Count));
        Assert.Equal(("Pinned", Key), (_api.Probes[1].TrustMode, Assert.Single(_api.Probes[1].PinnedSpkiSha256)));
        cut.WaitForAssertion(() => Assert.Contains("is empty and writable", cut.Markup, StringComparison.Ordinal));
    }

    private sealed class FakeApi : HttpMessageHandler
    {
        public Dictionary<string, object> Answers { get; } = new(StringComparer.Ordinal);

        public List<ObjectStoreRequestDto> Probes { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath.TrimStart('/');
            if (path == "api/repositories/object-store/probe")
            {
                Probes.Add((await request.Content!.ReadFromJsonAsync<ObjectStoreRequestDto>(cancellationToken))!);
            }

            return Answers.TryGetValue(path, out var answer)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(answer, answer.GetType()) }
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }
}
