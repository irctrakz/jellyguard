using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Wgslirp.Protocol;
using Wgslirp.Runtime;

internal static class ProvisioningChecks
{
    private const string ServerPublicKey = "hSDwCYkwp1R0i33ctD73Wg2/Og0mOBr066SpjqqbTmo=";
    private static EndpointSettings Settings => new("vpn.example.test", 51830, 51820,
        "10.77.0.1", 8096, "172.17.0.1", 18096, "10.77.0.0/24");

    public static async Task RunAsync(JsonElement configuration)
    {
        var settings = Settings;
        var server = settings.ToServerSettings();
        var mapping = server.Mappings[0];
        Check(server.ListenPort == 51820 && mapping.GetProperty("guest_port").GetInt32() == 8096 &&
              mapping.GetProperty("host_ip").GetString() == "172.17.0.1" &&
              mapping.GetProperty("host_port").GetInt32() == 18096, "public, virtual and container destination remain distinct");
        var peer = new PeerAssignment(configuration.GetProperty("peers")[0].GetProperty("public_key").GetString()!, "10.77.0.2");
        var document = ClientProvisioning.Render(server, peer, ServerPublicKey);
        Check(document.ServiceUrl == "http://10.77.0.1:8096/", "virtual Jellyfin URL");
        Check(document.Template.Contains("Endpoint = vpn.example.test:51830") &&
              document.Template.Contains("Address = 10.77.0.2/32") &&
              document.Template.Contains("AllowedIPs = 10.77.0.1/32") &&
              document.Template.Contains("MTU = 1380") && document.Template.Contains("PersistentKeepalive = 25") &&
              document.Template.Contains(ClientProvisioning.PrivateKeyPlaceholder) &&
              !document.Template.Contains("0.0.0.0/0") && !document.Template.Contains("172.17.0.1"),
              "client template contains narrow routes and a local-key placeholder");
        var ipv6 = ClientProvisioning.Render((settings with { PublicHost = "2001:db8::1", KeepaliveSeconds = 0, UseHttps = true })
            .ToServerSettings(), peer, ServerPublicKey);
        Check(ipv6.Template.Contains("Endpoint = [2001:db8::1]:51830") &&
              !ipv6.Template.Contains("PersistentKeepalive") && ipv6.ServiceUrl.StartsWith("https://"),
              "IPv6 public endpoint and optional keepalive");
        foreach (var invalid in new[]
        {
            settings with { PublicHost = "vpn.example.test\nAllowedIPs=0.0.0.0/0" },
            settings with { VirtualAddress = "127.0.0.1" }, settings with { HostAddress = "localhost" },
            settings with { ClientSubnet = "10.77.0.1/24" }, settings with { ClientSubnet = "10.77.0.0/32" },
            settings with { PublicHost = "0.0.0.0" }, settings with { PublicHost = "::" },
            settings with { PublicPort = 0 }, settings with { ListenPort = 0 }, settings with { Mtu = 9001 }, settings with { KeepaliveSeconds = -1 },
        })
        {
            try { invalid.ToServerSettings(); throw new InvalidOperationException("Invalid endpoints accepted."); }
            catch (HelperProtocolException error) when (error.Code == "invalid_endpoint_settings") { }
        }

        var pool = settings with { ClientSubnet = "10.77.0.0/30" };
        Check(ClientProvisioning.Allocate(new DesiredState { Settings = pool.ToServerSettings() }) == "10.77.0.2",
            "allocation skips virtual service and subnet boundaries");
        try
        {
            ClientProvisioning.Allocate(new DesiredState
            {
                Settings = pool.ToServerSettings(), Peers = [peer with { Revoked = true }],
            });
            throw new InvalidOperationException("Exhausted pool reused revoked address.");
        }
        catch (HelperProtocolException error) when (error.Code == "address_pool_exhausted") { }

        string root = NewRoot();
        try
        {
            using var store = new DesiredStateStore(root);
            using var platform = new RuntimeChecks.ChildPlatform("steady");
            await using var supervisor = new HelperSupervisor(_ => Task.FromResult(
                new HelperExecutable("scripted-helper", HelperDiscovery.CurrentTarget(), "v0.1.0")),
                platform, configurationSource: token => DesiredStateController.BuildConfigurationAsync(store, token));
            var controller = new DesiredStateController(store, supervisor);
            await controller.ConfigureEndpointsAsync(settings, configuration.GetProperty("private_key").GetString()!);
            var id = Guid.NewGuid();
            var imported = await controller.ImportPeerAsync(id, peer.PublicKey);
            Check(imported.Address == "10.77.0.2" && imported.Outcome == "pending", "import intent persisted while disabled");
            Check((await controller.ImportPeerAsync(id, peer.PublicKey)).Id == id, "import retry keeps allocation");
            await controller.SetEnabledAsync(true);
            await controller.ReconcileAsync();
            Check((await controller.GetClientConfigurationAsync(peer.PublicKey)).Template == document.Template,
                "applied public-key import exports active server identity");
            await CheckRejectedChangeAsync(settings with { VirtualAddress = peer.Address }, "endpoint_address_conflict");
            await CheckRejectedChangeAsync(settings with { ListenPort = 0 }, "invalid_endpoint_settings");
            Check((await controller.GetClientConfigurationAsync(peer.PublicKey)).Template == document.Template,
                "rejected settings leave the active client template unchanged");
            await controller.RevokePeerAsync(Guid.NewGuid(), peer.PublicKey);
            await controller.ReconcileAsync();
            try
            {
                await controller.GetClientConfigurationAsync(peer.PublicKey);
                throw new InvalidOperationException("Revoked configuration exported.");
            }
            catch (HelperProtocolException error) when (error.Code == "peer_not_found") { }
            await CheckRejectedChangeAsync(settings with { VirtualAddress = peer.Address }, "endpoint_address_conflict");
            string anotherKey = Convert.ToBase64String(Enumerable.Repeat((byte)8,32).ToArray());
            var next = await controller.ImportPeerAsync(Guid.NewGuid(), anotherKey);
            Check(next.Address == "10.77.0.3" && next.Outcome == "applied", "live import keeps revoked address reserved");
            var live = await controller.GetClientConfigurationAsync(anotherKey);
            Check(live.Address == next.Address, "live import immediately exportable after acknowledgement");
            async Task CheckRejectedChangeAsync(EndpointSettings change, string code)
            {
                byte[] before = await File.ReadAllBytesAsync(Path.Combine(root, "desired.json"));
                var saved = await store.LoadAsync();
                var running = supervisor.State;
                int starts = platform.Starts;
                try
                {
                    await controller.ConfigureEndpointsAsync(change, configuration.GetProperty("private_key").GetString()!);
                    throw new InvalidOperationException("Invalid endpoint change accepted.");
                }
                catch (HelperProtocolException error) when (error.Code == code) { }
                byte[] afterBytes = await File.ReadAllBytesAsync(Path.Combine(root, "desired.json"));
                Check(before.SequenceEqual(afterBytes),
                    "rejected endpoint change preserves durable policy bytes");
                var after = await store.LoadAsync();
                Check(after.Generation == saved.Generation && after.SecretId == saved.SecretId &&
                      supervisor.State == running && platform.Starts == starts && platform.LiveChildren == 1 &&
                      controller.State.State == "applied",
                    "rejected endpoint change preserves identity, live session and applied state");
            }

            var desired = await store.LoadAsync();
            Check(desired.Settings!.Provisioning == settings, "endpoint settings survive storage");
            Check(!(await File.ReadAllTextAsync(Path.Combine(root, "desired.json")))
                .Contains(ClientProvisioning.PrivateKeyPlaceholder), "client templates remain transient");
        }
        finally { DeleteRoot(root); }
        Console.WriteLine("Passed J4 endpoint validation, container mapping, IPv6 endpoint, narrow templates, allocation, idempotent import and revoked-export checks.");
    }

