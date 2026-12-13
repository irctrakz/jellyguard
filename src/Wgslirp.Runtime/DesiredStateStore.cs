using System.Text.Json;
using System.Text.Json.Serialization;
using Wgslirp.Protocol;

namespace Wgslirp.Runtime;

/// <summary>One exclusive writer, atomic state replacement, and separately stored immutable secrets.</summary>
public sealed class DesiredStateStore : IDesiredStateStore, IDisposable
{
    private const int MaximumStateBytes = 2 * 1024 * 1024;
    private readonly string _directory;
    private readonly string _durabilityAnchor;
    private string? _legacyDirectory;
    private bool _erasing;
    private FileStream? _ownership;
    private readonly Action<string> _synchronizeDirectory;
    private bool _disposed;
    private readonly SemaphoreSlim _gate = new(1);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, MaxDepth = 16,
    };

    // The anchor is an existing directory whose own entry is durable outside this store.
    public DesiredStateStore(string directory, string? durabilityAnchor = null)
        : this(directory, PrivateStateFiles.SynchronizeDirectory, durabilityAnchor) { }

    internal DesiredStateStore(string directory, Action<string> synchronizeDirectory, string? durabilityAnchor = null)
    {
        ArgumentNullException.ThrowIfNull(synchronizeDirectory);
        _directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        _durabilityAnchor = Path.TrimEndingDirectorySeparator(Path.GetFullPath(
            durabilityAnchor ?? Path.GetDirectoryName(_directory) ?? _directory));
        string relative = Path.GetRelativePath(_durabilityAnchor, _directory);
        if (Path.IsPathRooted(relative) || relative == ".." ||
            relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new HelperProtocolException("state_anchor_invalid");
        _synchronizeDirectory = synchronizeDirectory;
    }

    public static DesiredStateStore OpenJellyGuard(string dataPath) =>
        new(Path.Combine(dataPath, "JellyGuard"), durabilityAnchor: dataPath)
        {
            _legacyDirectory = Path.GetFullPath(Path.Combine(dataPath, "wgslirp")),
        };

    private void MigrateLegacyDirectory()
    {
        if (_legacyDirectory is not { } legacy) return;
        PrivateStateFiles.RejectLink(legacy);
        if (Directory.Exists(legacy))
        {
            PrivateStateFiles.RejectLink(_directory);
            if (Path.Exists(_directory)) throw new HelperProtocolException("state_directory_conflict");
            // Windows refuses the rename while an owner file is open. Probe the owner first;
            // a concurrent Windows owner would also prevent the rename itself.
            using (PrivateStateFiles.Create(Path.Combine(legacy, "owner.lock"), FileMode.OpenOrCreate))
            {
                if (!OperatingSystem.IsWindows()) Directory.Move(legacy, _directory);
            }
            if (OperatingSystem.IsWindows()) Directory.Move(legacy, _directory);
        }
        _legacyDirectory = null;
    }

    private void EnsureOpen()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_ownership is not null) return;
        MigrateLegacyDirectory();
        PrivateStateFiles.EnsureDirectory(_directory, _durabilityAnchor, _synchronizeDirectory);
        _ownership = PrivateStateFiles.Create(Path.Combine(_directory, "owner.lock"), FileMode.OpenOrCreate);
    }

    public async Task<DesiredState> LoadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { return await LoadOwnedAsync(cancellationToken).ConfigureAwait(false); }
        finally { _gate.Release(); }
    }

    private async Task<DesiredState> LoadOwnedAsync(CancellationToken cancellationToken)
    {
        EnsureOpen();
        if (_erasing) return new();
        string path = Path.Combine(_directory, "desired.json");
        if (!File.Exists(path)) return new();
        try
        {
            PrivateStateFiles.RejectLink(path);
            var info = new FileInfo(path);
            if (info.Length > MaximumStateBytes) throw new HelperProtocolException("state_too_large");
            var bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
            var state = JsonSerializer.Deserialize<DesiredState>(bytes, Json)
                ?? throw new HelperProtocolException("state_corrupt");
            Validate(state);
            return state;
        }
        catch (JsonException) { throw new HelperProtocolException("state_corrupt"); }
    }

    public async Task<string> ReadPrivateKeyAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureOpen();
            if (_erasing) throw new HelperProtocolException("clean_uninstall_in_progress");
            string path = SecretPath(id);
            PrivateStateFiles.RejectLink(path);
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > 1024) throw new HelperProtocolException("secret_missing");
            var bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
            try
            {
                return JsonSerializer.Deserialize<string>(bytes) ?? throw new HelperProtocolException("secret_invalid");
            }
            catch (JsonException) { throw new HelperProtocolException("secret_invalid"); }
            finally { Array.Clear(bytes); }
        }
        finally { _gate.Release(); }
    }

    public async Task<DesiredState> SaveAsync(DesiredState state, long expectedGeneration,
        string? privateKey = null, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_erasing) throw new HelperProtocolException("clean_uninstall_in_progress");
            var previous = await LoadOwnedAsync(cancellationToken).ConfigureAwait(false);
            if (previous.Generation != expectedGeneration || state.Generation != expectedGeneration + 1)
            {
                throw new HelperProtocolException("state_conflict");
            }

            if (privateKey is not null)
            {
                var id = Guid.NewGuid();
                await PrivateStateFiles.WriteAsync(SecretPath(id), JsonSerializer.SerializeToUtf8Bytes(privateKey),
                    cancellationToken, _synchronizeDirectory).ConfigureAwait(false);
                state = state with { SecretId = id };
            }

            Validate(state);
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(state, Json);
            if (bytes.Length > MaximumStateBytes) throw new HelperProtocolException("state_too_large");
            await PrivateStateFiles.WriteAsync(Path.Combine(_directory, "desired.json"), bytes, cancellationToken,
                _synchronizeDirectory)
                .ConfigureAwait(false);
            // Immutable secret files keep the previous committed state readable across an interrupted rotation.
            foreach (string secret in Directory.EnumerateFiles(_directory, "key-*.json"))
            {
                if (secret != (state.SecretId is { } active ? SecretPath(active) : null))
                {
                    PrivateStateFiles.RejectLink(secret);
                    File.Delete(secret);
                }
            }

            return state;
        }
        finally { _gate.Release(); }
    }

    public async Task EraseAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureOpen();
            PrivateStateFiles.RejectLink(_directory);
            var files = Directory.EnumerateFileSystemEntries(_directory)
                .Where(path => IsStateFile(Path.GetFileName(path))).ToArray();
            foreach (string path in files)
            {
                var attributes = File.GetAttributes(path);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                    throw new HelperProtocolException("state_path_invalid");
            }
            cancellationToken.ThrowIfCancellationRequested();
            // Keep the owner lock through shutdown. No request can recreate state during uninstall.
            _erasing = true;
            string policy = Path.Combine(_directory, "desired.json");
            File.Delete(policy);
            _synchronizeDirectory(_directory);
            // With no committed policy the helper stays disabled, even if cleanup is interrupted.
            foreach (string path in files)
                if (path != policy) File.Delete(path);
            _synchronizeDirectory(_directory);
        }
        finally { _gate.Release(); }
    }

    private static bool IsStateFile(string name)
    {
        string[] parts = name.Split('.');
        if (parts.Length != 2 && (parts.Length != 4 ||
            !Guid.TryParseExact(parts[2], "N", out _) || parts[3] != "tmp"))
            return false;
        return parts[1] == "json" && (parts[0] == "desired" ||
            (parts[0].StartsWith("key-", StringComparison.Ordinal) &&
             Guid.TryParseExact(parts[0].AsSpan(4), "N", out _)));
    }

    private string SecretPath(Guid id) => Path.Combine(_directory, "key-" + id.ToString("N") + ".json");

    private static void Validate(DesiredState state)
    {
        if (state.Version != 1 || state.Generation < 0 || state.Generation > 9_007_199_254_740_991 ||
            state.Peers is null || state.Intents is null || state.Peers.Any(peer => peer is null ||
                string.IsNullOrEmpty(peer.PublicKey) || string.IsNullOrEmpty(peer.Address)) ||
            state.Intents.Any(intent => intent is null || intent.Id == Guid.Empty ||
                string.IsNullOrEmpty(intent.PublicKey) || string.IsNullOrEmpty(intent.Address)) ||
            state.Peers.Length > 1024 || state.Intents.Length > 2048 ||
            state.Peers.Count(peer => !peer.Revoked) > 128 ||
            state.Peers.Select(peer => peer.Address).Distinct(StringComparer.Ordinal).Count() != state.Peers.Length ||
            state.Peers.Where(peer => !peer.Revoked).Select(peer => peer.PublicKey).Distinct(StringComparer.Ordinal).Count()
                != state.Peers.Count(peer => !peer.Revoked) ||
            state.Intents.Select(intent => intent.Id).Distinct().Count() != state.Intents.Length ||
            state.Intents.Any(intent => intent.Kind is not ("add" or "remove") ||
                intent.Outcome is not ("pending" or "applied" or "failed" or "uncertain" or "superseded")) ||
            (state.Enabled && (state.Settings is null || state.SecretId is null)))
        {
            throw new HelperProtocolException("state_corrupt");
        }
    }

    public void Dispose()
    {
        _gate.Wait();
        try { _disposed = true; _ownership?.Dispose(); }
        finally { _gate.Release(); }
    }
}

