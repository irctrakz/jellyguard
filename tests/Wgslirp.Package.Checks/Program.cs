using System.IO.Compression;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

internal static class Program
{
    internal static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException("J6 package check failed: " + message);
    }

    public static async Task Main(string[] args)
    {
        Check(args.Length == 2, "supply clean and newer package paths");
        string root = Path.Combine(Path.GetTempPath(), "wgslirp-j6-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string original = Install(args[0], root), upgrade = Install(args[1], root);
            Check(Version.Parse(Path.GetFileName(upgrade)[8..]) > Version.Parse(Path.GetFileName(original)[8..]), "upgrade version increases");
            RejectionRegressions(original, root);
            var native = Wgslirp.Runtime.HelperDiscovery.CurrentTarget();
            string nativeHelper = Path.Combine(original, "helpers", native.Os + "-" + native.Architecture,
                Wgslirp.Runtime.HelperDiscovery.ExecutableName(native));
            if (!File.Exists(nativeHelper))
            {
                Console.WriteLine("Passed J6 isolated packaged assembly/dependency identities, embedded pins, both helper hashes and missing/substituted/stale-pin regressions. This package contains no helper for this native target; live package lifecycle acceptance was not run.");
                return;
            }
            string? baseline = null, template = null;
            foreach (string versionPath in new[] { original, upgrade, original })
            {
                if (!Directory.Exists(versionPath)) Install(args[0], root);
                var context = new PackageContext(versionPath);
                try
                {
                    // Load the runner again in the package context. Every non-framework dependency
                    // must come from this version's ZIP, never from the harness/default context.
                    var runner = context.LoadFromAssemblyPath(typeof(Program).Assembly.Location).GetType("PackagePhase")!;
                    var result = await (Task<string[]>)runner.GetMethod("RunAsync")!.Invoke(null,
                        [versionPath, Path.Combine(root, "server-data"), Path.Combine(AppContext.BaseDirectory, "fixtures/sessions.json"), baseline, template])!;
                    baseline = result[0]; template = result[1];
                }
                finally { context.Unload(); }
                if (versionPath == original) Directory.Delete(original, true);
            }
            Console.WriteLine("Passed J6 isolated packaged-runtime install, upgrade and rollback: one helper per phase, stopped/reaped before replacement; identity, active/revoked peers, reservations and intent history preserved.");
        }
        finally { Directory.Delete(root, true); }
    }

    private static string Install(string package, string root)
    {
        using var archive = ZipFile.OpenRead(package);
        using var meta = JsonDocument.Parse(archive.GetEntry("meta.json")!.Open());
        Check(meta.RootElement.GetProperty("guid").GetString() == "fec1d8f0-1ce8-4226-9759-1af239a3c586", "plugin identity");
        Check(meta.RootElement.GetProperty("targetAbi").GetString() == "12.4.0.0", "Jellyfin ABI pinned");
        string version = meta.RootElement.GetProperty("version").GetString()!;
        string directory = Path.Combine(root, "wgslirp_" + Version.Parse(version));
        ZipFile.ExtractToDirectory(package, directory);
        ValidateManagedFiles(directory, version);
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "helper-release.json")));
        foreach (var item in manifest.RootElement.GetProperty("artifacts").EnumerateArray())
        {
            string path = Path.Combine(directory, "helpers", item.GetProperty("platform").GetString()!,
                item.GetProperty("platform").GetString()!.StartsWith("windows-", StringComparison.Ordinal) ? "wgslirp-helper.exe" : "wgslirp-helper");
            Check(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path))) == item.GetProperty("binarySha256").GetString(), "both bundled platform checksums");
        }
        return directory;
    }

    private static void ValidateManagedFiles(string directory, string version)
    {
        using var deps = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "Jellyfin.Plugin.Wgslirp.deps.json")));
        string target = deps.RootElement.GetProperty("runtimeTarget").GetProperty("name").GetString()!;
        foreach (var library in deps.RootElement.GetProperty("targets").GetProperty(target).EnumerateObject())
        {
            if (!library.Value.TryGetProperty("runtime", out var runtime)) continue;
            foreach (var file in runtime.EnumerateObject())
            {
                string name = Path.GetFileName(file.Name), path = Path.Combine(directory, name);
                var identity = AssemblyName.GetAssemblyName(path);
                Check(identity.Name == Path.GetFileNameWithoutExtension(name), "packaged dependency identity: " + name);
                if (file.Value.TryGetProperty("assemblyVersion", out var expected))
                    Check(identity.Version == Version.Parse(expected.GetString()!), "packaged dependency version: " + name);
            }
        }
        Check(AssemblyName.GetAssemblyName(Path.Combine(directory, "Jellyfin.Plugin.Wgslirp.dll")).Version!.ToString() == version, "package version matches actual assembly");
        var context = new PackageContext(directory);
        try
        {
            var runtime = context.LoadFromAssemblyName(new AssemblyName("Wgslirp.Runtime"));
            var protocol = context.LoadFromAssemblyName(new AssemblyName("Wgslirp.Protocol"));
            Check(runtime.GetType("Wgslirp.Runtime.HelperSupervisor") is not null && protocol.GetTypes().Length > 0, "packaged runtime/protocol load");
            using var embedded = runtime.GetManifestResourceStream("Wgslirp.Runtime.helper-release.json")!;
            using var trusted = JsonDocument.Parse(embedded);
            using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "helper-release.json")));
            Check(JsonElement.DeepEquals(trusted.RootElement, manifest.RootElement), "packaged runtime and ZIP share release pins");
        }
        finally { context.Unload(); }
    }

    private static void RejectionRegressions(string original, string root)
    {
        string version = Path.GetFileName(original)[8..];
        foreach (string name in new[] { "Wgslirp.Runtime.dll", "Wgslirp.Protocol.dll", "JsonSchema.Net.dll" })
        foreach (bool missing in new[] { true, false })
        {
            string directory = Path.Combine(root, "negative"); Directory.CreateDirectory(directory);
            foreach (string file in Directory.GetFiles(original)) File.Copy(file, Path.Combine(directory, Path.GetFileName(file)));
            string path = Path.Combine(directory, name);
            if (missing) File.Delete(path);
            else File.Copy(Path.Combine(original, name == "Wgslirp.Protocol.dll" ? "Wgslirp.Runtime.dll" : "Wgslirp.Protocol.dll"), path, true);
            ExpectRejected(directory, version, name + (missing ? " missing" : " substituted"));
            Directory.Delete(directory, true);
        }
        string stale = Path.Combine(root, "stale-pins"); Directory.CreateDirectory(stale);
        foreach (string file in Directory.GetFiles(original)) File.Copy(file, Path.Combine(stale, Path.GetFileName(file)));
        using var pins = JsonDocument.Parse(File.ReadAllText(Path.Combine(original, "helper-release.json")));
        string commit = pins.RootElement.GetProperty("sourceCommit").GetString()!;
        string runtimePath = Path.Combine(stale, "Wgslirp.Runtime.dll");
        byte[] bytes = File.ReadAllBytes(runtimePath), needle = Encoding.UTF8.GetBytes(commit);
        int offset = bytes.AsSpan().IndexOf(needle);
        Check(offset >= 0, "regression locates actual embedded pins");
        bytes[offset] = bytes[offset] == (byte)'a' ? (byte)'b' : (byte)'a'; File.WriteAllBytes(runtimePath, bytes);
        ExpectRejected(stale, version, "stale embedded runtime pins");
        Directory.Delete(stale, true);
    }

    private static void ExpectRejected(string directory, string version, string scenario)
    {
        try { ValidateManagedFiles(directory, version); }
        catch (Exception error) when (error is InvalidOperationException or IOException or BadImageFormatException or ReflectionTypeLoadException) { return; }
        throw new InvalidOperationException("J6 invalid package accepted: " + scenario);
    }
}

internal sealed class PackageContext(string directory) : AssemblyLoadContext(isCollectible: true)
{
    private static readonly HashSet<string> Framework = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
        .Split(Path.PathSeparator).Where(p => Path.GetDirectoryName(p) == Path.GetDirectoryName(typeof(object).Assembly.Location))
        .Select(p => Path.GetFileNameWithoutExtension(p)!).ToHashSet(StringComparer.OrdinalIgnoreCase);

    protected override Assembly? Load(AssemblyName name)
    {
        if (Framework.Contains(name.Name!)) return null;
        string path = Path.Combine(directory, name.Name + ".dll");
        if (!File.Exists(path)) throw new FileNotFoundException("Packaged dependency missing; fallback forbidden", path);
        using var bytes = File.OpenRead(path);
        return LoadFromStream(bytes);
    }
}

