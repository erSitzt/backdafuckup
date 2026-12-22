using System.Globalization;
using Backdafuckup.Agent.Core;
using Backdafuckup.Agent.Protocol;

namespace Backdafuckup.Agent.Tests;

/// <summary>
/// A domain with two domain controllers for authoritative restores: dc1 with the agent, dc2 as its partner, the replication
/// attributes of both, and dc1's database files. Starting AD DS with the backup's database gives the chosen objects raised
/// version numbers on dc1 and, unless <see cref="Replicates"/> is off, on dc2.
/// </summary>
internal sealed class InMemoryAdForest
{
    public const string Domain = "DC=corp,DC=example";
    public const string Dc2 = "dc2.corp.example";
    public const string Dc1Settings = "CN=NTDS Settings,CN=DC1,CN=Servers,CN=Site,CN=Sites,CN=Configuration," + Domain;
    public const string Dc2Settings = "CN=NTDS Settings,CN=DC2,CN=Servers,CN=Site,CN=Sites,CN=Configuration," + Domain;
    public static readonly Guid Dc1Id = Guid.Parse("11111111-0000-0000-0000-000000000001");
    public static readonly Guid Dc2Id = Guid.Parse("11111111-0000-0000-0000-000000000002");

    public InMemoryAdForest(string root, Func<InMemoryDirectory, InMemoryDirectory, FakeAdEnvironment> environment)
    {
        Backup = Directory("dc1:50000");
        Live = Directory("dc1:389");
        Partner = Directory(Dc2 + ":389");
        Partner.RootExtras["dsServiceName"] = Dc2Settings;
        Env = environment(Backup, Live);
        Env.Partners[Dc2] = Partner;
        Database = new FakeAdDatabase(Env, Env.Join(Path.GetPathRoot(root) is "/" && Env.WorkRoot.StartsWith('/') ? root : @"C:\Windows", "NTDS"), Started);
        Env.Database = Database;
        foreach (var directory in new[] { Live, Partner })
        {
            Replicate(directory);
        }
    }

    public InMemoryDirectory Backup { get; }

    public InMemoryDirectory Live { get; }

    public InMemoryDirectory Partner { get; }

    public FakeAdEnvironment Env { get; }

    public FakeAdDatabase Database { get; }

    /// <summary>The database's invocation ID; a start with the restored mark makes a new one.</summary>
    public Guid Invocation { get; private set; } = Guid.Parse("22222222-0000-0000-0000-000000000001");

    /// <summary>The partner takes over the restored objects.</summary>
    public bool Replicates { get; set; } = true;

    public DateTime Now { get; set; } = new(2026, 12, 22, 10, 0, 0, DateTimeKind.Utc);

    public static object[] MetaData(long version, Guid origin, long usn, string attribute = "description") =>
        [string.Create(CultureInfo.InvariantCulture, $"<DS_REPL_ATTR_META_DATA><pszAttributeName>{attribute}</pszAttributeName><dwVersion>{version}</dwVersion><uuidLastOriginatingDsaInvocationID>{origin}</uuidLastOriginatingDsaInvocationID><usnOriginatingChange>{usn}</usnOriginatingChange></DS_REPL_ATTR_META_DATA>\0")];

    /// <summary>An object on every directory; the backup's and the live version differ as given.</summary>
    public Guid Add(string dn, string objectClass, string backupPassword = "1", string? livePassword = "1", params (string Name, object[] Values)[] more)
    {
        var id = Guid.NewGuid();
        object[] classes = objectClass == "computer" ? ["top", "person", "user", "computer"] : ["top", objectClass];
        Backup.Add(dn, id, [("objectClass", classes), ("pwdLastSet", [backupPassword]), ("sAMAccountName", [AdText.RdnValue(dn)]), .. more]);
        if (livePassword is not null)
        {
            foreach (var directory in new[] { Live, Partner })
            {
                directory.Add(dn, id, [("objectClass", classes), ("pwdLastSet", [livePassword]), ("sAMAccountName", [AdText.RdnValue(dn)]), ("uSNChanged", ["10"]), (AdReplicationNames.Attributes, MetaData(3, Dc2Id, 5)), .. more]);
            }
        }

        return id;
    }

    /// <summary>The partner has the objects, but its replication has not ended with a success yet.</summary>
    public bool StillReplicating { get; set; }

