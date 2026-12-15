using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Backdafuckup.Agent.Core;
using Backdafuckup.Agent.Protocol;

namespace Backdafuckup.Agent.Tests;

public sealed class AgentCoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bdfu-agent-tests", Guid.NewGuid().ToString("N"));

    public AgentCoreTests() => Directory.CreateDirectory(_root);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData("rsa")]
    [InlineData("ecdsa")]
    public void The_pin_of_the_own_der_reader_equals_the_pin_of_the_framework(string kind)
    {
        using var certificate = kind == "rsa"
            ? new CertificateRequest("CN=backup.example.local", RSA.Create(3072), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).CreateSelfSigned(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddYears(5))
            : new CertificateRequest("CN=backup.example.local", ECDsa.Create(ECCurve.NamedCurves.nistP384), HashAlgorithmName.SHA384).CreateSelfSigned(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddYears(5));

        var expected = Convert.ToHexStringLower(SHA256.HashData(certificate.PublicKey.ExportSubjectPublicKeyInfo()));

        Assert.Equal(expected, ServerCertificatePin.SpkiSha256(certificate.RawData));
        Assert.Throws<CryptographicException>(() => ServerCertificatePin.SpkiSha256(certificate.RawData[..40]));
    }

    [Fact]
    public void Commands_must_come_in_order_and_a_failure_aborts_the_backup()
    {
        var vss = new FakeVss();
        var executor = new CommandExecutor(vss, new FakeHost(), new AgentLog(Path.Combine(_root, "agent.log")));
        var operation = Guid.NewGuid();

        // Freeze without prepare is refused; nothing is frozen.
        var early = executor.Execute(Command(AgentCommandKinds.Freeze, operation));
        Assert.False(early.Success);
        Assert.Contains("does not fit the state", early.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("freeze", vss.Calls);

        Assert.True(executor.Execute(Command(AgentCommandKinds.PrepareBackup, operation)).Success);
        Assert.False(executor.Execute(Command(AgentCommandKinds.Thaw, operation)).Success); // thaw before freeze

        Assert.True(executor.Execute(Command(AgentCommandKinds.PrepareBackup, operation)).Success);
        Assert.False(executor.Execute(Command(AgentCommandKinds.Freeze, Guid.NewGuid())).Success); // other operation
        Assert.True(executor.Execute(Command(AgentCommandKinds.PrepareBackup, operation)).Success);
        Assert.Empty(vss.LeftOut!);

        // The disks the backup leaves out go to the requester, whose VSS set leaves their volumes out.
        var prepare = Command(AgentCommandKinds.PrepareBackup, operation);
        prepare.LeaveOutDisks = ["1a2b3c4d-5e6f-4a7b-8c9d-0e1f2a3b4c5d"];
        Assert.True(executor.Execute(prepare).Success);
        Assert.Equal(["1a2b3c4d-5e6f-4a7b-8c9d-0e1f2a3b4c5d"], vss.LeftOut!);
        Assert.True(executor.Execute(Command(AgentCommandKinds.Freeze, operation)).Success);
        var thaw = executor.Execute(Command(AgentCommandKinds.Thaw, operation));
        Assert.True(thaw.Success);
        Assert.True(thaw.Thaw!.Consistent);

        // A failing freeze reports the HRESULT and aborts the prepared backup.
        vss.FailFreeze = true;
        Assert.True(executor.Execute(Command(AgentCommandKinds.PrepareBackup, operation)).Success);
        var failed = executor.Execute(Command(AgentCommandKinds.Freeze, operation));
        Assert.False(failed.Success);
        Assert.Equal(unchecked((int)0x80042314), failed.ErrorCode);
        Assert.Equal("abort", vss.Calls[^1]);
    }

    [Fact]
    public void An_unknown_command_fails_without_aborting_a_frozen_backup()
    {
        // A newer server may send commands this agent does not know; the running backup must not notice.
        var vss = new FakeVss();
        var executor = new CommandExecutor(vss, new FakeHost(), new AgentLog(Path.Combine(_root, "agent.log")));
        var operation = Guid.NewGuid();
        Assert.True(executor.Execute(Command(AgentCommandKinds.PrepareBackup, operation)).Success);
        Assert.True(executor.Execute(Command(AgentCommandKinds.Freeze, operation)).Success);

        var unknown = executor.Execute(Command("SomethingNew", Guid.NewGuid()));
        Assert.False(unknown.Success);
        Assert.Contains("Unknown command SomethingNew", unknown.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("abort", vss.Calls);
        Assert.True(executor.Execute(Command(AgentCommandKinds.Thaw, operation)).Success);
    }

    [Theory]
    [InlineData(@"C:\Users\x\a.txt", @"C:\Users\x")]
    [InlineData(@"C:\Users", @"C:\")]
    [InlineData(@"C:\", @"C:\")]
    [InlineData(@"D:\Restore\", @"D:\")]
    public void Windows_paths_have_parents_on_every_platform(string path, string parent) => Assert.Equal(parent, WindowsPath.Parent(path));

    [Theory]
    [InlineData(@"C:\Users\x", @"C:\", true)]
    [InlineData(@"C:\users\X", @"c:\Users", true)]
    [InlineData(@"C:\Users2\x", @"C:\Users", false)]
    [InlineData(@"D:\Restore", @"D:\Restore\", true)]
    [InlineData(@"E:\Restore", @"D:\Restore", false)]
    public void Below_compares_whole_components_without_case(string path, string root, bool below) => Assert.Equal(below, WindowsPath.IsBelow(path, root));

    [Theory]
    [InlineData(@"C:\", true)]
    [InlineData(@"D:\Restore\Sub dir\file.txt", true)]
    [InlineData(@"D:\Restore\..\Windows", false)]
    [InlineData(@"D:\Restore\.\x", false)]
    [InlineData(@"D:\Restore\\x", false)]
    [InlineData(@"D:\Restore\file.txt:stream", false)]
    [InlineData(@"\\server\share\x", false)]
    [InlineData(@"Restore\x", false)]
    [InlineData(@"D:Restore", false)]
    public void Only_plain_absolute_local_paths_are_valid(string path, bool valid) => Assert.Equal(valid, WindowsPath.IsValidAbsolute(path));

    [Fact]
    public void Nothing_is_written_to_disk_while_the_guest_is_frozen()
    {
        // A write to the frozen volume would block until Windows releases the hold (10 s): the agent would freeze itself.
        var path = Path.Combine(_root, "agent.log");
        var log = new AgentLog(path);
        var vss = new FakeVss();
        var executor = new CommandExecutor(vss, new FakeHost(), log);
        var operation = Guid.NewGuid();
        Assert.True(executor.Execute(Command(AgentCommandKinds.PrepareBackup, operation)).Success);
        var beforeFreeze = File.ReadAllText(path);

        Assert.True(executor.Execute(Command(AgentCommandKinds.Freeze, operation)).Success);
        Assert.True(log.IsPaused);
        Assert.Equal(beforeFreeze, File.ReadAllText(path));

        Assert.True(executor.Execute(Command(AgentCommandKinds.Thaw, operation)).Success);
        Assert.False(log.IsPaused);
        var afterThaw = File.ReadAllText(path);
        Assert.Contains("writes held after", afterThaw, StringComparison.Ordinal);
        Assert.Contains("thawed after", afterThaw, StringComparison.Ordinal);

        // A failed freeze writes again at once.
        vss.FailFreeze = true;
        Assert.True(executor.Execute(Command(AgentCommandKinds.PrepareBackup, operation)).Success);
        Assert.False(executor.Execute(Command(AgentCommandKinds.Freeze, operation)).Success);
        Assert.False(log.IsPaused);
        Assert.Contains("Freeze failed", File.ReadAllText(path), StringComparison.Ordinal);
    }

    [Fact]
    public void Configuration_key_and_log_are_not_program_files()
    {
        foreach (var name in new[] { "agent.json", "agent.key", "agent.log", "agent.log.1", "backdafuckup-agent.exe.old", "x.tmp", "version.txt" })
        {
            Assert.False(AgentFiles.IsProgramFile(name), name);
        }

        Assert.True(AgentFiles.IsProgramFile("backdafuckup-agent.exe"));
        Assert.True(AgentFiles.IsProgramFile("bdfu-vss.dll"));
    }

    [Fact]
    public void The_documented_removal_runs_from_the_folder_so_its_rest_goes_after_the_program_has_exited()
    {
        // As "%ProgramFiles%\backdafuckup Agent\backdafuckup-agent.exe" uninstall runs it (seen on 2026-12-15: the folder stayed).
        Assert.True(AgentFiles.RunsFrom(@"C:\Program Files\backdafuckup Agent\backdafuckup-agent.exe", @"C:\Program Files\backdafuckup Agent"));
        Assert.True(AgentFiles.RunsFrom(@"c:\program files\BACKDAFUCKUP AGENT\backdafuckup-agent.exe", @"C:\Program Files\backdafuckup Agent\"));
        // The setup package's copy elsewhere deletes the folder at once, and reports a failure as before.
        Assert.False(AgentFiles.RunsFrom(@"C:\Setup\agent\backdafuckup-agent.exe", @"C:\Program Files\backdafuckup Agent"));
        Assert.False(AgentFiles.RunsFrom(@"C:\Program Files\backdafuckup Agent\sub\backdafuckup-agent.exe", @"C:\Program Files\backdafuckup Agent"));
        Assert.False(AgentFiles.RunsFrom(null, @"C:\Program Files\backdafuckup Agent"));

        Assert.Equal("/d /c ping -n 6 127.0.0.1 >nul & rmdir /s /q \"C:\\Program Files\\backdafuckup Agent\"",
            AgentFiles.RemoveLaterArguments(@"C:\Program Files\backdafuckup Agent\"));
    }

    [Fact]
    public void A_program_file_in_use_is_moved_aside_when_the_setup_installs_over_it()
    {
        var source = Path.Combine(_root, "new-bdfu-vss.dll");
        var target = Path.Combine(_root, "bdfu-vss.dll");
        File.WriteAllText(source, "new");
        File.WriteAllText(target, "loaded");
        File.WriteAllText(target + ".old", "loaded before");

        // As the VSS provider's process holds it: readable and renamable, not writable (Windows enforces the share mode).
        using (new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
        using (new FileStream(target + ".old", FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
        {
            AgentFiles.CopyOver(source, target);
            Assert.Equal("new", File.ReadAllText(target));
        }

        if (OperatingSystem.IsWindows())
        {
            // The loaded one went aside (under .old, or a name of its own when the older .old could not be deleted).
            Assert.Contains(Directory.GetFiles(_root, "bdfu-vss.dll*.old"), f => File.ReadAllText(f) == "loaded");
        }

        AgentFiles.RemoveReplaced(_root);
        Assert.Empty(Directory.GetFiles(_root, "*.old"));
        Assert.Equal("new", File.ReadAllText(target));
    }

    [Fact]
    public void An_install_removes_the_program_files_of_the_other_build_and_keeps_configuration_key_and_log()
    {
        var target = Path.Combine(_root, "agent");
        Directory.CreateDirectory(target);
        // The .NET Framework build's files next to the .NET 10 build's (an install that fell back, then a forced one).
        foreach (var name in new[] { "backdafuckup-agent.exe", "backdafuckup-agent.exe.config", "Backdafuckup.Agent.Core.dll", "bdfu-vss.dll", "agent.json", "agent.key", "agent.log" })
        {
            File.WriteAllText(Path.Combine(target, name), name);
        }

        AgentFiles.RemoveOthers(target, new HashSet<string>(new[] { "backdafuckup-agent.exe", "bdfu-vss.dll" }, StringComparer.OrdinalIgnoreCase));

        Assert.Equal(["backdafuckup-agent.exe", "bdfu-vss.dll"], AgentFiles.List(target).Select(f => f.Name).Order(StringComparer.Ordinal));
        Assert.All(new[] { "agent.json", "agent.key", "agent.log" }, name => Assert.True(File.Exists(Path.Combine(target, name)), name));
    }

    [Fact]
    public void The_cleanup_after_the_snapshot_reaches_the_vss_bridge()
    {
        var vss = new FakeVss();
        var executor = new CommandExecutor(vss, new FakeHost(), new AgentLog(Path.Combine(_root, "agent.log")));

        var result = executor.Execute(new AgentCommand { Id = Guid.NewGuid(), Kind = AgentCommandKinds.Cleanup, OperationId = Guid.NewGuid() });

        Assert.True(result.Success, result.Error);
        Assert.Equal(1, vss.Cleanups);
    }

    [Fact]
    public async Task A_self_update_swaps_in_verified_files_and_requests_a_restart()
    {
        var paths = await InstalledAgentAsync();
        var newExe = Encoding.UTF8.GetBytes("new agent build");
        var server = new FakeServer
        {
            Files = { ["backdafuckup-agent.exe"] = newExe },
            Offer = new AgentUpdateOffer
            {
                Build = AgentProtocol.BuildNet10,
                Version = "0.2.0",
                Files = [new AgentFile { Name = "backdafuckup-agent.exe", Size = newExe.Length, Sha256 = Convert.ToHexStringLower(SHA256.HashData(newExe)) }],
            },
        };
        server.Offer.FilesHash = AgentFiles.Hash(server.Offer.Files);
        var runner = new AgentRunner(paths, new FakeHost(), new FakeVss(), new AgentLog(paths.LogFile), _ => server, TimeSpan.FromMilliseconds(50));

        var code = await runner.RunAsync(Ct).WaitAsync(TimeSpan.FromSeconds(30), Ct);

        Assert.Equal(AgentProtocol.RestartExitCode, code);
        Assert.Equal(newExe, await File.ReadAllBytesAsync(Path.Combine(paths.BaseDirectory, "backdafuckup-agent.exe"), Ct));
        Assert.True(File.Exists(Path.Combine(paths.BaseDirectory, "backdafuckup-agent.exe.old")));
        Assert.Equal("agent-key-1", (await File.ReadAllTextAsync(paths.KeyFile, Ct)).Trim());
    }

    [Fact]
    public async Task An_update_with_a_wrong_checksum_is_not_installed()
    {
        var paths = await InstalledAgentAsync();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var server = new FakeServer
        {
            Files = { ["backdafuckup-agent.exe"] = Encoding.UTF8.GetBytes("tampered") },
            Offer = new AgentUpdateOffer { Build = AgentProtocol.BuildNet10, FilesHash = "x", Files = [new AgentFile { Name = "backdafuckup-agent.exe", Size = 8, Sha256 = new string('0', 64) }] },
            AfterPolls = (count) => { if (count >= 3) stop.Cancel(); },
        };
        var runner = new AgentRunner(paths, new FakeHost(), new FakeVss(), new AgentLog(paths.LogFile), _ => server, TimeSpan.FromMilliseconds(50));

        Assert.Equal(0, await runner.RunAsync(stop.Token));

        Assert.Equal("old agent build", await File.ReadAllTextAsync(Path.Combine(paths.BaseDirectory, "backdafuckup-agent.exe"), Ct));
        Assert.Contains("does not match its checksum", await File.ReadAllTextAsync(paths.LogFile, Ct), StringComparison.Ordinal);
    }

    private async Task<AgentPaths> InstalledAgentAsync()
    {
        var paths = new AgentPaths(_root);
        await File.WriteAllTextAsync(Path.Combine(_root, "backdafuckup-agent.exe"), "old agent build", Ct);
        await File.WriteAllTextAsync(paths.ConfigFile, JsonSerializer.Serialize(new AgentConfig { ServerUrl = "https://backup.example.local:9555", EnrollmentSecret = "secret" }, AgentJson.Options), Ct);
        return paths;
    }

    private static AgentCommand Command(string kind, Guid operation) => new() { Id = Guid.NewGuid(), Kind = kind, OperationId = operation, TimeoutMs = 30_000 };

    [Fact]
    public void Rename_and_delete_touch_only_regular_files_and_never_the_agent_folder()
    {
        var fs = new Sandbox(Path.Combine(_root, "guest"));
        Directory.CreateDirectory(Path.Combine(_root, "guest", "D", "SQL"));
        File.WriteAllText(Path.Combine(_root, "guest", "D", "SQL", "shop.mdf"), "data");
        File.WriteAllText(Path.Combine(_root, "guest", "D", "SQL", "other.mdf"), "other");
        File.SetAttributes(Path.Combine(_root, "guest", "D", "SQL", "other.mdf"), FileAttributes.ReadOnly);

        fs.Rename(@"D:\SQL\shop.mdf", @"D:\SQL\shop.mdf.bdfu-replaced");
        Assert.Equal("data", File.ReadAllText(Path.Combine(_root, "guest", "D", "SQL", "shop.mdf.bdfu-replaced")));
        Assert.Equal(RestorePathKind.Missing, fs.Probe(@"D:\SQL\shop.mdf"));

        // The target must not exist; a folder is not renamed or deleted; a read-only file is deleted.
        Assert.Throws<IOException>(() => fs.Rename(@"D:\SQL\shop.mdf.bdfu-replaced", @"D:\SQL\other.mdf"));
        Assert.Throws<IOException>(() => fs.Rename(@"D:\SQL", @"D:\SQL2"));
        Assert.Throws<IOException>(() => fs.Delete(@"D:\SQL"));
        fs.Delete(@"D:\SQL\other.mdf");
        Assert.Equal(RestorePathKind.Missing, fs.Probe(@"D:\SQL\other.mdf"));
        fs.Delete(@"D:\SQL\missing.mdf");

        // A link is never deleted, and nothing in the agent's folder is touched.
        Directory.CreateSymbolicLink(Path.Combine(_root, "guest", "D", "SQL", "link.mdf"), Path.Combine(_root, "guest", "D", "SQL", "shop.mdf.bdfu-replaced"));
        Assert.Throws<IOException>(() => fs.Delete(@"D:\SQL\link.mdf"));
        Assert.Throws<UnauthorizedAccessException>(() => fs.Delete(@"C:\Program Files\backdafuckup Agent\agent.key"));
        Assert.Throws<PlatformNotSupportedException>(() => fs.GrantFullControl(@"D:\SQL\shop.mdf.bdfu-replaced", @"NT SERVICE\MSSQL$SQLEXPRESS"));
    }

    private sealed class Sandbox(string root) : PortableRestoreFileSystem
    {
        public override string? CheckRoot(string root) => null;

        public override string? CheckPath(string path) =>
            WindowsPath.IsBelow(path, @"C:\Program Files\backdafuckup Agent") ? "the agent's own folder is not restored" : null;

        protected override string Map(string windowsPath) =>
            Path.Combine([root, windowsPath[..1], .. windowsPath[3..].Split('\\', StringSplitOptions.RemoveEmptyEntries)]);
    }

    private sealed class FakeVss : IVssBridge
    {
        public List<string> Calls { get; } = [];

        public bool FailFreeze { get; set; }

        public string ProviderState => "registered";

        public IReadOnlyList<string>? LeftOut { get; private set; }

        public GuestBackupInfo Prepare(bool copyOnly, IReadOnlyList<string> leaveOutDisks)
        {
            Calls.Add("prepare");
            LeftOut = leaveOutDisks;
            return new GuestBackupInfo();
        }

        public FreezeReport Freeze(int holdTimeoutMs)
        {
            Calls.Add("freeze");
            return FailFreeze ? throw new VssException("Windows released the writes", unchecked((int)0x80042314)) : new FreezeReport { FreezeMs = 10 };
        }

        public ThawReport Thaw()
        {
            Calls.Add("thaw");
            return new ThawReport { Consistent = true, HeldMs = 20 };
        }

        public void Abort() => Calls.Add("abort");

        public int Cleanups { get; private set; }

        public void Cleanup() => Cleanups++;
    }

    private sealed class FakeHost : IHostInfoSource
    {
        public AgentHostInfo Collect() => new() { HostName = "SQL01", Build = AgentProtocol.BuildNet10, FilesHash = "old" };
    }

    /// <summary>The server side of enroll, poll and file download, enough for the self-update.</summary>
    private sealed class FakeServer : HttpMessageHandler
    {
        private int _polls;

        public Dictionary<string, byte[]> Files { get; } = [];

        public AgentUpdateOffer Offer { get; set; } = new();

        public Action<int>? AfterPolls { get; init; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath.TrimStart('/');
            HttpResponseMessage response;
            if (path == AgentProtocol.EnrollPath)
            {
                response = Json(new AgentEnrollResponse { AgentId = Guid.NewGuid(), AgentKey = "agent-key-1" });
            }
            else if (path == AgentProtocol.PollPath)
            {
                Assert.Equal("agent-key-1", request.Headers.GetValues(AgentProtocol.KeyHeader).Single());
                AfterPolls?.Invoke(Interlocked.Increment(ref _polls));
                response = Json(new AgentPollResponse { Update = Offer });
            }
            else if (path.StartsWith(AgentProtocol.FilesPath + "/", StringComparison.Ordinal))
            {
                response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Files[Path.GetFileName(path)]) };
            }
            else
            {
                response = new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            return Task.FromResult(response);
        }

        private static HttpResponseMessage Json(object value) =>
            new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value, value.GetType(), AgentJson.Options), Encoding.UTF8, "application/json") };
    }
}
