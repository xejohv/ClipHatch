using System;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace ClipHatch;

internal static class NetworkAddress
{
    // GetAllNetworkInterfaces + GetIPProperties are slow IP-helper queries (tens to hundreds of
    // milliseconds with VPN/virtual adapters) and the presence heartbeat asks for the address
    // every 5 seconds, so the result is cached until the OS reports a network change.
    private static readonly object CacheGate = new();
    private static string? cachedLanAddress;
    private static bool hasCachedLanAddress;

    static NetworkAddress()
    {
        NetworkChange.NetworkAddressChanged += (_, _) => InvalidateCache();
        NetworkChange.NetworkAvailabilityChanged += (_, _) => InvalidateCache();
    }

    private static void InvalidateCache()
    {
        lock (CacheGate)
        {
            hasCachedLanAddress = false;
            cachedLanAddress = null;
        }
    }

    public static string HostAddress()
    {
        return LocalLanIPv4Address() ?? Dns.GetHostName();
    }

    public static string ServerAddress(int port)
    {
        return $"{HostAddress()}:{port}";
    }

    public static bool IsLoopbackHost(string? host)
    {
        var normalized = host?.Trim().ToLowerInvariant() ?? "";
        if (normalized is "localhost" or "::1")
        {
            return true;
        }

        return IPAddress.TryParse(normalized, out var address)
            ? IPAddress.IsLoopback(address)
            : normalized.StartsWith("127.", StringComparison.Ordinal);
    }

    private static volatile string? preferredHost;

    /// <summary>
    /// Tailscale 自报的本机 100.x 地址优先使用：比枚举网卡可靠（Npcap 等过滤层会干扰）。
    /// </summary>
    public static void SetPreferredHost(string? ip)
    {
        var trimmed = ip?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return;
        }

        preferredHost = trimmed;
    }

    public static string? LocalLanIPv4Address()
    {
        var preferred = preferredHost;
        if (preferred is not null)
        {
            return preferred;
        }

        // Tailscale 地址优先且不复用缓存：服务刚起来时网卡可能还没挂上 IP，
        // 缓存下来就会一直卡在旧的内网地址上。
        var tailscale = TailscaleIPv4Address();
        if (tailscale is not null)
        {
            return tailscale;
        }

        lock (CacheGate)
        {
            if (hasCachedLanAddress)
            {
                return cachedLanAddress;
            }
        }

        var address = LookUpLanIPv4Address();
        lock (CacheGate)
        {
            cachedLanAddress = address;
            hasCachedLanAddress = true;
        }
        return address;
    }

    private static string? TailscaleIPv4Address()
    {
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up)
            {
                continue;
            }

            var text = (nic.Description + " " + nic.Name).ToLowerInvariant();
            if (!text.Contains("tailscale"))
            {
                continue;
            }

            // Npcap/WFP/QoS 这些过滤层名字里也带 Tailscale，取属性会抛异常，先排掉。
            if (text.Contains("npcap") || text.Contains("wfp") || text.Contains("qos"))
            {
                continue;
            }

            try
            {
                foreach (var addr in nic.GetIPProperties().UnicastAddresses)
                {
                    var ip = addr.Address.ToString();
                    if (addr.Address.AddressFamily == AddressFamily.InterNetwork && ip.StartsWith("100.", StringComparison.Ordinal))
                    {
                        return ip;
                    }
                }
            }
            catch
            {
                // 单个网卡读不到属性就跳过，不影响其它网卡。
            }
        }
        return null;
    }

    private static string? LookUpLanIPv4Address()
    {
        var interfaces = NetworkInterface.GetAllNetworkInterfaces()
            .Where(item =>
                item.OperationalStatus == OperationalStatus.Up &&
                item.NetworkInterfaceType != NetworkInterfaceType.Loopback &&
                item.NetworkInterfaceType != NetworkInterfaceType.Tunnel)
            .ToArray();

        return FindAddress(interfaces, preferPhysical: true) ??
            FindAddress(interfaces, preferPhysical: false);
    }

    private static string? FindAddress(NetworkInterface[] interfaces, bool preferPhysical)
    {
        foreach (var networkInterface in interfaces)
        {
            if (preferPhysical &&
                networkInterface.NetworkInterfaceType is not NetworkInterfaceType.Ethernet and not NetworkInterfaceType.Wireless80211)
            {
                continue;
            }

            var address = networkInterface.GetIPProperties()
                .UnicastAddresses
                .Select(item => item.Address)
                .FirstOrDefault(address =>
                    address.AddressFamily == AddressFamily.InterNetwork &&
                    !IPAddress.IsLoopback(address) &&
                    !address.ToString().StartsWith("169.254.", StringComparison.Ordinal));

            if (address is not null)
            {
                return address.ToString();
            }
        }

        return null;
    }
}
