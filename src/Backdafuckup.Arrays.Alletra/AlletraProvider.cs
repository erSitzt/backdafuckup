using System.Globalization;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;
using Backdafuckup.Core.Arrays;
using Backdafuckup.Core.Tls;

namespace Backdafuckup.Arrays.Alletra;

/// <summary>HPE Alletra Storage MP (and other arrays with WSAPI v3) through its public REST API.</summary>
/// <param name="retryDelays">Pauses between tries while the array is busy (null: about 90 s in all; tests pass zeros).</param>
public sealed class AlletraProvider(
    Func<ArrayConnectionSettings, HttpMessageHandler>? handlerFactory = null, TimeSpan? taskTimeout = null, IReadOnlyList<TimeSpan>? retryDelays = null) : IStorageArrayProvider
{
    public const string ProviderKind = "AlletraMp";

    public string Kind => ProviderKind;

    public StorageArrayType Type { get; } = new(
        ProviderKind, "HPE Alletra Storage MP B10000", "HPE", 443, "WSAPI", "WSAPI user",
        "A user with the role edit in the domain that holds the volumes is enough.",
        ["XCP-ng LVM storage over iSCSI or Fibre Channel", "vSphere VMFS 6 datastores"]);

    public async Task<ArrayInfo> TestConnectionAsync(ArrayConnectionSettings settings, CancellationToken cancellationToken)
    {
        await using var session = await OpenAsync(settings, cancellationToken).ConfigureAwait(false);
        return session.Info;
    }

    public async Task<IStorageArraySession> OpenAsync(ArrayConnectionSettings settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var client = new AlletraClient(Handler(settings), settings.Address, settings.Port, settings.UserName, settings.Password, taskTimeout, retryDelays);
        try
        {
            await client.LoginAsync(cancellationToken).ConfigureAwait(false);
            var info = await InfoAsync(client, cancellationToken).ConfigureAwait(false);
            return new AlletraSession(client, settings, info);
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private HttpMessageHandler Handler(ArrayConnectionSettings settings)
    {
        if (handlerFactory is not null)
        {
            return handlerFactory(settings);
        }

        return new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(20),
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = CertificatePinning.CreateValidator(settings.TrustMode, settings.PinnedSpkiSha256),
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            },
        };
    }

    /// <summary>The array's facts from <c>/server/info</c> and <c>/api/v3/systems</c> (name, model, serial, WWN, OS, licences).</summary>
    private static async Task<ArrayInfo> InfoAsync(AlletraClient client, CancellationToken cancellationToken)
    {
        var server = await client.GetAsync("server/info", cancellationToken).ConfigureAwait(false);
        var system = AlletraClient.Members(await client.GetAsync("api/v3/systems", cancellationToken).ConfigureAwait(false)).FirstOrDefault();
        var licenses = new List<ArrayLicense>();
        foreach (var feature in system?["licenses"]?["consolidatedFeatures"] as JsonArray ?? [])
        {
            var name = feature is JsonValue plain && plain.TryGetValue<string>(out var text) ? text
                : AlletraClient.Text(feature?["name"]) ?? AlletraClient.Text(feature?["displayName"]) ?? AlletraClient.Text(feature?["feature"]);
            if (name is null)
            {
                continue;
            }

            // The B10000 (OS 10.5) gives {"ms": …, "tz": "+0100"}; other versions a date text.
            var expiresMs = AlletraClient.Long(feature?["expiration"]?["ms"]);
            var expires = AlletraClient.Text(feature?["expiryDate"]) ?? AlletraClient.Text(feature?["expiration"]) ?? AlletraClient.Text(feature?["expires"]);
            licenses.Add(new ArrayLicense(name, expiresMs is { } ms ? DateTimeOffset.FromUnixTimeMilliseconds(ms)
                : DateTimeOffset.TryParse(expires, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var when) ? when : null));
        }

        // In minutes: a B10000 (OS 10.5) says 15 here and sessionTimeout 15 in its WSAPI 1.x configuration (minutes).
        var timeout = server?["timeout"] is JsonValue t && t.TryGetValue<int>(out var minutes) && minutes > 0 ? TimeSpan.FromMinutes(minutes) : (TimeSpan?)null;
        return new ArrayInfo(
            AlletraClient.Text(server?["systemName"]) ?? AlletraClient.Text(system?["name"]) ?? client.Endpoint,
            AlletraClient.Text(server?["systemModel"]) ?? AlletraClient.Text(server?["hwmodel"]) ?? "HPE Alletra",
            AlletraClient.Text(server?["systemSerial"]) ?? string.Empty,
            AlletraClient.Text(server?["systemWwn"]) ?? AlletraClient.Text(system?["systemWWN"]) ?? string.Empty,
            AlletraClient.Text(system?["version"]?["display"]) ?? AlletraClient.Text(server?["osVersion"]?["display"]) ?? AlletraClient.Text(server?["osVersion"]) ?? string.Empty,
            "WSAPI v3",
            licenses,
            client.Privileges,
            timeout);
    }
}
