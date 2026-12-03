using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace LanMirror.Core.Services;

public sealed record LocalAddress(IPAddress Address, string InterfaceName);

public static class NetworkInfo
{
    /// <summary>Local unicast IPv4 addresses of interfaces that are up (no loopback), physical adapters first.</summary>
    public static List<LocalAddress> GetLocalIPv4Addresses()
    {
        var list = new List<(LocalAddress Addr, int Rank)>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;

                IPInterfaceProperties props;
                try { props = ni.GetIPProperties(); }
                catch { continue; }

                bool hasGateway = props.GatewayAddresses.Any(g => !g.Address.Equals(IPAddress.Any) && g.Address.AddressFamily == AddressFamily.InterNetwork);
                string desc = (ni.Description + " " + ni.Name).ToLowerInvariant();
                bool looksVirtual = desc.Contains("virtual") || desc.Contains("vmware") || desc.Contains("hyper-v")
                    || desc.Contains("vethernet") || desc.Contains("virtualbox") || desc.Contains("wsl")
                    || desc.Contains("docker") || desc.Contains("tap") || desc.Contains("wintun") || desc.Contains("tailscale");

                foreach (var ua in props.UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    if (IPAddress.IsLoopback(ua.Address)) continue;
                    byte[] b = ua.Address.GetAddressBytes();
                    if (b[0] == 169 && b[1] == 254) continue; // APIPA

                    int rank = (hasGateway ? 0 : 2) + (looksVirtual ? 4 : 0);
                    list.Add((new LocalAddress(ua.Address, ni.Name), rank));
                }
            }
        }
        catch
        {
            // NetworkInterface may throw on exotic systems — fall back to DNS.
        }

        if (list.Count == 0)
        {
            try
            {
                foreach (var a in Dns.GetHostAddresses(Dns.GetHostName()))
                {
                    if (a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a))
                        list.Add((new LocalAddress(a, "DNS"), 5));
                }
            }
            catch
            {
            }
        }

        return list.OrderBy(x => x.Rank).Select(x => x.Addr).DistinctBy(x => x.Address).ToList();
    }

    /// <summary>Addresses at which the server can be reached for the given bind setting.</summary>
    public static List<string> GetReachableHosts(string bindAddress)
    {
        var result = new List<string>();
        if (bindAddress is "*" or "0.0.0.0" or "::" or "")
        {
            result.AddRange(GetLocalIPv4Addresses().Select(a => a.Address.ToString()));
            result.Add("localhost");
        }
        else if (bindAddress == "127.0.0.1")
        {
            result.Add("localhost");
        }
        else
        {
            result.Add(bindAddress.Contains(':') ? $"[{bindAddress}]" : bindAddress);
        }
        return result;
    }

    /// <summary>True if the TCP port is free on the given bind address.</summary>
    public static bool IsPortFree(int port, string bindAddress = "*")
    {
        try
        {
            var ip = ParseBind(bindAddress) ?? IPAddress.Any;
            using var l = new TcpListener(ip, port);
            l.Start();
            l.Stop();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    /// <summary>Parses a bind setting. Returns null for "*" (all interfaces, dual-stack).</summary>
    public static IPAddress? ParseBind(string? bindAddress)
    {
        if (string.IsNullOrWhiteSpace(bindAddress) || bindAddress == "*") return null;
        return IPAddress.TryParse(bindAddress.Trim('[', ']'), out var ip) ? ip : IPAddress.Any;
    }

    /// <summary>
    /// Starts listening on <paramref name="port"/>: "*" listens on IPv4 and IPv6 (IPv4 only where IPv6 is off).
    /// </summary>
    internal static TcpListener StartListener(string bindAddress, int port)
    {
        var ip = ParseBind(bindAddress);
        TcpListener listener;
        if (ip is null)
        {
            try
            {
                if (!Socket.OSSupportsIPv6) throw new SocketException((int)SocketError.AddressFamilyNotSupported);
                listener = new TcpListener(IPAddress.IPv6Any, port);
                listener.Server.DualMode = true;
            }
            catch (SocketException)
            {
                listener = new TcpListener(IPAddress.Any, port);
            }
        }
        else
        {
            listener = new TcpListener(ip, port);
        }

        try
        {
            listener.Start(128);
        }
        catch (SocketException) when (ip is null && Socket.OSSupportsIPv4)
        {
            // IPv6 disabled on this machine — fall back to IPv4 only.
            listener = new TcpListener(IPAddress.Any, port);
            listener.Start(128);
        }

        return listener;
    }
}
