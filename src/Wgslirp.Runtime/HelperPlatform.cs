using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Wgslirp.Protocol;

namespace Wgslirp.Runtime;

public sealed record HelperExecutable(string Path, HelperTarget Target, string? Version);

public static class HelperDiscovery
{
    public static HelperTarget CurrentTarget() => new(
        OperatingSystem.IsLinux() ? "linux" :
        OperatingSystem.IsWindows() ? "windows" :
        OperatingSystem.IsMacOS() ? "darwin" : "unsupported",
        RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => "amd64",
            Architecture.Arm64 => "arm64",
            _ => "unsupported",
        });

    public static string ExecutableName(HelperTarget target)
    {
        if ((target.Os, target.Architecture) is not
            (("linux", "amd64" or "arm64") or ("windows", "amd64") or ("darwin", "amd64" or "arm64")))
            throw new HelperProtocolException("unsupported_platform");
        return target.Os == "windows" ? "wgslirp-helper.exe" : "wgslirp-helper";
    }

    // Only trusted development code can opt out of bundled binary verification.
    // This override is deliberately absent from ordinary plugin configuration.
    public static async Task<HelperExecutable> ResolveAsync(
        string bundleRoot, string? developmentPath = null, CancellationToken cancellationToken = default)
    {
        var target = CurrentTarget();
        string executableName = ExecutableName(target);
        if (developmentPath is not null)
        {
            if (!System.IO.Path.IsPathFullyQualified(developmentPath) || !File.Exists(developmentPath))
            {
                throw new HelperProtocolException("helper_path_invalid");
            }

            return new HelperExecutable(developmentPath, target, null);
        }

        string digest = HelperBundle.Digest(target);
        string path = System.IO.Path.Combine(System.IO.Path.GetFullPath(bundleRoot),
            target.Os + "-" + target.Architecture, executableName);
        if (!File.Exists(path))
        {
            throw new HelperProtocolException("helper_missing");
        }

        await using var binary = File.OpenRead(path);
        string actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(binary, cancellationToken));
        if (actual != digest)
        {
            throw new HelperProtocolException("helper_checksum_mismatch");
        }

        return new HelperExecutable(path, target, HelperBundle.BinaryVersion);
    }
}

public interface IHelperPlatform
{
    Process Launch(HelperExecutable executable);
    void Terminate(Process process);
}

public sealed class NativeHelperPlatform : IHelperPlatform
{
    public Process Launch(HelperExecutable executable)
    {
        var start = new ProcessStartInfo(executable.Path)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        try
        {
            return Process.Start(start) ?? throw new HelperProtocolException("helper_launch_failed");
        }
        catch (Win32Exception error) when (!OperatingSystem.IsWindows() && error.NativeErrorCode == 13)
        {
            // Already executable installations require no ownership or permission changes.
            var mode = File.GetUnixFileMode(executable.Path);
            if ((mode & UnixFileMode.UserExecute) != 0)
            {
                throw;
            }

            File.SetUnixFileMode(executable.Path, mode | UnixFileMode.UserExecute);
            return Process.Start(start) ?? throw new HelperProtocolException("helper_launch_failed");
        }
    }

    public void Terminate(Process process)
    {
        if (!process.HasExited)
        {
            process.Kill(entireProcessTree: true);
        }
    }
}

