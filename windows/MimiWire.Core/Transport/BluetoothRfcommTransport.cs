using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using MimiWire.Core.Protocol;

namespace MimiWire.Core.Transport;

public sealed record BluetoothDeviceInfo(string Address, string Name, bool Connected, bool Authenticated);

internal sealed class BluetoothRfcommTransport(BluetoothRfcommStream stream) : MediaTransport(stream, stream, 60_000)
{
    private static readonly Guid ServiceUuid = new("7b5c9f10-4d3a-4e82-9a1b-6c8f3e2d1a09");
    private const int ErrorNoMoreItems = 259;
    private const int BluetoothMaxNameSize = 248;

    internal static bool TryParseAddress(string text, out ulong address)
    {
        address = 0;
        ReadOnlySpan<char> value = text.AsSpan().Trim();
        if (value.Contains('\0'))
            return false;
        if (value.Length == 12)
            return ulong.TryParse(value, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out address);
        if (value.Length != 17 || value[2] is not (':' or '-'))
            return false;

        char separator = value[2];
        ulong parsed = 0;
        for (int i = 0; i < value.Length; i += 3)
        {
            if ((i != 0 && value[i - 1] != separator) ||
                !byte.TryParse(value.Slice(i, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out byte octet))
                return false;
            parsed = (parsed << 8) | octet;
        }
        address = parsed;
        return true;
    }

    internal static string FormatAddress(ulong address) => string.Create(CultureInfo.InvariantCulture,
        $"{(byte)(address >> 40):X2}:{(byte)(address >> 32):X2}:{(byte)(address >> 24):X2}:" +
        $"{(byte)(address >> 16):X2}:{(byte)(address >> 8):X2}:{(byte)address:X2}");

    internal static Task<IReadOnlyList<BluetoothDeviceInfo>> ListPairedDevicesAsync(CancellationToken ct = default) =>
        Task.Run(() => ListPairedDevices(ct), ct);

    private static unsafe IReadOnlyList<BluetoothDeviceInfo> ListPairedDevices(CancellationToken ct)
    {
        var search = new BluetoothDeviceSearchParams
        {
            Size = sizeof(BluetoothDeviceSearchParams),
            ReturnAuthenticated = 1, ReturnRemembered = 1, ReturnConnected = 1, IssueInquiry = 0
        };
        var info = new NativeDeviceInfo { Size = sizeof(NativeDeviceInfo) };
        ct.ThrowIfCancellationRequested();
        nint find = BluetoothFindFirstDevice(&search, &info);
        int error = Marshal.GetLastPInvokeError();
        if (find == 0)
        {
            ct.ThrowIfCancellationRequested();
            return error == ErrorNoMoreItems ? [] : throw new Win32Exception(error);
        }

        try
        {
            var devices = new List<BluetoothDeviceInfo>();
            do
            {
                ct.ThrowIfCancellationRequested();
                var name = new ReadOnlySpan<char>(info.Name, BluetoothMaxNameSize);
                int end = name.IndexOf('\0');
                devices.Add(new BluetoothDeviceInfo(FormatAddress(info.Address), (end < 0 ? name : name[..end]).ToString(),
                    info.Connected != 0, info.Authenticated != 0));
            } while (BluetoothFindNextDevice(find, &info));
            error = Marshal.GetLastPInvokeError();
            ct.ThrowIfCancellationRequested();
            if (error != ErrorNoMoreItems)
                throw new Win32Exception(error);
            return devices.AsReadOnly();
        }
        finally
        {
            _ = BluetoothFindDeviceClose(find);
        }
    }

    internal static async Task<BluetoothRfcommTransport> ConnectAsync(string address, CancellationToken ct)
    {
        if (!TryParseAddress(address, out ulong parsed))
            throw new ArgumentException("Invalid Bluetooth MAC address.", nameof(address));
        var stream = await Task.Run(() => BluetoothRfcommStream.Connect(parsed, ServiceUuid, ct), ct).ConfigureAwait(false);
        if (ct.IsCancellationRequested)
        {
            stream.Dispose();
            ct.ThrowIfCancellationRequested();
        }
        return new BluetoothRfcommTransport(stream);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BluetoothDeviceSearchParams
    {
        public int Size;
        public int ReturnAuthenticated;
        public int ReturnRemembered;
        public int ReturnUnknown;
        public int ReturnConnected;
        public int IssueInquiry;
        public byte TimeoutMultiplier;
        public nint Radio;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct NativeDeviceInfo
    {
        public int Size;
        public ulong Address;
        public uint ClassOfDevice;
        public int Connected;
        public int Remembered;
        public int Authenticated;
        // SYSTEMTIME consists of eight WORDs.
        public fixed ushort LastSeen[8];
        public fixed ushort LastUsed[8];
        public fixed char Name[BluetoothMaxNameSize];
    }

    [DllImport("BluetoothAPIs.dll", ExactSpelling = true, SetLastError = true)]
    private static extern unsafe nint BluetoothFindFirstDevice(BluetoothDeviceSearchParams* search, NativeDeviceInfo* info);

    [DllImport("BluetoothAPIs.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool BluetoothFindNextDevice(nint find, NativeDeviceInfo* info);

    [DllImport("BluetoothAPIs.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BluetoothFindDeviceClose(nint find);
}

internal sealed class BluetoothRfcommStream(SafeHandle socket) : Stream
{
    private const int AfBth = 32;
    private const int SockStream = 1;
    private const int BthProtoRfcomm = 3;
    private const int WsaWouldBlock = 10035;
    private const int SocketError = -1;
    private const uint Fionbio = 0x8004667E;
    private const int SolSocket = 0xffff;
    private const int SoError = 0x1007;
    private int _disposed;

    public override bool CanRead => Volatile.Read(ref _disposed) == 0;
    public override bool CanWrite => CanRead;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Flush() => CheckOpen(CancellationToken.None);

    internal static unsafe BluetoothRfcommStream Connect(ulong address, Guid serviceUuid, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var socket = WinsockHandle.Open();
        var stream = new BluetoothRfcommStream(socket);
        try
        {
            uint enabled = 1;
            if (ioctlsocket(socket, Fionbio, &enabled) == SocketError)
                throw Error("ioctlsocket(FIONBIO)", Marshal.GetLastPInvokeError());

            // Poll the pending connect before handing off the socket. Cancellation closes it on this worker.
            var endpoint = new SockaddrBth { AddressFamily = AfBth, BtAddr = address, ServiceClassId = serviceUuid };
            ct.ThrowIfCancellationRequested();
            if (connect(socket, &endpoint, sizeof(SockaddrBth)) == SocketError)
            {
                int error = Marshal.GetLastPInvokeError();
                if (error != WsaWouldBlock)
                    throw Error("connect(AF_BTH/SDP)", error);

                while (!stream.WaitForSocket(writing: true, ct, connecting: true)) { }
                int length = sizeof(int);
                if (getsockopt(socket, SolSocket, SoError, &error, &length) == SocketError)
                    throw Error("getsockopt(SO_ERROR)", Marshal.GetLastPInvokeError());
                if (error != 0)
                    throw Error("connect(AF_BTH/SDP)", error);
            }
            ct.ThrowIfCancellationRequested();
            return stream;
        }
        catch
        {
            stream.Dispose();
            ct.ThrowIfCancellationRequested();
            throw;
        }
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ValidateBufferArguments(buffer, offset, count);
        return Read(buffer.AsSpan(offset, count));
    }

    public override int Read(Span<byte> buffer) => ReadCore(buffer, CancellationToken.None);

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        ValidateBufferArguments(buffer, offset, count);
        return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return ValueTask.FromCanceled<int>(cancellationToken);
        int count = ReceiveAvailable(buffer.Span, cancellationToken);
        return count != SocketError ? ValueTask.FromResult(count) : new ValueTask<int>(Task.Run(() =>
        {
            WaitForSocket(writing: false, cancellationToken);
            return ReadCore(buffer.Span, cancellationToken);
        }, cancellationToken));
    }

    private int ReadCore(Span<byte> buffer, CancellationToken ct)
    {
        int count;
        while ((count = ReceiveAvailable(buffer, ct)) == SocketError)
            WaitForSocket(writing: false, ct);
        return count;
    }

    private unsafe int ReceiveAvailable(Span<byte> buffer, CancellationToken ct)
    {
        CheckOpen(ct);
        if (buffer.IsEmpty)
            return 0;
        fixed (byte* bytes = buffer)
        {
            int count = recv(socket, bytes, buffer.Length, 0);
            if (count != SocketError)
                return count;
            int error = Marshal.GetLastPInvokeError();
            if (error != WsaWouldBlock)
                throw Error("recv", error);
        }
        return SocketError;
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        ValidateBufferArguments(buffer, offset, count);
        Write(buffer.AsSpan(offset, count));
    }

    public override void Write(ReadOnlySpan<byte> buffer) => WriteCore(buffer, CancellationToken.None);

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        ValidateBufferArguments(buffer, offset, count);
        return WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return ValueTask.FromCanceled(cancellationToken);
        int sent = SendAvailable(buffer.Span, cancellationToken);
        return sent == buffer.Length ? ValueTask.CompletedTask : new ValueTask(Task.Run(() =>
        {
            WaitForSocket(writing: true, cancellationToken);
            WriteCore(buffer.Span[sent..], cancellationToken);
        }, cancellationToken));
    }

    internal bool TryWriteWithDeadline(ReadOnlySpan<byte> buffer, ulong deadlineUs, CancellationToken ct)
    {
        if (buffer.IsEmpty)
            return true;
        int sent = 0;
        while (sent == 0)
        {
            if (MonotonicClock.NowUs > deadlineUs)
                return false;
            sent = SendAvailable(buffer, ct);
            if (sent > 0)
                break;
            ulong now = MonotonicClock.NowUs;
            if (now >= deadlineUs)
                return false;
            ulong remainingUs = deadlineUs - now;
            WaitForSocket(writing: true, ct, connecting: false, maxWaitUs: Math.Min(remainingUs, 50_000UL));
        }
        if (sent < buffer.Length)
            WriteCore(buffer[sent..], ct);
        return true;
    }

    private void WriteCore(ReadOnlySpan<byte> buffer, CancellationToken ct)
    {
        while (true)
        {
            int sent = SendAvailable(buffer, ct);
            if (sent == buffer.Length)
                return;
            buffer = buffer[sent..];
            WaitForSocket(writing: true, ct);
        }
    }

    private unsafe int SendAvailable(ReadOnlySpan<byte> buffer, CancellationToken ct)
    {
        CheckOpen(ct);
        int sent = 0;
        fixed (byte* bytes = buffer)
        {
            while (sent < buffer.Length)
            {
                CheckOpen(ct);
                int count = send(socket, bytes + sent, buffer.Length - sent, 0);
                if (count == SocketError)
                {
                    int error = Marshal.GetLastPInvokeError();
                    if (error != WsaWouldBlock)
                        throw Error("send", error);
                    break;
                }
                if (count == 0)
                    throw new EndOfStreamException("Phone closed the Bluetooth link during send.");
                sent += count;
            }
        }
        return sent;
    }

    private unsafe bool WaitForSocket(bool writing, CancellationToken ct, bool connecting = false, ulong maxWaitUs = 50_000)
    {
        CheckOpen(ct);
        bool held = false;
        try
        {
            // select uses raw SOCKET values. Keep the handle alive only for this bounded poll.
            socket.DangerousAddRef(ref held);
            var ready = new FdSet { Count = 1 };
            ready.Sockets[0] = socket.DangerousGetHandle();
            FdSet failed = ready;
            ulong clamped = Math.Clamp(maxWaitUs, 1UL, 50_000UL);
            var timeout = new Timeval { Seconds = 0, Microseconds = (int)clamped };
            int result = select(0, writing ? null : &ready, writing ? &ready : null, connecting ? &failed : null, &timeout);
            int error = Marshal.GetLastPInvokeError();
            CheckOpen(ct);
            return result == SocketError ? throw Error("select", error) : result != 0;
        }
        finally
        {
            if (held)
                socket.DangerousRelease();
        }
    }

    private void CheckOpen(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
            socket.Dispose();
        base.Dispose(disposing);
    }

    private static IOException Error(string operation, int code)
    {
        var exception = new System.Net.Sockets.SocketException(code);
        return new IOException($"{operation} failed (Winsock {code}): {exception.Message}", exception);
    }

    private sealed class WinsockHandle : SafeHandle
    {
        private WinsockHandle(nint socket) : base(new nint(SocketError), ownsHandle: true) => SetHandle(socket);

        public override bool IsInvalid => handle == SocketError;

        internal static unsafe WinsockHandle Open()
        {
            // WSADATA is 408 bytes on x64.
            byte* data = stackalloc byte[408];
            int status = WSAStartup(0x0202, data);
            if (status != 0)
                throw Error("WSAStartup", status);
            nint socket = CreateSocket(AfBth, SockStream, BthProtoRfcomm);
            if (socket == SocketError)
            {
                int error = Marshal.GetLastPInvokeError();
                _ = WSACleanup();
                throw Error("socket(AF_BTH)", error);
            }
            return new WinsockHandle(socket);
        }

        protected override bool ReleaseHandle()
        {
            int result = closesocket(handle);
            _ = WSACleanup();
            return result == 0;
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct SockaddrBth
    {
        public ushort AddressFamily;
        public ulong BtAddr;
        public Guid ServiceClassId;
        public uint Port;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct FdSet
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

    [DllImport("ws2_32.dll")]
    private static extern unsafe int WSAStartup(ushort version, byte* data);

    [DllImport("ws2_32.dll")]
    private static extern int WSACleanup();

    [DllImport("ws2_32.dll", EntryPoint = "socket", SetLastError = true)]
    private static extern nint CreateSocket(int family, int type, int protocol);

    [DllImport("ws2_32.dll", SetLastError = true)]
    private static extern unsafe int connect(SafeHandle socket, SockaddrBth* address, int length);

    [DllImport("ws2_32.dll", SetLastError = true)]
    private static extern unsafe int getsockopt(SafeHandle socket, int level, int option, int* value, int* length);

    [DllImport("ws2_32.dll", SetLastError = true)]
    private static extern unsafe int ioctlsocket(SafeHandle socket, uint command, uint* value);

    [DllImport("ws2_32.dll", SetLastError = true)]
    private static extern unsafe int recv(SafeHandle socket, byte* buffer, int length, int flags);

    [DllImport("ws2_32.dll", SetLastError = true)]
    private static extern unsafe int send(SafeHandle socket, byte* buffer, int length, int flags);

    [DllImport("ws2_32.dll", SetLastError = true)]
    private static extern unsafe int select(int ignored, FdSet* read, FdSet* write, FdSet* error, Timeval* timeout);

    [DllImport("ws2_32.dll")]
    private static extern int closesocket(nint socket);
}
