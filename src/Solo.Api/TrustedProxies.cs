using System.Net;

namespace Solo.Api;

/// <summary>
/// Which peers may set X-Forwarded-For. Solo's deployment shape is "reverse
/// proxy in front, app on a container or LAN network", so the proxy always
/// reaches the app from a loopback or private address — and a request arriving
/// straight from a public address is by definition not that proxy, so its
/// forwarding headers are somebody's claim about themselves.
/// </summary>
public static class TrustedProxies
{
    /// <summary>
    /// Loopback plus the private and link-local ranges of both address
    /// families: RFC 1918, RFC 4193 unique-local, and RFC 3927 / RFC 4291
    /// link-local.
    /// </summary>
    public static IReadOnlyList<IPNetwork> Networks { get; } =
    [
        new(IPAddress.Parse("127.0.0.0"), 8),
        new(IPAddress.Parse("10.0.0.0"), 8),
        new(IPAddress.Parse("172.16.0.0"), 12),
        new(IPAddress.Parse("192.168.0.0"), 16),
        new(IPAddress.Parse("169.254.0.0"), 16),
        new(IPAddress.IPv6Loopback, 128),
        new(IPAddress.Parse("fc00::"), 7),
        new(IPAddress.Parse("fe80::"), 10),
    ];

    /// <summary>
    /// Address space that is never a public destination but is not a proxy
    /// either: RFC 6598 shared space (carrier-grade NAT, and what Tailscale
    /// hands out), "this" network, the IETF protocol-assignment block, the
    /// benchmarking range, multicast and the reserved class E block. On a
    /// self-hosted instance the first of these is as likely to reach a
    /// neighbour as 10/8 is, so the fetch guard refuses it; it is kept out of
    /// <see cref="Networks"/> because that list also decides whose
    /// X-Forwarded-For is believed, and a tunnel peer is not a reverse proxy.
    /// </summary>
    private static readonly IReadOnlyList<IPNetwork> NonPublicNetworks =
    [
        new(IPAddress.Parse("0.0.0.0"), 8),
        new(IPAddress.Parse("100.64.0.0"), 10),
        new(IPAddress.Parse("192.0.0.0"), 24),
        new(IPAddress.Parse("192.0.2.0"), 24),
        new(IPAddress.Parse("198.18.0.0"), 15),
        new(IPAddress.Parse("198.51.100.0"), 24),
        new(IPAddress.Parse("203.0.113.0"), 24),
        new(IPAddress.Parse("224.0.0.0"), 4),
        new(IPAddress.Parse("240.0.0.0"), 4),
        new(IPAddress.Parse("::"), 96),
        new(IPAddress.Parse("::ffff:0:0:0"), 96),
        new(IPAddress.Parse("64:ff9b:1::"), 48),
        new(IPAddress.Parse("100::"), 64),
        new(IPAddress.Parse("2001::"), 32),
        new(IPAddress.Parse("2001:db8::"), 32),
        new(IPAddress.Parse("2002::"), 16),
        new(IPAddress.Parse("ff00::"), 8),
    ];

    /// <summary>
    /// Extra proxy addresses named in configuration, for a deployment whose
    /// proxy does sit on a public address. Unparseable entries are skipped
    /// rather than failing startup over a stray comma.
    /// </summary>
    public static IEnumerable<IPAddress> Configured(IConfiguration config) =>
        (config["ForwardedHeaders:KnownProxies"] ?? string.Empty)
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(value => IPAddress.TryParse(value, out var address) ? address : null)
        .OfType<IPAddress>();

    /// <summary>
    /// True when an address is one the server should never be talked into
    /// fetching from — loopback, private, link-local, or otherwise not a
    /// public destination. Used to keep the avatar proxy and the update feeds
    /// off the internal network. Broader than <see cref="Networks"/>: refusing
    /// to fetch from an address is cheap, while trusting its headers is not.
    /// </summary>
    public static bool IsPrivate(IPAddress address)
    {
        if (IPAddress.IsLoopback(address) || address.IsIPv6LinkLocal ||
            address.IsIPv6SiteLocal || address.IsIPv6UniqueLocal ||
            address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any))
        {
            return true;
        }

        // An IPv4 address tunnelled through IPv6 is still that IPv4 address.
        if (address.IsIPv4MappedToIPv6)
        {
            return IsPrivate(address.MapToIPv4());
        }

        // RFC 6052 well-known NAT64 prefix (64:ff9b::/96) embeds the destination IPv4
        // in the low 32 bits; evaluate that IPv4 so public NAT64 works while internal
        // targets stay blocked.
        if (TryExtractNat64EmbeddedIPv4(address, out var embedded))
        {
            return IsPrivate(embedded);
        }

        return Networks.Any(network => network.Contains(address))
               || NonPublicNetworks.Any(network => network.Contains(address));
    }

    private static bool TryExtractNat64EmbeddedIPv4(IPAddress address, out IPAddress ipv4)
    {
        ipv4 = IPAddress.None;
        if (address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            return false;
        }

        Span<byte> bytes = stackalloc byte[16];
        if (!address.TryWriteBytes(bytes, out var written) || written != 16)
        {
            return false;
        }

        if (bytes[0] != 0x00 || bytes[1] != 0x64 || bytes[2] != 0xff || bytes[3] != 0x9b)
        {
            return false;
        }

        for (var i = 4; i < 12; i++)
        {
            if (bytes[i] != 0)
            {
                return false;
            }
        }

        ipv4 = new IPAddress(bytes[12..16]);
        return true;
    }
}
