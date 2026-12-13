using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using Wgslirp.Protocol;
using Wgslirp.Runtime;

namespace Jellyfin.Plugin.Wgslirp;

public sealed record AdminError(string Code, string Message);
public sealed record PeerView(string PublicKey, string Address, bool Revoked, string? Endpoint,
    long? LastHandshakeUnixSec, string? ReceivedBytes, string? SentBytes);
public sealed record IntentView(Guid Id, string Kind, string PublicKey, string Address, string Outcome, AdminError? Error);
public sealed record AdminStatus(long SavedGeneration, bool Enabled, EndpointSettings? SavedEndpoints,
    bool HasServerIdentity, string PolicyState, long? AppliedGeneration, string HelperState,
    string? ServerPublicKey, int? ListenerPort, PeerView[] Peers, IntentView[] Intents, AdminError? Error);
public sealed record TargetDiagnostic(bool Reachable, AdminError Result);

// Deliberately project ordinary responses: neither secret IDs nor private keys leave the store.
public sealed class AdminService(IDesiredStateStore store, DesiredStateController controller)
{
    private readonly SemaphoreSlim _commands = new(1);

    public async Task<AdminStatus> GetAsync(CancellationToken token)
    {
        var snapshot = await controller.GetSnapshotAsync(token).ConfigureAwait(false);
        var desired = snapshot.Desired;
        var live = snapshot.LiveStatus;
        var reported = live?.GetProperty("peers").EnumerateArray().ToDictionary(
            peer => peer.GetProperty("public_key").GetString()!, StringComparer.Ordinal);
        var peers = desired.Peers.Select(peer =>
        {
            JsonElement? observation = !peer.Revoked && reported is not null && reported.TryGetValue(peer.PublicKey, out var item)
                ? item : null;
            return new PeerView(peer.PublicKey, peer.Address, peer.Revoked,
                observation?.GetProperty("endpoint").GetString(),
                observation?.GetProperty("last_handshake_unix_sec") is { ValueKind: JsonValueKind.Number } handshake
                    ? handshake.GetInt64() : null,
                observation?.GetProperty("rx_bytes").GetString(), observation?.GetProperty("tx_bytes").GetString());
        }).ToArray();
        return new(desired.Generation, desired.Enabled, desired.Settings?.Provisioning, desired.SecretId is not null,
            snapshot.Policy.State, snapshot.Policy.AppliedGeneration, snapshot.Helper.State,
            live?.GetProperty("server_public_key").GetString(), live?.GetProperty("listen_port").GetInt32(), peers,
            desired.Intents.Select(intent => new IntentView(intent.Id, intent.Kind, intent.PublicKey, intent.Address,
                intent.Outcome, intent.Error is null ? null : Describe(intent.Error))).ToArray(),
            (snapshot.Policy.Error ?? snapshot.Helper.Error) is { } error ? Describe(error) : null);
    }

