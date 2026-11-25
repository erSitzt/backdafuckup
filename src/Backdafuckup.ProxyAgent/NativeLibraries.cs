using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Backdafuckup.ProxyAgent;

/// <summary>
/// The agent is one file, and an update replaces only that file: OpenVmfs's native library (the VMFS reader of stage 4)
/// travels inside it as a resource and is written next to the program, under <c>native/&lt;hash&gt;/</c>, the first time
/// the reader needs it. A build without the resource (run from the build output) loads it the usual way.
/// </summary>
internal static class NativeLibraries
{
    private const string OpenVmfs = "openvmfs_c";

    private static readonly Lazy<IntPtr> OpenVmfsHandle = new(() => Extract(OpenVmfs), LazyThreadSafetyMode.ExecutionAndPublication);

    private static Action<string> _log = _ => { };

    private static int _registered;

    /// <summary>Once per process (a second resolver for the assembly would throw).</summary>
    public static void Register(Action<string> log)
    {
        _log = log;
        if (Interlocked.Exchange(ref _registered, 1) == 1)
        {
            return;
        }

        NativeLibrary.SetDllImportResolver(typeof(global::OpenVmfs.VmfsVolume).Assembly, (name, _, _) => name == OpenVmfs ? OpenVmfsHandle.Value : IntPtr.Zero);
    }

    /// <summary>The library from the agent's resources, written once per version; zero when the agent carries none (the default search follows).</summary>
    private static IntPtr Extract(string name)
    {
        var file = OperatingSystem.IsWindows() ? $"{name}.dll" : $"lib{name}.so";
        using var stream = typeof(NativeLibraries).Assembly.GetManifestResourceStream($"native/{file}");
        if (stream is null)
        {
            return IntPtr.Zero;
        }

        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        var bytes = copy.ToArray();
        var hash = Convert.ToHexStringLower(SHA256.HashData(bytes))[..16];
        var root = Path.Combine(Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory, "native");
        var target = Path.Combine(root, hash, file);
        try
        {
            if (!File.Exists(target) || new FileInfo(target).Length != bytes.Length)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                var temporary = $"{target}.{Environment.ProcessId}.tmp";
                File.WriteAllBytes(temporary, bytes);
                File.Move(temporary, target, overwrite: true);
                _log($"Native library {file} written to {target}.");
            }

            // Libraries of earlier agent versions go.
            foreach (var old in Directory.EnumerateDirectories(root).Where(d => !string.Equals(Path.GetFileName(d), hash, StringComparison.Ordinal)))
            {
                try
                {
                    Directory.Delete(old, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // In use or locked: next time.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log($"Native library {file} cannot be written to {target}: {ex.Message}. Disks on VMFS datastores are read by the server.");
            return IntPtr.Zero;
        }

        return NativeLibrary.Load(target);
    }
}
