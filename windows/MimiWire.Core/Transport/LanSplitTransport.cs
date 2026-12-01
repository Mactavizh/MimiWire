using System.Net;
using System.Net.Sockets;
using MimiWire.Core.Protocol;

namespace MimiWire.Core.Transport;

internal sealed class LanSplitTransport(TcpClient tcp) : MediaTransport(tcp)
{
    private readonly IPAddress _phoneIp = ((IPEndPoint)tcp.Client.RemoteEndPoint!).Address;
    private readonly IPAddress _localIp = ((IPEndPoint)tcp.Client.LocalEndPoint!).Address;
    private Socket? _udp;
    protected override Socket? DatagramSocket => _udp;
    internal override FrameLink KeepaliveLink => FrameLink.Datagram;

    internal static async Task<LanSplitTransport> ConnectAsync(string host, int tcpPort, CancellationToken ct,
        bool requireRndis = false)
    {
        var tcp = new TcpClient { NoDelay = true, SendBufferSize = 32768 };
        try
        {
            await tcp.ConnectAsync(host, tcpPort, ct).ConfigureAwait(false);
            if (requireRndis)
            {
                var localIp = ((IPEndPoint)tcp.Client.LocalEndPoint!).Address;
                if (!RndisDetector.IsRndisLocalAddress(localIp))
                    throw new IOException("Selected host does not route over an active USB RNDIS adapter; use LAN Wi-Fi mode instead.");
            }
            return new LanSplitTransport(tcp);
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    internal override void OpenDatagram(ushort port)
    {
        IPAddress phone = _phoneIp.IsIPv4MappedToIPv6 ? _phoneIp.MapToIPv4() : _phoneIp;
        IPAddress local = _localIp.IsIPv4MappedToIPv6 ? _localIp.MapToIPv4() : _localIp;
        if (local.AddressFamily != phone.AddressFamily)
            local = phone.AddressFamily == AddressFamily.InterNetwork ? IPAddress.Any : IPAddress.IPv6Any;
        var udp = new Socket(phone.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            try
            {
                const SocketOptionName ipv6TrafficClass = (SocketOptionName)39;
                if (phone.AddressFamily == AddressFamily.InterNetwork)
                    udp.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.TypeOfService, 0xb8);
                else
                    udp.SetSocketOption(SocketOptionLevel.IPv6, ipv6TrafficClass, 0xb8);
            }
            catch (SocketException) { /* Traffic class is best effort on Windows. */ }
            udp.Bind(new IPEndPoint(local, 0));
            udp.Connect(new IPEndPoint(phone, port));
            _udp = udp;
        }
        catch
        {
            udp.Dispose();
            throw;
        }
    }
}
