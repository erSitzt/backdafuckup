using System.Net;
using Backdafuckup.Agent.Core;
using Backdafuckup.Agent.Protocol;

namespace Backdafuckup.Agent.Tests;

/// <summary>
/// Authoritative restore: what refuses it, the order of the exchange, and that the domain controller has a usable
/// database after a failure or the end of the agent at any step.
/// </summary>
public sealed class AdAuthoritativeTests : IDisposable
{
    private const string Ou = "OU=Sales," + InMemoryAdForest.Domain;
    private readonly string _root = Directory.CreateTempSubdirectory("bdfu-ad-auth-").FullName;
    private readonly InMemoryAdForest _forest;
    private readonly List<string> _log = [];
    private readonly Guid _ou;
    private readonly Guid _anna;

    public AdAuthoritativeTests()
    {
        _forest = new InMemoryAdForest(_root, (backup, live) => new FakeAdEnvironment(_root, backup, live));
        _ou = _forest.Add(Ou, "organizationalUnit");
        _anna = _forest.Add("CN=Anna," + Ou, "user", "1", "2");
    }

    public void Dispose() => Directory.Delete(_root, true);

    private AdAuthoritative Restore() => new(_forest.Env, new AgentLog(Path.Combine(_root, "agent.log")), _root, () => _forest.Now, wait =>
    {
        _forest.Now += wait;
        _waited?.Invoke();
    });

    private Action? _waited;

