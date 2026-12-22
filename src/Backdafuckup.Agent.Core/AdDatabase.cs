using System;
using System.Collections.Generic;

namespace Backdafuckup.Agent.Core;

/// <summary>
/// The domain controller's own directory database and its AD DS service, for an authoritative restore. Folders that are
/// created, and files that are moved, are only ever in or below the database, log and working folder of NTDS.
/// </summary>
public interface IAdDatabase
{
    /// <summary>The live database, e.g. <c>C:\Windows\NTDS\ntds.dit</c> (<c>NTDS\Parameters\DSA Database file</c>).</summary>
    string File { get; }

    /// <summary>The folders with the database, its logs and the working files, without duplicates; the database's first.</summary>
    IReadOnlyList<string> Folders { get; }

    /// <summary>The AD DS service (NTDS) runs.</summary>
    bool Running { get; }

    /// <summary>When Windows started.</summary>
    DateTime BootedUtc { get; }

    /// <summary>
    /// <c>NTDS\Parameters\Database restored from backup</c>: set, NTDS takes a new invocation ID at its next start (and
    /// clears it), so partners do not mistake the older database for one they know.
    /// </summary>
    bool MarkedRestored { get; set; }

    /// <summary>Stops AD DS with the services that depend on it; returns those that ran.</summary>
    IReadOnlyList<string> Stop();

    void Start();

    /// <summary>Starts the dependent services; returns those that do not run after a while, with the reason.</summary>
    IReadOnlyList<string> StartDependents(IReadOnlyList<string> services);

    /// <summary><c>esentutl /mh</c> reports a clean shutdown.</summary>
    bool IsClean(string dit);

    long Size(string file);

    /// <summary>Creates an empty folder that only SYSTEM and Administrators may access.</summary>
    void CreateFolder(string folder);

    void DeleteFolder(string folder);

    /// <summary>The files in a folder (not below); empty if it is not there.</summary>
    IReadOnlyList<string> Files(string folder);

    /// <summary>Whether a file belongs to the database engine: logs, checkpoint, reserve logs, flush map, temporary database.</summary>
    bool IsEngineFile(string file);

    void Copy(string from, string to);

    void Move(string from, string to);

    void Delete(string file);

    /// <summary>
    /// In one step (ReplaceFile): <paramref name="current"/> becomes <paramref name="previous"/> and
    /// <paramref name="replacement"/> takes its place, all on one volume. A DC without a database does not start Windows
    /// normally, so there is no moment without one.
    /// </summary>
    void Replace(string replacement, string current, string previous);

    /// <summary>Runs ntdsutil with these menu commands (it writes its lists into <paramref name="folder"/>).</summary>
    AdToolResult Ntdsutil(IReadOnlyList<string> commands, string folder);

    /// <summary>Ends an ntdsutil that outlived the agent that started it: it holds the database open. Only ones started since.</summary>
    void EndNtdsutil(DateTime sinceUtc);

    string ReadText(string file);
}
