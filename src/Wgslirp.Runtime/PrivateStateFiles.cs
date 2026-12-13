using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Wgslirp.Protocol;

namespace Wgslirp.Runtime;

/// <summary>Filesystem permissions and durable rename handling live outside policy logic.</summary>
internal static class PrivateStateFiles
{
    public static void EnsureDirectory(string path, string durabilityAnchor, Action<string> synchronizeDirectory)
    {
        if (!Directory.Exists(durabilityAnchor)) throw new HelperProtocolException("state_anchor_missing");
        RejectLink(path);
        if (OperatingSystem.IsWindows())
        {
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!,
                FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));
            var directory = new DirectoryInfo(path);
            if (!directory.Exists) directory.Create(security);
            directory.SetAccessControl(security);
        }
        else
        {
            Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        // Re-sync the owned chain on reopen, including directories left by failed initialization.
        // The caller guarantees the anchor's own entry; no access above it is required.
        for (string directory = path; ; directory = Path.GetDirectoryName(directory)!)
        {
            synchronizeDirectory(directory);
            if (string.Equals(directory, durabilityAnchor,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) break;
        }
    }

    public static void RejectLink(string path)
    {
        if (File.Exists(path) || Directory.Exists(path))
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            {
                throw new HelperProtocolException("state_path_invalid");
            }
        }
    }

    public static FileStream Create(string path, FileMode mode)
    {
        RejectLink(path);
        var options = new FileStreamOptions
        {
            Mode = mode, Access = FileAccess.ReadWrite, Share = FileShare.None,
            Options = FileOptions.Asynchronous,
        };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        var file = new FileStream(path, options);
        try
        {
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            return file;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    public static async Task WriteAsync(string path, byte[] bytes, CancellationToken cancellationToken,
        Action<string> synchronizeDirectory)
    {
        RejectLink(path);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var file = Create(temporary, FileMode.CreateNew))
            {
                await file.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                await file.FlushAsync(cancellationToken).ConfigureAwait(false);
                file.Flush(flushToDisk: true);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite: true);
            synchronizeDirectory(Path.GetDirectoryName(path)!);
        }
        finally
        {
            Array.Clear(bytes);
            File.Delete(temporary);
        }
    }

    internal static void SynchronizeDirectory(string path)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return;
        // O_DIRECTORY differs between Linux architectures. Let libc select the
        // native flags while retaining directory-only validation and ownership.
        IntPtr directory = OpenDirectory(path);
        if (directory == IntPtr.Zero) throw new HelperProtocolException("state_sync_failed");
        try
        {
            if (Fsync(DirectoryDescriptor(directory)) != 0)
                throw new HelperProtocolException("state_sync_failed");
        }
        finally { CloseDirectory(directory); }
    }

    [DllImport("libc", EntryPoint = "opendir", SetLastError = true)]
    private static extern IntPtr OpenDirectory(string path);
    [DllImport("libc", EntryPoint = "dirfd", SetLastError = true)]
    private static extern int DirectoryDescriptor(IntPtr directory);
    [DllImport("libc", EntryPoint = "closedir", SetLastError = true)]
    private static extern int CloseDirectory(IntPtr directory);
    [DllImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static extern int Fsync(int descriptor);
}

