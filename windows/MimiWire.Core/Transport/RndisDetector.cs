using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace MimiWire.Core.Transport;

public sealed record RndisAdapterInfo(
    string AdapterName,
    string Description,
    string LocalIp,
    string? PhoneGatewayIp,
    bool HasDefaultGateway,
    bool MayHijackDefaultRoute,
    string? RouteWarning);

internal sealed record AdapterSnapshot(
    string Name,
    string Description,
    OperationalStatus Status,
    NetworkInterfaceType InterfaceType,
    IReadOnlyList<IPAddress> UnicastAddresses,
    IReadOnlyList<IPAddress> GatewayAddresses,
    uint? DefaultRouteMetric,
    bool IsBestRoute);

public static partial class RndisDetector
{
    private static readonly string[] UsbNames =
        ["Remote NDIS", "RNDIS", "USB Ethernet", "USB NCM", "CDC NCM", "Android"];
    private static readonly string[] VirtualNames =
        ["Hyper-V", "VMware", "VirtualBox", "TAP-Windows", "Tailscale", "WireGuard", "ZeroTier", "WSL"];
    private const string Warning =
        "检测到 USB 网络共享可能接管电脑默认上网路由（消耗手机流量）；建议优先使用 USB ADB，或在网络适配器属性中调高该网卡跃点数。";

