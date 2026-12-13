using System.Diagnostics;
using Wgslirp.Protocol;

namespace Wgslirp.Runtime;

public sealed record HelperState(string State, string? Error = null, int? ProcessId = null, Guid? SessionId = null);
public sealed record HelperSupervisorOptions
{
    public TimeSpan ShutdownGrace { get; init; } = TimeSpan.FromSeconds(20);
    public TimeSpan ReapTimeout { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan InitialBackoff { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan MaximumBackoff { get; init; } = TimeSpan.FromSeconds(30);
    public int MaximumRestarts { get; init; } = 3;
    public HelperTimeouts ProtocolTimeouts { get; init; } = new();
}

/// <summary>Owns one helper and its control pipes. Configuration is transient until J3 persistence.</summary>
public sealed class HelperSupervisor : IAsyncDisposable
{
    private readonly Func<CancellationToken, Task<HelperExecutable>> _resolve;
    private readonly IHelperPlatform _platform;
    private readonly HelperSupervisorOptions _options;
    private readonly SemaphoreSlim _gate = new(1);
    private readonly SemaphoreSlim _sessionGate = new(1);
    private readonly Func<CancellationToken, Task<byte[]>>? _configurationSource;
    private HelperClient? _activeClient;
    private CancellationToken _sessionCancellation;
    private TaskCompletionSource? _sessionFault;
    private CancellationTokenSource? _stop;
    private Task? _runner;
    private Task<bool>? _readiness;
    private Process? _unreaped;
    private volatile bool _disposed;
    private HelperState _state = new("stopped");

    public HelperSupervisor(Func<CancellationToken, Task<HelperExecutable>> resolve,
        IHelperPlatform? platform = null, HelperSupervisorOptions? options = null,
        Func<CancellationToken, Task<byte[]>>? configurationSource = null)
    {
        _resolve = resolve;
        _configurationSource = configurationSource;
        _platform = platform ?? new NativeHelperPlatform();
        _options = options ?? new();
        if (_options.MaximumRestarts < 0 || _options.InitialBackoff <= TimeSpan.Zero ||
            _options.MaximumBackoff < _options.InitialBackoff || _options.ShutdownGrace <= TimeSpan.Zero ||
            _options.ReapTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options));
        }
    }

    public HelperState State => Volatile.Read(ref _state);

    // Idempotent while active. Changing an active configuration requires StopAsync first.
    public async Task<bool> StartAsync(ReadOnlyMemory<byte> configuration, CancellationToken cancellationToken = default)
    {
        if (configuration.Length > FrameReader.MaxPayloadBytes)
        {
            throw new HelperProtocolException("frame_too_large");
        }

        Task<bool> readiness;
        CancellationTokenSource? createdStop = null;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_unreaped is not null)
            {
                return false;
            }

            if (_runner is not { IsCompleted: false })
            {
                _stop?.Dispose();
                createdStop = new CancellationTokenSource();
                _stop = createdStop;
                var firstAttempt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _readiness = firstAttempt.Task;
                byte[] ownedConfiguration = configuration.ToArray();
                var stopToken = createdStop.Token;
                _runner = Task.Run(() => RunAsync(ownedConfiguration, firstAttempt, stopToken));
            }

            // Once the first attempt has finished, report the worker's current runtime state.
            // Its original result may predate a crash or a successful retry.
            if (createdStop is null && _readiness!.IsCompleted)
            {
                return State.State == "running";
            }

