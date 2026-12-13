using System.Security.AccessControl;
using System.Text.Json;
using System.Text.Json.Nodes;
using Wgslirp.Protocol;
using Wgslirp.Runtime;

internal static class PolicyChecks
{
    private static readonly HelperSupervisorOptions Options = new()
    {
        MaximumRestarts = 1, InitialBackoff = TimeSpan.FromMilliseconds(50),
        MaximumBackoff = TimeSpan.FromMilliseconds(100),
        ShutdownGrace = TimeSpan.FromSeconds(2), ReapTimeout = TimeSpan.FromSeconds(3),
    };

    public static async Task RunAsync(JsonElement configuration)
    {
        CheckNativeDirectorySync();
        await CheckDirectoryDurabilityAsync(configuration);
        await CheckDurabilityAnchorAsync();
        await CheckLiveAndPersistenceAsync(configuration);
        await CheckMigrationAndErasureAsync(configuration);
        foreach (string boundary in new[] { "after-intent", "before-completion", "lost-reply" })
            await CheckRecoveryAsync(configuration, boundary);
        await CheckSupersededAsync(configuration);
        await CheckCorruptionAsync(configuration);
        Console.WriteLine("Passed J3 anchored directory sync ordering/failure recovery, persistence, secret separation, exclusive ownership, intent ordering, live peer changes, address reservations, lost-reply recovery, completion-write recovery and superseded intent checks.");
    }

