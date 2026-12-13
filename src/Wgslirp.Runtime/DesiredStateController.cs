using System.Text.Json;
using Wgslirp.Protocol;

namespace Wgslirp.Runtime;

/// <summary>Serializes durable intent, live mutation acknowledgement and full-policy recovery.</summary>
public sealed class DesiredStateController(IDesiredStateStore store, HelperSupervisor supervisor)
{
    private readonly SemaphoreSlim _gate = new(1);
    private PolicyState _state = new("disabled");


    public PolicyState State
    {
        get
        {
            var state = Volatile.Read(ref _state);
            var helper = supervisor.State;
            if (state.State == "applied" && (helper.State != "running" || helper.SessionId != state.SessionId))
            {
                return new("pending", Error: helper.Error);
            }

            return state;
        }
    }

    public static async Task<byte[]> BuildConfigurationAsync(
        IDesiredStateStore store, CancellationToken cancellationToken = default)
    {
        var desired = await store.LoadAsync(cancellationToken).ConfigureAwait(false);
        if (!desired.Enabled || desired.Settings is null || desired.SecretId is null)
        {
            throw new HelperProtocolException("policy_disabled");
        }

        string key = await store.ReadPrivateKeyAsync(desired.SecretId.Value, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            private_key = key,
            listen_port = desired.Settings.ListenPort,
            mtu = desired.Settings.Mtu,
            mappings = desired.Settings.Mappings,
            limits = desired.Settings.Limits,
            peers = desired.Peers.Where(peer => !peer.Revoked).Select(peer => new
            {
                public_key = peer.PublicKey, address = peer.Address,
            }),
        });
    }

    // The dashboard gets one policy/session snapshot, serialized with mutations.
    public async Task<PolicySnapshot> GetSnapshotAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var desired = await store.LoadAsync(cancellationToken).ConfigureAwait(false);
            var policy = State;
            if (desired.Enabled && policy.State == "disabled") policy = new("pending");
            JsonElement? live = null;
            if (policy.State == "applied" && policy.AppliedGeneration == desired.Generation)
            {
                try
                {
                    live = await supervisor.UseSessionAsync(async (client, token) =>
                    {
                        if (client is null) throw new HelperProtocolException("policy_not_applied");
                        var status = await RequireStatusAsync(client, token).ConfigureAwait(false);
                        if (!Matches(desired, status)) throw new HelperProtocolException("policy_mismatch");
                        return status.Result!.Value.Clone();
                    }, cancellationToken).ConfigureAwait(false);
                }
                catch (HelperProtocolException error) { policy = new("pending", Error: error.Code); }
            }
            else if (desired.Enabled && policy.State == "applied") policy = new("pending");
            var helper = supervisor.State;
            if (live is not null && (helper.State != "running" || helper.SessionId != policy.SessionId))
            {
                live = null;
                policy = new("pending", Error: helper.Error);
            }
            return new(desired, policy, helper, live);
        }
        finally { _gate.Release(); }
    }
    public Task ConfigureAsync(ServerSettings settings, string privateKey,
        CancellationToken cancellationToken = default) =>
        ConfigureCoreAsync(_ => settings, privateKey, cancellationToken);

    public Task ConfigureEndpointsAsync(EndpointSettings settings, string privateKey,
        CancellationToken cancellationToken = default) =>
        ConfigureCoreAsync(desired => settings.ToServerSettings(desired.Settings?.Limits), privateKey, cancellationToken);

    private async Task ConfigureCoreAsync(Func<DesiredState, ServerSettings> settingsFactory, string privateKey,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var desired = await store.LoadAsync(cancellationToken).ConfigureAwait(false);
            var settings = settingsFactory(desired);
            if (settings.Provisioning is { } provisioning)
            {
                ClientProvisioning.Validate(provisioning);
                if (desired.Peers.Any(peer => peer.Address == provisioning.VirtualAddress))
                    throw new HelperProtocolException("endpoint_address_conflict");
            }
            await supervisor.StopAsync(cancellationToken).ConfigureAwait(false);
            EnsureStopped();
            await store.SaveAsync(desired with { Generation = desired.Generation + 1, Settings = settings },
                desired.Generation, privateKey, cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _state, new("pending"));
        }
        finally { _gate.Release(); }
    }

    public async Task EraseAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Stopping the tunnel may disconnect the administrator's request.
            // Once admitted, complete the confirmed erasure even if the client disconnects.
            await supervisor.StopAsync().ConfigureAwait(false);
            EnsureStopped();
            await store.EraseAsync().ConfigureAwait(false);
            Volatile.Write(ref _state, new("disabled"));
        }
        finally { _gate.Release(); }
    }

    public async Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await supervisor.StopAsync(cancellationToken).ConfigureAwait(false);
            EnsureStopped();
            var desired = await store.LoadAsync(cancellationToken).ConfigureAwait(false);
            await store.SaveAsync(desired with { Generation = desired.Generation + 1, Enabled = enabled },
                desired.Generation, cancellationToken: cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _state, new(enabled ? "pending" : "disabled"));
        }
        finally { _gate.Release(); }
    }

    public async Task<PeerIntent> ImportPeerAsync(Guid id, string publicKey, CancellationToken cancellationToken = default)
    {
        var intent = await MutateAsync(id, "add", publicKey, null, cancellationToken).ConfigureAwait(false);
        if (intent.Outcome == "applied") await ReconcileAsync(cancellationToken).ConfigureAwait(false);
        return intent;
    }

    public async Task<ClientConfiguration> GetClientConfigurationAsync(
        string publicKey, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var desired = await store.LoadAsync(cancellationToken).ConfigureAwait(false);
            if (!desired.Enabled || State.State != "applied" || State.AppliedGeneration != desired.Generation)
                throw new HelperProtocolException("policy_not_applied");
            var peer = desired.Peers.SingleOrDefault(item => !item.Revoked && item.PublicKey == publicKey)
                ?? throw new HelperProtocolException("peer_not_found");
            return await supervisor.UseSessionAsync(async (client, token) =>
            {
                if (client is null) throw new HelperProtocolException("policy_not_applied");
                var status = await RequireStatusAsync(client, token).ConfigureAwait(false);
                if (!Matches(desired, status)) throw new HelperProtocolException("policy_mismatch");
                return ClientProvisioning.Render(desired.Settings!, peer,
                    status.Result!.Value.GetProperty("server_public_key").GetString()!);
            }, cancellationToken).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    public Task<PeerIntent> AddPeerAsync(Guid id, string publicKey, string address,
        CancellationToken cancellationToken = default) =>
        MutateAsync(id, "add", publicKey, address, cancellationToken);

    public Task<PeerIntent> RevokePeerAsync(Guid id, string publicKey, CancellationToken cancellationToken = default) =>
        MutateAsync(id, "remove", publicKey, null, cancellationToken);

    private async Task<PeerIntent> MutateAsync(
        Guid id, string kind, string key, string? address, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        bool saved = false;
        try
        {
            var desired = await store.LoadAsync(cancellationToken).ConfigureAwait(false);
            var previous = desired.Intents.SingleOrDefault(intent => intent.Id == id);
            if (previous is not null)
            {
                if (previous.Kind != kind || previous.PublicKey != key ||
                    (kind == "add" && address is not null && previous.Address != address))
                {
                    throw new HelperProtocolException("intent_conflict");
                }

                return previous;
            }

            if (kind == "add" && address is null) address = ClientProvisioning.Allocate(desired);
            var peers = desired.Peers.ToList();
            var existing = peers.SingleOrDefault(peer => !peer.Revoked && peer.PublicKey == key);
            if (id == Guid.Empty || (kind == "remove" && existing is null) ||
                (kind == "add" && (existing is not null || peers.Any(peer => peer.Address == address) ||
                                  peers.Count >= 1024 || peers.Count(peer => !peer.Revoked) >= 128)))
            {
                throw new HelperProtocolException("peer_conflict");
            }

            if (kind == "add")
            {
                var frame = JsonSerializer.SerializeToElement(new
                {
                    id = 2, op = "peer_add", instance_id = new string('0', 32),
                    @params = new { expected_revision = 0, peer = new { public_key = key, address } },
                });
                if (!ProtocolSchema.IsValid(frame)) throw new HelperProtocolException("invalid_config");
                peers.Add(new(key, address!));
            }
            else
            {
                address = existing!.Address;
                peers[peers.IndexOf(existing)] = existing with { Revoked = true };
            }

            var intent = new PeerIntent(id, kind, key, address!);
            var next = desired with
            {
                Generation = desired.Generation + 1, Peers = peers.ToArray(),
                Intents = [.. desired.Intents, intent],
            };
            var result = await supervisor.UseSessionAsync(async (client, token) =>
            {
                // Persist the new policy before a mutation can reach the helper.
                // The session lease excludes a restart loading the previous policy.
                next = await store.SaveAsync(next, desired.Generation, cancellationToken: token).ConfigureAwait(false);
                saved = true;
                Volatile.Write(ref _state, new("pending"));
                if (!next.Enabled || client is null) return intent;
                var status = await RequireStatusAsync(client, token).ConfigureAwait(false);
                byte[] parameters = kind == "add"
                    ? JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        expected_revision = status.Revision, peer = new { public_key = key, address },
                    })
                    : JsonSerializer.SerializeToUtf8Bytes(new { expected_revision = status.Revision, public_key = key });
                var exchange = await client.SendAsync(kind == "add" ? "peer_add" : "peer_remove", parameters, token)
                    .ConfigureAwait(false);
                if (exchange.Reply.ErrorCode is { } error)
                {
                    return await CompleteAsync(id, "failed", error, token).ConfigureAwait(false);
                }

                var verified = await RequireStatusAsync(client, token).ConfigureAwait(false);
                if (verified.Revision != exchange.Reply.Revision || !Matches(next, verified)) throw new HelperProtocolException("policy_mismatch");
                return await CompleteAsync(id, "applied", null, token).ConfigureAwait(false);
            }, cancellationToken).ConfigureAwait(false);
            if (result.Outcome is "failed" or "uncertain")
            {
                await supervisor.StopAsync().ConfigureAwait(false);
            }

            return result;
        }
        catch (Exception error) when (saved)
        {
            // The durable target remains authoritative even when the helper outcome is unknown.
            await supervisor.StopAsync().ConfigureAwait(false);
            Volatile.Write(ref _state, new("failed", Error: Code(error)));
            var result = await CompleteAsync(id, "uncertain", Code(error), CancellationToken.None).ConfigureAwait(false);
            if (error is OperationCanceledException && cancellationToken.IsCancellationRequested) throw;
            return result;
        }
        finally { _gate.Release(); }
    }

    public async Task ReconcileAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var desired = await store.LoadAsync(cancellationToken).ConfigureAwait(false);
            if (!desired.Enabled)
            {
                await supervisor.StopAsync(cancellationToken).ConfigureAwait(false);
                EnsureStopped();
                Volatile.Write(ref _state, new("disabled"));
                return;
            }

            if (supervisor.State.State != "running")
            {
                if (!await supervisor.StartAsync(ReadOnlyMemory<byte>.Empty, cancellationToken).ConfigureAwait(false))
                {
                    Volatile.Write(ref _state, new("failed", Error: supervisor.State.Error ?? "helper_not_running"));
                    return;
                }
            }

            Guid? verifiedSession = null;
            async Task<bool> VerifyAsync(HelperClient? client, CancellationToken token)
            {
                if (client is null || !Matches(desired, await RequireStatusAsync(client, token).ConfigureAwait(false)))
                    return false;
                verifiedSession = supervisor.State.SessionId;
                return verifiedSession is not null;
            }

            bool matches = await supervisor.UseSessionAsync(VerifyAsync, cancellationToken).ConfigureAwait(false);
            if (!matches)
            {
                await supervisor.StopAsync(cancellationToken).ConfigureAwait(false);
                EnsureStopped();
                if (!await supervisor.StartAsync(ReadOnlyMemory<byte>.Empty, cancellationToken).ConfigureAwait(false))
                {
                    Volatile.Write(ref _state, new("failed", Error: supervisor.State.Error ?? "helper_not_running"));
                    return;
                }

                matches = await supervisor.UseSessionAsync(VerifyAsync, cancellationToken).ConfigureAwait(false);
            }

            if (!matches) throw new HelperProtocolException("policy_mismatch");
            foreach (var intent in desired.Intents.Where(intent => intent.Outcome is "pending" or "uncertain" or "failed"))
            {
                bool present = desired.Peers.Any(peer => !peer.Revoked &&
                    peer.PublicKey == intent.PublicKey && peer.Address == intent.Address);
                bool holds = intent.Kind == "add" ? present :
                    desired.Peers.All(peer => peer.Revoked || peer.PublicKey != intent.PublicKey);
                await CompleteAsync(intent.Id, holds ? "applied" : "superseded", null, cancellationToken)
                    .ConfigureAwait(false);
            }

            desired = await store.LoadAsync(cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _state, new("applied", desired.Generation, SessionId: verifiedSession));
        }
        catch (Exception error)
        {
            await supervisor.StopAsync().ConfigureAwait(false);
            Volatile.Write(ref _state, new("failed", Error: Code(error)));
            if (error is OperationCanceledException && cancellationToken.IsCancellationRequested) throw;
        }
        finally { _gate.Release(); }
    }

    private static async Task<HelperReply> RequireStatusAsync(HelperClient client, CancellationToken token)
    {
        var status = (await client.SendAsync("status", cancellationToken: token).ConfigureAwait(false)).Reply;
        if (status.ErrorCode is not null || status.Result!.Value.GetProperty("state").GetString() != "running")
        {
            throw new HelperProtocolException("policy_status_failed");
        }

        return status;
    }

    private static bool Matches(DesiredState desired, HelperReply status)
    {
        var reported = status.Result!.Value.GetProperty("peers").EnumerateArray().ToArray();
        var active = desired.Peers.Where(peer => !peer.Revoked).ToArray();
        return reported.Length == active.Length &&
            reported.Select(peer => peer.GetProperty("public_key").GetString()).Distinct(StringComparer.Ordinal).Count()
                == reported.Length &&
            active.All(peer => reported.Any(applied =>
                applied.GetProperty("public_key").GetString() == peer.PublicKey &&
                applied.GetProperty("address").GetString() == peer.Address));
    }

    private async Task<PeerIntent> CompleteAsync(Guid id, string outcome, string? error, CancellationToken token)
    {
        var desired = await store.LoadAsync(token).ConfigureAwait(false);
        var intent = desired.Intents.Single(item => item.Id == id) with { Outcome = outcome, Error = error };
        var updated = desired with
        {
            Generation = desired.Generation + 1,
            Intents = desired.Intents.Select(item => item.Id == id ? intent : item).ToArray(),
        };
        await store.SaveAsync(updated, desired.Generation, cancellationToken: token).ConfigureAwait(false);
        return intent;
    }

    private void EnsureStopped()
    {
        if (supervisor.State.State != "stopped") throw new HelperProtocolException("helper_cleanup_failed");
    }

    private static string Code(Exception error) =>
        error is HelperProtocolException protocol ? protocol.Code :
        error is OperationCanceledException ? "operation_canceled" : "state_io_failed";
}

