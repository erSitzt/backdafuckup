using System.Threading.RateLimiting;

namespace Backdafuckup.Server.Security;

/// <summary>
/// The limit on sign-in requests per client address (<c>Auth:LoginsPerMinutePerAddress</c>, default 30 a minute); more
/// get 429 "too many requests". A singleton, so that the limiter's timer ends with the server: the limiter that
/// ASP.NET Core's rate limiting middleware builds for endpoint policies is never disposed and its timer keeps the whole
/// application alive, one per server started in a process (the integration tests start hundreds).
/// </summary>
public sealed class LoginAddressLimit : IDisposable
{
    private readonly PartitionedRateLimiter<string> _limiter;

    public LoginAddressLimit(IConfiguration configuration)
    {
        var perMinute = configuration.GetValue("Auth:LoginsPerMinutePerAddress", 30);
        var options = new FixedWindowRateLimiterOptions { PermitLimit = perMinute, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 };

        // The limiter's timer would otherwise carry the context of the request that created it.
        using (ExecutionContext.SuppressFlow())
        {
            _limiter = PartitionedRateLimiter.Create<string, string>(address => RateLimitPartition.GetFixedWindowLimiter(address, _ => options));
        }
    }

    /// <summary>Takes a sign-in request of this client; false if the address has used up its minute.</summary>
    public bool TryAcquire(HttpContext http)
    {
        ArgumentNullException.ThrowIfNull(http);
        using var lease = _limiter.AttemptAcquire(http.Connection.RemoteIpAddress?.ToString() ?? "unknown");
        return lease.IsAcquired;
    }

    public void Dispose() => _limiter.Dispose();
}
