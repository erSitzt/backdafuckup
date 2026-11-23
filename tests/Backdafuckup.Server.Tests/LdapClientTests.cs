using System.Formats.Asn1;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Backdafuckup.Contracts;
using Backdafuckup.Server.Ldap;
using Backdafuckup.Server.Security;
using Microsoft.Extensions.Logging.Abstractions;

namespace Backdafuckup.Server.Tests;

/// <summary>The LDAP client and the directory sign-in over it, against a small LDAP server over TLS (spec 2026-11-22-2200, phase D).</summary>
public sealed class LdapClientTests
{
    private const string Ops = "CN=bdfu-Operators,OU=Groups,DC=corp,DC=example";
    private const string Nested = "CN=Team,OU=Groups,DC=corp,DC=example";
    private static readonly Guid OlafGuid = Guid.Parse("8a3c2f1e-5b6d-4e7f-9a0b-1c2d3e4f5a6b");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static AdSettings Settings(FakeLdapServer server, bool pin = true, bool startTls = false) => new()
    {
        Enabled = true, Domain = "corp.example", Controllers = [$"127.0.0.1:{server.Port}"], StartTls = startTls,
        RoleGroups = new Dictionary<string, string> { [UserRoles.Operator] = Ops }, PinnedKeys = pin ? [server.KeySha256] : [],
    };

    [Fact]
    public async Task A_user_binds_over_ldaps_with_a_pinned_key_and_gets_the_groups_it_is_in_nested_included()
    {
        await using var server = FakeLdapServer.Start(startTls: false);
        var client = new LdapDirectoryClient(NullLogger<LdapDirectoryClient>.Instance);
        var user = await client.SignInAsync(Settings(server), @"CORP\olaf", "olaf-password", Ct);
        Assert.Equal((OlafGuid, "olaf", "Olaf Operator", false), (user.ObjectGuid, user.SamAccountName, user.DisplayName, user.Disabled));
        Assert.Equal([Ops], user.Groups);
        Assert.Equal(@"CORP\olaf", Assert.Single(server.Binds));
        Assert.Contains(server.Filters, f => f.Contains("1.2.840.113556.1.4.1941", StringComparison.Ordinal) && f.Contains("CN=olaf,OU=Users", StringComparison.Ordinal));

        // A bare name binds with the domain; the user is found by its sAMAccountName or UPN.
        await client.SignInAsync(Settings(server), "olaf", "olaf-password", Ct);
        Assert.Equal("olaf@corp.example", server.Binds[^1]);
    }

    [Fact]
    public async Task Without_the_pin_an_untrusted_certificate_is_refused_and_its_key_named()
    {
        await using var server = FakeLdapServer.Start(startTls: false);
        var client = new LdapDirectoryClient(NullLogger<LdapDirectoryClient>.Instance);
        var failed = await Assert.ThrowsAsync<DirectoryException>(() => client.SignInAsync(Settings(server, pin: false), "olaf", "olaf-password", Ct));
        Assert.Equal(DirectoryFailure.Unreachable, failed.Failure);
        Assert.Contains($"is not trusted by this server and not pinned; pin its key {server.KeySha256}", failed.Message, StringComparison.Ordinal);
        Assert.Empty(server.Binds);
    }

    [Fact]
    public async Task A_wrong_password_and_a_disabled_account_are_told_apart_only_by_the_account_state()
    {
        await using var server = FakeLdapServer.Start(startTls: false);
        var client = new LdapDirectoryClient(NullLogger<LdapDirectoryClient>.Instance);
        var wrong = await Assert.ThrowsAsync<DirectoryException>(() => client.SignInAsync(Settings(server), "olaf", "wrong", Ct));
        Assert.Equal((DirectoryFailure.Credentials, "Invalid user name or password."), (wrong.Failure, wrong.Message));
        var unknown = await Assert.ThrowsAsync<DirectoryException>(() => client.SignInAsync(Settings(server), "nobody", "whatever", Ct));
        Assert.Equal(wrong.Message, unknown.Message);
        var disabled = await Assert.ThrowsAsync<DirectoryException>(() => client.SignInAsync(Settings(server), "dis", "dis-password", Ct));
        Assert.Equal((DirectoryFailure.Account, "The directory account dis@corp.example is disabled."), (disabled.Failure, disabled.Message));
    }

