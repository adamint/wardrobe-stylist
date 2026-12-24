using System.Net;

namespace Cloakroom;

// Cloudflare's published addresses (https://www.cloudflare.com/ips/), for finding the visitor behind the Worker in
// deploy/cloudflare. Update them when Cloudflare does.
public static class Cloudflare
{
    private static readonly IPNetwork[] Ranges = [.. new[]
    {
        "173.245.48.0/20", "103.21.244.0/22", "103.22.200.0/22", "103.31.4.0/22", "141.101.64.0/18", "108.162.192.0/18",
        "190.93.240.0/20", "188.114.96.0/20", "197.234.240.0/22", "198.41.128.0/17", "162.158.0.0/15", "104.16.0.0/13",
        "104.24.0.0/14", "172.64.0.0/13", "131.0.72.0/22", "2400:cb00::/32", "2606:4700::/32", "2803:f800::/32",
        "2405:b500::/32", "2405:8100::/32", "2a06:98c0::/29", "2c0f:f248::/32",
    }.Select(IPNetwork.Parse)];

    public static bool Contains(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        return Ranges.Any(r => r.Contains(address));
    }

    // When the nearest hop is Cloudflare, the address before it in X-Forwarded-For (what's left after the forwarded
    // headers middleware took the last one), otherwise null.
    public static IPAddress? ClientBehind(IPAddress? hop, string? forwardedFor) =>
        hop is not null && Contains(hop)
        && (forwardedFor ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) is [.., var previous]
        && IPAddress.TryParse(previous, out var client)
            ? client
            : null;
}
