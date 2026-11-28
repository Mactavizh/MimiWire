using System.Net;
using System.Net.Sockets;
using MimiWire.Core.Protocol;

namespace MimiWire.Core.Transport;

internal sealed class LanSplitTransport(TcpClient tcp) : MediaTransport(tcp)
{
    private readonly IPAddress _phoneIp = ((IPEndPoint)tcp.Client.RemoteEndPoint!).Address;
    private Socket? _udp;
    protected override Socket? DatagramSocket => _udp;
    internal override FrameLink KeepaliveLink => FrameLink.Datagram;

    internal static async Task<LanSplitTransport> ConnectAsync(string host, int tcpPort, CancellationToken ct)
    {
        var tcp = new TcpClient { NoDelay = true, SendBufferSize = 32768 };
        try
        {
            await tcp.ConnectAsync(host, tcpPort, ct).ConfigureAwait(false);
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
            udp.Bind(new IPEndPoint(phone.AddressFamily == AddressFamily.InterNetwork ? IPAddress.Any :
                IPAddress.IPv6Any, 0));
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
