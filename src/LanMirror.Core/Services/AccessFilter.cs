using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using LanMirror.Core.Models;

namespace LanMirror.Core.Services;

/// <summary>Who may connect to the HTTP (and WebDAV) and FTP servers.</summary>
public enum AccessMode
{
    /// <summary>Any address, including the Internet (with port forwarding).</summary>
    Anyone,

    /// <summary>
    /// Private addresses (10/8, 172.16/12, 192.168/16, fc00::/7), link-local addresses, the subnets of this PC's
    /// network adapters, and the addresses of the list.
    /// </summary>
    LocalNetwork,

    /// <summary>Only the addresses of the list.</summary>
    AllowList,
}

/// <summary>
/// Decides whether a client address may connect (<see cref="ServerSettings.Access"/>,
/// <see cref="ServerSettings.AllowedAddresses"/>). This PC itself (loopback) is always allowed.
/// </summary>
public sealed class AccessFilter
{
    private static readonly IPNetwork[] PrivateNetworks =
    [
        Net("10.0.0.0", 8), Net("172.16.0.0", 12), Net("192.168.0.0", 16), Net("169.254.0.0", 16),
        Net("fc00::", 7), Net("fe80::", 10),
    ];

    private static readonly TimeSpan AdapterCacheTime = TimeSpan.FromSeconds(30);

    private volatile Rules _rules = new(AccessMode.Anyone, []);
    private volatile AdapterCache? _adapters;
    private readonly ConcurrentDictionary<IPAddress, DateTime> _reported = new();

    private sealed record Rules(AccessMode Mode, IReadOnlyList<IPNetwork> List);

    private sealed record AdapterCache(DateTime Time, IReadOnlyList<IPNetwork> Networks);

    /// <summary>Tests only: false treats 127.0.0.1 and ::1 as an ordinary remote address.</summary>
    internal bool LoopbackAlwaysAllowed { get; set; } = true;

    public AccessMode Mode => _rules.Mode;

    public void Apply(ServerSettings settings) =>
        _rules = new Rules(settings.Access, Parse(settings.AllowedAddresses, out _));

    public bool IsAllowed(IPAddress? address)
    {
        if (address is null) return true; // not an IP connection
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (LoopbackAlwaysAllowed && IPAddress.IsLoopback(address)) return true;

        var rules = _rules;
        if (rules.Mode == AccessMode.Anyone) return true;
        if (rules.List.Any(n => n.Contains(address))) return true;
        return rules.Mode == AccessMode.LocalNetwork && IsLocal(address);
    }

    /// <summary>True for private and link-local addresses and for the subnets of this PC's network adapters.</summary>
    public bool IsLocal(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (PrivateNetworks.Any(n => n.Contains(address))) return true;
        return AdapterNetworks().Any(n => n.Contains(address));
    }

    /// <summary>
    /// True the first time an address is refused, then at most once a minute for it: a scanner on the Internet
    /// must not flood the log.
    /// </summary>
    public bool ShouldReport(IPAddress address)
    {
        var now = DateTime.UtcNow;
        if (_reported.Count > 1000) _reported.Clear();
        if (_reported.TryGetValue(address, out var last) && now - last < TimeSpan.FromMinutes(1)) return false;
        _reported[address] = now;
        return true;
    }

    /// <summary>
    /// Parses addresses and subnets separated by commas, semicolons, spaces or new lines:
    /// "192.168.1.20", "192.168.1.0/24", "100.64.0.0/10", "2001:db8::/32". Bits after the prefix are ignored,
    /// so "192.168.1.5/24" means 192.168.1.0/24. Entries that cannot be read go to <paramref name="invalid"/>.
    /// </summary>
    public static List<IPNetwork> Parse(string? text, out List<string> invalid)
    {
        var result = new List<IPNetwork>();
        invalid = [];
        foreach (var raw in (text ?? "").Split([',', ';', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (TryParseNetwork(raw, out var network)) result.Add(network);
            else invalid.Add(raw);
        }
        return result;
    }

    private static bool TryParseNetwork(string text, out IPNetwork network)
    {
        network = default;
        int slash = text.IndexOf('/');
        string addressText = slash < 0 ? text : text[..slash];
        if (!IPAddress.TryParse(addressText, out var address)) return false;
        // IPAddress also reads old short forms ("1.2.3" = 1.2.0.3, "10" = 0.0.0.10): surely typos here.
        if (address.AddressFamily == AddressFamily.InterNetwork && addressText.Count(c => c == '.') != 3) return false;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        address = WithoutZone(address);

        int bits = address.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
        int prefix = bits;
        if (slash >= 0 && (!int.TryParse(text[(slash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out prefix) || prefix > bits))
            return false;

        network = new IPNetwork(Mask(address, prefix), prefix);
        return true;
    }

    private static IPAddress Mask(IPAddress address, int prefix)
    {
        byte[] bytes = address.GetAddressBytes();
        for (int i = 0; i < bytes.Length; i++)
        {
            int keep = Math.Clamp(prefix - i * 8, 0, 8);
            bytes[i] &= (byte)(0xFF << (8 - keep));
        }
        return new IPAddress(bytes);
    }

    /// <summary>A zone ("fe80::1%3") cannot be part of a subnet. (ScopeId throws for IPv4.)</summary>
    private static IPAddress WithoutZone(IPAddress address) =>
        address.AddressFamily == AddressFamily.InterNetworkV6 && address.ScopeId != 0 ? new IPAddress(address.GetAddressBytes()) : address;

    private static IPNetwork Net(string address, int prefix) => new(IPAddress.Parse(address), prefix);

    private IReadOnlyList<IPNetwork> AdapterNetworks()
    {
        var cache = _adapters;
        if (cache is not null && DateTime.UtcNow - cache.Time < AdapterCacheTime) return cache.Networks;

        var networks = new List<IPNetwork>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
                {
                    var address = unicast.Address;
                    int prefix = unicast.PrefixLength;
                    // A very short prefix would open (almost) the whole Internet.
                    int min = address.AddressFamily == AddressFamily.InterNetwork ? 8 : 32;
                    if (prefix < min || IPAddress.IsLoopback(address)) continue;
                    networks.Add(new IPNetwork(Mask(WithoutZone(address), prefix), prefix));
                }
            }
        }
        catch (NetworkInformationException)
        {
        }

        _adapters = new AdapterCache(DateTime.UtcNow, networks);
        return networks;
    }
}
