using System.ComponentModel;
using System.Runtime.InteropServices;

internal sealed unsafe class BluetoothSocket : IDisposable
{
    private const int AfBth = 32;
    private const int SockStream = 1;
    private const int BthProtoRfcomm = 3;
    private const int WsaWouldBlock = 10035;
    private const int SocketError = -1;
    private const uint Fionbio = 0x8004667E;

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct SockaddrBth
    {
        public ushort AddressFamily;
        public ulong BtAddr;
        public Guid ServiceClassId;
        public uint Port;
    }

    // Winsock uses the count followed by an aligned SOCKET array.
    [StructLayout(LayoutKind.Sequential)]
    private struct FdSet
    {
        public uint Count;
        public fixed long Sockets[64];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Timeval
    {
        public int Seconds;
        public int Microseconds;
    }

    private readonly nint socket;

    public BluetoothSocket()
    {
        // WSADATA is 408 bytes on x64.
        byte* data = stackalloc byte[408];
        int status = WSAStartup(0x0202, data);
        if (status != 0)
            throw Error("WSAStartup", status);

        socket = CreateSocket(AfBth, SockStream, BthProtoRfcomm);
        if (socket == SocketError)
        {
            int error = WSAGetLastError();
            WSACleanup();
            throw Error("socket(AF_BTH)", error);
        }
    }

    public void Connect(ulong address, Guid serviceId)
    {
        var endpoint = new SockaddrBth { AddressFamily = AfBth, BtAddr = address, ServiceClassId = serviceId };
        if (connect(socket, &endpoint, sizeof(SockaddrBth)) == SocketError)
            throw Error("connect(AF_BTH/SDP)", WSAGetLastError());
    }

    public void EnableNonBlockingIo()
    {
        uint enabled = 1;
        if (ioctlsocket(socket, Fionbio, &enabled) == SocketError)
            throw Error("ioctlsocket(FIONBIO)", WSAGetLastError());
    }

    public bool ReadExactly(Span<byte> buffer, CancellationToken token, bool allowEof = false)
    {
        int offset = 0;
        fixed (byte* bytes = buffer)
        {
            while (offset < buffer.Length)
            {
                token.ThrowIfCancellationRequested();
                int count = recv(socket, bytes + offset, buffer.Length - offset, 0);
                if (count == 0)
                {
                    if (allowEof && offset == 0)
                        return false;
                    throw new EndOfStreamException("Peer closed mid-frame.");
                }
                if (count == SocketError)
                    WaitAfterWouldBlock("recv", writing: false);
                else
                    offset += count;
            }
        }
        return true;
    }

    public void WriteAll(ReadOnlySpan<byte> buffer, CancellationToken token)
    {
        int offset = 0;
        fixed (byte* bytes = buffer)
        {
            while (offset < buffer.Length)
            {
                token.ThrowIfCancellationRequested();
                int count = send(socket, bytes + offset, buffer.Length - offset, 0);
                if (count == 0)
                    throw new EndOfStreamException("Peer closed during send.");
                if (count == SocketError)
                    WaitAfterWouldBlock("send", writing: true);
                else
                    offset += count;
            }
        }
    }

    private void WaitAfterWouldBlock(string operation, bool writing)
    {
        int error = WSAGetLastError();
        if (error != WsaWouldBlock)
            throw Error(operation, error);

        var set = new FdSet { Count = 1 };
        set.Sockets[0] = socket;
        var timeout = new Timeval { Microseconds = 50_000 };
        if (select(0, writing ? null : &set, writing ? &set : null, null, &timeout) == SocketError)
            throw Error("select", WSAGetLastError());
    }

    private static Win32Exception Error(string operation, int code) =>
        new(code, $"{operation} failed (Winsock {code}): {new Win32Exception(code).Message}");

    public void Dispose()
    {
        closesocket(socket);
        WSACleanup();
    }

    [DllImport("ws2_32.dll")]
    private static extern int WSAStartup(ushort version, byte* data);

    [DllImport("ws2_32.dll")]
    private static extern int WSACleanup();

    [DllImport("ws2_32.dll")]
    private static extern int WSAGetLastError();

    [DllImport("ws2_32.dll", EntryPoint = "socket")]
    private static extern nint CreateSocket(int family, int type, int protocol);

    [DllImport("ws2_32.dll")]
    private static extern int connect(nint socket, SockaddrBth* address, int length);

    [DllImport("ws2_32.dll")]
    private static extern int ioctlsocket(nint socket, uint command, uint* value);

    [DllImport("ws2_32.dll")]
    private static extern int recv(nint socket, byte* buffer, int length, int flags);

    [DllImport("ws2_32.dll")]
    private static extern int send(nint socket, byte* buffer, int length, int flags);

    [DllImport("ws2_32.dll")]
    private static extern int select(int ignored, FdSet* read, FdSet* write, FdSet* error, Timeval* timeout);

    [DllImport("ws2_32.dll")]
    private static extern int closesocket(nint socket);
}
