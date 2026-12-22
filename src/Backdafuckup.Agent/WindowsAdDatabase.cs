using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.ServiceProcess;
using System.Text;
using System.Text.RegularExpressions;
using Backdafuckup.Agent.Core;
using Microsoft.Win32;

namespace Backdafuckup.Agent;

/// <summary>
/// AD DS of this domain controller: the service NTDS, its database files and ntdsutil. Every path it changes is in or
/// directly below the folders NTDS itself names in the registry.
/// </summary>
internal sealed class WindowsAdDatabase : IAdDatabase
{
    private const string Service = "NTDS";
    private const string Parameters = @"SYSTEM\CurrentControlSet\Services\NTDS\Parameters";
    private const string RestoredValue = "Database restored from backup";
    private static readonly TimeSpan ServiceWait = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan NtdsutilLimit = TimeSpan.FromHours(1);
    private static readonly Regex Engine = new Regex(@"^(edb.*\.(log|chk|jrs|jtx)|temp\.edb|.*\.jfm)$", RegexOptions.IgnoreCase);

    private WindowsAdDatabase(string file, IReadOnlyList<string> folders)
    {
        File = file;
        Folders = folders;
    }

    public string File { get; }

    public IReadOnlyList<string> Folders { get; }

    public bool Running
    {
        get
        {
            using (var service = new ServiceController(Service))
            {
                return service.Status == ServiceControllerStatus.Running;
            }
        }
    }

    public DateTime BootedUtc => DateTime.UtcNow - TimeSpan.FromMilliseconds(NativeUptime.Milliseconds());

    public bool MarkedRestored
    {
        get
        {
            using (var key = Registry.LocalMachine.OpenSubKey(Parameters))
            {
                return key?.GetValue(RestoredValue) is int value && value != 0;
            }
        }

        set
        {
            using (var key = Registry.LocalMachine.OpenSubKey(Parameters, true) ?? throw new IOException($@"HKLM\{Parameters} is missing."))
            {
                if (value)
                {
                    key.SetValue(RestoredValue, 1, RegistryValueKind.DWord);
                }
                else
                {
                    key.DeleteValue(RestoredValue, false);
                }

                key.Flush();
            }
        }
    }

    /// <summary>The database as the registry names it; null (with the reason in the log) if it is not there.</summary>
    public static WindowsAdDatabase? TryCreate(AgentLog log)
    {
        try
        {
            using (var key = Registry.LocalMachine.OpenSubKey(Parameters))
            {
                if (key?.GetValue("DSA Database file") is not string file || !System.IO.File.Exists(file))
                {
                    log.Write("The directory database of this domain controller was not found; authoritative restores are not offered.");
                    return null;
                }

                var folders = new[] { Path.GetDirectoryName(file), key.GetValue("Database log files path") as string, key.GetValue("DSA Working Directory") as string }
                    .Where(f => !string.IsNullOrEmpty(f) && Directory.Exists(f)).Select(f => Path.GetFullPath(f!).TrimEnd('\\')).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                return new WindowsAdDatabase(Path.GetFullPath(file), folders);
            }
        }
        catch (Exception ex) when (ex is System.Security.SecurityException || ex is UnauthorizedAccessException || ex is IOException || ex is ArgumentException)
        {
            log.Write($"The directory database of this domain controller could not be found ({ex.Message}); authoritative restores are not offered.");
            return null;
        }
    }

    public IReadOnlyList<string> Stop()
    {
        using (var service = new ServiceController(Service))
        {
            var running = service.DependentServices.Where(d => d.Status != ServiceControllerStatus.Stopped).Select(d => d.ServiceName).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            try
            {
                // Stops the services that depend on it first.
                if (service.Status != ServiceControllerStatus.Stopped)
                {
                    service.Stop();
                }

                service.WaitForStatus(ServiceControllerStatus.Stopped, ServiceWait);
            }
            catch (Exception ex) when (ex is InvalidOperationException || ex is System.ServiceProcess.TimeoutException || ex is System.ComponentModel.Win32Exception)
            {
                throw new InvalidOperationException($"AD DS (service {Service}) did not stop: {Reason(ex)}", ex);
            }

            return running;
        }
    }

    public void Start()
    {
        using (var service = new ServiceController(Service))
        {
            try
            {
                if (service.Status == ServiceControllerStatus.Stopped)
                {
                    service.Start();
                }

                service.WaitForStatus(ServiceControllerStatus.Running, ServiceWait);
            }
            catch (Exception ex) when (ex is InvalidOperationException || ex is System.ServiceProcess.TimeoutException || ex is System.ComponentModel.Win32Exception)
            {
                throw new InvalidOperationException($"AD DS (service {Service}) did not start: {Reason(ex)}", ex);
            }
        }
    }

