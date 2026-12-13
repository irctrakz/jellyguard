using System.Text.Json;
using System.ComponentModel.DataAnnotations;
using MediaBrowser.Common.Api;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Common.Updates;
using MediaBrowser.Model.Plugins;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wgslirp.Protocol;
using Wgslirp.Runtime;

namespace Jellyfin.Plugin.Wgslirp;

public sealed class ApplySettingsRequest
{
    [Required] public EndpointSettings Endpoints { get; init; } = null!;
    [StringLength(44)] public string? ServerPrivateKey { get; init; }
    public bool ConfirmRestart { get; init; }
}
public sealed record CleanUninstallRequest(string? Confirmation);
public sealed record EnableRequest(bool Enabled, bool ConfirmRestart);
public sealed record PeerRequest(Guid OperationId, [Required, StringLength(44, MinimumLength = 44)] string PublicKey);

[ApiController]
[Route("Wgslirp")]
[Authorize(Policy = Policies.RequiresElevation)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[RequestSizeLimit(16384)]
public sealed class AdminController(AdminService admin) : ControllerBase
{
    [HttpGet("Status")]
    public Task<ActionResult<AdminStatus>> Status(CancellationToken token) => Execute(() => admin.GetAsync(token));

    [HttpPost("Settings/Apply")]
    public Task<ActionResult<AdminStatus>> Apply([FromBody] ApplySettingsRequest request, CancellationToken token) => Execute(async () =>
    {
        await admin.ApplyAsync(request.Endpoints, request.ServerPrivateKey, request.ConfirmRestart, token).ConfigureAwait(false);
        return await admin.GetAsync(token).ConfigureAwait(false);
    });

    [HttpPost("Enabled")]
    public Task<ActionResult<AdminStatus>> Enabled([FromBody] EnableRequest request, CancellationToken token) => Execute(async () =>
    {
        await admin.EnableAsync(request.Enabled, request.ConfirmRestart, token).ConfigureAwait(false);
        return await admin.GetAsync(token).ConfigureAwait(false);
    });

    [HttpPost("Peers/Import")]
    public Task<ActionResult<IntentView>> Import([FromBody] PeerRequest request, CancellationToken token) => Execute(async () =>
        View(await admin.ImportAsync(request.OperationId, request.PublicKey, token).ConfigureAwait(false)));

    [HttpPost("Peers/Revoke")]
    public Task<ActionResult<IntentView>> Revoke([FromBody] PeerRequest request, CancellationToken token) => Execute(async () =>
        View(await admin.RevokeAsync(request.OperationId, request.PublicKey, token).ConfigureAwait(false)));

    [HttpGet("Peers/Configuration")]
    public Task<ActionResult<ClientConfiguration>> Configuration([FromQuery, Required, StringLength(44, MinimumLength = 44)] string publicKey,
        CancellationToken token) => Execute(() => admin.ExportAsync(publicKey, token));

    [HttpPost("Reconcile")]
    public Task<ActionResult<AdminStatus>> Reconcile(CancellationToken token) => Execute(async () =>
    {
        await admin.RetryAsync(token).ConfigureAwait(false);
        return await admin.GetAsync(token).ConfigureAwait(false);
    });

    [HttpPost("CleanUninstall")]
    public Task<ActionResult<bool>> CleanUninstall([FromBody] CleanUninstallRequest request,
        [FromServices] IPluginManager plugins, [FromServices] IInstallationManager installation,
        CancellationToken token) => Execute(async () =>
    {
        if (request.Confirmation != "JellyGuard")
            throw new HelperProtocolException("clean_uninstall_confirmation_required");
        var installed = plugins.Plugins.Where(plugin => plugin.Id == Plugin.PluginId &&
            plugin.Manifest.Status != PluginStatus.Deleted).ToArray();
        if (installed.Any(plugin => plugin.Instance?.CanUninstall == false))
            throw new HelperProtocolException("uninstall_failed");
        await admin.EraseStateAsync(token).ConfigureAwait(false);
        foreach (var plugin in installed) installation.UninstallPlugin(plugin);
        if (plugins.Plugins.Any(plugin => plugin.Id == Plugin.PluginId && plugin.Manifest.Status != PluginStatus.Deleted))
            throw new HelperProtocolException("uninstall_failed");
        return true;
    });

    [HttpPost("Diagnostics/Target")]
    public Task<ActionResult<TargetDiagnostic>> Target(CancellationToken token) => Execute(() => admin.TestTargetAsync(token));

    [HttpGet("Diagnostics/PublicIpv4")]
    public Task<ActionResult<string>> PublicIpv4([FromServices] PublicIpv4Lookup lookup, CancellationToken token) =>
        Execute(() => lookup.GetAsync(token));

    private static IntentView View(PeerIntent intent) => new(intent.Id, intent.Kind, intent.PublicKey, intent.Address,
        intent.Outcome, intent.Error is { } error ? AdminService.Describe(error) : null);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static JsonResult Reply(object? body, int status = 200) => new(body, Json) { StatusCode = status };

    private async Task<ActionResult<T>> Execute<T>(Func<Task<T>> action)
    {
        try { return Reply(await action().ConfigureAwait(false)); }
        catch (HelperProtocolException error)
        {
            int status = error.Code switch
            {
                "policy_not_applied" or "policy_mismatch" or "restart_confirmation_required" or
                    "endpoint_address_conflict" or "peer_conflict" or "intent_conflict" or "clean_uninstall_confirmation_required" or
                    "clean_uninstall_in_progress" or "state_directory_conflict" or "uninstall_failed" => 409,
                "peer_not_found" => 404,
                "public_ipv4_lookup_failed" => 503,
                _ => 400,
            };
            return Reply(AdminService.Describe(error.Code), status);
        }
        catch (OperationCanceledException) { return Reply(AdminService.Describe("operation_canceled"), 408); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return Reply(AdminService.Describe("state_io_failed"), 503);
        }
    }
}
