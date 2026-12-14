using System.Security.Cryptography;
using Backdafuckup.Core.HyperV;

namespace Backdafuckup.Proxy.HyperV;

/// <summary>
/// The guest state files the host agent reads and writes for the server (spec 2026-12-14-1553, D), in pieces small enough
/// for an agent message. Only configuration, guest state and runtime state files: a recovery checkpoint's are opened
/// read-only, with Hyper-V still allowed to read, write and delete them (a write-capable open of a running VM's file
/// stopped the lab host, spike H1); a restore writes only new files in a staging folder, never one that exists.
/// </summary>
public static class GuestStateFileIo
{
    /// <summary>Size and SHA-256 of a guest state file, read read-only.</summary>
    public static async Task<HyperVHostFile> DescribeAsync(string path, CancellationToken cancellationToken)
    {
        await using var file = OpenRead(path);
        if (file.Length > HyperVGuestStateFiles.MostBytes)
        {
            throw new InvalidOperationException($"{path} has {file.Length} bytes; a guest state file of more than {HyperVGuestStateFiles.MostBytes >> 20} MiB is not taken.");
        }

        var hash = await SHA256.HashDataAsync(file, cancellationToken).ConfigureAwait(false);
        return new HyperVHostFile(path, file.Length, Convert.ToHexStringLower(hash));
    }

    /// <summary>Up to <paramref name="length"/> bytes (at most a piece) at <paramref name="offset"/>; fewer at the end of the file.</summary>
    public static async Task<byte[]> ReadAsync(string path, long offset, long length, CancellationToken cancellationToken)
    {
        if (offset < 0 || length is <= 0 or > HyperVGuestStateFiles.PieceBytes)
        {
            throw new InvalidOperationException($"read-file of {path}: offset {offset} and length {length} (at most {HyperVGuestStateFiles.PieceBytes}) do not make a piece.");
        }

        await using var file = OpenRead(path);
        var data = new byte[(int)Math.Clamp(file.Length - offset, 0, length)];
        file.Position = offset;
        await file.ReadExactlyAsync(data, cancellationToken).ConfigureAwait(false);
        return data;
    }

    /// <summary>
    /// Writes a piece of a staged file: offset 0 creates it and refuses one that exists, any other offset appends exactly at
    /// its end (a piece sent twice, or one missing, fails instead of leaving a file with a gap).
    /// </summary>
    public static async Task WriteAsync(string path, long offset, byte[] data, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(data);
        Staged(path, null);
        if (data.Length > HyperVGuestStateFiles.PieceBytes || offset < 0 || offset + data.Length > HyperVGuestStateFiles.MostBytes)
        {
            throw new InvalidOperationException($"write-file of {path}: {data.Length} bytes at {offset} do not make a piece of a guest state file.");
        }

        if (offset == 0)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        }

        await using var file = new FileStream(path, offset == 0 ? FileMode.CreateNew : FileMode.Open, FileAccess.Write, FileShare.None);
        if (file.Length != offset)
        {
            throw new InvalidOperationException($"write-file of {path}: the file has {file.Length} bytes, the piece is for offset {offset}.");
        }

        file.Position = offset;
        await file.WriteAsync(data, cancellationToken).ConfigureAwait(false);
        await file.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Writes <paramref name="content"/> into the existing file <paramref name="path"/> in place, so that it keeps its
    /// permissions (a VM's guest state file grants the VM's own account access). If the write fails, the old content is
    /// put back.
    /// </summary>
    public static async Task ReplaceContentAsync(string path, byte[] content, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        await using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        var old = new byte[file.Length];
        await file.ReadExactlyAsync(old, cancellationToken).ConfigureAwait(false);
        try
        {
            file.SetLength(0);
            await file.WriteAsync(content, cancellationToken).ConfigureAwait(false);
            file.Flush(flushToDisk: true);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException)
        {
            file.SetLength(0);
            file.Position = 0;
            await file.WriteAsync(old, CancellationToken.None).ConfigureAwait(false);
            file.Flush(flushToDisk: true);
            throw;
        }
    }

    /// <summary>The path of a staged file, checked (and of the extension asked for); throws for any other.</summary>
    public static string Staged(string path, string? extension)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (!Plain(path) || !HyperVGuestStateFiles.IsStaged(path)
            || (extension is not null && !path.EndsWith(extension, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException(
                $"{path} is not a staged {extension ?? "guest state"} file (a .vmcx, .vmgs or .vmrs file in {HyperVGuestStateFiles.ConfigurationFolder} of a folder {HyperVGuestStateFiles.StagingPrefix}*).");
        }

        return path;
    }

    /// <summary>Deletes a staging folder with what it holds; gone already is fine.</summary>
    public static void DropStaging(string folder)
    {
        ArgumentNullException.ThrowIfNull(folder);
        if (!Plain(folder) || !HyperVGuestStateFiles.IsStagingFolder(folder))
        {
            throw new InvalidOperationException($"{folder} is not a staging folder ({HyperVGuestStateFiles.StagingPrefix}*).");
        }

        if (Directory.Exists(folder))
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary><see cref="DropStaging"/>, but a folder that cannot be deleted (a file still open) is named instead of thrown about; null when it is gone.</summary>
    public static string? TryDropStaging(string folder)
    {
        try
        {
            DropStaging(folder);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"The staging folder {folder} with a copy of the guest state could not be removed ({ex.Message}); delete it by hand.";
        }
    }

    /// <summary>A full path without <c>.</c> or <c>..</c> parts: what it names is what the checks see.</summary>
    private static bool Plain(string path) =>
        Path.IsPathFullyQualified(path) && !path.Split('\\', '/').Any(part => part is "." or "..");

    private static FileStream OpenRead(string path)
    {
        if (!Plain(path) || !HyperVGuestStateFiles.IsGuestStateFile(path))
        {
            throw new InvalidOperationException($"{path} is not the full path of a .vmcx, .vmgs or .vmrs file.");
        }

        // Read-only, and Hyper-V may go on reading, writing or deleting it meanwhile.
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, useAsync: true);
    }
}
