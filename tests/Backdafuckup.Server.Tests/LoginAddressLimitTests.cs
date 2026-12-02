using System.Net;
using Backdafuckup.Server.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;

namespace Backdafuckup.Server.Tests;

/// <summary>Sign-in requests per client address and minute (<c>Auth:LoginsPerMinutePerAddress</c>).</summary>
public sealed class LoginAddressLimitTests
{
    [Fact]
    public void An_address_gets_its_sign_ins_per_minute_and_other_addresses_their_own()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Auth:LoginsPerMinutePerAddress"] = "2" }).Build();
        using var limit = new LoginAddressLimit(configuration);

        Assert.True(limit.TryAcquire(From("192.0.2.10")));
        Assert.True(limit.TryAcquire(From("192.0.2.10")));
        Assert.False(limit.TryAcquire(From("192.0.2.10")));
        Assert.True(limit.TryAcquire(From("192.0.2.11")));
    }

    private static DefaultHttpContext From(string address) => new() { Connection = { RemoteIpAddress = IPAddress.Parse(address) } };
}
