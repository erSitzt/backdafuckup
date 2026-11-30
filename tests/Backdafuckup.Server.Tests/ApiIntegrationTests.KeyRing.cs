using System.Net;
using System.Net.Http.Json;
using Backdafuckup.Contracts;
using Backdafuckup.Server.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Backdafuckup.Server.Tests;

/// <summary>The key ring's export: in the console for administrators, on the command line, and as a reminder on Home.</summary>
public sealed partial class ApiIntegrationTests
{
    [Fact]
    public async Task An_administrator_exports_the_key_ring_and_home_and_getting_started_follow_whether_the_export_is_current()
    {
        var admin = await SignedInClientAsync();
        var operatorClient = await ClientWithRoleAsync("keyop", UserRoles.Operator);

        var before = await Read<KeyRingStatusDto>(admin.GetAsync("/api/settings/key-ring", Ct));
        Assert.True(before.Keys > 0);
        Assert.Null(before.ExportedUtc);
        Assert.False(before.Current);
        Assert.Equal(KeyRingTransfer.MinPassphraseLength, before.MinPassphraseLength);
        Assert.Contains((await Read<HomeDto>(admin.GetAsync("/api/home?cards=attention", Ct))).Attention!, a => a is { Kind: "key-ring", Title: "The server's key ring was never exported" });
        Assert.DoesNotContain((await Read<HomeDto>(operatorClient.GetAsync("/api/home?cards=attention", Ct))).Attention!, a => a.Kind == "key-ring");
        Assert.False((await Read<GettingStartedDto>(admin.GetAsync("/api/help/getting-started", Ct))).Steps.Single(s => s.Id == "key").Done);

        Assert.Equal(HttpStatusCode.Forbidden, (await operatorClient.PostAsJsonAsync("/api/settings/key-ring/export", new KeyRingExportDto { Passphrase = "correct horse battery" }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await operatorClient.GetAsync("/api/settings/key-ring", Ct)).StatusCode);
        var tooShort = await admin.PostAsJsonAsync("/api/settings/key-ring/export", new KeyRingExportDto { Passphrase = "short" }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, tooShort.StatusCode);
        Assert.Contains("at least 12 characters", await tooShort.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);

        var response = await admin.PostAsJsonAsync("/api/settings/key-ring/export", new KeyRingExportDto { Passphrase = "correct horse battery" }, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.EndsWith(".bdfukeys", response.Content.Headers.ContentDisposition?.FileNameStar ?? response.Content.Headers.ContentDisposition?.FileName?.Trim('"'), StringComparison.Ordinal);
        var file = await response.Content.ReadAsByteArrayAsync(Ct);

        var after = await Read<KeyRingStatusDto>(admin.GetAsync("/api/settings/key-ring", Ct));
        Assert.True(after is { Current: true, ExportedBy: "admin" });
        Assert.Equal(after.Keys, after.ExportedKeys);
        Assert.DoesNotContain((await Read<HomeDto>(admin.GetAsync("/api/home?cards=attention", Ct))).Attention!, a => a.Kind == "key-ring");
        var key = (await Read<GettingStartedDto>(admin.GetAsync("/api/help/getting-started", Ct))).Steps.Single(s => s.Id == "key");
        Assert.True(key is { Done: true, Checked: true, Marked: false });

        // The file goes back into a key ring folder with the passphrase: here the server's own, which has every key already.
        var path = Path.Combine(_root, "export.bdfukeys");
        await File.WriteAllBytesAsync(path, file, Ct);
        var output = new StringWriter();
        var error = new StringWriter();
        Assert.Equal(2, await KeyRingCli.RunAsync(_factory!.Services, "import-keys", path, _ => "wrong horse battery", confirm: false, output, error));
        Assert.Contains("The passphrase is wrong", error.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, await KeyRingCli.RunAsync(_factory.Services, "import-keys", path, _ => "correct horse battery", confirm: false, output, error));
        Assert.Contains("has every key of the file already", output.ToString(), StringComparison.Ordinal);

        // The command line exports too (twice the passphrase on a console), and refuses to overwrite a file.
        var asked = new Queue<string>(["another horse battery", "another horse batteries"]);
        Assert.Equal(2, await KeyRingCli.RunAsync(_factory.Services, "export-keys", Path.Combine(_root, "cli.bdfukeys"), _ => asked.Dequeue(), confirm: true, output, error));
        Assert.Contains("The two passphrases differ", error.ToString(), StringComparison.Ordinal);
        Assert.Equal(2, await KeyRingCli.RunAsync(_factory.Services, "export-keys", path, _ => "another horse battery", confirm: false, output, error));
        Assert.Equal(0, await KeyRingCli.RunAsync(_factory.Services, "export-keys", Path.Combine(_root, "cli.bdfukeys"), _ => "another horse battery", confirm: false, output, error));
        Assert.True(File.Exists(Path.Combine(_root, "cli.bdfukeys")));
        Assert.EndsWith("(command line)", (await Read<KeyRingStatusDto>(admin.GetAsync("/api/settings/key-ring", Ct))).ExportedBy, StringComparison.Ordinal);
    }
}
