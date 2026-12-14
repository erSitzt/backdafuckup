using System.Globalization;
using System.Net;
using System.Net.Sockets;
using DiskAccessLibrary;
using ISCSI.Server;

namespace Backdafuckup.Proxy.HyperV;

/// <summary>
/// The loopback iSCSI target of an instant recovery on a Hyper-V host (the same libraries and approach as the guest
/// agent's publishing): listens on 127.0.0.1, serves the instant disks as LUN 0, 1, …, gives each a serial number by which
/// the host finds it, and lets only the host's own iSCSI initiator log in. After a restart of the agent it listens on the
/// same port again, so that the initiator's sessions reconnect and the VM's disk I/O goes on.
/// </summary>
public sealed class InstantTarget : IDisposable
{
    private readonly ISCSIServer _server = new();

    public InstantTarget(string targetName, IReadOnlyList<Disk> disks, string serialPrefix, int port, Func<IPEndPoint, string, bool> authorize, Action<string> log)
    {
        ArgumentNullException.ThrowIfNull(disks);
        ArgumentNullException.ThrowIfNull(authorize);
        ArgumentNullException.ThrowIfNull(log);
        TargetName = targetName;
        SerialPrefix = serialPrefix;
        var target = new ISCSITarget(targetName, [.. disks]);
        target.OnAuthorizationRequest += (_, e) =>
        {
            e.Accept = authorize(e.InitiatorEndPoint, e.InitiatorName);
            if (!e.Accept)
            {
                log($"Refused an iSCSI login to {targetName} from {e.InitiatorName} at {e.InitiatorEndPoint}: only this host's iSCSI initiator may log in.");
            }
        };
        target.OnUnitSerialNumberInquiry += (_, e) => e.Page.ProductSerialNumber = Serial(serialPrefix, e.LUN);
        _server.AddTarget(target);
        _server.OnLogEntry += (_, e) =>
        {
            if (e.Severity <= ISCSI.Logging.Severity.Error)
            {
                log($"iSCSI target {targetName}: {e.Message}");
            }
        };
        Port = port > 0 ? port : FreePort();
        _server.Start(new IPEndPoint(IPAddress.Loopback, Port));
    }

    public string TargetName { get; }

    public string SerialPrefix { get; }

    public int Port { get; }

    /// <summary>The serial number of LUN <paramref name="lun"/>, e.g. BDFUIR1A2B3C4D-0.</summary>
    public static string Serial(string prefix, int lun) => prefix + "-" + lun.ToString(CultureInfo.InvariantCulture);

    private static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    public void Dispose() => _server.Stop();
}