    /// <summary>The replication state of both DCs as it is now.</summary>
    public void Replicate(InMemoryDirectory directory, long inboundResult = 0, long knownUsn = 100)
    {
        var (sourceDn, sourceId) = directory == Partner ? (Dc1Settings, Dc1Id) : (Dc2Settings, Dc2Id);
        foreach (var partition in new[] { Domain, "CN=Configuration," + Domain, directory.SchemaDn })
        {
            var head = directory.Find(partition, true)!;
            head.Attributes["msDS-NCReplInboundNeighbors"] = [$"<DS_REPL_NEIGHBOR><pszSourceDsaDN>{sourceDn}</pszSourceDsaDN><uuidSourceDsaObjGuid>{sourceId}</uuidSourceDsaObjGuid><dwLastSyncResult>{inboundResult}</dwLastSyncResult><ftimeLastSyncSuccess>{Now:yyyy-MM-ddTHH:mm:ssZ}</ftimeLastSyncSuccess></DS_REPL_NEIGHBOR>\0"];
            head.Attributes["msDS-NCReplCursors"] = [$"<DS_REPL_CURSOR><uuidSourceDsaInvocationID>{Invocation}</uuidSourceDsaInvocationID><usnAttributeFilter>{knownUsn}</usnAttributeFilter></DS_REPL_CURSOR>\0"];
        }
    }

    private InMemoryDirectory Directory(string endpoint)
    {
        var directory = new InMemoryDirectory(endpoint, Domain);
        directory.RootExtras["dsServiceName"] = Dc1Settings;
        directory.RootExtras["isSynchronized"] = "TRUE";
        directory.Add(Domain, Guid.Parse("33333333-0000-0000-0000-000000000001"), ("objectClass", ["top", "domain", "domainDNS"]), ("fSMORoleOwner", [Dc1Settings]));
        directory.Add("CN=Configuration," + Domain, Guid.Parse("33333333-0000-0000-0000-000000000002"), ("objectClass", ["top", "configuration"]));
        directory.Add(directory.SchemaDn, Guid.Parse("33333333-0000-0000-0000-000000000003"), ("objectClass", ["top", "dMD"]), ("fSMORoleOwner", [Dc2Settings]));
        foreach (var (settings, id, host) in new[] { (Dc1Settings, Dc1Id, "dc1.corp.example"), (Dc2Settings, Dc2Id, Dc2) })
        {
            directory.Add(AdText.Parent(settings)!, Guid.NewGuid(), ("objectClass", ["top", "server"]), ("dNSHostName", [host]));
            directory.Add(settings, id, ("objectClass", ["top", "applicationSettings", "nTDSDSA"]), ("msDS-hasMasterNCs", [Domain]), ("invocationId", [Invocation.ToByteArray()]));
        }

        return directory;
    }

    /// <summary>AD DS starts: with the mark a new invocation ID; with the backup's database the authoritative objects are raised.</summary>
    private void Started(bool marked, bool backup, IReadOnlyCollection<Guid> authoritative, long increase)
    {
        if (marked)
        {
            Invocation = Guid.NewGuid();
            Live.Find(Dc1Settings, true)!.Attributes["invocationId"] = [Invocation.ToByteArray()];
        }

        Now = Now.AddSeconds(5);
        Replicate(Live);
        Replicate(Partner, StillReplicating ? 8461 : 0);
        if (!backup)
        {
            return;
        }

        foreach (var directory in Replicates ? new[] { Live, Partner } : [Live])
        {
            foreach (var record in Backup.Records.Where(r => authoritative.Any(a => Backup.Find(a) is { } top && (r.Guid == a || r.Dn.EndsWith("," + top.Dn, StringComparison.OrdinalIgnoreCase)))))
            {
                var now = directory.Find(record.Guid!.Value);
                if (now is not null)
                {
                    directory.Records.Remove(now);
                }

                directory.Add(record.Dn, record.Guid.Value, [.. record.Attributes.Where(a => a.Key is not ("memberOf" or "member")).Select(a => (a.Key, a.Value.ToArray())),
                    (AdReplicationNames.Attributes, MetaData(1 + increase, Invocation, 200)), .. now is null ? Array.Empty<(string, object[])>() : [("member", now.Values("member").ToArray())]]);
            }
        }
    }

    private static class AdReplicationNames
    {
        public const string Attributes = "msDS-ReplAttributeMetaData";
    }
}

/// <summary>NTDS with its files on disk ("own" or "backup" in ntds.dit); any step can fail or end the agent.</summary>
internal sealed class FakeAdDatabase : IAdDatabase
{
    private readonly FakeAdEnvironment _env;
    private readonly Action<bool, bool, IReadOnlyCollection<Guid>, long> _started;
    private readonly HashSet<Guid> _authoritative = [];
    private long _increase = 100000;

    public FakeAdDatabase(FakeAdEnvironment env, string folder, Action<bool, bool, IReadOnlyCollection<Guid>, long> started)
    {
        _env = env;
        _started = started;
        Folders = [folder];
        File = env.Join(folder, "ntds.dit");
        Directory.CreateDirectory(env.Map(folder));
        System.IO.File.WriteAllText(env.Map(File), "own");
        System.IO.File.WriteAllText(env.Map(env.Join(folder, "edb.log")), "own log");
        System.IO.File.WriteAllText(env.Map(env.Join(folder, "edb.chk")), "own checkpoint");
    }

