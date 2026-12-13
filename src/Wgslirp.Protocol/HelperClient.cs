using System.Text.Json;

namespace Wgslirp.Protocol;

public sealed record HelperTarget(string Os, string Architecture);

public sealed record HelperHello(string BinaryVersion, HelperTarget Target, IReadOnlyList<string> Capabilities);

public sealed record HelperReply(ulong Revision, JsonElement? Result, string? ErrorCode, string? Reason);

/// <summary>An optional status reply is the snapshot obtained after a peer response deadline.</summary>
public sealed record HelperExchange(
    HelperReply Reply, HelperReply? StatusAfterDeadline = null, bool? DesiredStateHolds = null);

public sealed record HelperTimeouts
{
    public TimeSpan Write { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan DefaultResponse { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan StartOrStop { get; init; } = TimeSpan.FromSeconds(15);
    public TimeSpan PeerMutation { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan Reconciliation { get; init; } = TimeSpan.FromSeconds(15);
}

/// <summary>One protocol session over caller-owned pipes. The caller handles process teardown.</summary>
public sealed class HelperClient
{
    private const ulong MaxId = 9_007_199_254_740_991;
    private static readonly JsonElement EmptyObject = JsonSerializer.SerializeToElement(new object());
    private static readonly byte[] Versions = """{"versions":[1]}"""u8.ToArray();
    private readonly SemaphoreSlim _gate = new(1);
    private readonly Stream _input;
    private readonly FrameReader _output;
    private readonly HelperTarget _expectedTarget;
    private readonly HelperTimeouts _timeouts;
    private bool _usable = true;
    private string? _instance;
    private bool _livePeers;
    private ulong _lastId;
    private int _listenerPort;
    private string? _serverPublicKey;

    public HelperClient(Stream input, Stream output, HelperTarget expectedTarget, HelperTimeouts? timeouts = null)
    {
        _input = input;
        _output = new FrameReader(output);
        _expectedTarget = expectedTarget;
        _timeouts = timeouts ?? new HelperTimeouts();
    }

    public async Task<HelperHello> NegotiateAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureUsable();
            if (_instance is not null)
            {
                throw new InvalidOperationException("The helper session is already negotiated.");
            }

            var (reply, instance) = await ExchangeAsync("hello", Versions, cancellationToken).ConfigureAwait(false);
            if (reply.Reply.ErrorCode is { } error)
            {
                _usable = false;
                throw new HelperProtocolException(error);
            }

            var result = reply.Reply.Result!.Value;
            var target = new HelperTarget(result.GetProperty("os").GetString()!, result.GetProperty("arch").GetString()!);
            var capabilities = result.GetProperty("capabilities").EnumerateArray()
                .Select(item => item.GetString()!).ToArray();
            // The v1 schema already requires the selected version, initial
            // revision, and restricted_tcp capability.
            if (target != _expectedTarget)
            {
                _usable = false;
                throw new HelperProtocolException("incompatible_helper");
            }

            _instance = instance;
            _livePeers = capabilities.Contains("live_peers", StringComparer.Ordinal);
            return new HelperHello(result.GetProperty("binary_version").GetString()!, target, Array.AsReadOnly(capabilities));
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Sends a bounded UTF-8 JSON parameter object. Empty input represents an empty object.</summary>
    public async Task<HelperExchange> SendAsync(
        string operation, ReadOnlyMemory<byte> parameters = default, CancellationToken cancellationToken = default)
    {
        if (operation is not ("validate" or "start" or "status" or "peer_add" or "peer_remove" or "stop"))
        {
            throw new ArgumentException("Unknown helper operation.", nameof(operation));
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureUsable();
            if (_instance is null)
            {
                throw new InvalidOperationException("Negotiate with the helper before sending requests.");
            }

            if (IsPeerOperation(operation) && !_livePeers)
            {
                throw new HelperProtocolException("unsupported_capability");
            }

            var (exchange, _) = await ExchangeAsync(operation, parameters, cancellationToken)
                .ConfigureAwait(false);
            if ((operation == "stop" && exchange.Reply.ErrorCode is null) || exchange.Reply.ErrorCode == "start_failed")
            {
                _usable = false;
            }

            return exchange;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<(HelperExchange Exchange, string Instance)> ExchangeAsync(
        string operation, ReadOnlyMemory<byte> parameterBytes, CancellationToken caller)
    {
        if (_lastId == MaxId)
        {
            _usable = false;
            throw new HelperProtocolException("request_id_exhausted");
        }

        caller.ThrowIfCancellationRequested();
        // Check the raw size before the parser or serializer can copy the input.
        var parameters = parameterBytes.IsEmpty ? EmptyObject : FrameReader.ParsePayload(parameterBytes);
        var id = _lastId + 1;
        byte[] frame = BuildFrame(id, operation, parameters);
        caller.ThrowIfCancellationRequested();
        _lastId = id;

        // A timeout can leave an incomplete read or write. The session is sealed
        // on failure, and the owner can close its pipes before replacing it.
        var io = new CancellationTokenSource();
        Task<(HelperReply Reply, string Instance)>? receiving = null;
        bool failed = false;
        try
        {
            await WriteAsync(frame, io.Token, caller).ConfigureAwait(false);
            receiving = StartRead(id, operation, io.Token);
            var responseTimeout = operation switch
            {
                "start" or "stop" => _timeouts.StartOrStop,
                "peer_add" or "peer_remove" => _timeouts.PeerMutation,
                _ => _timeouts.DefaultResponse,
            };
            try
            {
                var (reply, instance) = await receiving.WaitAsync(responseTimeout, caller).ConfigureAwait(false);
                CheckRuntimeReply(operation, parameters, reply);
                return (new HelperExchange(reply), instance);
            }
            catch (TimeoutException) when (IsPeerOperation(operation))
            {
                if (_lastId == MaxId)
                {
                    throw new HelperProtocolException("request_id_exhausted");
                }

                // Keep the original read alive, including any buffered prefix.
                // Status is the only request that may overtake our wait.
                ulong statusId = ++_lastId;
                await WriteAsync(BuildFrame(statusId, "status", EmptyObject), io.Token, caller).ConfigureAwait(false);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(caller);
                deadline.CancelAfter(_timeouts.Reconciliation);
                var (mutation, instance) = await receiving.WaitAsync(deadline.Token).ConfigureAwait(false);
                receiving = StartRead(statusId, "status", io.Token);
                var (status, _) = await receiving.WaitAsync(deadline.Token).ConfigureAwait(false);
                if (status.ErrorCode is not null || status.Revision != mutation.Revision ||
                    status.Result!.Value.GetProperty("state").GetString() != "running")
                {
                    throw new HelperProtocolException("reconciliation_failed");
                }

                CheckRuntimeReply(operation, parameters, mutation);
                CheckRuntimeReply("status", EmptyObject, status);
                bool desiredStateHolds = CheckPeerSnapshot(operation, parameters, status.Result!.Value, mutation);
                return (new HelperExchange(mutation, status, desiredStateHolds), instance);
            }
        }
        catch (Exception error)
        {
            _usable = false;
            failed = true;
            ObserveFailure(CancelIoAsync(io));
            if (receiving is not null)
            {
                ObserveFailure(receiving);
            }

            if (error is TimeoutException || (error is OperationCanceledException && !caller.IsCancellationRequested))
            {
                throw new HelperProtocolException("response_timeout");
            }

            if (error is IOException and not HelperProtocolException || error is ObjectDisposedException)
            {
                throw new HelperProtocolException("pipe_failure");
            }

            throw;
        }
        finally
        {
            if (!failed)
            {
                io.Dispose();
            }
        }
    }

    private void CheckRuntimeReply(string operation, JsonElement parameters, HelperReply reply)
    {
        if (reply.Result is not { } result)
        {
            return;
        }

        if (operation == "start")
        {
            int requested = parameters.TryGetProperty("listen_port", out var value) ? value.GetInt32() : 51820;
            int bound = result.GetProperty("listen_port").GetInt32();
            if (_serverPublicKey is not null || (requested != 0 && bound != requested))
            {
                throw new HelperProtocolException("inconsistent_readiness");
            }

            _listenerPort = bound;
            _serverPublicKey = result.GetProperty("server_public_key").GetString()!;
        }
        else if (IsPeerOperation(operation))
        {
            ulong expectedRevision = parameters.GetProperty("expected_revision").GetUInt64();
            if (reply.Revision == 0 || reply.Revision - 1 != expectedRevision)
            {
                throw new HelperProtocolException("inconsistent_revision");
            }
        }
        else if (operation == "status")
        {
            bool running = result.GetProperty("state").GetString() == "running";
            if (running != (_serverPublicKey is not null) ||
                (running && (result.GetProperty("listen_port").GetInt32() != _listenerPort ||
                             result.GetProperty("server_public_key").GetString() != _serverPublicKey)))
            {
                throw new HelperProtocolException("inconsistent_status");
            }
        }
    }

    private static bool CheckPeerSnapshot(string operation, JsonElement parameters, JsonElement status, HelperReply mutation)
    {
        bool adding = operation == "peer_add";
        var peer = adding ? parameters.GetProperty("peer") : parameters;
        string? key = peer.GetProperty("public_key").GetString();
        string? address = adding ? peer.GetProperty("address").GetString() : null;
        bool found = false;
        bool addressMatches = false;
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var addresses = new HashSet<string>(StringComparer.Ordinal);
        foreach (var applied in status.GetProperty("peers").EnumerateArray())
        {
            string appliedKey = applied.GetProperty("public_key").GetString()!;
            string appliedAddress = applied.GetProperty("address").GetString()!;
            if (!keys.Add(appliedKey) || !addresses.Add(appliedAddress))
            {
                throw new HelperProtocolException("reconciliation_failed");
            }

            if (appliedKey == key)
            {
                found = true;
                addressMatches = appliedAddress == address;
            }
        }

        bool desiredStateHolds = adding ? found && addressMatches : !found;
        if (mutation.ErrorCode is null && !desiredStateHolds)
        {
            throw new HelperProtocolException("reconciliation_failed");
        }

        return desiredStateHolds;
    }

    private byte[] BuildFrame(ulong id, string operation, JsonElement parameters)
    {
        var request = new Dictionary<string, object>
        {
            ["id"] = id,
            ["op"] = operation,
            ["params"] = parameters,
        };
        if (_instance is not null)
        {
            request.Add("instance_id", _instance);
        }

        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(request);
        if (!ProtocolSchema.IsValid(FrameReader.ParsePayload(bytes)))
        {
            throw new HelperProtocolException("invalid_request");
        }

        Array.Resize(ref bytes, bytes.Length + 1);
        bytes[^1] = (byte)'\n';
        return bytes;
    }

    private async Task WriteAsync(byte[] frame, CancellationToken ioToken, CancellationToken caller)
    {
        // Stream implementations can do synchronous work before returning their task.
        Task writing = Task.Run(() => WriteLineAsync(frame, ioToken), ioToken);
        try
        {
            await writing.WaitAsync(_timeouts.Write, caller).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            ObserveFailure(writing);
            throw new HelperProtocolException("write_timeout");
        }
        catch
        {
            ObserveFailure(writing);
            throw;
        }
    }

    private Task<(HelperReply Reply, string Instance)> StartRead(ulong id, string operation, CancellationToken ioToken) =>
        Task.Run(() => ReadReplyAsync(id, operation, ioToken), ioToken);

    private static async Task CancelIoAsync(CancellationTokenSource io)
    {
        using (io)
        {
            await io.CancelAsync().ConfigureAwait(false);
        }
    }

    private async Task WriteLineAsync(byte[] frame, CancellationToken cancellationToken)
    {
        await _input.WriteAsync(frame.AsMemory(), cancellationToken).ConfigureAwait(false);
        await _input.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<(HelperReply Reply, string Instance)> ReadReplyAsync(
        ulong id, string operation, CancellationToken cancellationToken)
    {
        JsonElement frame;
        try
        {
            frame = await _output.ReadAsync(cancellationToken).ConfigureAwait(false)
                ?? throw new HelperProtocolException("unexpected_eof");
        }
        catch (TimeoutException)
        {
            // A transport fault cannot be reconciled by extending the wait.
            throw new HelperProtocolException("pipe_failure");
        }

        if (!ProtocolSchema.IsValid(frame))
        {
            throw new HelperProtocolException("invalid_response");
        }

        if (!frame.TryGetProperty("instance_id", out var responseInstance))
        {
            throw new HelperProtocolException("invalid_response");
        }

        string instance = responseInstance.GetString()!;
        if (_instance is not null && _instance != instance)
        {
            throw new HelperProtocolException("uncorrelated_response");
        }

        if (frame.TryGetProperty("type", out _))
        {
            throw new HelperProtocolException(frame.GetProperty("code").GetString()!);
        }

        if (!frame.TryGetProperty("ok", out var ok))
        {
            throw new HelperProtocolException("invalid_response");
        }

        if (frame.GetProperty("id").GetUInt64() != id || frame.GetProperty("op").GetString() != operation)
        {
            throw new HelperProtocolException("uncorrelated_response");
        }

        var revision = frame.GetProperty("revision").GetUInt64();
        if (ok.GetBoolean())
        {
            return (new HelperReply(revision, frame.GetProperty("result"), null, null), instance);
        }

        var error = frame.GetProperty("error");
        return (new HelperReply(revision, null, error.GetProperty("code").GetString(),
            error.TryGetProperty("reason", out var reason) ? reason.GetString() : null), instance);
    }

    private void EnsureUsable()
    {
        if (!_usable)
        {
            throw new HelperProtocolException("session_unusable");
        }
    }

    private static bool IsPeerOperation(string operation) => operation is "peer_add" or "peer_remove";

    private static void ObserveFailure(Task task) => _ = task.ContinueWith(
        static completed => _ = completed.Exception,
        CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
        TaskScheduler.Default);
}