    private AdJobRequest Request(params Guid[] objects) => new()
    {
        JobId = Guid.NewGuid(),
        Kind = AdJobKinds.Authoritative,
        Account = new AdAccount { UserName = @"CORP\backup", Password = "secret" },
        BackupUtc = new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc),
        RequiredBytes = 100 << 20,
        StagedId = Guid.Parse("99999999-0000-0000-0000-000000000001"),
        Objects = [.. objects.Select(o => new AdRestoreObject { Guid = o })],
    };

    private static AdMountInfo Info(int? lifetime = 180) => new()
    {
        LiveDomainDn = InMemoryAdForest.Domain,
        BackupDomainDn = InMemoryAdForest.Domain,
        TombstoneLifetimeDays = lifetime,
        DeletedObjectLifetimeDays = lifetime,
    };

    private AdAuthoritativeReport Check(params Guid[] objects) => Restore().Check(Request(objects), Info(), _forest.Backup, _forest.Live);

    private static AdAuthoritativeCheck Refused(AdAuthoritativeReport report, string id)
    {
        var refused = Assert.Single(report.Checks, c => c.State == AdCheckStates.Refused);
        Assert.Equal(id, refused.Id);
        return refused;
    }

    private void Stage()
    {
        var folder = Path.Combine(_root, "ad", "99999999-0000-0000-0000-000000000001");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "ntds.dit"), "backup");
    }

    private AdAuthoritativeReport Run(params Guid[] objects)
    {
        Stage();
        return Restore().Run(Request(objects), Info(), _forest.Backup, _forest.Live, _log.Add);
    }

    [Fact]
    public void The_check_says_what_comes_back_and_what_it_means()
    {
        _forest.Add("CN=Ben," + Ou, "user", "5", null);
        _forest.Add("CN=PC1," + Ou, "computer", "1", "9");
        _forest.Add("CN=PC2," + Ou, "computer", "3", "3");
        _forest.Live.Add("CN=New," + Ou, Guid.NewGuid(), ("objectClass", ["top", "user"]));

        // Anna is chosen with the OU already.
        var report = Check(_ou, _anna);

        Assert.DoesNotContain(report.Checks, c => c.State == AdCheckStates.Refused);
        var chosen = Assert.Single(report.Objects);
        Assert.True(chosen.Tree);
        Assert.Equal(5, chosen.Count);
        Assert.Equal((2, 2, 2, 1), (report.Users, report.PasswordsBack, report.Computers, report.ComputersBroken));
        Assert.Equal(["PC1"], report.ComputersBrokenNames);
        Assert.Equal(["CN=New," + Ou], report.NewerNames);
        Assert.Equal([InMemoryAdForest.Dc2], report.Partners);
        Assert.Equal("PDC emulator", Assert.Single(report.Roles));
        Assert.Empty(_forest.Database.Steps);
    }

    [Fact]
    public void The_only_domain_controller_is_refused_with_the_reason_and_the_alternatives()
    {
        _forest.Live.Records.RemoveAll(r => r.Dn.Contains("CN=DC2", StringComparison.Ordinal));

        var report = Check(_anna);

        Assert.True(report.OnlyDc);
        var refused = Refused(report, "partners");
        Assert.Contains("only writable domain controller", refused.Text, StringComparison.Ordinal);
        Assert.Contains("whole directory", refused.Text, StringComparison.Ordinal);
        Assert.Contains("ordinary restore", refused.Hint, StringComparison.Ordinal);
    }

    [Fact]
    public void A_domain_controller_that_does_not_answer_is_not_the_same_as_none()
    {
        _forest.Env.Partners.Clear();

        var report = Check(_anna);

        Assert.False(report.OnlyDc);
        Assert.Contains("online", Refused(report, "partners").Hint, StringComparison.Ordinal);
    }

    [Fact]
    public void A_read_only_domain_controller_is_no_partner()
    {
        _forest.Live.Find(InMemoryAdForest.Dc2Settings, true)!.Attributes["objectClass"] = ["top", "applicationSettings", "nTDSDSA", "nTDSDSARO"];

        Assert.True(Check(_anna).OnlyDc);
    }

    [Fact]
    public void The_backup_must_be_of_this_domain_controller()
    {
        _forest.Backup.RootExtras["dsServiceName"] = InMemoryAdForest.Dc2Settings;

        Assert.Contains("is of DC2", Refused(Check(_anna), "same-dc").Text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_backup_older_than_the_deleted_object_lifetime_is_refused()
    {
        var report = Restore().Check(Request(_anna), Info(2), _forest.Backup, _forest.Live);

        Assert.Contains("kept for 2 days", Refused(report, "age").Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_replication_error_in_either_direction_is_refused(bool inbound)
    {
        _forest.Replicate(inbound ? _forest.Live : _forest.Partner, inboundResult: 8453);

        Assert.Contains("error 8453", Refused(Check(_anna), "replication").Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Changes_only_this_domain_controller_has_are_named_and_refuse_the_run()
    {
        var own = _forest.Live.Find(_anna)!;
        own.Attributes["uSNChanged"] = ["150"];
        own.Attributes["msDS-ReplAttributeMetaData"] = InMemoryAdForest.MetaData(4, _forest.Invocation, 150).ToList();

        // Came in from the other DC: a new local USN, but not a change of this one.
        var other = _forest.Live.Find(_ou)!;
        other.Attributes["uSNChanged"] = ["151"];

        var note = Assert.Single(Check(_anna).Checks, c => c.Id == "unreplicated");
        Assert.Equal(AdCheckStates.Note, note.State);
        Assert.StartsWith("1 changed object(s)", note.Text, StringComparison.Ordinal);

        var before = _forest.Now;
        var error = Assert.Throws<InvalidOperationException>(() => Run(_anna));
        Assert.Contains("would be lost: CN=Anna", error.Message, StringComparison.Ordinal);
        Assert.True(_forest.Now - before >= TimeSpan.FromMinutes(2));
        Assert.Empty(_forest.Database.Steps);
    }

    [Fact]
    public void Objects_of_Windows_domain_controllers_and_the_own_account_are_refused()
    {
        _forest.Add("OU=Domain Controllers," + InMemoryAdForest.Domain, "organizationalUnit", more: [("isCriticalSystemObject", ["TRUE"])]);
        var dc = _forest.Add("CN=DC9," + Ou, "computer", more: [("userAccountControl", ["532480"])]);
        var self = _forest.Add("CN=backup," + InMemoryAdForest.Domain, "user");
        var krbtgt = _forest.Add("CN=krbtgt," + InMemoryAdForest.Domain, "user", more: [("isCriticalSystemObject", ["TRUE"])]);

        Assert.Contains("belongs to Windows", Refused(Check(krbtgt), "selection").Text, StringComparison.Ordinal);
        Assert.Contains("domain controller", Refused(Check(dc), "selection").Text, StringComparison.Ordinal);
        Assert.Contains("CN=DC9", Refused(Check(_ou), "selection").Text, StringComparison.Ordinal);
        Assert.Contains("runs as", Refused(Check(self), "selection").Text, StringComparison.Ordinal);
        Refused(Check(_forest.Backup.Find(InMemoryAdForest.Domain, false)!.Guid!.Value), "selection");
    }

    [Fact]
    public void A_gone_container_and_a_name_taken_since_are_refused()
    {
        var gone = _forest.Add("OU=Gone," + InMemoryAdForest.Domain, "organizationalUnit", livePassword: null);
        var inside = _forest.Add("CN=Ida,OU=Gone," + InMemoryAdForest.Domain, "user", livePassword: null);
        var taken = _forest.Add("CN=Carl," + Ou, "user", livePassword: null);
        _forest.Live.Add("CN=Carl," + Ou, Guid.NewGuid(), ("objectClass", ["top", "user"]), ("sAMAccountName", ["Carl"]));

        Assert.Contains("Choose that container", Refused(Check(inside), "selection").Text, StringComparison.Ordinal);
        Assert.Contains("logon name Carl", Refused(Check(taken), "selection").Text, StringComparison.Ordinal);
        Assert.DoesNotContain(Check(gone).Checks, c => c.State == AdCheckStates.Refused);
    }

    [Fact]
    public void A_deleted_account_counts_as_gone_and_its_logon_name_may_be_taken()
    {
        // In the Recycle Bin an account keeps its logon name and pwdLastSet: only isDeleted tells.
        var deleted = _forest.Add("CN=Dora," + Ou, "user", livePassword: null);
        _forest.Live.Add($"CN=Dora\\0ADEL:{deleted:D},CN=Deleted Objects," + InMemoryAdForest.Domain, deleted,
            ("objectClass", ["top", "user"]), ("sAMAccountName", ["Dora"]), ("pwdLastSet", ["1"]), ("isDeleted", ["TRUE"]));

        var report = Check(deleted);
        Assert.DoesNotContain(report.Checks, c => c.State == AdCheckStates.Refused);
        Assert.Equal((1, 1), (report.Users, report.PasswordsBack));

        _forest.Live.Add("CN=Dora 2," + InMemoryAdForest.Domain, Guid.NewGuid(), ("objectClass", ["top", "user"]), ("sAMAccountName", ["Dora"]));
        Assert.Contains("logon name Dora", Refused(Check(deleted), "selection").Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_agent_waits_for_the_running_replication_before_it_warns(bool ends)
    {
        _forest.StillReplicating = true;
        var waits = 0;
        _waited = () =>
        {
            if (ends && ++waits == 3)
            {
                _forest.Replicate(_forest.Partner);
            }
        };

        var report = Run(_anna);

        Assert.True(report.Restored);
        Assert.Equal(ends ? 0 : 1, report.Warnings.Count);
        Assert.Equal(ends, _forest.Database.Left.SequenceEqual(["edb.log", "ntds.dit"]));
        if (!ends)
        {
            _forest.Replicate(_forest.Partner);
            Restore().SweepCleanup();
            Assert.Equal(["edb.log", "ntds.dit"], _forest.Database.Left);
        }
    }

    [Fact]
    public void An_ntdsutil_that_outlives_the_agent_does_not_block_the_way_back()
    {
        _forest.Database.Before = step =>
        {
            if (step == "ntdsutil")
            {
                _forest.Database.NtdsutilOrphan = true;
                throw new AgentEnds();
            }
        };
        Assert.Throws<AgentEnds>(() => Run(_anna));
        Assert.Equal("backup", _forest.Database.Content);
        _forest.Database.Before = null;

        Restore().Recover();

        AssertOwn();
    }

    [Theory]
    [InlineData("invocationId", AdCheckStates.Ok)]
    [InlineData("options", AdCheckStates.Note)]
    public void Only_the_own_invocation_id_may_be_missing_on_the_other_domain_controllers(string attribute, string state)
    {
        var settings = _forest.Live.Find(InMemoryAdForest.Dc1Settings, true)!;
        settings.Attributes["uSNChanged"] = ["150"];
        settings.Attributes["msDS-ReplAttributeMetaData"] = InMemoryAdForest.MetaData(9, _forest.Invocation, 150, attribute).ToList();

        Assert.Equal(state, Assert.Single(Check(_anna).Checks, c => c.Id == "unreplicated").State);
    }

    [Fact]
    public void The_exchange_runs_in_order_and_leaves_nothing_behind()
    {
        var report = Run(_ou);

        Assert.True(report.Restored);
        Assert.Empty(report.Warnings);
        Assert.All(report.Objects, o => Assert.True(o.Restored && o.Replicated));
        Assert.Equal(["copy", "stop", "move", "move", "replace", "ntdsutil", "start backup", "dependents Kdc,DNS", "delete bdfu-previous", "delete bdfu-restore"], _forest.Database.Steps);
        Assert.Contains($"restore subtree \"<GUID={_ou:D}>\"", _forest.Database.Commands!);
        Assert.Equal("backup", _forest.Database.Content);
        Assert.Equal(["edb.log", "ntds.dit"], _forest.Database.Left);
        Assert.False(File.Exists(Path.Combine(_root, "ad-authoritative.json")));
    }

    [Fact]
    public void Version_numbers_win_against_an_earlier_authoritative_restore()
    {
        _forest.Live.Find(_anna)!.Attributes["msDS-ReplAttributeMetaData"] = InMemoryAdForest.MetaData(100003, InMemoryAdForest.Dc2Id, 5).ToList();

        Run(_anna);

        Assert.Contains($"restore object \"<GUID={_anna:D}>\" verinc 200000", _forest.Database.Commands!);
    }

    [Fact]
    public void Missing_memberships_are_added_on_the_other_domain_controller()
    {
        var group = _forest.Add("CN=Printers," + InMemoryAdForest.Domain, "group");
        _forest.Backup.Find(_anna)!.Attributes["memberOf"] = [InMemoryDirectory.Link(_forest.Backup.Find(group)!)];

        Assert.Equal(["Anna → Printers"], Check(_anna).MembershipNames);
        var report = Run(_anna);

        Assert.Equal(1, report.Memberships);
        Assert.Equal(InMemoryDirectory.Link(_forest.Partner.Find(_anna)!), Assert.Single(_forest.Partner.Find(group)!.Values("member")));
        Assert.Empty(_forest.Live.Writes);
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("move")]
    [InlineData("replace")]
    [InlineData("ntdsutil")]
    [InlineData("start backup")]
    public void A_failing_step_puts_the_own_database_back(string step)
    {
        _forest.Database.Before = s =>
        {
            if (s == step)
            {
                _forest.Database.Before = null;
                throw new IOException($"{step} failed on purpose");
            }
        };

        var error = Assert.Throws<InvalidOperationException>(() => Run(_anna));

        Assert.Contains("failed on purpose", error.Message, StringComparison.Ordinal);
        Assert.Contains("own database again", error.Message, StringComparison.Ordinal);
        AssertOwn();
    }

    [Fact]
    public void Ntdsutil_that_restores_nothing_puts_the_own_database_back()
    {
        _forest.Database.NtdsutilFindsNothing = true;

        var error = Assert.Throws<InvalidOperationException>(() => Run(_anna));

        Assert.Contains("did not make CN=Anna", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("start backup", _forest.Database.Steps);
        AssertOwn();
    }

    public static TheoryData<string, bool> Ends()
    {
        var data = new TheoryData<string, bool>();
        foreach (var step in new[] { "copy", "stop", "move", "replace", "ntdsutil", "start backup" })
        {
            data.Add(step, false);
            data.Add(step, true);
        }

        return data;
    }

    /// <summary>The agent ends at a step; <paramref name="reboot"/>: with Windows, which then starts AD DS itself.</summary>
    [Theory]
    [MemberData(nameof(Ends))]
    public void The_end_of_the_agent_at_any_step_leaves_a_usable_database(string step, bool reboot)
    {
        _forest.Database.Before = s =>
        {
            if (s == step)
            {
                throw new AgentEnds();
            }
        };
        Assert.Throws<AgentEnds>(() => Run(_anna));
        _forest.Database.Before = null;
        var exchanged = _forest.Database.Content == "backup";
        if (reboot)
        {
            _forest.Now = _forest.Now.AddMinutes(1);
            _forest.Database.BootedUtc = _forest.Now;
            _forest.Database.Start();
        }

        var restore = Restore();
        restore.Recover();

        Assert.True(_forest.Database.Running);
        Assert.NotNull(restore.Kept);
        if (exchanged && reboot)
        {
            // AD DS has run with the backup's database: the own one never comes back.
            Assert.Equal("backup", _forest.Database.Content);
            Assert.Equal(step == "start backup", restore.Kept.Success);
            Assert.NotEqual(Guid.Parse("22222222-0000-0000-0000-000000000001"), _forest.Invocation);
            restore.SweepCleanup();
            Assert.Equal(["edb.log", "ntds.dit"], _forest.Database.Left);
        }
        else
        {
            AssertOwn();
            Assert.Contains("Nothing was restored", restore.Kept.Error, StringComparison.Ordinal);
        }

        // Nothing is left to recover.
        var steps = _forest.Database.Steps.Count;
        Restore().Recover();
        Assert.Equal(steps, _forest.Database.Steps.Count);
    }

    [Fact]
    public void The_previous_database_stays_until_replication_is_confirmed()
    {
        _forest.Replicates = false;
        _forest.Database.Before = s =>
        {
            if (s.StartsWith("dependents", StringComparison.Ordinal))
            {
                _forest.Replicate(_forest.Partner, inboundResult: 1722);
            }
        };

        var report = Run(_anna);

        Assert.True(report.Restored);
        Assert.Contains(report.Warnings, w => w.Contains("No other domain controller had the restored objects", StringComparison.Ordinal));
        Assert.Contains("bdfu-previous", _forest.Database.Left);
        Assert.Throws<InvalidOperationException>(() => Run(_anna));

        var restore = Restore();
        restore.SweepCleanup();
        Assert.Contains("bdfu-previous", _forest.Database.Left);

        _forest.Replicate(_forest.Partner);
        restore.SweepCleanup();
        Assert.Contains("bdfu-previous", _forest.Database.Left);
        _forest.Now = _forest.Now.AddMinutes(6);
        restore.SweepCleanup();
        Assert.DoesNotContain("bdfu-previous", _forest.Database.Left);
    }

    [Fact]
    public async Task A_result_is_kept_until_the_server_takes_it()
    {
        var restore = Restore();
        restore.Keep(new AdJobResult { JobId = Guid.NewGuid(), Success = true });
        var answers = new Queue<Func<HttpResponseMessage>>([() => throw new HttpRequestException("no route"), () => new HttpResponseMessage(HttpStatusCode.BadGateway), () => new HttpResponseMessage(HttpStatusCode.OK)]);
        using var http = new HttpClient(new Answers(answers)) { BaseAddress = new Uri("http://192.0.2.10/") };

        await Assert.ThrowsAsync<HttpRequestException>(() => restore.DeliverAsync(http, TestContext.Current.CancellationToken));
        await restore.DeliverAsync(http, TestContext.Current.CancellationToken);
        Assert.NotNull(restore.Kept);
        await restore.DeliverAsync(http, TestContext.Current.CancellationToken);
        Assert.Null(restore.Kept);
        await restore.DeliverAsync(http, TestContext.Current.CancellationToken);
    }

    private void AssertOwn()
    {
        Assert.True(_forest.Database.Running);
        Assert.Equal("own", _forest.Database.Content);
        Assert.DoesNotContain(_forest.Database.Left, f => f.StartsWith("bdfu-", StringComparison.Ordinal));
        Assert.False(File.Exists(Path.Combine(_root, "ad-authoritative.json")));
    }

    private sealed class Answers(Queue<Func<HttpResponseMessage>> answers) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(answers.Dequeue()());
    }
}
