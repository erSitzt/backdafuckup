using System.Net;
using Backdafuckup.Server.Hosting;
using Backdafuckup.Core.Tls;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;

namespace Backdafuckup.Server.Tests;

public sealed class ServerCertificateTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "bdfu-cert-tests", Guid.NewGuid().ToString("N"));

    private static (IReadOnlyList<string>, IReadOnlyList<IPAddress>) Names(params string[] dns) => (dns, [IPAddress.Parse("192.0.2.10")]);

    [Fact]
    public void A_certificate_of_another_host_or_close_to_expiry_is_issued_again_with_the_same_key()
    {
        var pfx = Path.Combine(_folder, "server-certificate.pfx");
        var now = DateTimeOffset.UtcNow;

        // First start: a new key, named after the host.
        using var first = ServerCertificate.LoadOrCreate(pfx, Names("dev-box"), now);
        var pin = CertificatePinning.SpkiSha256(first);
        Assert.Contains("dev-box", ServerCertificate.Names(first));
        Assert.Contains("localhost", ServerCertificate.Names(first));

        // The same host again: the stored certificate as it is.
        using (var again = ServerCertificate.LoadOrCreate(pfx, Names("dev-box"), now.AddDays(1)))
        {
            Assert.Equal(first.Thumbprint, again.Thumbprint);
        }

        // The data folder taken over by another host: issued again for its names, with the same key (the agents' pin).
        using var moved = ServerCertificate.LoadOrCreate(pfx, Names("BACKUP01", "backup01.example.org"), now.AddDays(2));
        Assert.NotEqual(first.Thumbprint, moved.Thumbprint);
        Assert.Equal(pin, CertificatePinning.SpkiSha256(moved));
        Assert.Equal(new HashSet<string>(["BACKUP01", "backup01.example.org", "localhost"], StringComparer.OrdinalIgnoreCase), ServerCertificate.Names(moved));
        Assert.Equal("CN=BACKUP01, O=backdafuckup", moved.Subject);
        Assert.True(moved.HasPrivateKey);

        // Close to its end: renewed, still with the same key.
        using var renewed = ServerCertificate.LoadOrCreate(pfx, Names("BACKUP01", "backup01.example.org"), now.AddYears(5).AddDays(-10));
        Assert.True(renewed.NotAfter > now.AddYears(9).UtcDateTime);
        Assert.Equal(pin, CertificatePinning.SpkiSha256(renewed));

        // Stored: the next start loads it.
        using var stored = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadPkcs12FromFile(pfx, password: null);
        Assert.Equal(renewed.Thumbprint, stored.Thumbprint);
    }

    [Fact]
    public async Task The_servers_own_endpoint_serves_the_certificate_of_kestrel_certificates_default_and_agents_pin_nothing()
    {
        Directory.CreateDirectory(_folder);
        var pfx = Path.Combine(_folder, "own.pfx");
        // P-256 like the server's own certificate: Windows TLS serves no handshake with ECDsa.Create()'s default, P-521.
        using (var key = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256))
        {
            var request = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=backup01.example.com", key, System.Security.Cryptography.HashAlgorithmName.SHA256);
            using var own = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
            await File.WriteAllBytesAsync(pfx, own.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Pfx, "pw"), TestContext.Current.CancellationToken);
        }

        int port;
        using (var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }

        var builder = Microsoft.AspNetCore.Builder.WebApplication.CreateSlimBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Server:HttpsPort"] = port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["Kestrel:Certificates:Default:Path"] = pfx,
            ["Kestrel:Certificates:Default:Password"] = "pw",
        });
        builder.WebHost.UseKestrelHttpsConfiguration();
        builder.WebHost.ConfigureServerKestrel(builder.Configuration, new ServerPaths(_folder, _folder, _folder));
        await using var app = builder.Build();
        await app.StartAsync(TestContext.Current.CancellationToken);

        using var client = new System.Net.Sockets.TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port, TestContext.Current.CancellationToken);
        await using var tls = new System.Net.Security.SslStream(client.GetStream(), false, (_, _, _, _) => true);
        await tls.AuthenticateAsClientAsync(new System.Net.Security.SslClientAuthenticationOptions { TargetHost = "localhost" }, TestContext.Current.CancellationToken);
        Assert.Equal("CN=backup01.example.com", tls.RemoteCertificate!.Subject);
        Assert.False(File.Exists(Path.Combine(_folder, "server-certificate.pfx")));
        Assert.True(ServerCertificate.UsesConfiguredCertificate(builder.Configuration));
        await app.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public void Paths_come_from_the_environment_with_the_servers_prefix_and_from_the_configuration_file_it_names()
    {
        var config = Directory.CreateDirectory(Path.Combine(_folder, "config")).FullName;
        File.WriteAllText(Path.Combine(config, "appsettings.json"), $$"""{ "Paths": { "DataDirectory": {{System.Text.Json.JsonSerializer.Serialize(Path.Combine(_folder, "data"))}} } }""");

        // A prefix of this test's own, so that no other test sees its variables.
        var prefix = $"BDFUTEST{Guid.NewGuid():N}_";
        Environment.SetEnvironmentVariable($"{prefix}Paths__ConfigDirectory", config);
        Environment.SetEnvironmentVariable($"{prefix}Paths__LogDirectory", Path.Combine(_folder, "logs"));
        try
        {
            var configuration = new Microsoft.Extensions.Configuration.ConfigurationManager();
            var environment = new Microsoft.Extensions.Hosting.Internal.HostingEnvironment { EnvironmentName = "Production" };
            var paths = configuration.AddServerConfiguration(environment, prefix);
            Assert.Equal((config, Path.Combine(_folder, "data"), Path.Combine(_folder, "logs")), (paths.ConfigDirectory, paths.DataDirectory, paths.LogDirectory));
            Assert.True(Directory.Exists(paths.DataDirectory));
        }
        finally
        {
            Environment.SetEnvironmentVariable($"{prefix}Paths__ConfigDirectory", null);
            Environment.SetEnvironmentVariable($"{prefix}Paths__LogDirectory", null);
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }
}
