using System.Net;

namespace AnimeOverseer.Server.Services;

/// <summary>Decides whether a request comes from a network the owner chose to trust without signing in.</summary>
public static class NetworkAccess
{
    // Loopback, RFC 1918 private ranges, link-local, and IPv6 unique-local / link-local.
    private static readonly IPNetwork[] PrivateNetworks =
    [
        IPNetwork.Parse("127.0.0.0/8"),
        IPNetwork.Parse("10.0.0.0/8"),
        IPNetwork.Parse("172.16.0.0/12"),
        IPNetwork.Parse("192.168.0.0/16"),
        IPNetwork.Parse("169.254.0.0/16"),
        IPNetwork.Parse("::1/128"),
        IPNetwork.Parse("fc00::/7"),
        IPNetwork.Parse("fe80::/10")
    ];

    /// <summary>
    /// Headers that reverse proxies and tunnels add. When any is present the connection's address is the
    /// proxy's (often 127.0.0.1 or a Docker bridge address), not the visitor's, so it proves nothing about
    /// where the visitor is. A visitor cannot remove a header their proxy adds, so this fails closed.
    /// </summary>
    private static readonly string[] ForwardingHeaders =
        ["X-Forwarded-For", "X-Forwarded-Host", "X-Forwarded-Proto", "Forwarded", "X-Real-IP", "CF-Connecting-IP", "True-Client-IP", "X-Original-For"];

    public static bool IsPrivate(IPAddress? address)
    {
        if (address is null) return false;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        return PrivateNetworks.Any(network => network.Contains(address));
    }

    public static bool HasForwardingHeaders(IHeaderDictionary headers)
        => ForwardingHeaders.Any(headers.ContainsKey);

    /// <summary>
    /// True when a reverse proxy says the visitor reached it over HTTPS (<c>X-Forwarded-Proto: https</c> or
    /// <c>Forwarded: proto=https</c>). Used only to mark cookies Secure: a visitor who fakes the header on a
    /// plain-HTTP connection only stops their own browser from sending the cookie back.
    /// </summary>
    public static bool ForwardedOverHttps(IHeaderDictionary headers)
    {
        var proto = headers["X-Forwarded-Proto"].ToString();
        if (!string.IsNullOrEmpty(proto))
            return string.Equals(proto.Split(',')[0].Trim(), "https", StringComparison.OrdinalIgnoreCase);

        var forwarded = headers["Forwarded"].ToString();
        if (string.IsNullOrEmpty(forwarded)) return false;
        // The first element describes the hop nearest the visitor.
        return forwarded.Split(',')[0].Split(';')
            .Select(part => part.Trim())
            .Any(part => string.Equals(part, "proto=https", StringComparison.OrdinalIgnoreCase)
                         || string.Equals(part, "proto=\"https\"", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>True for a request made straight to the app from a private address (no proxy in between).</summary>
    public static bool IsDirectPrivateRequest(IPAddress? remoteAddress, IHeaderDictionary headers)
        => !HasForwardingHeaders(headers) && IsPrivate(remoteAddress);

    public static bool IsTrusted(IPAddress? remoteAddress, IHeaderDictionary headers, bool trustPrivateNetworks, IReadOnlyCollection<IPNetwork> extraNetworks)
    {
        if (remoteAddress is null || HasForwardingHeaders(headers)) return false;
        if (remoteAddress.IsIPv4MappedToIPv6) remoteAddress = remoteAddress.MapToIPv4();
        if (trustPrivateNetworks && IsPrivate(remoteAddress)) return true;
        return extraNetworks.Any(network => network.Contains(remoteAddress));
    }

    /// <summary>Parses one CIDR range or single address per line (commas also separate). Blank lines are ignored.</summary>
    public static bool TryParseNetworks(string? text, out List<IPNetwork> networks, out string? error)
    {
        networks = [];
        error = null;
        if (string.IsNullOrWhiteSpace(text)) return true;

        foreach (var raw in text.Split(['\n', '\r', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (IPNetwork.TryParse(raw, out var network))
            {
                networks.Add(network);
            }
            else if (IPAddress.TryParse(raw, out var address))
            {
                if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
                networks.Add(new IPNetwork(address, address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 32 : 128));
            }
            else
            {
                error = $"“{raw}” is not an IP address or CIDR range (for example 100.64.0.0/10).";
                networks = [];
                return false;
            }
        }

        return true;
    }
}