    private static void CheckNativeDirectorySync()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return;
        string root = Directory.CreateTempSubdirectory("wgslirp-directory-sync-").FullName;
        try
        {
            PrivateStateFiles.SynchronizeDirectory(root);
            string file = Path.Combine(root, "regular-file"); File.WriteAllText(file, "fixture");
            foreach (string path in new[] { file, Path.Combine(root, "missing") })
            {
                try
                {
                    PrivateStateFiles.SynchronizeDirectory(path);
                    throw new InvalidOperationException("Non-directory synchronized as a directory.");
                }
                catch (HelperProtocolException error) when (error.Code == "state_sync_failed") { }
            }
        }
        finally { Directory.Delete(root, true); }
    }

    private static async Task CheckDirectoryDurabilityAsync(JsonElement configuration)
    {
        string key = configuration.GetProperty("private_key").GetString()!;
        string outer = NewDirectory();
        string root = Path.Combine(outer, "ancestor", "state");
        try
        {
            var initialization = new List<string>();
            var commits = new List<string>();
            string[] expected = DirectoryAncestors(root).ToArray();
            using var store = new DesiredStateStore(root, path =>
            {
                if (!File.Exists(Path.Combine(root, "owner.lock")))
                {
                    Check(!File.Exists(Path.Combine(root, "desired.json")) &&
                          !Directory.EnumerateFiles(root, "key-*.json").Any(),
                        "ancestors synchronized before ownership or state publication");
                    initialization.Add(path);
                }
                else
                {
                    Check(initialization.SequenceEqual(expected), "all ancestors synchronized before first commit");
                    Check(path == root, "renamed files synchronized in their containing directory");
                    commits.Add(File.Exists(Path.Combine(root, "desired.json")) ? "state" : "secret");
                }

                PrivateStateFiles.SynchronizeDirectory(path);
            }, durabilityAnchor: Path.GetTempPath());
            var saved = await store.SaveAsync(new DesiredState { Generation = 1 }, 0, key);
            Check(initialization.SequenceEqual(expected), "initial directory sync proceeds from leaf to root");
            Check(commits.SequenceEqual(new[] { "secret", "state" }),
                "secret directory sync precedes state publication and acknowledgement");
            Check(await store.ReadPrivateKeyAsync(saved.SecretId!.Value) == key, "initial commit remains readable");
            if (OperatingSystem.IsLinux())
            {
                string regularFile = Path.Combine(root, "not-a-directory");
                await File.WriteAllTextAsync(regularFile, "fixture");
                try
                {
                    PrivateStateFiles.SynchronizeDirectory(regularFile);
                    throw new InvalidOperationException("Invalid directory sync was accepted.");
                }
                catch (HelperProtocolException error) when (error.Code == "state_sync_failed") { }
            }
        }
        finally { DeleteDirectory(outer); }

        foreach (bool reopen in new[] { false, true })
        foreach (string boundary in new[] { "leaf", "parent", "ancestor", "secret", "state" })
        {
            outer = NewDirectory();
            root = Path.Combine(outer, "ancestor", "state");
            try
            {
                bool failed = false;
                bool initializing = true;
                int initializedDirectories = 0;
                string[] ancestors = DirectoryAncestors(root).ToArray();
                var retryInitialization = new List<string>();
                void Synchronize(string path)
                {
                    bool initialized = !initializing;
                    bool statePublished = File.Exists(Path.Combine(root, "desired.json"));
                    bool shouldFail = boundary switch
                    {
                        "leaf" => !initialized && path == root,
                        "parent" => !initialized && path == Path.GetDirectoryName(root),
                        "ancestor" => !initialized && path == Path.GetDirectoryName(outer),
                        "secret" => initialized && !statePublished,
                        "state" => statePublished,
                        _ => throw new InvalidOperationException("Unknown durability fixture."),
                    };
                    if (!failed && shouldFail)
                    {
                        failed = true;
                        throw new HelperProtocolException("state_sync_failed");
                    }

                    if (!initialized)
                    {
                        Check(path == ancestors[initializedDirectories], "initialization sync order");
                        retryInitialization.Add(path);
                        initializedDirectories++;
                        initializing = initializedDirectories != ancestors.Length;
                    }

                    PrivateStateFiles.SynchronizeDirectory(path);
                }

                var store = new DesiredStateStore(root, Synchronize, durabilityAnchor: Path.GetTempPath());
                try
                {
                    try
                    {
                        await store.SaveAsync(new DesiredState { Generation = 1 }, 0, key);
                        throw new InvalidOperationException("Failed sync returned commit success.");
                    }
                    catch (HelperProtocolException error) when (error.Code == "state_sync_failed") { }
                    Check(failed, boundary + ": targeted sync failure reached");
                    if (boundary is "leaf" or "parent" or "ancestor")
                    {
                        Check(!File.Exists(Path.Combine(root, "owner.lock")) &&
                              !File.Exists(Path.Combine(root, "desired.json")) &&
                              !Directory.EnumerateFiles(root, "key-*.json").Any(),
                            boundary + ": failed initialization published no state or secret");
                    }
                    else if (boundary == "secret")
                    {
                        Check(!File.Exists(Path.Combine(root, "desired.json")),
                            "failed secret sync prevented state publication");
                    }

                    if (reopen)
                    {
                        store.Dispose();
                        store = new DesiredStateStore(root, Synchronize, durabilityAnchor: Path.GetTempPath());
                    }

                    retryInitialization.Clear();
                    initializing = reopen || boundary is "leaf" or "parent" or "ancestor";
                    initializedDirectories = 0;
                    long previousGeneration = boundary == "state" ? 1 : 0;
                    var recovered = await store.SaveAsync(new DesiredState
                    {
                        Generation = previousGeneration + 1,
                    }, previousGeneration, key);
                    Check(recovered.Generation == previousGeneration + 1, "retry acknowledged a synchronized commit");
                    if (reopen || boundary is "leaf" or "parent" or "ancestor")
                    {
                        Check(retryInitialization.SequenceEqual(DirectoryAncestors(root)),
                            "retry synchronized existing directories after an earlier failed initialization");
                    }

                    Check((await store.LoadAsync()).Generation == recovered.Generation, "retry state readable");
                }
                finally { store.Dispose(); }
            }
            finally { DeleteDirectory(outer); }
        }
    }

    private static async Task CheckDurabilityAnchorAsync()
    {
        string outer = NewDirectory();
        string barrier = Path.Combine(outer, "traversal");
        string anchor = Path.Combine(barrier, "data");
        string root = Path.Combine(anchor, "state");
        try
        {
            Directory.CreateDirectory(anchor);
            if (OperatingSystem.IsLinux())
            {
                File.SetUnixFileMode(anchor, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                File.SetUnixFileMode(barrier, UnixFileMode.UserExecute);
            }

            var synchronized = new List<string>();
            using (var store = new DesiredStateStore(root, path =>
            {
                Check(path == root || path == anchor, "sync bounded to declared anchor");
                synchronized.Add(path);
                PrivateStateFiles.SynchronizeDirectory(path);
            }, durabilityAnchor: anchor))
            {
                await store.SaveAsync(new DesiredState { Generation = 1 }, 0);
                Check(synchronized.SequenceEqual(new[] { root, anchor, root }),
                    "new state directory synchronized through its durable anchor");
            }

            using (var reopened = new DesiredStateStore(root, durabilityAnchor: anchor))
                Check((await reopened.LoadAsync()).Generation == 1, "existing state reopened below traversal-only ancestor");

            try
            {
                using var invalid = new DesiredStateStore(Path.Combine(outer, "outside"), durabilityAnchor: anchor);
                throw new InvalidOperationException("Out-of-anchor state path admitted.");
            }
            catch (HelperProtocolException error) when (error.Code == "state_anchor_invalid") { }

            string missing = Path.Combine(anchor, "missing");
            using var absent = new DesiredStateStore(Path.Combine(missing, "state"), durabilityAnchor: missing);
            try
            {
                await absent.LoadAsync();
                throw new InvalidOperationException("Missing durable anchor admitted.");
            }
            catch (HelperProtocolException error) when (error.Code == "state_anchor_missing") { }
            Check(!Directory.Exists(missing), "missing anchor was not silently created");
        }
        finally
        {
            if (OperatingSystem.IsLinux() && Directory.Exists(barrier))
                File.SetUnixFileMode(barrier, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            DeleteDirectory(outer);
        }
    }

    private static IEnumerable<string> DirectoryAncestors(string path)
    {
        string anchor = Path.TrimEndingDirectorySeparator(Path.GetTempPath());
        for (string directory = path; ; directory = Path.GetDirectoryName(directory)!)
        {
            yield return directory;
            if (directory == anchor) break;
        }
    }

    private static HelperSupervisor Create(IDesiredStateStore store, IHelperPlatform platform) =>
        new(_ => Task.FromResult(new HelperExecutable("scripted-helper", HelperDiscovery.CurrentTarget(), "v0.1.0")),
            platform, Options, token => DesiredStateController.BuildConfigurationAsync(store, token));

    private static async Task SeedAsync(DesiredStateController controller, JsonElement configuration)
    {
        var settings = new ServerSettings(0, 1380, configuration.GetProperty("mappings").Clone(),
            JsonSerializer.SerializeToElement(new { }));
        await controller.ConfigureAsync(settings, configuration.GetProperty("private_key").GetString()!);
        foreach (var peer in configuration.GetProperty("peers").EnumerateArray())
            await controller.AddPeerAsync(Guid.NewGuid(), peer.GetProperty("public_key").GetString()!,
                peer.GetProperty("address").GetString()!);
        await controller.SetEnabledAsync(true);
        await controller.ReconcileAsync();
        Check(controller.State.State == "applied", "initial desired policy acknowledged");
    }

    private static async Task CheckMigrationAndErasureAsync(JsonElement configuration)
    {
        string data = NewDirectory();
        Directory.CreateDirectory(data);
        try
        {
            string legacy = Path.Combine(data, "wgslirp");
            string current = Path.Combine(data, "JellyGuard");
            string key = configuration.GetProperty("private_key").GetString()!;
            DesiredState expected;
            using (var old = new DesiredStateStore(legacy, durabilityAnchor: data))
            {
                expected = await old.SaveAsync(new DesiredState
                {
                    Generation = 1,
                    Peers = [new(configuration.GetProperty("peers")[0].GetProperty("public_key").GetString()!, "10.77.0.2", Revoked: true)],
                }, 0, key);
                using var competing = DesiredStateStore.OpenJellyGuard(data);
                try
                {
                    await competing.LoadAsync();
                    throw new InvalidOperationException("Migration acquired a live legacy directory.");
                }
                catch (IOException) { Check(Directory.Exists(legacy) && !Directory.Exists(current), "migration honors existing ownership"); }
            }

            Directory.CreateDirectory(current);
            using (var conflicted = DesiredStateStore.OpenJellyGuard(data))
            {
                try
                {
                    await conflicted.LoadAsync();
                    throw new InvalidOperationException("Migration discarded an existing directory.");
                }
                catch (HelperProtocolException error) when (error.Code == "state_directory_conflict") { }
            }
            Directory.Delete(current);

            using (var upgraded = DesiredStateStore.OpenJellyGuard(data))
            {
                var restored = await upgraded.LoadAsync();
                Check(!Directory.Exists(legacy) && restored.Generation == expected.Generation &&
                    restored.SecretId == expected.SecretId && restored.Peers.Single().Revoked &&
                    await upgraded.ReadPrivateKeyAsync(expected.SecretId!.Value) == key,
                    "upgrade migrates private identity and revoked peer state");
            }

            using (var reinstalled = DesiredStateStore.OpenJellyGuard(data))
            {
                Check((await reinstalled.LoadAsync()).SecretId == expected.SecretId, "normal disposal and reinstall keep state");
                string orphan = Path.Combine(current, $"key-{Guid.NewGuid():N}.json.{Guid.NewGuid():N}.tmp");
                string other = Path.Combine(current, "wireguard.conf");
                await File.WriteAllTextAsync(orphan, "fixture");
                await File.WriteAllTextAsync(other, "unmanaged fixture");
                string unsafePath = Path.Combine(current, $"key-{Guid.NewGuid():N}.json");
                Directory.CreateDirectory(unsafePath);
                try
                {
                    await reinstalled.EraseAsync();
                    throw new InvalidOperationException("Erase accepted a directory in place of a key.");
                }
                catch (HelperProtocolException error) when (error.Code == "state_path_invalid")
                {
                    Check((await reinstalled.LoadAsync()).SecretId == expected.SecretId, "unsafe path rejected before deletion");
                }
                Directory.Delete(unsafePath);

                await reinstalled.EraseAsync();
                await reinstalled.EraseAsync();
                Check((await reinstalled.LoadAsync()).Generation == 0 && File.Exists(other) && !File.Exists(orphan) &&
                    !File.Exists(Path.Combine(current, "desired.json")) && !Directory.EnumerateFiles(current, "key-*.json").Any(),
                    "clean uninstall erases only plugin state and works on retry");
                try
                {
                    await reinstalled.SaveAsync(new DesiredState { Generation = 1 }, 0, key);
                    throw new InvalidOperationException("Write accepted after clean uninstall.");
                }
                catch (HelperProtocolException error) when (error.Code == "clean_uninstall_in_progress") { }
            }
            using var fresh = DesiredStateStore.OpenJellyGuard(data);
            Check((await fresh.LoadAsync()).SecretId is null, "clean reinstall starts without a key");
        }
        finally { DeleteDirectory(data); }
    }

    private static async Task CheckLiveAndPersistenceAsync(JsonElement configuration)
    {
        string root = NewDirectory();
        try
        {
            using var store = new DesiredStateStore(root);
            using var platform = new RuntimeChecks.ChildPlatform("steady");
            await using var supervisor = Create(store, platform);
            var controller = new DesiredStateController(store, supervisor);
            await SeedAsync(controller, configuration);
            var original = await store.LoadAsync();
            string ordinary = await File.ReadAllTextAsync(Path.Combine(root, "desired.json"));
            Check(!ordinary.Contains(configuration.GetProperty("private_key").GetString()!, StringComparison.Ordinal),
                "private key omitted from ordinary state");
            Check(original.SecretId is not null, "state references separate secret");
            Check(await store.ReadPrivateKeyAsync(original.SecretId!.Value) ==
                configuration.GetProperty("private_key").GetString(), "private key restored");
            if (OperatingSystem.IsLinux())
            {
                var other = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
                            UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
                Check((File.GetUnixFileMode(root) & other) == 0, "private state directory");
                foreach (string file in Directory.EnumerateFiles(root))
                    Check((File.GetUnixFileMode(file) & other) == 0, "private state and secret files");
            }
            else if (OperatingSystem.IsWindows())
            {
                Check(new DirectoryInfo(root).GetAccessControl().AreAccessRulesProtected, "private Windows state ACL");
            }

            using (var competitor = new DesiredStateStore(root))
            {
                try
                {
                    await competitor.LoadAsync();
                    throw new InvalidOperationException("Second state owner was admitted.");
                }
                catch (IOException) { }
            }

            string key = Convert.ToBase64String(Enumerable.Repeat((byte)8, 32).ToArray());
            var addId = Guid.NewGuid();
            var added = await controller.AddPeerAsync(addId, key, "10.77.0.3");
            Check(added.Outcome == "applied", "addition acknowledged");
            Check((await controller.AddPeerAsync(addId, key, "10.77.0.3")) == added, "mutation ID is idempotent");
            Check(platform.Starts == 1, "live addition preserved helper");
            var removed = await controller.RevokePeerAsync(Guid.NewGuid(), key);
            Check(removed.Outcome == "applied", "revocation acknowledged");
            Check(platform.Starts == 1, "live revocation preserved helper");
            try
            {
                await controller.AddPeerAsync(Guid.NewGuid(), key, "10.77.0.3");
                throw new InvalidOperationException("Revoked address reused.");
            }
            catch (HelperProtocolException error) when (error.Code == "peer_conflict") { }
            var desired = await store.LoadAsync();
            try
            {
                await store.SaveAsync(original with { Generation = original.Generation + 1 }, original.Generation);
                throw new InvalidOperationException("Stale desired state overwrote policy.");
            }
            catch (HelperProtocolException error) when (error.Code == "state_conflict") { }
            Check((await store.LoadAsync()).Generation == desired.Generation, "conflict preserved current state");
            await supervisor.StopAsync();
            Check(controller.State.State != "applied", "stopped helper never reports applied runtime state");
            await controller.ReconcileAsync();
            Check(controller.State.State == "applied" && platform.Starts == 2,
                "restart reloaded durable peer policy");
            await supervisor.StopAsync();
            platform.CheckReaped();
        }
        finally { DeleteDirectory(root); }
    }

    private static async Task CheckRecoveryAsync(JsonElement configuration, string boundary)
    {
        string root = NewDirectory();
        var revokeId = Guid.NewGuid();
        string key = configuration.GetProperty("peers")[0].GetProperty("public_key").GetString()!;
        try
        {
            using (var real = new DesiredStateStore(root))
            {
                var fault = new FaultStore(real);
                using var platform = new RuntimeChecks.ChildPlatform(boundary == "lost-reply" ? "remove-drop-reply" : "steady");
                await using var supervisor = Create(fault, platform);
                var controller = new DesiredStateController(fault, supervisor);
                await SeedAsync(controller, configuration);
                fault.Boundary = boundary;
                try
                {
                    var result = await controller.RevokePeerAsync(revokeId, key);
                    Check(result.Outcome == "uncertain", boundary + ": uncertain result after interruption");
                }
                catch (IOException) when (boundary == "after-intent") { }
                var durable = await real.LoadAsync();
                Check(durable.Peers.Single(peer => peer.PublicKey == key).Revoked,
                    boundary + ": revocation target durable");
                Check(durable.Intents.Single(intent => intent.Id == revokeId).Outcome != "applied",
                    boundary + ": missing acknowledgement never reported applied");
                await supervisor.StopAsync();
                platform.CheckReaped();
            }

            using (var restored = new DesiredStateStore(root))
            {
                using var platform = new RuntimeChecks.ChildPlatform("steady");
                await using var supervisor = Create(restored, platform);
                var controller = new DesiredStateController(restored, supervisor);
                await controller.ReconcileAsync();
                Check(controller.State.State == "applied", boundary + ": fresh helper confirmed target policy");
                Check((await restored.LoadAsync()).Intents.Single(intent => intent.Id == revokeId).Outcome == "applied",
                    boundary + ": completion recorded after recovery acknowledgement");
                await supervisor.UseSessionAsync(async (client, token) =>
                {
                    var status = await client!.SendAsync("status", cancellationToken: token);
                    Check(status.Reply.Result!.Value.GetProperty("peers").EnumerateArray()
                        .All(peer => peer.GetProperty("public_key").GetString() != key),
                        boundary + ": revoked peer absent after process replacement");
                    return true;
                });
            }
        }
        finally { DeleteDirectory(root); }
    }

    private static async Task CheckSupersededAsync(JsonElement configuration)
    {
        string root = NewDirectory();
        try
        {
            using var store = new DesiredStateStore(root);
            using var platform = new RuntimeChecks.ChildPlatform("steady");
            await using var supervisor = Create(store, platform);
            var controller = new DesiredStateController(store, supervisor);
            await controller.ConfigureAsync(new ServerSettings(0, 1380, configuration.GetProperty("mappings").Clone(),
                JsonSerializer.SerializeToElement(new { })), configuration.GetProperty("private_key").GetString()!);
            var peer = configuration.GetProperty("peers")[0];
            var add = await controller.AddPeerAsync(Guid.NewGuid(), peer.GetProperty("public_key").GetString()!,
                peer.GetProperty("address").GetString()!);
            var remove = await controller.RevokePeerAsync(Guid.NewGuid(), add.PublicKey);
            Check(add.Outcome == "pending" && remove.Outcome == "pending" && platform.Starts == 0,
                "disabled mutations persist without claiming acknowledgement");
            await controller.SetEnabledAsync(true);
            await controller.ReconcileAsync();
            var desired = await store.LoadAsync();
            Check(desired.Intents.Single(intent => intent.Id == add.Id).Outcome == "superseded",
                "unapplied addition never marked applied after later revocation");
            Check(desired.Intents.Single(intent => intent.Id == remove.Id).Outcome == "applied",
                "fresh helper acknowledged removal policy");
        }
        finally { DeleteDirectory(root); }
    }

    private static async Task CheckCorruptionAsync(JsonElement configuration)
    {
        string root = NewDirectory();
        try
        {
            using var store = new DesiredStateStore(root);
            using var platform = new RuntimeChecks.ChildPlatform("steady");
            await using var supervisor = Create(store, platform);
            var controller = new DesiredStateController(store, supervisor);
            await SeedAsync(controller, configuration);
            string path = Path.Combine(root, "desired.json");
            string complete = await File.ReadAllTextAsync(path);
            await File.WriteAllTextAsync(path, "{}");
            await controller.ReconcileAsync();
            Check(controller.State.State == "failed" && controller.State.Error == "state_corrupt",
                "incomplete state fails closed");
            Check(supervisor.State.State == "stopped" && platform.Starts == 1,
                "corrupt state stopped forwarding without starting an empty policy");
            platform.CheckReaped();
            var damaged = JsonNode.Parse(complete)!;
            damaged["peers"]![0]!.AsObject().Remove("revoked");
            await File.WriteAllTextAsync(path, damaged.ToJsonString());
            await controller.ReconcileAsync();
            Check(controller.State.Error == "state_corrupt" && platform.Starts == 1,
                "missing revocation marker never defaults to an active assignment");
        }
        finally { DeleteDirectory(root); }
    }

    public static async Task LiveAsync(string helper, JsonElement configuration)
    {
        string root = NewDirectory();
        try
        {
            using var store = new DesiredStateStore(root);
            await using var supervisor = new HelperSupervisor(
                _ => Task.FromResult(new HelperExecutable(helper, HelperDiscovery.CurrentTarget(), "v0.1.0")),
                configurationSource: token => DesiredStateController.BuildConfigurationAsync(store, token));
            var controller = new DesiredStateController(store, supervisor);
            await SeedAsync(controller, configuration);
            var peer = configuration.GetProperty("peers")[0];
            var result = await controller.RevokePeerAsync(Guid.NewGuid(), peer.GetProperty("public_key").GetString()!);
            Check(result.Outcome == "applied", "published Go helper acknowledged persisted revocation");
            await supervisor.StopAsync();
            await controller.ReconcileAsync();
            Check(controller.State.State == "applied", "published Go helper restored persisted policy");
            await supervisor.UseSessionAsync(async (client, token) =>
            {
                var status = await client!.SendAsync("status", cancellationToken: token);
                Check(status.Reply.Result!.Value.GetProperty("peers").GetArrayLength() == 0,
                    "published Go helper restart retained revocation");
                return true;
            });
            Console.WriteLine("Published Go helper passed J3 durable startup, live revocation acknowledgement and restart without resurrecting the peer.");
        }
        finally { DeleteDirectory(root); }
    }

    private static string NewDirectory() => Path.Combine(Path.GetTempPath(), "wgslirp-j3-" + Guid.NewGuid().ToString("N"));

    private static void DeleteDirectory(string path)
    {
        string resolved = Path.GetFullPath(path);
        if (!resolved.StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFileName(resolved).StartsWith("wgslirp-j3-", StringComparison.Ordinal))
            throw new InvalidOperationException("Unexpected fixture cleanup path.");
        if (Directory.Exists(resolved)) Directory.Delete(resolved, recursive: true);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("J3 check failed: " + message);
    }

    private sealed class FaultStore(IDesiredStateStore inner) : IDesiredStateStore
    {
        public Task EraseAsync(CancellationToken cancellationToken = default) => inner.EraseAsync(cancellationToken);
        public string? Boundary;
        private bool _failed;
        public Task<DesiredState> LoadAsync(CancellationToken cancellationToken = default) => inner.LoadAsync(cancellationToken);
        public Task<string> ReadPrivateKeyAsync(Guid id, CancellationToken cancellationToken = default) =>
            inner.ReadPrivateKeyAsync(id, cancellationToken);
        public async Task<DesiredState> SaveAsync(DesiredState state, long expectedGeneration,
            string? privateKey = null, CancellationToken cancellationToken = default)
        {
            bool removing = state.Intents.LastOrDefault()?.Kind == "remove";
            if (!_failed && removing && Boundary == "before-completion" && state.Intents[^1].Outcome == "applied")
            {
                _failed = true;
                throw new IOException("Scripted completion write failure.");
            }

            var saved = await inner.SaveAsync(state, expectedGeneration, privateKey, cancellationToken);
            if (!_failed && removing && Boundary == "after-intent" && state.Intents[^1].Outcome == "pending")
            {
                _failed = true;
                throw new IOException("Scripted interruption after intent commit.");
            }

            return saved;
        }
    }
}

