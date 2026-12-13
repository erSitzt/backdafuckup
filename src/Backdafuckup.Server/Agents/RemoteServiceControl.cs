using Backdafuckup.Smb;

namespace Backdafuckup.Server.Agents;

/// <summary>The service steps of a push installation over SMB/SCM: start and watch, stop, remove.</summary>
internal static class RemoteServiceControl
{
    /// <summary>Starts the service and watches it: true if it keeps running for <paramref name="stable"/>.</summary>
    public static (bool Running, string Status) StartAndWatch(IRemoteServices services, string name, TimeSpan stable, TimeSpan poll, CancellationToken cancellationToken)
    {
        try
        {
            services.Start(name);
        }
        catch (ScmException ex)
        {
            return (false, ex.Message);
        }

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var runningSince = TimeSpan.MinValue;
        while (watch.Elapsed < stable + TimeSpan.FromSeconds(20))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var status = services.Query(name);
            if (status is null || status.CurrentState == ServiceStatus.Stopped)
            {
                return (false, status is null ? "the service disappeared" : $"stopped with exit code {status.Win32ExitCode}/{status.ServiceSpecificExitCode}");
            }

            if (status.CurrentState == ServiceStatus.Running)
            {
                if (runningSince == TimeSpan.MinValue)
                {
                    runningSince = watch.Elapsed;
                }
                else if (watch.Elapsed - runningSince >= stable)
                {
                    return (true, status.StateName);
                }
            }

            Thread.Sleep(poll);
        }

        return (false, "did not reach a stable running state");
    }

    /// <summary>Stops the service if it runs and waits until it stopped.</summary>
    public static void Stop(IRemoteServices services, string name, TimeSpan poll, CancellationToken cancellationToken)
    {
        if (services.Query(name) is { CurrentState: not ServiceStatus.Stopped })
        {
            services.Stop(name);
            WaitUntil(() => services.Query(name) is null or { CurrentState: ServiceStatus.Stopped }, poll, cancellationToken);
        }
    }

    /// <summary>Stops and deletes the service.</summary>
    public static void Remove(IRemoteServices services, string name, TimeSpan poll, CancellationToken cancellationToken)
    {
        Stop(services, name, poll, cancellationToken);
        if (services.Query(name) is not null)
        {
            services.Delete(name);
            WaitUntil(() => services.Query(name) is null, poll, cancellationToken);
        }
    }

    private static void WaitUntil(Func<bool> condition, TimeSpan poll, CancellationToken cancellationToken)
    {
        for (var i = 0; i < 30 && !condition(); i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Thread.Sleep(poll);
        }
    }
}