    public static Task<IReadOnlyList<RndisAdapterInfo>> DetectAsync(CancellationToken ct = default) =>
        Task.Run(() =>
        {
            var metrics = ReadDefaultRouteMetrics(ct);
            uint? cloudflareRoute = BestRouteIndex(0x01010101);
            uint? googleRoute = BestRouteIndex(0x08080808);
            var snapshots = new List<AdapterSnapshot>();
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                ct.ThrowIfCancellationRequested();
                if (adapter.OperationalStatus != OperationalStatus.Up || !adapter.Supports(NetworkInterfaceComponent.IPv4))
                    continue;
                var properties = adapter.GetIPProperties();
                uint index = (uint)properties.GetIPv4Properties().Index;
                snapshots.Add(new AdapterSnapshot(adapter.Name, adapter.Description, adapter.OperationalStatus,
                    adapter.NetworkInterfaceType, properties.UnicastAddresses.Select(entry => entry.Address).ToArray(),
                    properties.GatewayAddresses.Select(entry => entry.Address).ToArray(),
                    metrics.TryGetValue(index, out uint metric) ? metric : null,
                    index == cloudflareRoute || index == googleRoute));
            }
            ct.ThrowIfCancellationRequested();
            return Analyze(snapshots);
        }, ct);

    internal static volatile bool AllowLoopbackForTesting;

    internal static string? ResolveRndisAddress(string host)
    {
        IPAddress[] addresses;
        if (IPAddress.TryParse(host, out IPAddress? parsed))
            addresses = [parsed];
        else
        {
            try { addresses = Dns.GetHostAddresses(host); }
            catch { return null; }
        }
        var rndisIndices = new HashSet<uint>();
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != OperationalStatus.Up || !adapter.Supports(NetworkInterfaceComponent.IPv4))
                continue;
            var props = adapter.GetIPProperties();
            var snapshot = new AdapterSnapshot(adapter.Name, adapter.Description, adapter.OperationalStatus,
                adapter.NetworkInterfaceType, props.UnicastAddresses.Select(e => e.Address).ToArray(),
                Array.Empty<IPAddress>(), null, false);
            if (RndisLocalIp(snapshot) is not null)
                rndisIndices.Add((uint)props.GetIPv4Properties().Index);
        }
        Span<byte> bytes = stackalloc byte[4];
        foreach (var raw in addresses)
        {
            IPAddress ip = raw.IsIPv4MappedToIPv6 ? raw.MapToIPv4() : raw;
            if (AllowLoopbackForTesting && IPAddress.IsLoopback(ip))
                return ip.ToString();
            if (ip.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(ip))
                continue;
            ip.TryWriteBytes(bytes, out _);
            uint dest = BitConverter.ToUInt32(bytes);
            if (BestRouteIndex(dest) is uint iface && rndisIndices.Contains(iface))
                return ip.ToString();
        }
        return null;
    }

    internal static bool IsRndisLocalAddress(IPAddress address)
    {
        IPAddress ip = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        if (AllowLoopbackForTesting && IPAddress.IsLoopback(ip))
            return true;
        if (ip.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(ip))
            return false;
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != OperationalStatus.Up || !adapter.Supports(NetworkInterfaceComponent.IPv4))
                continue;
            var snapshot = new AdapterSnapshot(adapter.Name, adapter.Description, adapter.OperationalStatus,
                adapter.NetworkInterfaceType, adapter.GetIPProperties().UnicastAddresses.Select(e => e.Address).ToArray(),
                Array.Empty<IPAddress>(), null, false);
            if (RndisLocalIp(snapshot) is not null &&
                snapshot.UnicastAddresses.Any(u => u.AddressFamily == AddressFamily.InterNetwork && u.Equals(ip)))
                return true;
        }
        return false;
    }

    internal static IReadOnlyList<RndisAdapterInfo> Analyze(IReadOnlyList<AdapterSnapshot> snapshots)
    {
        var candidates = new List<(AdapterSnapshot Adapter, IPAddress LocalIp, IPAddress? Gateway)>();
        uint? bestOtherMetric = null;
        foreach (var adapter in snapshots)
        {
            if (adapter.Status != OperationalStatus.Up)
                continue;
            var gateway = adapter.GatewayAddresses.FirstOrDefault(ip =>
                ip.AddressFamily == AddressFamily.InterNetwork && !ip.Equals(IPAddress.Any));
            var localIp = RndisLocalIp(adapter);
            if (localIp is not null)
                candidates.Add((adapter, localIp, gateway));
            else if (gateway is not null && adapter.DefaultRouteMetric is uint metric &&
                (bestOtherMetric is null || metric < bestOtherMetric))
                bestOtherMetric = metric;
        }

        var adapters = new List<RndisAdapterInfo>(candidates.Count);
        foreach (var (adapter, localIp, gateway) in candidates)
        {
            bool lowerAlternative = bestOtherMetric < adapter.DefaultRouteMetric;
            bool risk = gateway is not null && (adapter.IsBestRoute || !lowerAlternative);
            adapters.Add(new RndisAdapterInfo(adapter.Name, adapter.Description, localIp.ToString(), gateway?.ToString(),
                gateway is not null, risk, risk ? Warning : null));
        }
        return adapters.AsReadOnly();
    }

    private static IPAddress? RndisLocalIp(AdapterSnapshot adapter)
    {
        if (adapter.InterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
            return null;
        bool Matches(string pattern) => adapter.Name.Contains(pattern, StringComparison.OrdinalIgnoreCase) ||
            adapter.Description.Contains(pattern, StringComparison.OrdinalIgnoreCase);
        if (VirtualNames.Any(Matches) || !UsbNames.Any(Matches))
            return null;
        return adapter.UnicastAddresses.FirstOrDefault(IsUsableLocalIp);
    }

    private static bool IsUsableLocalIp(IPAddress ip)
    {
        if (ip.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any))
            return false;
        Span<byte> bytes = stackalloc byte[4];
        ip.TryWriteBytes(bytes, out _);
        return bytes[0] != 169 || bytes[1] != 254;
    }

    private static uint? BestRouteIndex(uint destination) =>
        GetBestRoute(destination, 0, out var route) == 0 ? route.InterfaceIndex : null;

    private static unsafe Dictionary<uint, uint> ReadDefaultRouteMetrics(CancellationToken ct)
    {
        const uint insufficientBuffer = 122;
        var metrics = new Dictionary<uint, uint>();
        uint size = 0;
        void* buffer = null;
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                uint result = GetIpForwardTable(buffer, ref size, 0);
                if (result != insufficientBuffer)
                {
                    if (result != 0 || buffer == null)
                        return metrics;
                    break;
                }
                void* resized = NativeMemory.Realloc(buffer, size);
                buffer = resized;
            }
            uint count = *(uint*)buffer;
            var rows = (Ipv4Route*)((uint*)buffer + 1);
            for (uint i = 0; i < count; i++)
            {
                var route = rows[i];
                const uint invalidRoute = 2;
                if (route.Destination != 0 || route.Mask != 0 || route.Type == invalidRoute || route.Metric == uint.MaxValue)
                    continue;
                if (!metrics.TryGetValue(route.InterfaceIndex, out uint metric) || route.Metric < metric)
                    metrics[route.InterfaceIndex] = route.Metric;
            }
            return metrics;
        }
        finally { NativeMemory.Free(buffer); }
    }

    // MIB_IPFORWARDROW is 14 DWORDs. Metric1 includes the IPv4 interface metric on Windows 11.
    [StructLayout(LayoutKind.Explicit, Size = 56)]
    private struct Ipv4Route
    {
        [FieldOffset(0)] internal uint Destination;
        [FieldOffset(4)] internal uint Mask;
        [FieldOffset(16)] internal uint InterfaceIndex;
        [FieldOffset(20)] internal uint Type;
        [FieldOffset(36)] internal uint Metric;
    }

    [LibraryImport("iphlpapi.dll")]
    private static partial uint GetBestRoute(uint destination, uint source, out Ipv4Route route);

    [LibraryImport("iphlpapi.dll")]
    private static unsafe partial uint GetIpForwardTable(void* table, ref uint size, int order);
}