    public string File { get; }

    public IReadOnlyList<string> Folders { get; }

    public bool Running { get; set; } = true;

    public DateTime BootedUtc { get; set; } = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

    public bool MarkedRestored { get; set; }

    /// <summary>What was done, in order; <see cref="Before"/> sees each step first.</summary>
    public List<string> Steps { get; } = [];

    /// <summary>Throws to fail a step, or an <see cref="AgentEnds"/> to simulate the end of the agent.</summary>
    public Action<string>? Before { get; set; }

    /// <summary>ntdsutil ends with 0 but restores nothing.</summary>
    public bool NtdsutilFindsNothing { get; set; }

    public IReadOnlyList<string>? Commands { get; private set; }

    public string Content => System.IO.File.ReadAllText(_env.Map(File));

    /// <summary>What is in NTDS's folder, with the folders of a restore.</summary>
    public List<string> Left => [.. Directory.GetFileSystemEntries(_env.Map(Folders[0])).Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal)];

    public IReadOnlyList<string> Stop()
    {
        Step("stop");
        Running = false;
        return ["Kdc", "DNS"];
    }

    public void Start()
    {
        Step(Content == "backup" ? "start backup" : "start own");
        _started(MarkedRestored, Content == "backup", _authoritative, _increase);
        MarkedRestored = false;
        Running = true;
        System.IO.File.WriteAllText(_env.Map(_env.Join(Folders[0], "edb.log")), "new log");
    }

    public IReadOnlyList<string> StartDependents(IReadOnlyList<string> services)
    {
        Step($"dependents {string.Join(",", services)}");
        return [];
    }

    public bool IsClean(string dit) => System.IO.File.ReadAllText(_env.Map(dit)) is "own" or "backup";

    public long Size(string file) => new FileInfo(_env.Map(file)).Length;

    public void CreateFolder(string folder) => Directory.CreateDirectory(_env.Map(folder));

    public void DeleteFolder(string folder)
    {
        Step("delete " + Path.GetFileName(_env.Map(folder)));
        Directory.Delete(_env.Map(folder), true);
    }

    public IReadOnlyList<string> Files(string folder) =>
        Directory.Exists(_env.Map(folder)) ? [.. Directory.GetFiles(_env.Map(folder)).Select(f => _env.Join(folder, Path.GetFileName(f)))] : [];

    public bool IsEngineFile(string file) => file.EndsWith(".log", StringComparison.Ordinal) || file.EndsWith(".chk", StringComparison.Ordinal);

    public void Copy(string from, string to)
    {
        Step("copy");
        System.IO.File.Copy(_env.Map(from), _env.Map(to));
    }

    public void Move(string from, string to)
    {
        Step("move");
        System.IO.File.Move(_env.Map(from), _env.Map(to));
    }

    public void Delete(string file) => System.IO.File.Delete(_env.Map(file));

    public void Replace(string replacement, string current, string previous)
    {
        Step("replace");
        if (NtdsutilOrphan)
        {
            throw new IOException("The file is used by another process.");
        }

        System.IO.File.Replace(_env.Map(replacement), _env.Map(current), _env.Map(previous));
    }

    public AdToolResult Ntdsutil(IReadOnlyList<string> commands, string folder)
    {
        Step("ntdsutil");
        Commands = commands;
        var ids = commands.Where(c => c.StartsWith("restore ", StringComparison.Ordinal)).Select(c => Guid.Parse(c.Split("<GUID=")[1][..36])).ToList();
        if (commands.FirstOrDefault(c => c.Contains(" verinc ", StringComparison.Ordinal)) is { } raised)
        {
            _increase = long.Parse(raised.Split(' ')[^1], CultureInfo.InvariantCulture);
        }

        if (!NtdsutilFindsNothing)
        {
            _authoritative.UnionWith(ids);
        }

        System.IO.File.WriteAllLines(_env.Map(_env.Join(folder, "ar_20261222-100000_objects.txt")), NtdsutilFindsNothing ? [] : ids.Select(i => $"{i:D};CN=x"));
        return new AdToolResult { ExitCode = 0, Output = "Gefundene Einträge: 0" };
    }

    /// <summary>An ntdsutil of the ended agent still holds the database.</summary>
    public bool NtdsutilOrphan { get; set; }

    public void EndNtdsutil(DateTime sinceUtc) => NtdsutilOrphan = false;

    public string ReadText(string file) => System.IO.File.ReadAllText(_env.Map(file));

    private void Step(string name)
    {
        Before?.Invoke(name);
        Steps.Add(name);
    }
}

/// <summary>The agent's process ended in the middle: nothing of it runs any more, so nothing may handle this.</summary>
internal sealed class AgentEnds : OutOfMemoryException;