    public IReadOnlyList<string> StartDependents(IReadOnlyList<string> services)
    {
        var problems = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in services)
        {
            try
            {
                using (var service = new ServiceController(name))
                {
                    if (service.Status == ServiceControllerStatus.Stopped)
                    {
                        service.Start();
                    }
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException || ex is System.ComponentModel.Win32Exception)
            {
                problems[name] = Reason(ex);
            }
        }

        // DNS waits for the first synchronization: about half a minute.
        var until = DateTime.UtcNow + TimeSpan.FromMinutes(3);
        foreach (var name in services.Where(s => !problems.ContainsKey(s)))
        {
            try
            {
                using (var service = new ServiceController(name))
                {
                    var left = until - DateTime.UtcNow;
                    service.WaitForStatus(ServiceControllerStatus.Running, left > TimeSpan.FromSeconds(1) ? left : TimeSpan.FromSeconds(1));
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException || ex is System.ServiceProcess.TimeoutException || ex is System.ComponentModel.Win32Exception)
            {
                problems[name] = Reason(ex);
            }
        }

        return problems.Select(p => $"{p.Key} ({p.Value.TrimEnd('.')})").ToList();
    }

    public bool IsClean(string dit)
    {
        var output = new StringBuilder();
        using (var process = WindowsAdEnvironment.Start(Path.Combine(Environment.SystemDirectory, "esentutl.exe"), $"/mh \"{dit}\"", Environment.SystemDirectory,
            line => { lock (output) { output.AppendLine(line); } }))
        {
            if (!process.WaitForExit(120000))
            {
                process.Kill();
                return false;
            }

            process.WaitForExit();
            lock (output)
            {
                // Not localized, also on a German Windows.
                return output.ToString().IndexOf("State: Clean Shutdown", StringComparison.OrdinalIgnoreCase) >= 0;
            }
        }
    }

    public long Size(string file) => new FileInfo(file).Length;

    public void CreateFolder(string folder)
    {
        Own(folder);
        if (Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any())
        {
            throw new IOException($"{folder} exists and is not empty.");
        }

        WindowsAdEnvironment.Create(folder);
    }

    public void DeleteFolder(string folder)
    {
        Own(folder);
        Directory.Delete(folder, true);
    }

    public IReadOnlyList<string> Files(string folder) => Directory.Exists(folder) ? Directory.GetFiles(folder) : Array.Empty<string>();

    public bool IsEngineFile(string file) => Engine.IsMatch(Path.GetFileName(file));

    public void Copy(string from, string to)
    {
        Inside(to);
        System.IO.File.Copy(from, to, false);
    }

    public void Move(string from, string to)
    {
        Inside(from);
        Inside(to);
        System.IO.File.Move(from, to);
    }

    public void Delete(string file)
    {
        Inside(file);
        System.IO.File.Delete(file);
    }

    public void Replace(string replacement, string current, string previous)
    {
        Inside(replacement);
        Inside(current);
        Inside(previous);
        System.IO.File.Replace(replacement, current, previous, true);
    }

    public AdToolResult Ntdsutil(IReadOnlyList<string> commands, string folder)
    {
        Own(folder);
        var output = new StringBuilder();
        var arguments = string.Join(" ", commands.Select(c => "\"" + c.Replace("\"", "\\\"") + "\""));
        using (var process = WindowsAdEnvironment.Start(Path.Combine(Environment.SystemDirectory, "ntdsutil.exe"), arguments, folder, line => { lock (output) { output.AppendLine(line); } }))
        {
            if (!process.WaitForExit((int)NtdsutilLimit.TotalMilliseconds))
            {
                process.Kill();
                process.WaitForExit();
                return new AdToolResult { ExitCode = -1, Output = $"ntdsutil did not finish within {NtdsutilLimit.TotalMinutes:0} minutes" };
            }

            process.WaitForExit();
            lock (output)
            {
                return new AdToolResult { ExitCode = process.ExitCode, Output = output.ToString() };
            }
        }
    }

    public void EndNtdsutil(DateTime sinceUtc)
    {
        foreach (var process in Process.GetProcessesByName("ntdsutil"))
        {
            using (process)
            {
                try
                {
                    if (process.StartTime.ToUniversalTime() >= sinceUtc.AddSeconds(-1))
                    {
                        process.Kill();
                        process.WaitForExit(30000);
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException || ex is System.ComponentModel.Win32Exception)
                {
                    // Ended by itself meanwhile; if not, putting the database back says what is in the way.
                }
            }
        }
    }

    /// <summary>ntdsutil writes its lists as UTF-16 without a byte order mark.</summary>
    public string ReadText(string file)
    {
        var bytes = System.IO.File.ReadAllBytes(file);
        var utf16 = bytes.Length >= 2 && (bytes[1] == 0 || (bytes[0] == 0xFF && bytes[1] == 0xFE));
        return (utf16 ? Encoding.Unicode : Encoding.UTF8).GetString(bytes).TrimStart('\uFEFF');
    }

    private static string Reason(Exception ex) => (ex.InnerException ?? ex).Message;

    /// <summary>One of our own folders (<c>bdfu-…</c>) directly in a folder of NTDS.</summary>
    private void Own(string folder)
    {
        var full = Path.GetFullPath(folder).TrimEnd('\\');
        if (!Path.GetFileName(full).StartsWith("bdfu-", StringComparison.OrdinalIgnoreCase) || !Folders.Contains(Path.GetDirectoryName(full), StringComparer.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"{folder} is not a folder of an authoritative restore; not changed.");
        }
    }

    /// <summary>A file of ours, or the database or an engine file of NTDS itself.</summary>
    private void Inside(string file)
    {
        var full = Path.GetFullPath(file);
        var folder = Path.GetDirectoryName(full)!;
        if (Folders.Contains(folder, StringComparer.OrdinalIgnoreCase) && (IsEngineFile(full) || string.Equals(full, File, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        Own(folder);
    }

    private static class NativeUptime
    {
        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        private static extern ulong GetTickCount64();

        public static double Milliseconds() => GetTickCount64();
    }
}
