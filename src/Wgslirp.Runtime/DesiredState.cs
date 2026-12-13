using System.Text.Json;
using System.Text.Json.Serialization;

namespace Wgslirp.Runtime;

public sealed record ServerSettings(
    [property: JsonRequired] int ListenPort,
    [property: JsonRequired] int Mtu,
    [property: JsonRequired] JsonElement Mappings,
    [property: JsonRequired] JsonElement Limits)
{
    public EndpointSettings? Provisioning { get; init; }
}
public sealed record PeerAssignment(
    [property: JsonRequired] string PublicKey,
    [property: JsonRequired] string Address,
    [property: JsonRequired] bool Revoked = false);
public sealed record PeerIntent(
    [property: JsonRequired] Guid Id,
    [property: JsonRequired] string Kind,
    [property: JsonRequired] string PublicKey,
    [property: JsonRequired] string Address,
    [property: JsonRequired] string Outcome = "pending",
    [property: JsonRequired] string? Error = null);
public sealed record DesiredState
{
    [JsonRequired] public int Version { get; init; } = 1;
    [JsonRequired] public long Generation { get; init; }
    [JsonRequired] public bool Enabled { get; init; }
    [JsonRequired] public ServerSettings? Settings { get; init; }
    [JsonRequired] public Guid? SecretId { get; init; }
    [JsonRequired] public PeerAssignment[] Peers { get; init; } = [];
    [JsonRequired] public PeerIntent[] Intents { get; init; } = [];
}
public sealed record PolicyState(string State, long? AppliedGeneration = null,
    string? Error = null, Guid? SessionId = null);

public interface IDesiredStateStore
{
    Task EraseAsync(CancellationToken cancellationToken = default);
    Task<DesiredState> LoadAsync(CancellationToken cancellationToken = default);
    Task<string> ReadPrivateKeyAsync(Guid id, CancellationToken cancellationToken = default);
    Task<DesiredState> SaveAsync(DesiredState state, long expectedGeneration,
        string? privateKey = null, CancellationToken cancellationToken = default);
}


public sealed record PolicySnapshot(DesiredState Desired, PolicyState Policy, HelperState Helper, JsonElement? LiveStatus);
