namespace Backdafuckup.Proxy.Tests;

/// <summary>An iSCSI tape library connected by the proxy itself: targets listed, commands shown first, logged in also at boot.</summary>
public sealed class TapeIscsiTests
{
    private const string Changer = "iqn.2025-01.example.vtl:lib2.changer";
    private const string Drive = "iqn.2025-01.example.vtl:lib2.drive1";
    private const string Other = "iqn.2025-01.example.vtl:lib1.changer";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A small open-iscsi: discovery lists three targets, sessions and node.startup follow the calls.</summary>
    private sealed class FakeIscsi
    {
        public List<string> Calls { get; } = [];

        public HashSet<string> Sessions { get; } = [Other];

        public HashSet<string> AtBoot { get; } = [];

        public bool ServiceEnabled { get; set; }

        public Task<(int ExitCode, string Output)> RunAsync(string program, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
        {
            var line = $"{program} {string.Join(' ', arguments)}";
            Calls.Add(line);
            var target = arguments.SkipWhile(a => a != "-T").Skip(1).FirstOrDefault();
            (int, string) answer = line switch
            {
                _ when line.StartsWith("iscsiadm -m discovery", StringComparison.Ordinal) =>
                    (0, $"192.0.2.10:3260,1 {Other}\n192.0.2.10:3260,1 {Changer}\n192.0.2.10:3260,1 {Drive}\n"),
                "iscsiadm -m session" => (0, string.Join('\n', Sessions.Select((s, i) => $"tcp: [{i + 1}] 192.0.2.10:3260,1 {s} (non-flash)"))),
                _ when line.EndsWith("--login", StringComparison.Ordinal) => Sessions.Add(target!) ? (0, "Login successful.") : (15, "session exists"),
                _ when line.EndsWith("--logout", StringComparison.Ordinal) => Sessions.Remove(target!) ? (0, "Logout successful.") : (21, "no session"),
                _ when line.Contains("node.startup -v automatic", StringComparison.Ordinal) => AtBoot.Add(target!) ? (0, string.Empty) : (0, string.Empty),
                _ when line.Contains("node.startup -v manual", StringComparison.Ordinal) => AtBoot.Remove(target!) ? (0, string.Empty) : (0, string.Empty),
                _ when line.StartsWith("iscsiadm -m node -T", StringComparison.Ordinal) => (0, $"node.name = {target}\nnode.startup = {(AtBoot.Contains(target!) ? "automatic" : "manual")}\n"),
                "systemctl cat open-iscsi.service" => (0, "[Unit]"),
                "systemctl is-enabled --quiet open-iscsi.service" => (ServiceEnabled ? 0 : 1, string.Empty),
                _ when line.StartsWith("systemd-run", StringComparison.Ordinal) => Enable(),
                _ => (0, string.Empty),
            };
            return Task.FromResult(answer);
        }

        private (int, string) Enable()
        {
            ServiceEnabled = true;
            return (0, string.Empty);
        }
    }

    [Fact]
    public async Task The_portal_lists_its_targets_with_session_and_boot_state()
    {
        var iscsi = new FakeIscsi();
        var targets = await new LinuxTapeIscsi(iscsi.RunAsync).DiscoverAsync("192.0.2.10", Ct);

        Assert.Equal([(Other, true, false), (Changer, false, false), (Drive, false, false)], targets.Select(t => (t.Iqn, t.LoggedIn, t.AtBoot)).ToArray());
        Assert.Contains("iscsiadm -m discovery -t sendtargets -p 192.0.2.10:3260 -o new", iscsi.Calls);
    }

    [Fact]
    public async Task Connecting_shows_the_commands_first_then_logs_in_also_at_boot_and_enables_the_boot_service()
    {
        var iscsi = new FakeIscsi();
        var tapeIscsi = new LinuxTapeIscsi(iscsi.RunAsync);

        // The dry run changes nothing and names every command.
        var dry = await tapeIscsi.ConnectAsync("192.0.2.10:3260", [Changer, Drive], dryRun: true, Ct);
        Assert.True(dry.Succeeded);
        Assert.Contains($"would run: iscsiadm -m node -T {Changer} -p 192.0.2.10:3260 -o update -n node.startup -v automatic", dry.Output);
        Assert.Contains($"would run: iscsiadm -m node -T {Drive} -p 192.0.2.10:3260 --login", dry.Output);
        Assert.Contains("would run: systemd-run --wait --pipe --collect --quiet systemctl enable open-iscsi.service", dry.Output);
        Assert.DoesNotContain(iscsi.Calls, c => c.EndsWith("--login", StringComparison.Ordinal) || c.Contains("-v automatic", StringComparison.Ordinal));

        var done = await tapeIscsi.ConnectAsync("192.0.2.10:3260", [Changer, Drive], dryRun: false, Ct);
        Assert.True(done.Succeeded, string.Join("\n", done.Output));
        Assert.Equal([(Other, true, false), (Changer, true, true), (Drive, true, true)], done.Targets.Select(t => (t.Iqn, t.LoggedIn, t.AtBoot)).ToArray());
        Assert.True(iscsi.ServiceEnabled);

        // Again: already logged in is fine, and the enabled service is left alone.
        iscsi.Calls.Clear();
        Assert.True((await tapeIscsi.ConnectAsync("192.0.2.10:3260", [Changer], dryRun: false, Ct)).Succeeded);
        Assert.DoesNotContain(iscsi.Calls, c => c.StartsWith("systemd-run", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_target_the_portal_does_not_list_or_an_odd_portal_is_refused()
    {
        var iscsi = new FakeIscsi();
        var tapeIscsi = new LinuxTapeIscsi(iscsi.RunAsync);

        var unknown = await tapeIscsi.ConnectAsync("192.0.2.10", ["iqn.2025-01.example.vtl:nothing"], dryRun: false, Ct);
        Assert.False(unknown.Succeeded);
        Assert.Equal("Refused: the portal does not list iqn.2025-01.example.vtl:nothing.", Assert.Single(unknown.Output));
        Assert.DoesNotContain(iscsi.Calls, c => c.EndsWith("--login", StringComparison.Ordinal));
        await Assert.ThrowsAsync<InvalidOperationException>(() => tapeIscsi.DiscoverAsync("192.0.2.10; reboot", Ct));
    }

    [Fact]
    public async Task Disconnecting_logs_out_and_not_at_boot_but_not_while_the_server_has_tape_devices_open()
    {
        var iscsi = new FakeIscsi();
        var open = true;
        var tapeIscsi = new LinuxTapeIscsi(iscsi.RunAsync, () => open);
        Assert.True((await tapeIscsi.ConnectAsync("192.0.2.10", [Changer, Drive], dryRun: false, Ct)).Succeeded);

        var refused = await tapeIscsi.DisconnectAsync("192.0.2.10", [Changer, Drive], dryRun: false, Ct);
        Assert.False(refused.Succeeded);
        Assert.StartsWith("Refused: the server has tape devices of this proxy open", Assert.Single(refused.Output), StringComparison.Ordinal);

        open = false;
        var done = await tapeIscsi.DisconnectAsync("192.0.2.10", [Changer, Drive], dryRun: false, Ct);
        Assert.True(done.Succeeded, string.Join("\n", done.Output));
        Assert.Equal([(Other, true, false), (Changer, false, false), (Drive, false, false)], done.Targets.Select(t => (t.Iqn, t.LoggedIn, t.AtBoot)).ToArray());
    }
}
