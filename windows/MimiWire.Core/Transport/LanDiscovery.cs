using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;

namespace MimiWire.Core.Transport;

public sealed record DiscoveredDevice(Guid DeviceId, string DeviceName, string Host, int TcpPort, int UdpPort,
    IReadOnlyList<string> Capabilities)
{
    public bool IsPaired { get; internal init; }

    internal static string? SpecificName(string? name)
    {
        string? trimmed = name?.Trim();
        return string.IsNullOrEmpty(trimmed) || trimmed.Equals("MimiWire Android", StringComparison.OrdinalIgnoreCase)
            ? null : trimmed;
    }
}

internal static class LanDiscovery
{
    internal static async Task<IReadOnlyList<DiscoveredDevice>> DiscoverAsync(Guid clientId, CancellationToken ct,
        IReadOnlySet<IPAddress>? peers = null)
    {
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Any, 0)) { EnableBroadcast = true };
        byte[] probe = JsonSerializer.SerializeToUtf8Bytes(new
        {
            v = 1, op = "discover", client_id = clientId, client_name = Environment.MachineName
        });
        foreach (IPAddress address in peers ?? Broadcasts())
        {
            try { await udp.SendAsync(probe, new IPEndPoint(address, 49159), ct).ConfigureAwait(false); }
            catch (SocketException) { /* A network adapter can disappear during discovery. */ }
        }

        using var window = CancellationTokenSource.CreateLinkedTokenSource(ct);
        window.CancelAfter(TimeSpan.FromSeconds(2));
        var devices = new Dictionary<(Guid DeviceId, string? Host, int Port), DiscoveredDevice>();
        try
        {
            while (true)
            {
                var response = await udp.ReceiveAsync(window.Token).ConfigureAwait(false);
                if ((peers is null || peers.Contains(response.RemoteEndPoint.Address)) && TryParse(response, out var device))
                    devices[(device!.DeviceId, peers is null ? null : device.Host, peers is null ? 0 : device.TcpPort)] = device;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        return Array.AsReadOnly(devices.Values.ToArray());
    }

    private static IReadOnlySet<IPAddress> Broadcasts()
    {
        var addresses = new HashSet<IPAddress> { IPAddress.Broadcast };
        foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                continue;
            foreach (var ip in nic.GetIPProperties().UnicastAddresses)
            {
                if (ip.Address.AddressFamily != AddressFamily.InterNetwork || ip.PrefixLength >= 31)
                    continue;
                byte[] bytes = ip.Address.GetAddressBytes();
                byte[] mask = ip.IPv4Mask.GetAddressBytes();
                for (int i = 0; i < bytes.Length; i++)
                    bytes[i] |= (byte)~mask[i];
                addresses.Add(new IPAddress(bytes));
            }
        }
        return addresses;
    }

    private static bool TryParse(UdpReceiveResult response, out DiscoveredDevice? device)
    {
        device = null;
        if (response.Buffer.Length > 4096)
            return false;
        try
        {
            using var doc = JsonDocument.Parse(response.Buffer);
            var obj = doc.RootElement;
            if (obj.GetProperty("v").GetInt32() != 1 || obj.GetProperty("op").GetString() != "announce" ||
                !Guid.TryParse(obj.GetProperty("device_id").GetString(), out Guid id))
                return false;
            int tcp = obj.GetProperty("tcp_port").GetInt32();
            int udp = obj.GetProperty("udp_port").GetInt32();
            string? name = obj.TryGetProperty("device_name", out var deviceName) && deviceName.ValueKind == JsonValueKind.String
                ? deviceName.GetString() : null;
            if (tcp is < 1 or > 65535 || udp is < 1 or > 65535)
                return false;
            var capabilities = obj.GetProperty("capabilities").EnumerateArray()
                .Select(value => value.GetString() ?? "").ToArray();
            device = new DiscoveredDevice(id, name ?? "", response.RemoteEndPoint.Address.ToString(), tcp, udp,
                Array.AsReadOnly(capabilities));
            return true;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            return false;
        }
    }
}
