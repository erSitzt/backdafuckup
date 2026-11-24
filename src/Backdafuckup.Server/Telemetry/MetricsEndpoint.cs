namespace Backdafuckup.Server.Telemetry;

/// <summary>The Prometheus scrape endpoint.</summary>
public static class MetricsEndpoint
{
    public const string Path = "/metrics";

    /// <summary>Users with a global role (Read-only and above), their full API tokens, and metrics-only API tokens; roles on object groups alone do not read the metrics (they name every VM).</summary>
    public const string Policy = "Metrics";
}
