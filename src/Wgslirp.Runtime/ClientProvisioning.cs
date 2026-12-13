using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Wgslirp.Protocol;

namespace Wgslirp.Runtime;

public sealed record EndpointSettings(
    string PublicHost, int PublicPort, int ListenPort,
    string VirtualAddress, int VirtualPort, string HostAddress, int HostPort,
    string ClientSubnet, int Mtu = 1380, int KeepaliveSeconds = 25, bool UseHttps = false)
{
    public ServerSettings ToServerSettings(JsonElement? limits = null)
    {
        ClientProvisioning.Validate(this);
        return new ServerSettings(ListenPort, Mtu, JsonSerializer.SerializeToElement(new[]
        {
            new { guest_ip = VirtualAddress, guest_port = VirtualPort, host_ip = HostAddress, host_port = HostPort },
        }), limits ?? JsonSerializer.SerializeToElement(new { })) { Provisioning = this };
    }
}

public sealed record ClientConfiguration(string PublicKey, string Address, string ServiceUrl, string Template);

public static class ClientProvisioning
{
    public const string PrivateKeyPlaceholder = "{{CLIENT_PRIVATE_KEY}}";

    public static void Validate(EndpointSettings settings)
    {
        _ = FormatHost(settings.PublicHost);
        uint guest = IPv4(settings.VirtualAddress);
        uint host = IPv4(settings.HostAddress);
        if (!Unicast(guest) || !Unicast(host) || guest >> 24 == 127 ||
            settings.PublicPort is < 1 or > 65535 || settings.ListenPort is < 1 or > 65535 ||
            settings.VirtualPort is < 1 or > 65535 || settings.HostPort is < 1 or > 65535 ||
            settings.Mtu is < 576 or > 9000 || settings.KeepaliveSeconds is < 0 or > 65535)
            throw new HelperProtocolException("invalid_endpoint_settings");
        _ = Subnet(settings.ClientSubnet);
    }

    public static string Allocate(DesiredState desired)
    {
        var settings = desired.Settings?.Provisioning ?? throw new HelperProtocolException("endpoint_settings_required");
        Validate(settings);
        var (network, last) = Subnet(settings.ClientSubnet);
        var reserved = desired.Peers.Select(peer => IPv4(peer.Address)).ToHashSet();
        reserved.Add(IPv4(settings.VirtualAddress));
        for (uint address = network + 1; address < last; address++)
        {
            if (!reserved.Contains(address)) return FormatIPv4(address);
        }

        throw new HelperProtocolException("address_pool_exhausted");
    }

    public static ClientConfiguration Render(ServerSettings server, PeerAssignment peer, string serverPublicKey)
    {
        var settings = server.Provisioning ?? throw new HelperProtocolException("endpoint_settings_required");
        var expected = settings.ToServerSettings(server.Limits);
        if (server.ListenPort != expected.ListenPort || server.Mtu != expected.Mtu ||
            !JsonElement.DeepEquals(server.Mappings, expected.Mappings) || peer.Revoked)
            throw new HelperProtocolException("inconsistent_endpoint_settings");
        _ = IPv4(peer.Address);
        if (serverPublicKey.Length != 44 || !ProtocolSchema.IsValid(JsonSerializer.SerializeToElement(new
        {
            id = 2, op = "peer_add", instance_id = new string('0', 32),
            @params = new { expected_revision = 0, peer = new { public_key = serverPublicKey, address = peer.Address } },
        }))) throw new HelperProtocolException("invalid_server_identity");
        var text = new StringBuilder();
        text.AppendLine("[Interface]");
        text.AppendLine("PrivateKey = " + PrivateKeyPlaceholder);
        text.AppendLine("Address = " + peer.Address + "/32");
        text.AppendLine("MTU = " + settings.Mtu.ToString(CultureInfo.InvariantCulture));
        text.AppendLine();
        text.AppendLine("[Peer]");
        text.AppendLine("PublicKey = " + serverPublicKey);
        text.AppendLine("AllowedIPs = " + settings.VirtualAddress + "/32");
        text.AppendLine("Endpoint = " + FormatHost(settings.PublicHost) + ":" +
            settings.PublicPort.ToString(CultureInfo.InvariantCulture));
        if (settings.KeepaliveSeconds != 0)
            text.AppendLine("PersistentKeepalive = " + settings.KeepaliveSeconds.ToString(CultureInfo.InvariantCulture));
        string scheme = settings.UseHttps ? "https" : "http";
        return new(peer.PublicKey, peer.Address,
            scheme + "://" + settings.VirtualAddress + ":" + settings.VirtualPort.ToString(CultureInfo.InvariantCulture) + "/",
            text.ToString().Replace("\r\n", "\n"));
    }

    private static string FormatHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host) || host.Any(char.IsWhiteSpace) || host.Any(char.IsControl))
            throw new HelperProtocolException("invalid_endpoint_settings");
        if (IPAddress.TryParse(host, out var address))
        {
            if (address.AddressFamily == AddressFamily.InterNetworkV6)
            {
                if (address.Equals(IPAddress.IPv6Any) || address.IsIPv6Multicast ||
                    (address.IsIPv4MappedToIPv6 && !Unicast(IPv4(address.MapToIPv4().ToString()))))
                    throw new HelperProtocolException("invalid_endpoint_settings");
                return "[" + address + "]";
            }
            if (address.ToString() == host && Unicast(IPv4(host))) return host;
            throw new HelperProtocolException("invalid_endpoint_settings");
        }

        try
        {
            string ascii = new IdnMapping().GetAscii(host);
            if (ascii.Length > 253 || Uri.CheckHostName(ascii) != UriHostNameType.Dns)
                throw new HelperProtocolException("invalid_endpoint_settings");
            return ascii;
        }
        catch (ArgumentException) { throw new HelperProtocolException("invalid_endpoint_settings"); }
    }

    private static (uint Network, uint Last) Subnet(string subnet)
    {
        if (string.IsNullOrWhiteSpace(subnet)) throw new HelperProtocolException("invalid_endpoint_settings");
        var parts = subnet.Split('/');
        if (parts.Length != 2 || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int prefix) ||
            prefix is < 1 or > 30 || prefix.ToString(CultureInfo.InvariantCulture) != parts[1])
            throw new HelperProtocolException("invalid_endpoint_settings");
        uint network = IPv4(parts[0]);
        uint mask = uint.MaxValue << (32 - prefix);
        uint last = network | ~mask;
        if ((network & mask) != network || !Unicast(network) || !Unicast(last) ||
            (network >> 24 <= 127 && last >> 24 >= 127))
            throw new HelperProtocolException("invalid_endpoint_settings");
        return (network, last);
    }

    private static bool Unicast(uint address) => address >> 24 is > 0 and < 224;

    private static uint IPv4(string value)
    {
        if (!IPAddress.TryParse(value, out var address) || address.AddressFamily != AddressFamily.InterNetwork ||
            address.ToString() != value)
            throw new HelperProtocolException("invalid_endpoint_settings");
        byte[] bytes = address.GetAddressBytes();
        return (uint)bytes[0] << 24 | (uint)bytes[1] << 16 | (uint)bytes[2] << 8 | bytes[3];
    }

    private static string FormatIPv4(uint address) => string.Join(".",
        address >> 24, (address >> 16) & 255, (address >> 8) & 255, address & 255);
}

