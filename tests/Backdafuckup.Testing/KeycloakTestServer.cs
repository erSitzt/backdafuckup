using System.Text;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;

namespace Backdafuckup.Testing;

/// <summary>
/// A Keycloak (Apache-2.0) in a container with the realm <c>bdfu</c>: a confidential client <c>backdafuckup</c> (code flow,
/// PKCE, redirects to https://localhost/*) whose tokens carry the user's groups in the claim <c>groups</c>; the user
/// <c>olga</c> in the group <c>bdfu-operators</c>, <c>nora</c> in none.
/// </summary>
public sealed class KeycloakTestServer : IAsyncDisposable
{
    public const string Image = "quay.io/keycloak/keycloak:26.0.7";

    public const string ClientId = "backdafuckup";

    public const string ClientSecret = "test-secret";

    private const string Realm = """
        {
          "realm": "bdfu", "enabled": true, "sslRequired": "none",
          "groups": [ { "name": "bdfu-operators" }, { "name": "bdfu-admins" }, { "name": "bdfu-sql-publishers" } ],
          "clients": [ {
            "clientId": "backdafuckup", "enabled": true, "protocol": "openid-connect", "publicClient": false, "secret": "test-secret",
            "standardFlowEnabled": true, "directAccessGrantsEnabled": false, "redirectUris": [ "https://localhost/*" ], "webOrigins": [],
            "attributes": { "pkce.code.challenge.method": "S256" },
            "protocolMappers": [ {
              "name": "groups", "protocol": "openid-connect", "protocolMapper": "oidc-group-membership-mapper",
              "config": { "claim.name": "groups", "full.path": "false", "id.token.claim": "true", "access.token.claim": "true", "userinfo.token.claim": "true" }
            } ]
          } ],
          "users": [
            { "username": "olga", "enabled": true, "email": "olga@example.test", "emailVerified": true, "firstName": "Olga", "lastName": "Operator",
              "credentials": [ { "type": "password", "value": "olga-password", "temporary": false } ], "groups": [ "/bdfu-operators" ] },
            { "username": "nora", "enabled": true, "email": "nora@example.test", "emailVerified": true, "firstName": "Nora", "lastName": "Nobody",
              "credentials": [ { "type": "password", "value": "nora-password", "temporary": false } ] },
            { "username": "pia", "enabled": true, "email": "pia@example.test", "emailVerified": true, "firstName": "Pia", "lastName": "Publisher",
              "credentials": [ { "type": "password", "value": "pia-password", "temporary": false } ], "groups": [ "/bdfu-sql-publishers" ] }
          ]
        }
        """;

    private readonly IContainer _container;

    private KeycloakTestServer(IContainer container)
    {
        _container = container;
    }

    /// <summary>The realm's issuer, which is also the authority to configure.</summary>
    public string Authority => $"http://{_container.Hostname}:{_container.GetMappedPublicPort(8080)}/realms/bdfu";

    public static async Task<KeycloakTestServer> StartAsync(CancellationToken cancellationToken)
    {
        var container = new ContainerBuilder(Image)
            .WithPortBinding(8080, true)
            .WithResourceMapping(Encoding.UTF8.GetBytes(Realm), "/opt/keycloak/data/import/bdfu-realm.json")
            .WithCommand("start-dev", "--import-realm", "--http-port=8080")
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(8080).ForPath("/realms/bdfu/.well-known/openid-configuration")))
            .Build();
        await container.StartAsync(cancellationToken);
        return new KeycloakTestServer(container);
    }

    public ValueTask DisposeAsync() => _container.DisposeAsync();
}
