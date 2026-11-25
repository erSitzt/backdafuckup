using System.Text.RegularExpressions;

namespace Backdafuckup.Proxy;

/// <summary>An iSCSI target of a tape library at a portal (one per changer or drive, as iSCSI libraries publish them).</summary>
/// <param name="AtBoot">The proxy logs in to it at boot (node.startup automatic).</param>
public sealed record ProxyTapeIscsiTarget(string Iqn, bool LoggedIn, bool AtBoot);

/// <summary>What connecting or disconnecting did (or, as a dry run, would do), and the portal's targets afterwards.</summary>
public sealed record ProxyTapeIscsiResult(bool Succeeded, IReadOnlyList<string> Output, IReadOnlyList<ProxyTapeIscsiTarget> Targets);

/// <summary>
/// A tape library reached over iSCSI (a virtual tape library, an iSCSI bridge): the proxy logs in to its targets itself,
/// for good (at boot too), so that its changer and drives become ordinary tape devices of the machine; then the server
/// scans the proxy as a tape host. Nothing is done before the admin names the targets; a dry run shows every command.
/// </summary>
public interface ITapeIscsi
{
    Task<IReadOnlyList<ProxyTapeIscsiTarget>> DiscoverAsync(string portal, CancellationToken cancellationToken);

    Task<ProxyTapeIscsiResult> ConnectAsync(string portal, IReadOnlyList<string> targets, bool dryRun, CancellationToken cancellationToken);

    Task<ProxyTapeIscsiResult> DisconnectAsync(string portal, IReadOnlyList<string> targets, bool dryRun, CancellationToken cancellationToken);
}

/// <summary>
/// open-iscsi through <c>iscsiadm</c>: discovery writes the node records (the service may write <c>/etc/iscsi</c>), a
/// connection sets <c>node.startup automatic</c> for exactly these targets and logs in; the boot service is enabled
/// through a transient unit (the service's sandbox keeps <c>/etc/systemd</c> read-only). Disconnecting sets them back to
/// manual and logs out.
/// </summary>
public sealed partial class LinuxTapeIscsi(CommandRunner? run = null, Func<bool>? devicesOpen = null) : ITapeIscsi
{
    private const int SessionExists = 15;
    private const int NoSession = 21;
    private readonly CommandRunner _run = run ?? Commands.RunAsync;