    public async Task ApplyAsync(EndpointSettings settings, string? privateKey, bool confirmRestart, CancellationToken token)
    {
        if (!confirmRestart) throw new HelperProtocolException("restart_confirmation_required");
        await _commands.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var desired = await store.LoadAsync(token).ConfigureAwait(false);
            string key = !string.IsNullOrEmpty(privateKey) ? privateKey : desired.SecretId is { } id
                ? await store.ReadPrivateKeyAsync(id, token).ConfigureAwait(false)
                : GenerateServerKey();
            // Validate the public wire shape locally; key derivation remains in Go.
            var server = settings.ToServerSettings(desired.Settings?.Limits);
            if (!ProtocolSchema.IsValid(JsonSerializer.SerializeToElement(new
            {
                id = 2, op = "validate", instance_id = new string('0', 32),
                @params = new { private_key = key, peers = Array.Empty<object>(), mappings = server.Mappings,
                    listen_port = server.ListenPort, mtu = server.Mtu, limits = server.Limits },
            }))) throw new HelperProtocolException("invalid_config");
            await controller.ConfigureEndpointsAsync(settings, key, token).ConfigureAwait(false);
            await controller.ReconcileAsync(token).ConfigureAwait(false);
        }
        finally { _commands.Release(); }
    }

    private static string GenerateServerKey()
    {
        Span<byte> key = stackalloc byte[32];
        RandomNumberGenerator.Fill(key);
        // Use the same X25519 scalar encoding as wg genkey.
        key[0] &= 248;
        key[31] = (byte)((key[31] & 127) | 64);
        string encoded = Convert.ToBase64String(key);
        CryptographicOperations.ZeroMemory(key);
        return encoded;
    }

    public async Task EnableAsync(bool enabled, bool confirmRestart, CancellationToken token)
    {
        if (!confirmRestart) throw new HelperProtocolException("restart_confirmation_required");
        await _commands.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var desired = await store.LoadAsync(token).ConfigureAwait(false);
            if (enabled && (desired.Settings is null || desired.SecretId is null))
                throw new HelperProtocolException("server_key_required");
            await controller.SetEnabledAsync(enabled, token).ConfigureAwait(false);
            await controller.ReconcileAsync(token).ConfigureAwait(false);
        }
        finally { _commands.Release(); }
    }

    public async Task EraseStateAsync(CancellationToken token)
    {
        await _commands.WaitAsync(token).ConfigureAwait(false);
        try { await controller.EraseAsync(token).ConfigureAwait(false); }
        finally { _commands.Release(); }
    }

    public Task<PeerIntent> ImportAsync(Guid id, string key, CancellationToken token) => controller.ImportPeerAsync(id, key, token);
    public Task<PeerIntent> RevokeAsync(Guid id, string key, CancellationToken token) => controller.RevokePeerAsync(id, key, token);
    public Task<ClientConfiguration> ExportAsync(string key, CancellationToken token) => controller.GetClientConfigurationAsync(key, token);
    public Task RetryAsync(CancellationToken token) => controller.ReconcileAsync(token);

    public async Task<TargetDiagnostic> TestTargetAsync(CancellationToken token)
    {
        var desired = await store.LoadAsync(token).ConfigureAwait(false);
        var settings = desired.Settings?.Provisioning ?? throw new HelperProtocolException("endpoint_settings_required");
        ClientProvisioning.Validate(settings);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        using var connection = new TcpClient(AddressFamily.InterNetwork);
        try
        {
            await connection.ConnectAsync(settings.HostAddress, settings.HostPort, deadline.Token).ConfigureAwait(false);
            return new(true, new("target_reachable", "TCP connection succeeded from the server network namespace. This does not test external UDP reachability or Jellyfin playback."));
        }
        catch (Exception error) when (error is SocketException || (error is OperationCanceledException && !token.IsCancellationRequested))
        {
            return new(false, Describe("target_unreachable"));
        }
    }

    public static AdminError Describe(string code) => code switch
    {
        "address_in_use" => new(code, "The UDP listener port is occupied. Choose a free listener port and update any container or router mapping."),
        "permission_denied" or "state_io_failed" => new(code, "Check helper execute permission and the Jellyfin account's access to its private data directory and listener port."),
        "unsupported_platform" => new(code, "Use a server platform included in this package's verified helper bundle."),
        "helper_missing" => new(code, "Install the pinned helper in the plugin's helpers directory for this platform."),
        "incompatible_helper" or "incompatible_protocol" or "incompatible_platform" or "helper_checksum_mismatch" or "unsupported_version" =>
            new(code, "Install the helper version and checksum pinned by this plugin; do not substitute another binary."),
        "public_ipv4_lookup_failed" => new(code, "Could not look up the Jellyfin server\u2019s public IPv4 address. Enter the address manually."),
        "target_unreachable" => new(code, "The configured TCP destination is unreachable. Check the service port, firewall and helper/container network namespace; loopback selects that container."),
        "restart_confirmation_required" => new(code, "Confirm the apply or enable/disable operation: it interrupts existing tunnels and connections."),
        "clean_uninstall_confirmation_required" => new(code, "Type JellyGuard to confirm deletion of all saved settings, keys and peers."),
        "clean_uninstall_in_progress" => new(code, "Clean uninstall has started. Finish uninstalling and restart Jellyfin."),
        "state_directory_conflict" => new(code, "Both the old wgslirp and new JellyGuard data directories exist. Stop Jellyfin and resolve the duplicate state before continuing."),
        "uninstall_failed" => new(code, "Jellyfin could not remove every installed version. Check My Plugins and the Jellyfin server log before retrying."),
        "state_path_invalid" => new(code, "A JellyGuard state path has an unexpected file type. Check its private data directory."),
        "server_key_required" => new(code, "Apply endpoint settings to create a WireGuard server identity before enabling the helper."),
        "invalid_config" or "invalid_endpoint_settings" => new(code, "Check the endpoint addresses, fixed UDP listener port, TCP ports, subnet, MTU and WireGuard key format."),
        "endpoint_address_conflict" => new(code, "Choose a virtual service address that has never been assigned to a client."),
        "address_pool_exhausted" => new(code, "The client subnet has no unused addresses. Expand it; revoked addresses remain reserved."),
        "peer_conflict" or "intent_conflict" => new(code, "This key, address or operation ID conflicts with an existing assignment. Refresh the peer list before retrying."),
        "peer_not_found" => new(code, "The active peer was not found. Refresh the peer list."),
        "policy_not_applied" or "policy_mismatch" => new(code, "Saved policy is not verified on the current helper session. Retry reconciliation and check runtime diagnostics."),
        "helper_cleanup_failed" => new(code, "The previous helper could not be reaped. Resolve process ownership before restarting."),
        "start_failed" or "helper_launch_failed" or "helper_path_invalid" => new(code, "The helper could not start. Check its bundle, executable permissions and listener port."),
        "operation_canceled" => new(code, "The operation was canceled. Refresh status to inspect its durable outcome."),
        _ => new("runtime_unavailable", "The operation could not complete. Refresh saved policy and runtime status, then retry reconciliation. Raw helper output is intentionally withheld."),
    };
}