            readiness = _readiness!;
        }
        finally
        {
            _gate.Release();
        }

        try
        {
            return await readiness.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (createdStop is not null && cancellationToken.IsCancellationRequested)
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                // A canceled starter must never stop a replacement generation.
                if (ReferenceEquals(_stop, createdStop))
                {
                    await StopOwnedAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                _gate.Release();
            }

            throw;
        }
    }

    // Callbacks may persist intent and issue protocol requests while replacement is excluded.
    // Lifecycle Start/Stop calls belong outside this callback.
    public async Task<T> UseSessionAsync<T>(
        Func<HelperClient?, CancellationToken, Task<T>> action, CancellationToken cancellationToken = default)
    {
        await _sessionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var client = State.State == "running" ? _activeClient : null;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken,
                client is null ? CancellationToken.None : _sessionCancellation);
            try { return await action(client, linked.Token).ConfigureAwait(false); }
            catch
            {
                if (client is not null) _sessionFault?.TrySetResult();
                throw;
            }
        }
        finally { _sessionGate.Release(); }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await StopOwnedAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task StopOwnedAsync()
    {
        if (_runner is { IsCompleted: false }) Volatile.Write(ref _state, new("stopping"));
        if (_stop is not null)
        {
            await _stop.CancelAsync().ConfigureAwait(false);
        }

        if (_runner is not null)
        {
            await _runner.ConfigureAwait(false);
        }

        if (_unreaped is not null)
        {
            var process = _unreaped;
            if (!await ReapAsync(process).ConfigureAwait(false))
            {
                return;
            }

            process.Dispose();
            _unreaped = null;
        }

        _stop?.Dispose();
        _stop = null;
        _runner = null;
        _readiness = null;
        Volatile.Write(ref _state, new("stopped"));
    }

    private async Task RunAsync(byte[] configuration, TaskCompletionSource<bool> firstAttempt, CancellationToken stop)
    {
        try
        {
            for (int attempt = 0; ; attempt++)
            {
                Process? process = null;
                HelperClient? client = null;
                Task? stderr = null;
                using var stderrStop = new CancellationTokenSource();
                using var sessionStop = CancellationTokenSource.CreateLinkedTokenSource(stop);
                var sessionFault = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                byte[]? suppliedConfiguration = null;
                bool sessionHeld = false;
                bool ready = false;
                try
                {
                    stop.ThrowIfCancellationRequested();
                    Volatile.Write(ref _state, new("starting"));
                    var executable = await _resolve(stop).ConfigureAwait(false);
                    await _sessionGate.WaitAsync(stop).ConfigureAwait(false);
                    sessionHeld = true;
                    if (_configurationSource is not null)
                    {
                        suppliedConfiguration = await _configurationSource(stop).ConfigureAwait(false);
                    }

                    var candidate = suppliedConfiguration ?? configuration;
                    if (candidate.Length > FrameReader.MaxPayloadBytes)
                    {
                        throw new HelperProtocolException("frame_too_large");
                    }

                    stop.ThrowIfCancellationRequested();
                    process = _platform.Launch(executable);
                    stderr = DrainStderrAsync(process.StandardError.BaseStream, stderrStop.Token);
                    client = new HelperClient(process.StandardInput.BaseStream,
                        process.StandardOutput.BaseStream, executable.Target, _options.ProtocolTimeouts);
                    var hello = await client.NegotiateAsync(stop).ConfigureAwait(false);
                    if (executable.Version is not null && hello.BinaryVersion != executable.Version)
                    {
                        throw new HelperProtocolException("incompatible_helper");
                    }

                    var validation = await client.SendAsync("validate", candidate, stop).ConfigureAwait(false);
                    if (validation.Reply.ErrorCode is { } validationError)
                    {
                        throw new HelperProtocolException(validationError);
                    }

                    var start = await client.SendAsync("start", candidate, stop).ConfigureAwait(false);
                    if (start.Reply.ErrorCode is { } startError)
                    {
                        throw new HelperProtocolException(startError == "start_failed" &&
                            start.Reply.Reason is "address_in_use" or "permission_denied"
                                ? start.Reply.Reason : startError);
                    }

                    ready = true;
                    _activeClient = client;
                    _sessionCancellation = sessionStop.Token;
                    _sessionFault = sessionFault;
                    Volatile.Write(ref _state, new("running", ProcessId: process.Id, SessionId: Guid.NewGuid()));
                    firstAttempt.TrySetResult(true);
                    _sessionGate.Release();
                    sessionHeld = false;
                    var exit = process.WaitForExitAsync(sessionStop.Token);
                    var fault = sessionFault.Task.WaitAsync(sessionStop.Token);
                    try
                    {
                        if (await Task.WhenAny(exit, fault).ConfigureAwait(false) == fault)
                        {
                            await fault.ConfigureAwait(false);
                            throw new HelperProtocolException("helper_session_failed");
                        }

                        await exit.ConfigureAwait(false);
                        throw new HelperProtocolException("helper_exited");
                    }
                    finally
                    {
                        await sessionStop.CancelAsync().ConfigureAwait(false);
                        ObserveFailure(exit);
                        ObserveFailure(fault);
                    }
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception error)
                {
                    Volatile.Write(ref _state, new("failed",
                        error is HelperProtocolException protocol ? protocol.Code : "helper_launch_failed"));
                    firstAttempt.TrySetResult(false);
                }
                finally
                {
                    await sessionStop.CancelAsync().ConfigureAwait(false);
                    if (!sessionHeld) await _sessionGate.WaitAsync().ConfigureAwait(false);
                    _activeClient = null;
                    _sessionFault = null;
                    _sessionGate.Release();
                    if (suppliedConfiguration is not null) Array.Clear(suppliedConfiguration);
                    if (process is not null)
                    {
                        await ShutdownAsync(process, ready ? client : null).ConfigureAwait(false);
                        if (stderr is not null)
                        {
                            // Keep draining through the stop exchange and process exit.
                            await stderrStop.CancelAsync().ConfigureAwait(false);
                            process.StandardError.Dispose();
                            try { await stderr.WaitAsync(_options.ReapTimeout).ConfigureAwait(false); }
                            catch (Exception) { /* Diagnostics never escape into the server or retain raw helper output. */ }
                        }

                        if (_unreaped is null)
                        {
                            process.Dispose();
                        }
                    }
                }

                if (_unreaped is not null || stop.IsCancellationRequested || attempt >= _options.MaximumRestarts)
                {
                    break;
                }

                var failure = State.Error;
                Volatile.Write(ref _state, new("restarting", failure));
                double delay = Math.Min(_options.MaximumBackoff.TotalMilliseconds,
                    _options.InitialBackoff.TotalMilliseconds * Math.Pow(2, attempt));
                await Task.Delay(TimeSpan.FromMilliseconds(delay), stop).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // The owned process is cleaned up before the worker completes.
        }
        finally
        {
            Array.Clear(configuration);
            firstAttempt.TrySetResult(false);
        }
    }

    private async Task ShutdownAsync(Process process, HelperClient? client)
    {
        using var deadline = new CancellationTokenSource(_options.ShutdownGrace);
        try
        {
            if (!process.HasExited && client is not null)
            {
                await client.SendAsync("stop", cancellationToken: deadline.Token).ConfigureAwait(false);
            }

            process.StandardInput.Close();
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            if (!await ReapAsync(process).ConfigureAwait(false))
            {
                _unreaped = process;
            }
        }
    }

    private async Task<bool> ReapAsync(Process process)
    {
        try
        {
            _platform.Terminate(process);
            await process.WaitForExitAsync().WaitAsync(_options.ReapTimeout).ConfigureAwait(false);
            return true;
        }
        catch (Exception)
        {
            Volatile.Write(ref _state, new("failed", "helper_cleanup_failed"));
            return false;
        }
    }

    private static void ObserveFailure(Task task) => _ = task.ContinueWith(
        static completed => _ = completed.Exception, CancellationToken.None,
        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    private static async Task DrainStderrAsync(Stream stderr, CancellationToken cancellationToken)
    {
        // Consume continuously with fixed memory. Never log raw output that might contain secrets.
        var buffer = new byte[4096];
        while (await stderr.ReadAsync(buffer, cancellationToken).ConfigureAwait(false) != 0) { }
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            // Disposal closes admission immediately; retained ownership remains retryable.
            _disposed = true;
            await StopOwnedAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }
}

