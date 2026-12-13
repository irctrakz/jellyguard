using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Claims;
using System.Reflection;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Common.Updates;
using MediaBrowser.Model.Plugins;
using System.Text.Encodings.Web;
using System.Text.Json;
using Jellyfin.Plugin.Wgslirp;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Wgslirp.Protocol;
using Wgslirp.Runtime;

internal static class Program
{
    public static Task Main(string[] args) => args is ["--fake-helper", var mode]
        ? RuntimeChecks.FakeAsync(mode) : RunAsync(args);

    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException("J5 check failed: " + message);
    }

    private static async Task RunAsync(string[] args)
    {
        Check(args.Length == 0 || (args.Length == 2 && args[0] == "--helper"), "known arguments");
        string? helper = args.Length == 2 ? Path.GetFullPath(args[1]) : null;
        using var fixture = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "fixtures/sessions.json")));
        var steps = fixture.RootElement.EnumerateArray().First(item => item.GetProperty("id").GetString() == "timeout_reconcile_applied").GetProperty("steps");
        var config = steps.EnumerateArray().First(step => step.TryGetProperty("send", out var send) && send.GetProperty("op").GetString() == "start")
            .GetProperty("send").GetProperty("params");
        string privateKey = config.GetProperty("private_key").GetString()!;
        string clientKey = config.GetProperty("peers")[0].GetProperty("public_key").GetString()!;
        string root = Path.Combine(Path.GetTempPath(), "wgslirp-j5-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var storage = new DesiredStateStore(root);
            var store = new FaultingStore(storage, privateKey);
            using var platform = new RuntimeChecks.ChildPlatform("steady");
            await using var supervisor = new HelperSupervisor(_ => Task.FromResult(new HelperExecutable(
                helper ?? "scripted-helper", HelperDiscovery.CurrentTarget(), "v0.1.0")),
                helper is null ? platform : null, configurationSource: token => DesiredStateController.BuildConfigurationAsync(store, token));
            var controller = new DesiredStateController(store, supervisor);
            var admin = new AdminService(store, controller);
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [], EnvironmentName = "Production" });
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Services.AddSingleton(admin);
            var ipv4Provider = new PublicIpv4Fixture();
            using var ipv4Client = new HttpClient(ipv4Provider) { MaxResponseContentBufferSize = 32 };
            builder.Services.AddSingleton(new PublicIpv4Lookup(ipv4Client));
            Guid jellyGuardId = new("fec1d8f0-1ce8-4226-9759-1af239a3c586");
            var packages = new List<LocalPlugin>
            {
                new("previous", true, new() { Id = jellyGuardId, Name = "JellyGuard", Version = "1.0.0.0" }),
                new("current", true, new() { Id = jellyGuardId, Name = "JellyGuard", Version = "1.0.0.1" }),
                new("unrelated", true, new() { Id = Guid.NewGuid(), Name = "Unrelated", Version = "1.0.0.0" }),
            };
            builder.Services.AddSingleton(ServiceStub.Create<IPluginManager>((method, _) =>
                method == "get_Plugins" ? packages : throw new NotSupportedException(method)));
            builder.Services.AddSingleton(ServiceStub.Create<IInstallationManager>((method, arguments) =>
            {
                Check(method == "UninstallPlugin" && arguments?[0] is LocalPlugin, "delegate package removal to Jellyfin");
                Check(supervisor.State.State == "stopped" && !File.Exists(Path.Combine(root, "desired.json")) &&
                    !Directory.EnumerateFiles(root, "key-*.json").Any(), "Jellyfin removal follows helper stop and durable erasure");
                packages.Remove((LocalPlugin)arguments![0]!);
                return null;
            }));
            builder.Services.AddAuthentication("fixture").AddScheme<AuthenticationSchemeOptions, FixtureAuthentication>("fixture", _ => { });
            // Exercise real ASP.NET endpoint authorization with Jellyfin's pinned policy name.
            // Jellyfin supplies its own elevation handler in the installed server.
            builder.Services.AddAuthorization(options => options.AddPolicy(Policies.RequiresElevation,
                policy => policy.RequireAuthenticatedUser().RequireClaim("IsAdministrator", "true")));
            builder.Services.AddControllers().AddApplicationPart(typeof(AdminController).Assembly);
            await using var app = builder.Build();
            app.UseAuthentication(); app.UseAuthorization(); app.MapControllers();
            await app.StartAsync();
            try
            {
                using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
                var routes = new (HttpMethod Method, string Path)[]
                {
                    (HttpMethod.Get, "Status"), (HttpMethod.Post, "Settings/Apply"), (HttpMethod.Post, "Enabled"),
                    (HttpMethod.Post, "Peers/Import"), (HttpMethod.Post, "Peers/Revoke"),
                    (HttpMethod.Get, "Peers/Configuration?publicKey=" + Uri.EscapeDataString(clientKey)),
                    (HttpMethod.Post, "Reconcile"), (HttpMethod.Post, "Diagnostics/Target"), (HttpMethod.Post, "CleanUninstall"),
                    (HttpMethod.Get, "Diagnostics/PublicIpv4"),
                };
                foreach (string? identity in new string?[] { null, "reader" })
                foreach (var route in routes)
                {
                    int reads = store.Reads;
                    using var request = new HttpRequestMessage(route.Method, "Wgslirp/" + route.Path);
                    if (identity is not null) request.Headers.Add("Authorization", identity);
                    if (route.Method == HttpMethod.Post) request.Content = JsonContent.Create(new { });
                    using var denied = await http.SendAsync(request);
                    Check(denied.StatusCode == (identity is null ? HttpStatusCode.Unauthorized : HttpStatusCode.Forbidden), "all routes deny unauthorized callers: " + route.Path);
                    Check(store.Reads == reads, "authorization precedes state access and side effects");
                    Check(!(await denied.Content.ReadAsStringAsync()).Contains(privateKey), "denied response contains no private key");
                }
                Check(ipv4Provider.Requests == 0, "unauthorized lookups do not contact the provider");
                http.DefaultRequestHeaders.Add("Authorization", "admin");
                string? generatedKey = null;
                async Task<JsonElement> SendAsync(string path, object? body = null, HttpStatusCode expected = HttpStatusCode.OK)
                {
                    using var response = body is null ? await http.GetAsync("Wgslirp/" + path) : await http.PostAsJsonAsync("Wgslirp/" + path, body);
                    string text = await response.Content.ReadAsStringAsync();
                    Check(!text.Contains(privateKey) && (generatedKey is null || !text.Contains(generatedKey)) &&
                        !text.Contains("secretId", StringComparison.OrdinalIgnoreCase), "API response omits secret values and identifiers");
                    Check(response.StatusCode == expected, path + " returned " + (int)response.StatusCode + ": " + text);
                    if (expected == HttpStatusCode.OK) Check(response.Headers.CacheControl?.NoStore == true, "administrator responses cannot be cached");
                    using var document = JsonDocument.Parse(text);
                    return document.RootElement.Clone();
                }
                int readsBeforeLookup = store.Reads;
                var address = await SendAsync("Diagnostics/PublicIpv4");
                Check(address.GetString() == "203.0.113.42" && ipv4Provider.Requests == 1,
                    "look up the server's public IPv4 through the fixed provider");
                foreach (string invalid in new[] { "2001:db8::42", "203.0.113.999", "203.0.113.42 BAD", new string('x', 33) })
                {
                    ipv4Provider.Payload = invalid;
                    var failed = await SendAsync("Diagnostics/PublicIpv4", expected: HttpStatusCode.ServiceUnavailable);
                    Check(failed.GetProperty("code").GetString() == "public_ipv4_lookup_failed" &&
                        !failed.GetRawText().Contains(invalid), "invalid, oversized or non-IPv4 results get fixed guidance");
                }
                ipv4Provider.Status = HttpStatusCode.Found;
                await SendAsync("Diagnostics/PublicIpv4", expected: HttpStatusCode.ServiceUnavailable);
                Check(store.Reads == readsBeforeLookup, "address lookup leaves JellyGuard state alone");
                var initial = await SendAsync("Status");
                Check(initial.GetProperty("savedGeneration").GetInt64() == 0 && !initial.GetProperty("hasServerIdentity").GetBoolean(), "initial state has no server identity");
                int listenerPort;
                using (var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0))) listenerPort = ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
                var target = new TcpListener(IPAddress.Loopback, 0); target.Start();
                try
                {
                    var settings = new EndpointSettings("127.0.0.1", listenerPort, listenerPort, "10.77.0.1", 8096,
                        "127.0.0.1", ((IPEndPoint)target.LocalEndpoint).Port, "10.77.0.0/24");
                    await SendAsync("Settings/Apply", new { endpoints = settings }, HttpStatusCode.Conflict);
                    await SendAsync("Settings/Apply", new { endpoints = settings with { ListenPort = 0 }, confirmRestart = true }, HttpStatusCode.BadRequest);
                    await SendAsync("Settings/Apply", new { endpoints = settings, serverPrivateKey = "bad", confirmRestart = true }, HttpStatusCode.BadRequest);
                    Check((await store.LoadAsync()).Generation == 0 && !Directory.EnumerateFiles(root, "key-*.json").Any(),
                        "unconfirmed or invalid first apply does not persist any key");
                    var firstApply = await SendAsync("Settings/Apply", new { endpoints = settings, confirmRestart = true });
                    var initialized = await store.LoadAsync();
                    Check(initialized.SecretId.HasValue && initialized.Generation == 1, "first apply saves one identity");
                    generatedKey = await store.ReadPrivateKeyAsync(initialized.SecretId!.Value);
                    byte[] scalar = Convert.FromBase64String(generatedKey);
                    Check(scalar.Length == 32 && (scalar[0] & 7) == 0 && (scalar[31] & 192) == 64,
                        "generated server key is a clamped WireGuard scalar");
                    Check(!firstApply.GetRawText().Contains(generatedKey) &&
                        !(await File.ReadAllTextAsync(Path.Combine(root, "desired.json"))).Contains(generatedKey),
                        "generated key is saved only in private state");
                    var saved = await SendAsync("Status");
                    Check(saved.GetProperty("hasServerIdentity").GetBoolean() && saved.GetProperty("policyState").GetString() == "disabled" &&
                        saved.GetProperty("appliedGeneration").ValueKind == JsonValueKind.Null, "disabled saved settings are not claimed applied");
                    var reachable = await SendAsync("Diagnostics/Target", new { });
                    Check(reachable.GetProperty("reachable").GetBoolean(), "bounded target probe reaches configured local listener");
                    target.Stop();
                    var unreachable = await SendAsync("Diagnostics/Target", new { });
                    Check(!unreachable.GetProperty("reachable").GetBoolean() && unreachable.GetProperty("result").GetProperty("code").GetString() == "target_unreachable", "unreachable destination has actionable diagnostic");
                    var id = Guid.NewGuid();
                    var intent = await SendAsync("Peers/Import", new { operationId = id, publicKey = clientKey });
                    Check(intent.GetProperty("outcome").GetString() == "pending", "disabled import is pending");
                    Check((await SendAsync("Peers/Import", new { operationId = id, publicKey = clientKey })).GetProperty("address").GetString() == "10.77.0.2", "HTTP retry preserves reservation");
                    await SendAsync("Peers/Configuration?publicKey=" + Uri.EscapeDataString(clientKey), expected: HttpStatusCode.Conflict);
                    await SendAsync("Enabled", new { enabled = true }, HttpStatusCode.Conflict);
                    Check(!(await store.LoadAsync()).Enabled, "enable requires explicit interruption confirmation");
                    await SendAsync("Enabled", new { enabled = true, confirmRestart = true });
                    var applied = await SendAsync("Status");
                    Check(applied.GetProperty("policyState").GetString() == "applied" && applied.GetProperty("appliedGeneration").GetInt64() ==
                        applied.GetProperty("savedGeneration").GetInt64(), "applied snapshot verifies current saved generation");
                    Check(applied.GetProperty("intents")[0].GetProperty("outcome").GetString() == "applied", "pending intent acknowledged");
                    var exported = await SendAsync("Peers/Configuration?publicKey=" + Uri.EscapeDataString(clientKey));
                    Check(exported.GetProperty("template").GetString()!.Contains(ClientProvisioning.PrivateKeyPlaceholder), "export stays import-first with no client secret");
                    var before = await store.LoadAsync(); var session = supervisor.State.SessionId;
                    await SendAsync("Settings/Apply", new { endpoints = settings with { ListenPort = 0 }, confirmRestart = true }, HttpStatusCode.BadRequest);
                    await SendAsync("Settings/Apply", new { endpoints = settings with { VirtualAddress = "10.77.0.2" }, confirmRestart = true }, HttpStatusCode.Conflict);
                    Check((await store.LoadAsync()).Generation == before.Generation && supervisor.State.SessionId == session, "invalid HTTP apply preserves policy and session");
                    var reapplied = await SendAsync("Settings/Apply", new { endpoints = settings, serverPrivateKey = "", confirmRestart = true });
                    var retained = await store.LoadAsync();
                    Check(retained.SecretId.HasValue && await store.ReadPrivateKeyAsync(retained.SecretId!.Value) == generatedKey &&
                        reapplied.GetProperty("serverPublicKey").GetString() == applied.GetProperty("serverPublicKey").GetString(),
                        "empty key input retains the generated identity across helper restarts");
                    var replacement = await SendAsync("Settings/Apply", new { endpoints = settings, serverPrivateKey = privateKey, confirmRestart = true });
                    var imported = await store.LoadAsync();
                    Check(imported.SecretId.HasValue && await store.ReadPrivateKeyAsync(imported.SecretId!.Value) == privateKey,
                        "explicit imports still save the supplied server key");
                    if (helper is not null)
                        Check(replacement.GetProperty("serverPublicKey").GetString() != applied.GetProperty("serverPublicKey").GetString(),
                            "the published Go helper uses the new identity after explicit replacement");
                    await SendAsync("Peers/Revoke", new { operationId = Guid.NewGuid(), publicKey = clientKey });
                    var pending = await SendAsync("Status");
                    Check(pending.GetProperty("policyState").GetString() == "pending", "unreconciled mutation is not shown as applied");
                    await SendAsync("Reconcile", new { });
                    await SendAsync("Peers/Configuration?publicKey=" + Uri.EscapeDataString(clientKey), expected: HttpStatusCode.NotFound);
                    var revoked = await SendAsync("Status");
                    Check(revoked.GetProperty("peers")[0].GetProperty("revoked").GetBoolean(), "revocation visible in ordinary status");
                    store.Fail = true;
                    await SendAsync("Status", expected: HttpStatusCode.ServiceUnavailable);
                    store.Fail = false;
                    await SendAsync("CleanUninstall", new { confirmation = "yes" }, HttpStatusCode.Conflict);
                    Check(packages.Count == 3 && File.Exists(Path.Combine(root, "desired.json")), "wrong confirmation changes nothing");
                    await SendAsync("Enabled", new { enabled = false, confirmRestart = true });
                }
                finally { target.Stop(); }
                if (helper is null)
                {
                    await controller.SetEnabledAsync(true);
                    var afterRestart = await new AdminService(store, new DesiredStateController(store, supervisor)).GetAsync(CancellationToken.None);
                    Check(afterRestart.Enabled && afterRestart.PolicyState == "pending" && afterRestart.AppliedGeneration is null,
                        "saved enabled policy is pending before startup reconciliation");
                    foreach (string reason in new[] { "address_in_use", "permission_denied" })
                    {
                        using var failedPlatform = new RuntimeChecks.ChildPlatform("start-" + reason);
                        await using var failedSupervisor = new HelperSupervisor(_ => Task.FromResult(new HelperExecutable("scripted-helper", HelperDiscovery.CurrentTarget(), "v0.1.0")),
                            failedPlatform, new HelperSupervisorOptions { MaximumRestarts = 0 }, token => DesiredStateController.BuildConfigurationAsync(store, token));
                        var failedController = new DesiredStateController(store, failedSupervisor);
                        await failedController.ReconcileAsync();
                        var failed = await new AdminService(store, failedController).GetAsync(CancellationToken.None);
                        Check(failed.PolicyState == "failed" && failed.AppliedGeneration is null && failed.Error?.Code == reason, "startup reason preserved in failed runtime snapshot");
                        await failedSupervisor.StopAsync(); failedPlatform.CheckReaped();
                    }
                    Check(AdminService.Describe("unsupported_platform").Message.Contains("verified helper bundle") &&
                        AdminService.Describe("incompatible_helper").Message.Contains("pinned") &&
                        AdminService.Describe("sensitive raw input").Code == "runtime_unavailable", "safe actionable discovery diagnostics");
                }
                await controller.SetEnabledAsync(true);
                await controller.ReconcileAsync();
                Check(supervisor.State.State == "running", "clean uninstall starts with a live helper");
                store.FailErase = true;
                await SendAsync("CleanUninstall", new { confirmation = "JellyGuard" }, HttpStatusCode.ServiceUnavailable);
                Check(packages.Count == 3 && File.Exists(Path.Combine(root, "desired.json")),
                    "failed state cleanup preserves the package so the administrator can retry");
                store.FailErase = false;
                await SendAsync("CleanUninstall", new { confirmation = "JellyGuard" });
                Check(packages.Count == 1 && packages.Single().Manifest.Name == "Unrelated", "clean uninstall removes only JellyGuard versions");
                await SendAsync("Reconcile", new { });
                Check(supervisor.State.State == "stopped" && (await store.LoadAsync()).Generation == 0,
                    "background reconciliation cannot recreate erased state");
            }
            finally { await app.StopAsync(); }
            platform.CheckReaped();
            var embedded = typeof(Plugin).Assembly.GetManifestResourceStream("Jellyfin.Plugin.Wgslirp.Configuration.dashboard.html");
            Check(embedded is not null, "dashboard embedded for Jellyfin page discovery");
            using (embedded)
            using (var reader = new StreamReader(embedded!))
            {
                string page = await reader.ReadToEndAsync();
                Check(!page.Contains("innerHTML") && !page.Contains("localStorage") && page.Contains("confirmRestart") && page.Contains("pagehide"), "dashboard uses safe text rendering and clears transient material");
            }
            Console.WriteLine(helper is null
                ? "Passed J5 HTTP administrator gates on all routes, safe responses, explicit apply, pending/applied/failed states, provisioning, revocation, bounded diagnostics and startup reason checks."
                : "Published Go helper passed J5 HTTP apply, enable, peer import/export/revoke, status and target diagnostics.");
        }
        finally
        {
            string full = Path.GetFullPath(root);
            Check(full.StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase) && Path.GetFileName(full).StartsWith("wgslirp-j5-"), "fixture cleanup boundary");
            if (Directory.Exists(full)) Directory.Delete(full, true);
        }
    }

    private sealed class PublicIpv4Fixture : HttpMessageHandler
    {
        public int Requests { get; private set; }
        public string Payload { get; set; } = "203.0.113.42\n";
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests++;
            Check(request.Method == HttpMethod.Get && request.RequestUri?.AbsoluteUri == "https://api.ipify.org/" &&
                request.Headers.Authorization is null && request.Content is null,
                "provider request has a fixed destination and sends no Jellyfin credentials or data");
            return Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent(Payload) });
        }
    }

    private sealed class FaultingStore(IDesiredStateStore inner, string secret) : IDesiredStateStore
    {
        public Task EraseAsync(CancellationToken cancellationToken = default) => FailErase
            ? Task.FromException(new IOException("Private path " + secret))
            : inner.EraseAsync(cancellationToken);

        public bool FailErase { get; set; }
        public bool Fail { get; set; }
        public int Reads { get; private set; }
        public Task<DesiredState> LoadAsync(CancellationToken cancellationToken = default)
        {
            Reads++;
            if (Fail) throw new IOException("Private path " + secret);
            return inner.LoadAsync(cancellationToken);
        }
        public Task<string> ReadPrivateKeyAsync(Guid id, CancellationToken cancellationToken = default) => inner.ReadPrivateKeyAsync(id, cancellationToken);
        public Task<DesiredState> SaveAsync(DesiredState state, long expectedGeneration, string? privateKey = null, CancellationToken cancellationToken = default) =>
            inner.SaveAsync(state, expectedGeneration, privateKey, cancellationToken);
    }
}

public class ServiceStub : DispatchProxy
{
    private Func<string, object?[]?, object?> _invoke = null!;

    public static T Create<T>(Func<string, object?[]?, object?> invoke) where T : class
    {
        var service = Create<T, ServiceStub>();
        ((ServiceStub)(object)service)._invoke = invoke;
        return service;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => _invoke(targetMethod!.Name, args);
}

internal sealed class FixtureAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger, UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        string identity = Request.Headers.Authorization.ToString();
        if (identity is not ("admin" or "reader")) return Task.FromResult(AuthenticateResult.NoResult());
        var claims = new[] { new Claim(ClaimTypes.NameIdentifier, identity), new Claim("IsAdministrator", identity == "admin" ? "true" : "false") };
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name)), Scheme.Name)));
    }
}
