using System.Net;
using System.Net.Http;
using OnyxNet.Core.Interfaces;

namespace OnyxNet.Network.Platform;

/// <summary>Asks api.ipify.org for this connection's public IP. Only runs after the user confirmed it, because that service sees the request.</summary>
public sealed class PublicIpLookup : IPublicIpLookup
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(6) };

    public string ServiceHost => "api.ipify.org";

    public async Task<string> LookupAsync(CancellationToken ct = default)
    {
        try
        {
            var text = (await Http.GetStringAsync("https://api.ipify.org", ct).ConfigureAwait(false)).Trim();
            // Never display arbitrary text from a remote service: accept only a valid IP address.
            return IPAddress.TryParse(text, out var ip) ? ip.ToString() : "The service returned an unexpected answer.";
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return "Unavailable (no internet connection or the service did not answer).";
        }
    }
}