    public static async Task LiveAsync(string helper, string clientExecutable, JsonElement configuration)
    {
        string root = NewRoot();
        try
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            try
            {
                int publicPort;
                using (var reservation = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
                    publicPort = ((IPEndPoint)reservation.Client.LocalEndPoint!).Port;
                var settings = Settings with
                {
                    PublicHost = "127.0.0.1", PublicPort = publicPort, ListenPort = publicPort,
                    HostAddress = "127.0.0.1", HostPort = ((IPEndPoint)listener.LocalEndpoint).Port,
                };
                using var store = new DesiredStateStore(root);
                await using var supervisor = new HelperSupervisor(_ => Task.FromResult(
                    new HelperExecutable(helper, HelperDiscovery.CurrentTarget(), "v0.1.0")),
                    configurationSource: token => DesiredStateController.BuildConfigurationAsync(store, token));
                var controller = new DesiredStateController(store, supervisor);
                await controller.ConfigureEndpointsAsync(settings, configuration.GetProperty("private_key").GetString()!, deadline.Token);
                string publicKey = configuration.GetProperty("peers")[0].GetProperty("public_key").GetString()!;
                await controller.ImportPeerAsync(Guid.NewGuid(), publicKey, deadline.Token);
                await controller.SetEnabledAsync(true, deadline.Token);
                await controller.ReconcileAsync(deadline.Token);
                var exported = await controller.GetClientConfigurationAsync(publicKey, deadline.Token);
                // RFC 7748 Bob key, completed locally by the test client rather than stored in plugin state.
                string clientPrivate = Convert.ToBase64String(Convert.FromHexString(
                    "5dab087e624a8a4b79e17f8b83800ee66f3bb1292618b6fd1c2f8b27ff88e0eb"));
                string file = Path.Combine(root, "client.conf");
                await using (var output = PrivateStateFiles.Create(file, FileMode.CreateNew))
                {
                    await output.WriteAsync(Encoding.UTF8.GetBytes(exported.Template.Replace(
                        ClientProvisioning.PrivateKeyPlaceholder, clientPrivate)), deadline.Token);
                }

                var echo = EchoAsync(listener, deadline.Token);
                var info = new ProcessStartInfo(Path.GetFullPath(clientExecutable))
                {
                    UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
                };
                info.ArgumentList.Add(file);
                info.ArgumentList.Add(settings.VirtualAddress + ":" + settings.VirtualPort);
                using var process = Process.Start(info)!;
                var stdout = process.StandardOutput.ReadToEndAsync(deadline.Token);
                var stderr = process.StandardError.ReadToEndAsync(deadline.Token);
                try
                {
                    await process.WaitForExitAsync(deadline.Token);
                    Check(process.ExitCode == 0, "WireGuard client probe succeeded: " + await stderr);
                    await echo;
                    Check((await stdout).Contains("encrypted mapped TCP"), "encrypted client test completed");
                }
                finally
                {
                    if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); }
                }
                Check(!(await File.ReadAllTextAsync(Path.Combine(root, "desired.json"), deadline.Token)).Contains(clientPrivate),
                    "client private key never persisted in plugin policy");
                Console.WriteLine("Published Go helper passed J4 generated-template encrypted TCP and narrow-route acceptance.");
            }
            finally { listener.Stop(); }
        }
        finally { DeleteRoot(root); }
    }

    private static async Task EchoAsync(TcpListener listener, CancellationToken token)
    {
        using var connection = await listener.AcceptTcpClientAsync(token);
        var bytes = new byte[Encoding.UTF8.GetByteCount("wgslirp-j4-encrypted")];
        await connection.GetStream().ReadExactlyAsync(bytes, token);
        await connection.GetStream().WriteAsync(bytes, token);
    }

    private static string NewRoot() => Path.Combine(Path.GetTempPath(), "wgslirp-j4-" + Guid.NewGuid().ToString("N"));
    private static void DeleteRoot(string path)
    {
        string root = Path.GetFullPath(path);
        if (!root.StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFileName(root).StartsWith("wgslirp-j4-", StringComparison.Ordinal)) throw new InvalidOperationException();
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("J4 check failed: " + message);
    }
}