    public async Task<IReadOnlyList<ProxyTapeIscsiTarget>> DiscoverAsync(string portal, CancellationToken cancellationToken)
    {
        portal = Portal(portal);
        var (code, text) = await BoundedAsync(["-m", "discovery", "-t", "sendtargets", "-p", portal, "-o", "new"], IscsiadmInitiator.DiscoveryTimeout, cancellationToken).ConfigureAwait(false);
        if (code != 0)
        {
            throw new InvalidOperationException(code == Commands.NotFound
                ? "iscsiadm is missing: install open-iscsi on this proxy."
                : $"iSCSI discovery at {portal} failed ({code}): {text.Trim()}");
        }

        var iqns = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Where(p => p.Length >= 2 && p[1].StartsWith("iqn.", StringComparison.Ordinal) || p.Length >= 2 && p[1].StartsWith("eui.", StringComparison.Ordinal))
            .Select(p => p[1]).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        return await DescribeAsync(portal, iqns, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ProxyTapeIscsiResult> ConnectAsync(string portal, IReadOnlyList<string> targets, bool dryRun, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(targets);
        portal = Portal(portal);
        var output = new List<string>();
        try
        {
            var known = await DiscoverAsync(portal, cancellationToken).ConfigureAwait(false);
            if (Unknown(known, targets) is { } refusal)
            {
                return new ProxyTapeIscsiResult(false, [$"Refused: {refusal}"], known);
            }

            foreach (var target in targets)
            {
                await StepAsync(output, dryRun, [0], cancellationToken, "iscsiadm", "-m", "node", "-T", target, "-p", portal, "-o", "update", "-n", "node.startup", "-v", "automatic").ConfigureAwait(false);
                await StepAsync(output, dryRun, [0, SessionExists], cancellationToken, "iscsiadm", "-m", "node", "-T", target, "-p", portal, "--login").ConfigureAwait(false);
            }

            // The boot service logs in to the targets set to automatic; enabled once, through a transient unit.
            if (await ServiceAsync(cancellationToken).ConfigureAwait(false) is { } service && !await EnabledAsync(service, cancellationToken).ConfigureAwait(false))
            {
                await StepAsync(output, dryRun, [0], cancellationToken, "systemd-run", "--wait", "--pipe", "--collect", "--quiet", "systemctl", "enable", service).ConfigureAwait(false);
            }

            await StepAsync(output, dryRun, [0, 1], cancellationToken, "udevadm", "settle", "--timeout=20").ConfigureAwait(false);
            if (!dryRun)
            {
                output.Add("Logged in, also at boot. Scan the proxy as a tape host (Tape → Add library) to see the changer and drives.");
            }

            return new ProxyTapeIscsiResult(true, output, dryRun ? known : await DiscoverAsync(portal, cancellationToken).ConfigureAwait(false));
        }
        catch (InvalidOperationException ex)
        {
            output.Add($"Failed: {ex.Message}");
            return new ProxyTapeIscsiResult(false, output, []);
        }
    }

    public async Task<ProxyTapeIscsiResult> DisconnectAsync(string portal, IReadOnlyList<string> targets, bool dryRun, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(targets);
        portal = Portal(portal);
        if (!dryRun && devicesOpen?.Invoke() == true)
        {
            return new ProxyTapeIscsiResult(false, ["Refused: the server has tape devices of this proxy open; disconnect when no tape job, scan or library action runs."], []);
        }

        var output = new List<string>();
        try
        {
            var known = await DiscoverAsync(portal, cancellationToken).ConfigureAwait(false);
            if (Unknown(known, targets) is { } refusal)
            {
                return new ProxyTapeIscsiResult(false, [$"Refused: {refusal}"], known);
            }

            foreach (var target in targets)
            {
                await StepAsync(output, dryRun, [0], cancellationToken, "iscsiadm", "-m", "node", "-T", target, "-p", portal, "-o", "update", "-n", "node.startup", "-v", "manual").ConfigureAwait(false);
                await StepAsync(output, dryRun, [0, NoSession], cancellationToken, "iscsiadm", "-m", "node", "-T", target, "-p", portal, "--logout").ConfigureAwait(false);
            }

            return new ProxyTapeIscsiResult(true, output, dryRun ? known : await DiscoverAsync(portal, cancellationToken).ConfigureAwait(false));
        }
        catch (InvalidOperationException ex)
        {
            output.Add($"Failed: {ex.Message}");
            return new ProxyTapeIscsiResult(false, output, []);
        }
    }

    /// <summary>Why the named targets cannot be used: none named, or one the portal does not list; null: they can.</summary>
    private static string? Unknown(IReadOnlyList<ProxyTapeIscsiTarget> known, IReadOnlyList<string> targets)
    {
        if (targets.Count == 0)
        {
            return "name the targets of the library (its changer and drives).";
        }

        var missing = targets.Where(t => known.All(k => k.Iqn != t)).ToList();
        return missing.Count > 0 ? $"the portal does not list {string.Join(", ", missing)}." : null;
    }

    /// <summary>Each target with whether a session is open and whether it logs in at boot.</summary>
    private async Task<IReadOnlyList<ProxyTapeIscsiTarget>> DescribeAsync(string portal, IReadOnlyList<string> iqns, CancellationToken cancellationToken)
    {
        var (_, sessions) = await _run("iscsiadm", ["-m", "session"], cancellationToken).ConfigureAwait(false);
        var open = SessionLine().Matches(sessions).Select(m => m.Groups["iqn"].Value).ToHashSet(StringComparer.Ordinal);
        var result = new List<ProxyTapeIscsiTarget>();
        foreach (var iqn in iqns)
        {
            var (code, record) = await _run("iscsiadm", ["-m", "node", "-T", iqn, "-p", portal], cancellationToken).ConfigureAwait(false);
            var atBoot = code == 0 && record.Split('\n').Any(l => l.Replace(" ", string.Empty, StringComparison.Ordinal) == "node.startup=automatic");
            result.Add(new ProxyTapeIscsiTarget(iqn, open.Contains(iqn), atBoot));
        }

        return result;
    }

    private async Task StepAsync(List<string> output, bool dryRun, int[] accepted, CancellationToken cancellationToken, string program, params string[] arguments)
    {
        var shown = $"{program} {string.Join(' ', arguments)}";
        if (dryRun)
        {
            output.Add($"would run: {shown}");
            return;
        }

        output.Add($"run: {shown}");
        var (code, text) = await _run(program, arguments, cancellationToken).ConfigureAwait(false);
        if (!accepted.Contains(code))
        {
            throw new InvalidOperationException($"{shown} failed ({code}): {text.Trim()}");
        }
    }

    private async Task<string?> ServiceAsync(CancellationToken cancellationToken)
    {
        foreach (var service in new[] { "open-iscsi.service", "iscsi.service" })
        {
            if ((await _run("systemctl", ["cat", service], cancellationToken).ConfigureAwait(false)).ExitCode == 0)
            {
                return service;
            }
        }

        return null;
    }

    private async Task<bool> EnabledAsync(string service, CancellationToken cancellationToken) =>
        (await _run("systemctl", ["is-enabled", "--quiet", service], cancellationToken).ConfigureAwait(false)).ExitCode == 0;

    private async Task<(int Code, string Output)> BoundedAsync(string[] arguments, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        try
        {
            return await _run("iscsiadm", arguments, limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (-1, $"no answer within {timeout.TotalSeconds:0} s (is {arguments[^3]} reachable from this proxy on its iSCSI port?)");
        }
    }

    /// <summary>The portal as address:port (3260 when none is given); refused when it holds anything but an address.</summary>
    internal static string Portal(string portal)
    {
        var value = (portal ?? string.Empty).Trim();
        if (!PortalPattern().IsMatch(value))
        {
            throw new InvalidOperationException($"'{value}' is no iSCSI portal (an address, or address:port).");
        }

        return value.Contains(':', StringComparison.Ordinal) ? value : value + ":3260";
    }

    [GeneratedRegex(@"^[A-Za-z0-9.\-]+(:\d{1,5})?$")]
    private static partial Regex PortalPattern();

    [GeneratedRegex(@"^\S+: \[\d+\] \S+ (?<iqn>\S+)", RegexOptions.Multiline)]
    private static partial Regex SessionLine();
}

/// <summary>On Windows the agent does not connect iSCSI libraries yet: the admin uses the iSCSI initiator (persistent targets).</summary>
public sealed class UnsupportedTapeIscsi : ITapeIscsi
{
    private const string Why = "this proxy's agent connects iSCSI tape libraries only on Linux so far; on Windows, connect the library's targets as favorites in the iSCSI initiator, then scan the proxy as a tape host.";

    public Task<IReadOnlyList<ProxyTapeIscsiTarget>> DiscoverAsync(string portal, CancellationToken cancellationToken) => throw new InvalidOperationException(Why);

    public Task<ProxyTapeIscsiResult> ConnectAsync(string portal, IReadOnlyList<string> targets, bool dryRun, CancellationToken cancellationToken) =>
        Task.FromResult(new ProxyTapeIscsiResult(false, [$"Refused: {Why}"], []));

    public Task<ProxyTapeIscsiResult> DisconnectAsync(string portal, IReadOnlyList<string> targets, bool dryRun, CancellationToken cancellationToken) =>
        Task.FromResult(new ProxyTapeIscsiResult(false, [$"Refused: {Why}"], []));
}
