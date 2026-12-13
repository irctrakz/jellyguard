using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;
using Wgslirp.Runtime;

// Invoked only via reflection in a fresh PackageContext for each installed version.
public static class PackagePhase
{
    private static void Check(bool value, string message) => Program.Check(value, message);
    public static async Task<string[]> RunAsync(string versionPath, string data, string fixturePath, string? baselineJson, string? template)
    {
        Check(AssemblyLoadContext.GetLoadContext(typeof(HelperSupervisor).Assembly) == AssemblyLoadContext.GetLoadContext(typeof(PackagePhase).Assembly), "lifecycle uses this ZIP's runtime, with no default-context fallback");
        using var fixture = JsonDocument.Parse(await File.ReadAllTextAsync(fixturePath));
        var scenario = fixture.RootElement.EnumerateArray().First(s => s.GetProperty("id").GetString() == "timeout_reconcile_applied");
        var configuration = scenario.GetProperty("steps").EnumerateArray().First(s => s.TryGetProperty("send", out var send) && send.GetProperty("op").GetString() == "start").GetProperty("send").GetProperty("params");
        string key = configuration.GetProperty("private_key").GetString()!;
        Directory.CreateDirectory(data);
        string statePath = Path.Combine(data, "JellyGuard");
        var platform = new TrackingPlatform();
        DesiredState? baseline = baselineJson is null ? null : JsonSerializer.Deserialize<DesiredState>(baselineJson);
        var files = Directory.GetFiles(versionPath, "*", SearchOption.AllDirectories)
            .ToDictionary(p => p, p => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p))));
        using var store = DesiredStateStore.OpenJellyGuard(data);
        await using var supervisor = new HelperSupervisor(token => HelperDiscovery.ResolveAsync(Path.Combine(versionPath, "helpers"), cancellationToken: token),
            platform, configurationSource: token => DesiredStateController.BuildConfigurationAsync(store, token));
        var controller = new DesiredStateController(store, supervisor);
        if (baseline is null)
        {
            using var listener = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            int port = ((IPEndPoint)listener.Client.LocalEndPoint!).Port; listener.Close();
            await controller.ConfigureEndpointsAsync(new("vpn.example.test", port, port, "10.77.0.1", 8096, "127.0.0.1", 8096, "10.77.0.0/24"), key);
            await controller.SetEnabledAsync(true);
            await controller.ReconcileAsync();
            await controller.ImportPeerAsync(Guid.NewGuid(), "3p7bfXt9wbTTW2HC7OQ1Nz+DQ8hbeGdNrfx+FG+IK08=");
            await controller.ImportPeerAsync(Guid.NewGuid(), "EGPZJF+iTSHsXJtQGBBzvAflI9efpEVliRbEwPtjkhw=");
            await controller.RevokePeerAsync(Guid.NewGuid(), "EGPZJF+iTSHsXJtQGBBzvAflI9efpEVliRbEwPtjkhw=");
            await controller.ReconcileAsync();
            baseline = await store.LoadAsync();
            Check(baseline.Peers.Length == 2 && baseline.Peers.Count(p => p.Revoked) == 1, "active/revoked reservations seeded");
        }
        else
        {
            var restored = await store.LoadAsync();
            Check(JsonSerializer.Serialize(restored) == JsonSerializer.Serialize(baseline), "upgrade/rollback preserves identity, peers, reservations and intent history");
            await controller.ReconcileAsync();
        }
        var snapshot = await controller.GetSnapshotAsync();
        Check(snapshot.Policy.State == "applied" && snapshot.Helper.State == "running", $"installed pinned helper ready (policy={snapshot.Policy.State}/{snapshot.Policy.Error}, helper={snapshot.Helper.State}/{snapshot.Helper.Error})");
        Check(await store.ReadPrivateKeyAsync(baseline.SecretId!.Value) == key, "server identity survives version changes");
        Check(snapshot.LiveStatus!.Value.GetProperty("peers").GetArrayLength() == 1, "revoked peer is absent after restart");
        var exported = await controller.GetClientConfigurationAsync("3p7bfXt9wbTTW2HC7OQ1Nz+DQ8hbeGdNrfx+FG+IK08=");
        if (template is null) template = exported.Template; else Check(template == exported.Template, "client configuration stable across upgrade and rollback");
        using (var duplicate = new DesiredStateStore(statePath, durabilityAnchor: data))
        {
            try { await duplicate.LoadAsync(); throw new InvalidOperationException("Second package acquired live state."); }
            catch (IOException) { }
        }
        int pid = snapshot.Helper.ProcessId!.Value;
        await supervisor.StopAsync(); CheckExited(pid);
        Check(Directory.GetFiles(versionPath, "*", SearchOption.AllDirectories).Order().SequenceEqual(files.Keys.Order()) &&
            files.All(p => File.Exists(p.Key) && Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p.Key))) == p.Value),
            "persistent files never enter versioned executable directory");

        Check(platform.Starts == 1, "exactly one helper for this packaged runtime");
        return [JsonSerializer.Serialize(baseline), template!];
    }

    private static void CheckExited(int pid)
    {
        try { using var process = Process.GetProcessById(pid); Check(process.HasExited, "old helper exited before replacement"); }
        catch (ArgumentException) { }
    }

    private sealed class TrackingPlatform : IHelperPlatform
    {
        private readonly NativeHelperPlatform _inner = new();
        private readonly List<int> _pids = [];
        public int Starts => _pids.Count;
        public Process Launch(HelperExecutable executable)
        {
            foreach (int pid in _pids) CheckExited(pid);
            var process = _inner.Launch(executable); _pids.Add(process.Id); return process;
        }
        public void Terminate(Process process) => _inner.Terminate(process);
    }
}
