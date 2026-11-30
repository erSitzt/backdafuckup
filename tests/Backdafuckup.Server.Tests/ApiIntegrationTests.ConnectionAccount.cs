using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Backdafuckup.Contracts;

namespace Backdafuckup.Server.Tests;

/// <summary>A connection gets a new account after a password or token change; a cluster goes back from its agent to direct access.</summary>
public sealed partial class ApiIntegrationTests
{
    [Fact]
    public async Task A_pool_gets_a_new_password_tested_first_and_keeps_its_jobs_and_inventory()
    {
        var client = await SignedInClientAsync();
        _pool.AddVm("app01", 1L << 20);
        var pool = await Read<ConnectionDto>(client.PostAsJsonAsync("/api/connections", new CreateConnectionDto { DisplayName = "Lab pool", Address = "xcp1", UserName = "root", Password = "secret" }, Ct));

        // The password was changed on the pool: the rescan fails until the connection has the new one.
        _pool.Password = "changed-on-the-pool";
        Assert.Equal(HttpStatusCode.BadGateway, (await client.PostAsync($"/api/connections/{pool.Id}/rescan", null, Ct)).StatusCode);
        var wrong = await client.PutAsJsonAsync($"/api/connections/{pool.Id}/account", new UpdateConnectionAccountDto { UserName = "root", Password = "still-wrong" }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync($"/api/connections/{pool.Id}/account", new UpdateConnectionAccountDto { UserName = " ", Password = "x" }, Ct)).StatusCode);

        var updated = await Read<ConnectionDto>(client.PutAsJsonAsync($"/api/connections/{pool.Id}/account", new UpdateConnectionAccountDto { UserName = "root", Password = "changed-on-the-pool" }, Ct));
        Assert.Equal(("Connected", "root", (string?)null), (updated.Status, updated.UserName, updated.LastError));
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync($"/api/connections/{pool.Id}/rescan", null, Ct)).StatusCode);
        Assert.Contains((await client.GetFromJsonAsync<List<InventoryItemDto>>($"/api/connections/{pool.Id}/inventory", Ct))!, i => i.Name == "app01");
    }

    [Fact]
    public async Task A_cluster_reached_through_its_agent_goes_back_to_direct_access_with_a_token_and_its_ca()
    {
        var client = await SignedInClientAsync();
        var created = await Read<ConnectionDto>(client.PostAsJsonAsync("/api/connections", new CreateConnectionDto
        {
            Kind = "Kubernetes", Access = "Agent", DisplayName = "rke2-edge", Address = string.Empty, UserName = string.Empty, Password = string.Empty,
        }, Ct));

        // Direct access needs the API server and the CA.
        var noAddress = await client.PutAsJsonAsync($"/api/connections/{created.Id}/account", new UpdateConnectionAccountDto { Password = "token-for-tests" }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, noAddress.StatusCode);
        Assert.Contains("API server", await noAddress.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=rke2-edge-server-ca", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using var ca = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        var direct = await Read<ConnectionDto>(client.PutAsJsonAsync($"/api/connections/{created.Id}/account", new UpdateConnectionAccountDto
        {
            Password = "token-for-tests", Address = "10.26.1.10", Port = 6443, CaCertificatePem = ca.ExportCertificatePem(),
        }, Ct));
        Assert.Equal(("Connected", "10.26.1.10", 6443), (direct.Status, direct.Address, direct.Port));
        Assert.Null(direct.Agent);
        Assert.Contains((await client.GetFromJsonAsync<List<InventoryItemDto>>($"/api/connections/{created.Id}/inventory", Ct))!, i => i.Kind == "Namespace");
    }
}
