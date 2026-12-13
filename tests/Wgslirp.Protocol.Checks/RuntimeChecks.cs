using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Wgslirp.Protocol;
using Wgslirp.Runtime;

internal static class RuntimeChecks
{
    private static readonly HelperSupervisorOptions Options = new()
    {
        ShutdownGrace = TimeSpan.FromMilliseconds(500),
        ReapTimeout = TimeSpan.FromSeconds(3),
        InitialBackoff = TimeSpan.FromMilliseconds(50),
        MaximumBackoff = TimeSpan.FromMilliseconds(100),
        MaximumRestarts = 1,
        ProtocolTimeouts = new HelperTimeouts
        {
            Write = TimeSpan.FromSeconds(2),
            DefaultResponse = TimeSpan.FromSeconds(2),
            StartOrStop = TimeSpan.FromSeconds(2),
        },
    };

    public static async Task RunAsync(byte[] configuration)
    {
        await CheckDiscoveryAsync();
        await CheckNativeFixtureDeleteAsync();
        await CheckFixtureFailureCleanupAsync(configuration);
        await CheckRecoveryReadinessAsync(configuration);
        await CheckStopDuringResolutionAsync(configuration);
        await CheckStopDuringHandshakeAsync(configuration);
        await CheckDisposalRecoveryAsync(configuration);
        using (var platform = new ChildPlatform("steady"))
        {
            await using var supervisor = Create(platform);
            var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => supervisor.StartAsync(configuration)));
            Check(results.All(result => result) && platform.Starts == 1, "concurrent starts own one ready helper");
            await supervisor.StopAsync();
            platform.CheckReaped();
            Check(supervisor.State.State == "stopped" && platform.Kills == 0, "stop is graceful");
            Check(await supervisor.StartAsync(configuration), "start again after stop");
            Check(platform.Starts == 2, "explicit restart launches a fresh process");
            await supervisor.StopAsync();
            platform.CheckReaped();
        }

        using (var platform = new ChildPlatform("flood"))
        {
            await using var supervisor = Create(platform);
            Check(await supervisor.StartAsync(configuration), "stderr flood cannot block readiness");
            await supervisor.DisposeAsync();
            platform.CheckReaped();
            Check(supervisor.State.State == "stopped", "server disposal stops helper");
            try
            {
                await supervisor.StartAsync(configuration);
                throw new InvalidOperationException("Disposed supervisor admitted a helper.");
            }
            catch (ObjectDisposedException) { }
        }

        using (var platform = new ChildPlatform("stop-flood"))
        {
            await using var supervisor = Create(platform, Options with { ShutdownGrace = TimeSpan.FromSeconds(3) });
            Check(await supervisor.StartAsync(configuration), "shutdown stderr fixture ready");
            await supervisor.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
            platform.CheckReaped();
            Check(platform.Kills == 0, "stderr drained through a cooperative stop exchange");
        }

        using (var platform = new ChildPlatform("hang-stop"))
        {
            await using var supervisor = Create(platform);
            Check(await supervisor.StartAsync(configuration), "stalled shutdown fixture ready");
            await supervisor.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Check(platform.Kills == 1, "shutdown deadline forced termination");
            platform.CheckReaped();
        }

        using (var platform = new ChildPlatform("hang-stop") { RefuseTermination = true })
        {
            await using var supervisor = Create(platform, Options with { MaximumRestarts = 0 });
            Check(await supervisor.StartAsync(configuration), "failed termination fixture ready");
            await supervisor.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Check(supervisor.State.Error == "helper_cleanup_failed", "cleanup failure remains visible");
            Check(!await supervisor.StartAsync(configuration) && platform.Starts == 1,
                "unreaped handle prevents duplicate launch");
            platform.RefuseTermination = false;
            await supervisor.StopAsync();
            platform.CheckReaped();
            Check(supervisor.State.State == "stopped", "cleanup can be retried against retained handle");
        }
        using (var platform = new ChildPlatform("hang-hello"))
        {
            await using var supervisor = Create(platform, Options with { MaximumRestarts = 0 });
            using var canceled = new CancellationTokenSource();
            var start = supervisor.StartAsync(configuration, canceled.Token);
            await WaitAsync(() => platform.Starts == 1);
            canceled.Cancel();
            try
            {
                await start.WaitAsync(TimeSpan.FromSeconds(5));
                throw new InvalidOperationException("Canceled startup completed successfully.");
            }
            catch (OperationCanceledException) { }
            platform.CheckReaped();
            Check(supervisor.State.State != "running", "canceled readiness remains inactive");
        }

        using (var platform = new ChildPlatform("crash"))
        {
            await using var supervisor = Create(platform);
            Check(await supervisor.StartAsync(configuration), "crash fixture ready");
            await WaitAsync(() => platform.Starts == 2 && supervisor.State.State == "running");
            Check(platform.MaximumLive == 1, "crash recovery reaps before restart");
            await supervisor.StopAsync();
            platform.CheckReaped();
        }

        using (var platform = new ChildPlatform("crash-always"))
        {
            await using var supervisor = Create(platform);
            Check(await supervisor.StartAsync(configuration), "repeated crash fixture ready");
            await WaitAsync(() => platform.Starts == 2 && supervisor.State.State == "failed");
            await Task.Delay(Options.MaximumBackoff + TimeSpan.FromMilliseconds(100));
            Check(platform.Starts == 2 && supervisor.State.Error == "helper_exited", "restart budget is finite");
            await supervisor.StopAsync();
            platform.CheckReaped();
        }

        using (var platform = new ChildPlatform("steady", failLaunch: true))
        {
            await using var supervisor = Create(platform);
            Check(!await supervisor.StartAsync(configuration), "launch failure contained");
            Check(supervisor.State.Error == "helper_launch_failed", "launch failure has safe plugin error");
            await supervisor.StopAsync();
            Check(platform.Starts == 0, "stopping backoff prevents another launch");
        }

        using (var platform = new ChildPlatform("wrong-platform"))
        {
            await using var supervisor = Create(platform, Options with { MaximumRestarts = 0 });
            Check(!await supervisor.StartAsync(configuration), "incompatible helper is contained");
            await supervisor.StopAsync();
            platform.CheckReaped();
        }

        Console.WriteLine("Passed J2 discovery, recovery readiness, duplicate starts, startup shutdown, retryable disposal, shutdown stderr flood, graceful/forced shutdown, cancellation, crash recovery, restart budget and failed-launch checks.");
    }

    private static async Task CheckFixtureFailureCleanupAsync(byte[] configuration)
    {
        foreach (bool delayCompletion in new[] { false, true })
        foreach (bool duringStartup in new[] { true, false })
        {
            using var platform = new ChildPlatform(duringStartup ? "hang-hello" : "steady");
            HelperSupervisor? supervisor = null;
            Task<bool>? starting = null;
            var resumeCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task<bool> DelayedCompletionAsync(Task<bool> task)
            {
                bool ready = await task;
                await resumeCompletion.Task;
                return ready;
            }
            var original = new InvalidOperationException("Scripted fixture assertion failure.");
            try
            {
                await using var owned = Create(platform);
                supervisor = owned;
                var initial = owned.StartAsync(configuration);
                starting = delayCompletion ? DelayedCompletionAsync(initial) : initial;
                if (duringStartup)
                    await WaitAsync(() => File.Exists(platform.HandshakeMarker));
                else
                    Check(await initial, "fixture ready before injected assertion");
                throw original;
            }
            catch (InvalidOperationException error) when (ReferenceEquals(error, original)) { }
            if (delayCompletion)
                Check(!starting!.IsCompleted, "startup completion deliberately held beyond disposal");
            resumeCompletion.TrySetResult();
            await starting!.WaitAsync(TimeSpan.FromSeconds(5));
            Check(supervisor!.State.State == "stopped",
                "assertion failure awaited supervisor cleanup");
            platform.CheckReaped();
            platform.Dispose();
            try
            {
                platform.Launch(new HelperExecutable("scripted-helper", HelperDiscovery.CurrentTarget(), "v0.1.0"));
                throw new InvalidOperationException("Disposed fixture admitted a late launch.");
            }
            catch (ObjectDisposedException) { }
        }
    }

    private static async Task CheckRecoveryReadinessAsync(byte[] configuration)
    {
        using (var platform = new ChildPlatform("crash"))
        {
            var retryEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseRetry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int resolutions = 0;
            await using var supervisor = new HelperSupervisor(async token =>
            {
                if (Interlocked.Increment(ref resolutions) > 1)
                {
                    retryEntered.TrySetResult();
                    await releaseRetry.Task.WaitAsync(token);
                }

                return new HelperExecutable("scripted-helper", HelperDiscovery.CurrentTarget(), "v0.1.0");
            }, platform, Options);
            try
            {
                Check(await supervisor.StartAsync(configuration), "first attempt ready before crash");
                await retryEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Check(platform.Starts == 1 && platform.LiveChildren == 0 && supervisor.State.State == "starting",
                    "retry held after crash cleanup and before replacement launch");
                Check(!await supervisor.StartAsync(configuration),
                    "repeated start reports inactive runtime during automatic recovery");
                Check(platform.Starts == 1 && !releaseRetry.Task.IsCompleted,
                    "repeated start did not bypass the held retry");
                releaseRetry.SetResult();
                await WaitAsync(() => platform.Starts == 2 && supervisor.State.State == "running");
                Check(await supervisor.StartAsync(configuration) && platform.Starts == 2,
                    "repeated start reports readiness after crash recovery without another launch");
                await supervisor.StopAsync();
                platform.CheckReaped();
            }
            finally
            {
                releaseRetry.TrySetResult();
            }
        }

        using (var platform = new ChildPlatform("steady", failFirstLaunch: true))
        {
            await using var supervisor = Create(platform);
            Check(!await supervisor.StartAsync(configuration), "first launch failure returned false");
            await WaitAsync(() => platform.Starts == 1 && supervisor.State.State == "running");
            Check(await supervisor.StartAsync(configuration),
                "repeated start reports readiness after initially failed launch recovers");
            Check(platform.Starts == 1 && platform.MaximumLive == 1, "recovery did not admit duplicate helper");
            await supervisor.StopAsync();
            platform.CheckReaped();
        }
    }

    private static async Task CheckStopDuringResolutionAsync(byte[] configuration)
    {
        foreach (bool dispose in new[] { false, true })
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            bool canceled = false;
            await using var supervisor = new HelperSupervisor(async token =>
            {
                entered.SetResult();
                try
                {
                    await release.Task.WaitAsync(token);
                }
                catch (OperationCanceledException)
                {
                    canceled = true;
                    throw;
                }

                throw new HelperProtocolException("scripted_resolution_failure");
            }, options: Options with { MaximumRestarts = 0 });
            var starting = supervisor.StartAsync(configuration);
            Task? stopping = null;
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                stopping = dispose ? supervisor.DisposeAsync().AsTask() : supervisor.StopAsync();
                await stopping.WaitAsync(TimeSpan.FromSeconds(3));
                Check(!await starting && canceled && !release.Task.IsCompleted,
                    "shutdown canceled the resolver independently of the startup caller");
                Check(supervisor.State.State == "stopped", "resolver shutdown completed cleanup");
            }
            finally
            {
                release.TrySetResult();
                await starting.WaitAsync(TimeSpan.FromSeconds(5));
                if (stopping is not null) await stopping.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
    }

    private static async Task CheckStopDuringHandshakeAsync(byte[] configuration)
    {
        using var platform = new ChildPlatform("hang-hello");
        await using var supervisor = Create(platform, Options with
        {
            MaximumRestarts = 0,
            ProtocolTimeouts = Options.ProtocolTimeouts with { DefaultResponse = TimeSpan.FromSeconds(15) },
        });
        using var cancellation = new CancellationTokenSource();
        var starting = supervisor.StartAsync(configuration, cancellation.Token);
        try
        {
            await WaitAsync(() => File.Exists(platform.HandshakeMarker));
            await supervisor.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Check(!await starting && !cancellation.IsCancellationRequested,
                "stop interrupted a received hello before its response deadline");
            Check(supervisor.State.State == "stopped", "handshake shutdown completed cleanup");
            platform.CheckReaped();
        }
        finally
        {
            cancellation.Cancel();
            try { await starting.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (OperationCanceledException) { }
        }
    }

    private static async Task CheckDisposalRecoveryAsync(byte[] configuration)
    {
        foreach (bool retryWithStop in new[] { false, true })
        {
            using var platform = new ChildPlatform("hang-stop") { RefuseTermination = true };
            await using var supervisor = Create(platform, Options with { MaximumRestarts = 0 });
            Check(await supervisor.StartAsync(configuration), "disposal failure fixture ready");
            await supervisor.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Check(supervisor.State.Error == "helper_cleanup_failed" && platform.LiveChildren == 1,
                "failed disposal retained its live child");
            platform.RefuseTermination = false;
            if (retryWithStop)
            {
                await supervisor.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
            else
            {
                await supervisor.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            }

            platform.CheckReaped();
            Check(supervisor.State.State == "stopped", "cleanup succeeded after failed disposal");
            try
            {
                await supervisor.StartAsync(configuration);
                throw new InvalidOperationException("Disposed supervisor admitted a replacement.");
            }
            catch (ObjectDisposedException) { }
        }
    }

    public static async Task LiveAsync(string helper, byte[] configuration, bool candidate = false)
    {
        // Unix executable installs require no ownership/permission mutation.
        UnixFileMode? originalMode = OperatingSystem.IsWindows() ? null : File.GetUnixFileMode(helper);
        await using (var direct = new HelperSupervisor(_ => Task.FromResult(
            new HelperExecutable(Path.GetFullPath(helper), HelperDiscovery.CurrentTarget(), "v0.1.0"))))
        {
            Check(await direct.StartAsync(configuration), "existing executable launched without chmod");
            int processId = direct.State.ProcessId!.Value;
            await direct.StopAsync();
            CheckExited(processId);
            if (!OperatingSystem.IsWindows())
                Check(File.GetUnixFileMode(helper) == originalMode, "existing executable mode preserved");
        }

        string directory = Path.Combine(Path.GetTempPath(), "wgslirp-j2-" + Guid.NewGuid().ToString("N"));
        try
        {
            var target = HelperDiscovery.CurrentTarget();
            var bundled = Path.Combine(directory, target.Os + "-" + target.Architecture, HelperDiscovery.ExecutableName(target));
            Directory.CreateDirectory(Path.GetDirectoryName(bundled)!);
            File.Copy(helper, bundled);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(bundled, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            await using var supervisor = new HelperSupervisor(
                token => HelperDiscovery.ResolveAsync(directory, candidate ? bundled : null, token));
            Check(await supervisor.StartAsync(configuration), "pinned bundled Go helper ready");
            if (!OperatingSystem.IsWindows()) Check((File.GetUnixFileMode(bundled) & UnixFileMode.UserExecute) != 0,
                "owned non-executable bundle gained execute permission");
            int first = supervisor.State.ProcessId!.Value;
            await supervisor.StopAsync();
            CheckExited(first);
            Check(await supervisor.StartAsync(configuration), "Go helper restarted");
            int second = supervisor.State.ProcessId!.Value;
            await supervisor.StopAsync();
            CheckExited(second);
            Console.WriteLine(candidate
                ? "Candidate Go helper passed J8 native launch, readiness, clean stop, reaping and restart (development path; not release-pin acceptance)."
                : "Published Go helper passed J2 pinned discovery, readiness, clean stop, reaping and restart.");
        }
        finally
        {
            await DeleteNativeFixtureAsync(directory);
        }
    }

    private static async Task DeleteNativeFixtureAsync(string directory)
    {
        string path = Path.GetFullPath(directory);
        string parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        if (!string.Equals(Path.GetDirectoryName(path), parent, StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFileName(path).StartsWith("wgslirp-j2-", StringComparison.Ordinal))
            throw new InvalidOperationException("Unexpected native fixture cleanup path.");
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); return; }
            catch (Exception error) when (OperatingSystem.IsWindows() &&
                error is IOException or UnauthorizedAccessException &&
                (error.HResult & 0xffff) is 5 or 32 && elapsed.Elapsed < Options.ReapTimeout)
            {
                // Windows image/scanner handles can briefly outlive process exit.
                // Reuse the existing reap budget; never hide a persistent lock.
                await Task.Delay(20);
            }
        }
    }

    private static async Task CheckNativeFixtureDeleteAsync()
    {
        if (!OperatingSystem.IsWindows()) return;
        string root = Directory.CreateTempSubdirectory("wgslirp-j2-delete-").FullName;
        try
        {
            var file = new FileStream(Path.Combine(root, "locked.exe"), FileMode.CreateNew,
                FileAccess.ReadWrite, FileShare.Read);
            Task deletion;
            try
            {
                deletion = DeleteNativeFixtureAsync(root);
                Check(!deletion.IsCompleted, "native cleanup waits for a sharing lock");
            }
            finally { file.Dispose(); }
            await deletion.WaitAsync(Options.ReapTimeout);
            Check(!Directory.Exists(root), "native fixture deleted after sharing lock release");
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    private static HelperSupervisor Create(ChildPlatform platform, HelperSupervisorOptions? options = null) =>
        new(_ => Task.FromResult(new HelperExecutable("scripted-helper", HelperDiscovery.CurrentTarget(), "v0.1.0")),
            platform, options ?? Options);

    private static async Task CheckDiscoveryAsync()
    {
        foreach (string os in new[] { "linux", "windows", "darwin" })
            foreach (string arch in new[] { "amd64", "arm64" })
            {
                var item = new HelperTarget(os, arch);
                if (os == "windows" && arch == "arm64")
                {
                    try { HelperDiscovery.ExecutableName(item); throw new InvalidOperationException("Unselected Windows ARM64 accepted."); }
                    catch (HelperProtocolException error) when (error.Code == "unsupported_platform") { }
                }
                else Check(HelperDiscovery.ExecutableName(item) == (os == "windows" ? "wgslirp-helper.exe" : "wgslirp-helper"), "platform executable name");
            }
        try { HelperDiscovery.ExecutableName(new("freebsd", "amd64")); throw new InvalidOperationException("Unknown OS accepted."); }
        catch (HelperProtocolException error) when (error.Code == "unsupported_platform") { }
        string directory = Path.Combine(Path.GetTempPath(), "wgslirp-j2-discovery-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var target = HelperDiscovery.CurrentTarget();
            Check(target.Architecture is "amd64" or "arm64", "process architecture selected");
            string candidate = Path.Combine(directory, target.Os + "-" + target.Architecture, HelperDiscovery.ExecutableName(target));
            Directory.CreateDirectory(Path.GetDirectoryName(candidate)!);
            await File.WriteAllTextAsync(candidate, "mismatched binary");
            var development = await HelperDiscovery.ResolveAsync(directory, candidate);
            Check(development.Path == candidate && development.Version is null, "explicit development override");
            bool hasPublishedPin = OperatingSystem.IsLinux() || OperatingSystem.IsWindows();
            try
            {
                await HelperDiscovery.ResolveAsync(directory);
                throw new InvalidOperationException("Unpinned binary accepted.");
            }
            catch (HelperProtocolException error) when (
                error.Code == (hasPublishedPin ? "helper_checksum_mismatch" : "unsupported_platform")) { }
            File.Delete(candidate);
            try
            {
                await HelperDiscovery.ResolveAsync(directory);
                throw new InvalidOperationException("Missing binary accepted.");
            }
            catch (HelperProtocolException error) when (
                error.Code == (hasPublishedPin ? "helper_missing" : "unsupported_platform")) { }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    public static async Task FakeAsync(string mode)
    {
        using var sessions = JsonDocument.Parse(await File.ReadAllTextAsync(
            Path.Combine(AppContext.BaseDirectory, "fixtures/sessions.json")));
        var steps = sessions.RootElement.EnumerateArray()
            .First(item => item.GetProperty("id").GetString() == "timeout_reconcile_applied").GetProperty("steps");
        var peers = new JsonArray();
        ulong revision = 0;
        int port = 51821;
        if (mode == "flood") await Console.OpenStandardError().WriteAsync(new byte[256 * 1024]);
        while (await Console.In.ReadLineAsync() is { } line)
        {
            using var request = JsonDocument.Parse(line);
            string op = request.RootElement.GetProperty("op").GetString()!;
            var parameters = request.RootElement.GetProperty("params");
            if (op == "hello" && Environment.GetEnvironmentVariable("WGSLIRP_TEST_HANDSHAKE_MARKER") is { } marker)
            {
                await File.WriteAllTextAsync(marker, "hello");
            }

            if (mode == "stop-flood" && op == "stop")
                await Console.OpenStandardError().WriteAsync(new byte[1024 * 1024]);
            if (mode == "hang-hello" || (mode == "hang-stop" && op == "stop"))
                await Task.Delay(Timeout.Infinite);
            var reply = JsonNode.Parse(steps[op == "hello" ? 1 : 3].GetProperty("receive").GetRawText())!;
            reply["id"] = request.RootElement.GetProperty("id").GetInt32();
            reply["op"] = op;
            if (op == "hello")
            {
                var target = HelperDiscovery.CurrentTarget();
                reply["result"]!["os"] = mode == "wrong-platform" ? "unsupported" : target.Os;
                reply["result"]!["arch"] = target.Architecture;
                reply["result"]!["binary_version"] = "v0.1.0";
            }
            else if (op == "start" && mode.StartsWith("start-", StringComparison.Ordinal))
            {
                reply["ok"] = false;
                reply.AsObject().Remove("result");
                reply["error"] = new JsonObject { ["code"] = "start_failed", ["reason"] = mode[6..] };
            }
            else if (op == "start")
            {
                peers = new JsonArray(parameters.GetProperty("peers").EnumerateArray()
                    .Select(PeerStatus).ToArray());
                revision = 1;
                int requested = parameters.TryGetProperty("listen_port", out var value) ? value.GetInt32() : 51820;
                port = requested == 0 ? 51821 : requested;
                reply["result"]!["listen_port"] = port;
            }
            else if (op == "status")
            {
                var result = JsonNode.Parse(steps[8].GetProperty("receive").GetProperty("result").GetRawText())!;
                result["listen_port"] = port;
                result["peers"] = new JsonArray(peers.OrderBy(peer => peer!["public_key"]!.GetValue<string>(),
                    StringComparer.Ordinal).Select(peer => peer!.DeepClone()).ToArray());
                reply["result"] = result;
            }
            else
            {
                reply["result"] = new JsonObject();
                if (op == "peer_add")
                {
                    peers.Add(PeerStatus(parameters.GetProperty("peer")));
                    revision++;
                }
                else if (op == "peer_remove")
                {
                    string key = parameters.GetProperty("public_key").GetString()!;
                    var peer = peers.SingleOrDefault(item => item!["public_key"]!.GetValue<string>() == key);
                    if (peer is null)
                    {
                        reply["ok"] = false;
                        reply.AsObject().Remove("result");
                        reply["error"] = new JsonObject { ["code"] = "peer_not_found" };
                    }
                    else
                    {
                        peers.Remove(peer);
                        revision++;
                    }

                    if (mode == "remove-drop-reply") Environment.Exit(17);
                }
            }

            if (op != "hello") reply["revision"] = revision;
            Console.WriteLine(reply.ToJsonString());
            await Console.Out.FlushAsync();
            if (op == "stop") return;
            if (op == "start" && mode is "crash" or "crash-always")
            {
                await Task.Delay(150);
                Environment.Exit(17);
            }
        }

        static JsonNode PeerStatus(JsonElement peer) => new JsonObject
        {
            ["public_key"] = peer.GetProperty("public_key").GetString(),
            ["address"] = peer.GetProperty("address").GetString(),
            ["endpoint"] = null, ["last_handshake_unix_sec"] = null,
            ["rx_bytes"] = null, ["tx_bytes"] = null,
        };
    }

    private static async Task WaitAsync(Func<bool> condition)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition())
        {
            await Task.Delay(20, deadline.Token);
        }
    }

    private static void CheckExited(int id)
    {
        try
        {
            using var process = Process.GetProcessById(id);
            Check(process.HasExited, "owned child reaped");
        }
        catch (ArgumentException) { }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("J2 check failed: " + message);
    }

    internal sealed class ChildPlatform(string mode, bool failLaunch = false, bool failFirstLaunch = false) : IHelperPlatform, IDisposable
    {
        private readonly object _childrenGate = new();
        private bool _disposed;
        private readonly List<Process> _children = [];
        private readonly NativeHelperPlatform _native = new();
        public int Starts => Volatile.Read(ref _starts);
        private int _starts;
        private int _launchAttempts;
        public int Kills { get; private set; }
        public bool RefuseTermination { get; set; }
        public int MaximumLive { get; private set; }
        public string HandshakeMarker { get; } = Path.Combine(Path.GetTempPath(),
            "wgslirp-j2-handshake-" + Guid.NewGuid().ToString("N"));
        public int LiveChildren
        {
            get
            {
                lock (_childrenGate)
                {
                    return _children.Count(child =>
                    {
                        try { return !child.HasExited; }
                        catch (InvalidOperationException) { return false; }
                    });
                }
            }
        }

        public Process Launch(HelperExecutable executable)
        {
            lock (_childrenGate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                int attempt = Interlocked.Increment(ref _launchAttempts);
                if (failLaunch || (failFirstLaunch && attempt == 1))
                {
                    throw new IOException("Scripted launch failure.");
                }
                var info = new ProcessStartInfo(Environment.ProcessPath!)
                {
                    UseShellExecute = false,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                };
                if (Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "dotnet")
                {
                    info.ArgumentList.Add(typeof(RuntimeChecks).Assembly.Location);
                }

                info.Environment["WGSLIRP_TEST_HANDSHAKE_MARKER"] = HandshakeMarker;
                info.ArgumentList.Add("--fake-helper");
                info.ArgumentList.Add(mode == "crash" && Starts != 0 ? "steady" : mode);
                var process = Process.Start(info)!;
                _children.Add(process);
                _ids.Add(process, process.Id);
                MaximumLive = Math.Max(MaximumLive, LiveChildren);
                Interlocked.Increment(ref _starts);
                return process;

            }
        }

        public void Terminate(Process process)
        {
            Kills++;
            if (RefuseTermination) throw new IOException("Scripted termination failure.");
            _native.Terminate(process);
        }

        public void CheckReaped()
        {
            lock (_childrenGate)
            {
                foreach (var child in _children)
                {
                    // The supervisor disposes its process handle, so check the retained PID.
                    CheckExited(GetId(child));
                }

            }
        }

        private readonly Dictionary<Process, int> _ids = [];
        private int GetId(Process child) => _ids.TryGetValue(child, out int id) ? id : child.Id;

        public void Dispose()
        {
            lock (_childrenGate)
            {
                _disposed = true;
                foreach (var child in _children)
                {
                    try { _native.Terminate(child); child.WaitForExit(3000); }
                    catch (InvalidOperationException) { }
                    child.Dispose();
                }

                File.Delete(HandshakeMarker);

            }
        }
    }
}