    [Fact]
    public async Task StartTls_encrypts_before_the_bind_and_the_first_controller_that_answers_is_used()
    {
        await using var server = FakeLdapServer.Start(startTls: true);
        var client = new LdapDirectoryClient(NullLogger<LdapDirectoryClient>.Instance);
        using var closed = new TcpListener(IPAddress.Loopback, 0);
        closed.Start();
        var deadPort = ((IPEndPoint)closed.LocalEndpoint).Port;
        closed.Stop();
        var settings = Settings(server, startTls: true) with { Controllers = [$"127.0.0.1:{deadPort}", $"127.0.0.1:{server.Port}"] };
        var user = await client.SignInAsync(settings, "olaf@corp.example", "olaf-password", Ct);
        Assert.Equal("olaf", user.SamAccountName);
        Assert.True(server.StartedTls);

        var none = await Assert.ThrowsAsync<DirectoryException>(() => client.SignInAsync(settings with { Controllers = [$"127.0.0.1:{deadPort}"] }, "olaf", "olaf-password", Ct));
        Assert.Contains($"127.0.0.1:{deadPort}: ", none.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_test_shows_each_certificate_signs_in_and_resolves_the_groups()
    {
        await using var server = FakeLdapServer.Start(startTls: false);
        var client = new LdapDirectoryClient(NullLogger<LdapDirectoryClient>.Instance);
        var unpinned = await client.TestAsync(Settings(server, pin: false), "olaf", "olaf-password", Ct);
        Assert.False(unpinned.Ok);
        var certificate = Assert.Single(unpinned.Certificates);
        Assert.Equal((server.KeySha256, false, false, "CN=dc1.corp.example"), (certificate.KeySha256, certificate.Trusted, certificate.Pinned, certificate.Subject));

        var result = await client.TestAsync(Settings(server) with { RoleGroups = new() { [UserRoles.Operator] = Ops, [UserRoles.ReadOnly] = "CN=Missing,DC=corp,DC=example" } },
            "olaf", "olaf-password", Ct);
        Assert.Contains($"Group {Ops}: found.", result.Lines);
        Assert.Contains("Group CN=Missing,DC=corp,DC=example: not found.", result.Lines);
        Assert.Contains(result.Lines, l => l.StartsWith("olaf is in " + Ops + ": role Operator", StringComparison.Ordinal));
        Assert.False(result.Ok);
    }

    [Fact]
    public void Filters_are_encoded_as_rfc_4511_says()
    {
        var writer = new AsnWriter(AsnEncodingRules.BER);
        typeof(LdapFilter).GetMethod("Write", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(LdapFilter.And(LdapFilter.Equal("cn", "x"), LdapFilter.Present("mail")), [writer]);
        // and [0] { equalityMatch [3] { "cn" "x" } present [7] "mail" }
        Assert.Equal("a00fa3070402636e040178870" + "46d61696c", Convert.ToHexStringLower(writer.Encode()));
        Assert.Equal(("u@corp.example", "u", "u@corp.example"), LdapDirectoryClient.Names("u", "corp.example"));
        Assert.Equal((@"CORP\u", "u", null), LdapDirectoryClient.Names(@"CORP\u", "corp.example"));
        Assert.Equal(("u@other.example", "u", "u@other.example"), LdapDirectoryClient.Names("u@other.example", "corp.example"));
    }

    /// <summary>
    /// An LDAP server for the tests: TLS from the start or after StartTLS, with a self-signed certificate (CN=dc1.corp.example,
    /// so neither its issuer nor its name fit 127.0.0.1); simple binds against fixed passwords, answering like AD (data 52e,
    /// data 533); searches answered from the filter: a user by name or GUID, groups by LDAP_MATCHING_RULE_IN_CHAIN, a group by its DN.
    /// </summary>
    private sealed class FakeLdapServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly X509Certificate2 _certificate;
        private readonly bool _startTls;
        private readonly CancellationTokenSource _stop = new();
        private readonly Dictionary<string, string> _passwords = new(StringComparer.OrdinalIgnoreCase)
        {
            [@"CORP\olaf"] = "olaf-password", ["olaf@corp.example"] = "olaf-password", ["dis@corp.example"] = "dis-password",
        };

        private Task? _accepting;

        private FakeLdapServer(bool startTls)
        {
            _startTls = startTls;
            using var key = RSA.Create(2048);
            var request = new CertificateRequest("CN=dc1.corp.example", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
            var builder = new SubjectAlternativeNameBuilder();
            builder.AddDnsName("dc1.corp.example");
            request.CertificateExtensions.Add(builder.Build());
            using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
            _certificate = X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null);
            KeySha256 = LdapDirectoryClient.KeySha256(_certificate);
        }

        public int Port { get; private set; }

        public string KeySha256 { get; }

        public List<string> Binds { get; } = [];

        public List<string> Filters { get; } = [];

        public bool StartedTls { get; private set; }

        public static FakeLdapServer Start(bool startTls)
        {
            var server = new FakeLdapServer(startTls);
            server._listener.Start();
            server.Port = ((IPEndPoint)server._listener.LocalEndpoint).Port;
            server._accepting = server.AcceptAsync();
            return server;
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            try
            {
                await _accepting!;
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
            }

            _certificate.Dispose();
            _stop.Dispose();
        }

        private async Task AcceptAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                var tcp = await _listener.AcceptTcpClientAsync(_stop.Token);
                _ = Task.Run(async () =>
                {
                    using (tcp)
                    {
                        try
                        {
                            await ServeAsync(tcp.GetStream());
                        }
                        catch (Exception ex) when (ex is IOException or System.Security.Authentication.AuthenticationException or OperationCanceledException or ObjectDisposedException or EndOfStreamException)
                        {
                        }
                    }
                });
            }
        }

        private async Task ServeAsync(Stream plain)
        {
            if (_startTls)
            {
                var (id, tag, _) = Parse(await ReadAsync(plain));
                Assert.Equal(23, tag);
                StartedTls = true;
                await WriteAsync(plain, id, Result(24, 0, string.Empty));
            }

            await using var tls = new SslStream(plain);
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = _certificate }, _stop.Token);
            while (true)
            {
                var (id, tag, op) = Parse(await ReadAsync(tls));
                switch (tag)
                {
                    case 0:
                        {
                            var bind = new AsnReader(op, AsnEncodingRules.BER).ReadSequence(new Asn1Tag(TagClass.Application, 0, true));
                            bind.ReadInteger();
                            var name = Encoding.UTF8.GetString(bind.ReadOctetString());
                            var password = Encoding.UTF8.GetString(bind.ReadOctetString(new Asn1Tag(TagClass.ContextSpecific, 0)));
                            lock (Binds)
                            {
                                Binds.Add(name);
                            }

                            var ok = _passwords.TryGetValue(name, out var expected) && expected == password;
                            var data = name.StartsWith("dis", StringComparison.OrdinalIgnoreCase) && ok ? "533" : "52e";
                            await WriteAsync(tls, id, ok && data != "533"
                                ? Result(1, 0, string.Empty)
                                : Result(1, 49, $"80090308: LdapErr: DSID-0C09041C, comment: AcceptSecurityContext error, data {data}, v4563"));
                            break;
                        }

                    case 3:
                        {
                            var search = new AsnReader(op, AsnEncodingRules.BER).ReadSequence(new Asn1Tag(TagClass.Application, 3, true));
                            var baseDn = Encoding.UTF8.GetString(search.ReadOctetString());
                            var scope = search.ReadEnumeratedBytes().Span[0];
                            search.ReadEnumeratedBytes();
                            search.ReadInteger();
                            search.ReadInteger();
                            search.ReadBoolean();
                            var filter = Encoding.Latin1.GetString(search.ReadEncodedValue().Span);
                            lock (Filters)
                            {
                                Filters.Add(filter);
                            }

                            if (filter.Contains("1.2.840.113556.1.4.1941", StringComparison.Ordinal) && filter.Contains("CN=olaf,", StringComparison.Ordinal))
                            {
                                // Olaf is in Team, which is in the operators' group: both match the chain, only the operators are asked for.
                                await WriteAsync(tls, id, Entry(Ops, []));
                            }
                            else if (scope == 0)
                            {
                                if (baseDn is Ops or Nested)
                                {
                                    await WriteAsync(tls, id, Entry(baseDn, []));
                                }
                            }
                            else if (filter.Contains("olaf", StringComparison.Ordinal))
                            {
                                await WriteAsync(tls, id, Entry("CN=olaf,OU=Users,DC=corp,DC=example", new()
                                {
                                    ["objectGUID"] = OlafGuid.ToByteArray(), ["sAMAccountName"] = "olaf"u8.ToArray(), ["userPrincipalName"] = "olaf@corp.example"u8.ToArray(),
                                    ["displayName"] = "Olaf Operator"u8.ToArray(), ["userAccountControl"] = "512"u8.ToArray(),
                                }));
                            }

                            await WriteAsync(tls, id, Result(5, 0, string.Empty));
                            break;
                        }

                    case 2:
                        return;
                    default:
                        throw new InvalidDataException($"operation {tag}");
                }
            }
        }

        private static (int Id, int Tag, ReadOnlyMemory<byte> Operation) Parse(byte[] message)
        {
            var reader = new AsnReader(message, AsnEncodingRules.BER).ReadSequence();
            var id = (int)reader.ReadInteger();
            var tag = reader.PeekTag().TagValue;
            return (id, tag, reader.ReadEncodedValue());
        }

        private static async Task<byte[]> ReadAsync(Stream stream)
        {
            var head = new byte[2];
            await stream.ReadExactlyAsync(head);
            var lengthBytes = head[1] < 0x80 ? [] : new byte[head[1] & 0x7f];
            await stream.ReadExactlyAsync(lengthBytes);
            var length = head[1] < 0x80 ? head[1] : lengthBytes.Aggregate(0, (n, b) => (n << 8) | b);
            var message = new byte[2 + lengthBytes.Length + length];
            head.CopyTo(message, 0);
            lengthBytes.CopyTo(message, 2);
            await stream.ReadExactlyAsync(message.AsMemory(2 + lengthBytes.Length));
            return message;
        }

        private static async Task WriteAsync(Stream stream, int id, AsnWriter operation)
        {
            var message = new AsnWriter(AsnEncodingRules.BER);
            using (message.PushSequence())
            {
                message.WriteInteger(id);
                message.WriteEncodedValue(operation.Encode());
            }

            await stream.WriteAsync(message.Encode());
            await stream.FlushAsync();
        }

        private static AsnWriter Result(int tag, int code, string diagnostic)
        {
            var writer = new AsnWriter(AsnEncodingRules.BER);
            using (writer.PushSequence(new Asn1Tag(TagClass.Application, tag, true)))
            {
                writer.WriteEnumeratedValue((ResultCode)code);
                writer.WriteOctetString([]);
                writer.WriteOctetString(Encoding.UTF8.GetBytes(diagnostic));
            }

            return writer;
        }

        private static AsnWriter Entry(string dn, Dictionary<string, byte[]> attributes)
        {
            var writer = new AsnWriter(AsnEncodingRules.BER);
            using (writer.PushSequence(new Asn1Tag(TagClass.Application, 4, true)))
            {
                writer.WriteOctetString(Encoding.UTF8.GetBytes(dn));
                using (writer.PushSequence())
                {
                    foreach (var (name, value) in attributes)
                    {
                        using (writer.PushSequence())
                        {
                            writer.WriteOctetString(Encoding.UTF8.GetBytes(name));
                            using (writer.PushSetOf())
                            {
                                writer.WriteOctetString(value);
                            }
                        }
                    }
                }
            }

            return writer;
        }

        private enum ResultCode
        {
        }
    }
}
