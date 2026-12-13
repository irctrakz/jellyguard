using System.Net;
using System.Net.Sockets;
using Wgslirp.Protocol;

namespace Jellyfin.Plugin.Wgslirp;

public sealed class PublicIpv4Lookup(HttpClient client)
{
    public async Task<string> GetAsync(CancellationToken token)
    {
        try
        {
            var value = (await client.GetStringAsync("https://api.ipify.org/", token).ConfigureAwait(false)).Trim();
            if (IPAddress.TryParse(value, out var address) && address.AddressFamily == AddressFamily.InterNetwork &&
                address.ToString() == value)
                return value;
        }
        catch (Exception error) when (error is HttpRequestException or IOException ||
            error is OperationCanceledException && !token.IsCancellationRequested)
        {
            // Report a fixed error to the dashboard.
        }

        throw new HelperProtocolException("public_ipv4_lookup_failed");
    }
}
