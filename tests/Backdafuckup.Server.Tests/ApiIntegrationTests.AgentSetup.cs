using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using Backdafuckup.Agent.Protocol;
using Backdafuckup.Server.Agents;
using Microsoft.Extensions.DependencyInjection;

namespace Backdafuckup.Server.Tests;

/// <summary>The agent setup the console offers for manual installation (Guest agents → Settings → Download setup).</summary>
public sealed partial class ApiIntegrationTests
{
    [Fact]
    public async Task The_agent_setup_downloads_as_a_zip_with_both_builds_the_settings_and_the_install_script()
    {
        var client = await SignedInClientAsync();
        await _factory!.Services.GetRequiredService<AgentSettingsStore>().SetServerUrlAsync("https://backup.corp.example:9555/", Ct);
        var executables = new Dictionary<string, byte[]>();
        foreach (var build in new[] { AgentProtocol.BuildNet10, AgentProtocol.BuildNet48 })
        {
            var directory = Path.Combine(_root, "agent", build);
            Directory.CreateDirectory(directory);
            // Larger than the response's buffers, so that the archive is written out while the download runs.
            executables[build] = RandomNumberGenerator.GetBytes(3 << 20);
            await File.WriteAllBytesAsync(Path.Combine(directory, "backdafuckup-agent.exe"), executables[build], Ct);
            await File.WriteAllTextAsync(Path.Combine(directory, "bdfu-vss.dll"), "vss " + build, Ct);
        }

        using var response = await client.GetAsync("/api/agents/package", Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/zip", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("backdafuckup-agent-setup.zip", response.Content.Headers.ContentDisposition?.FileName?.Trim('"'));

        await using var zip = new ZipArchive(new MemoryStream(await response.Content.ReadAsByteArrayAsync(Ct)), ZipArchiveMode.Read);
        Assert.Equal(
            new[] { "Install-Agent.cmd", AgentProtocol.ConfigFile, $"{AgentProtocol.BuildNet10}/backdafuckup-agent.exe", $"{AgentProtocol.BuildNet10}/bdfu-vss.dll", $"{AgentProtocol.BuildNet48}/backdafuckup-agent.exe", $"{AgentProtocol.BuildNet48}/bdfu-vss.dll" }.Order(StringComparer.Ordinal),
            zip.Entries.Select(e => e.FullName).Order(StringComparer.Ordinal));
        foreach (var (build, bytes) in executables)
        {
            await using var entry = await zip.GetEntry($"{build}/backdafuckup-agent.exe")!.OpenAsync(Ct);
            using var copy = new MemoryStream();
            await entry.CopyToAsync(copy, Ct);
            Assert.Equal(bytes, copy.ToArray());
        }

        await using var config = await zip.GetEntry(AgentProtocol.ConfigFile)!.OpenAsync(Ct);
        Assert.Contains("https://backup.corp.example:9555/", await new StreamReader(config).ReadToEndAsync(Ct), StringComparison.Ordinal);
    }
}
