using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using Backdafuckup.Contracts;

namespace Backdafuckup.Server.Tests;

/// <summary>
/// A stopped server leaves nothing running that keeps it in memory. Each of these tests starts a server; if a timer or
/// listener of a stopped server stays alive, the test process grows by a whole server per test (once 11 GB for one run).
/// </summary>
public sealed partial class ApiIntegrationTests
{
    [Fact]
    public async Task A_stopped_server_can_be_collected()
    {
        var server = await SignInAndStopAsync();

        for (var i = 0; i < 20 && server.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            await Task.Delay(50, Ct);
        }

        Assert.False(server.IsAlive, "the stopped server's services are still referenced: something it started outlives it");
    }

    /// <summary>A sign-in, so that the limit on sign-ins per address exists, then the server stops.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private async Task<WeakReference> SignInAndStopAsync()
    {
        using (var client = NewClient())
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/auth/login", new LoginRequestDto("nobody", "not the password"), Ct)).StatusCode);
        }

        var services = new WeakReference(_factory!.Services);
        await _factory.DisposeAsync();
        _factory = null;
        return services;
    }
}
