using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using MimiWire.Core.Native;

namespace MimiWire.Core.Protocol;

public enum FrameType : byte { ControlJson, AudioOpus, AudioPcm16, Ping, Pong }
public enum FrameLink { Stream, Datagram }
internal enum FrameResult { Accept, BadSize, InvalidFrame, BadTag, Old, Duplicate }
internal sealed record DecodedFrame(MwFrameHeader Header, byte[] Payload)
{
    internal FrameType Type => (FrameType)(Header.VerType & 15);
}

internal struct ReplayWindow
{
    internal const long MaxSequence = 0xFFFFFFFFFFFF;
    internal long High = -1;
    internal ulong Bitmap;

    public ReplayWindow() { }

    internal readonly FrameResult Preview(uint sequence, out long candidate)
    {
        if (High < 0)
        {
            candidate = sequence;
            return FrameResult.Accept;
        }
        int delta = unchecked((int)(sequence - (uint)High));
        candidate = High + delta;
        if (delta == int.MinValue || candidate is < 0 or > MaxSequence || delta <= -64)
            return FrameResult.Old;
        return delta <= 0 && (Bitmap & (1UL << -delta)) != 0 ? FrameResult.Duplicate : FrameResult.Accept;
    }

    internal void Commit(long candidate)
    {
        long delta = candidate - High;
        if (delta > 0)
        {
            Bitmap = (delta >= 64 ? 0 : Bitmap << (int)delta) | 1;
            High = candidate;
        }
        else
            Bitmap |= 1UL << (int)-delta;
    }
}

internal sealed class FrameCodec : IDisposable
{
    internal const int HeaderSize = 16;
    internal const int TagSize = 16;
    internal const int Overhead = HeaderSize + TagSize;
    internal const int StreamBudget = 4096;
    internal const int DatagramBudget = 1200;

    private readonly object _gate = new();
    private readonly AesGcm _tx;
    private readonly AesGcm _rx;
    private readonly byte[] _txSalt;
    private readonly byte[] _rxSalt;
    private readonly WireDirection _txDirection;
    private readonly WireDirection _rxDirection;
    private readonly long[] _next = new long[5];
    private readonly ReplayWindow[] _windows = [new(), new(), new(), new(), new()];
    private long _authFailures;
    private long _replays;

    internal FrameCodec(ReadOnlySpan<byte> keys, WireDirection sendDirection)
    {
        if (keys.Length != 72)
            throw new ArgumentException("Expected a 72-byte key schedule.", nameof(keys));
        _txDirection = sendDirection;
        _rxDirection = (WireDirection)(1 - (byte)sendDirection);
        int tx = 36 * (byte)_txDirection;
        int rx = 36 * (byte)_rxDirection;
        _tx = new AesGcm(keys.Slice(tx, 32), TagSize);
        _txSalt = keys.Slice(tx + 32, 4).ToArray();
        _rx = new AesGcm(keys.Slice(rx, 32), TagSize);
        _rxSalt = keys.Slice(rx + 32, 4).ToArray();
    }

    internal long AuthFailures => Interlocked.Read(ref _authFailures);
    internal long ReplaysDropped => Interlocked.Read(ref _replays);

    internal long Reserve(byte streamId)
    {
        lock (_gate)
        {
            if (_next[streamId] > ReplayWindow.MaxSequence)
                throw new CryptographicException("Session sequence space exhausted. Rekey required.");
            return _next[streamId]++;
        }
    }

    internal byte[] Encode(FrameType type, ReadOnlySpan<byte> payload, FrameLink link)
    {
        long sequence = Reserve(0);
        var header = new MwFrameHeader((byte)(0x10 | (byte)type), 0, 0, 0, (uint)sequence, 0,
            checked((ushort)payload.Length), 0);
        return Seal(header, payload, link, sequence);
    }

    internal byte[] Seal(in MwFrameHeader header, ReadOnlySpan<byte> payload, FrameLink link, long reserved)
    {
        if ((uint)reserved != header.Seq || reserved is < 0 or > ReplayWindow.MaxSequence ||
            Validate(header, payload, link, _txDirection) is not null ||
            (header.VerType == 0x10 && ValidateJson(payload.ToArray()) is not null))
            throw new InvalidDataException("Invalid outbound frame.");
        byte[] wire = new byte[Overhead + payload.Length];
        WriteHeader(wire, header);
        Span<byte> nonce = stackalloc byte[12];
        ProtocolCrypto.WriteNonce(nonce, _txSalt, _txDirection, header.StreamId, header.CfgEpoch,
            (ushort)(reserved >> 32), header.Seq);
        lock (_gate)
            _tx.Encrypt(nonce, payload, wire.AsSpan(HeaderSize, payload.Length), wire.AsSpan(wire.Length - TagSize),
                wire.AsSpan(0, HeaderSize));
        return wire;
    }

    internal FrameResult Open(ReadOnlySpan<byte> wire, FrameLink link, out DecodedFrame? frame)
    {
        frame = null;
        if (wire.Length < Overhead || wire.Length > Overhead + Budget(link))
            return FrameResult.BadSize;
        var header = ReadHeader(wire);
        if (wire.Length != Overhead + header.PayloadLen)
            return FrameResult.BadSize;
        if (header.StreamId >= _windows.Length)
            return FrameResult.InvalidFrame;

        lock (_gate)
        {
            ref ReplayWindow window = ref _windows[header.StreamId];
            FrameResult result = window.Preview(header.Seq, out long candidate);
            if (result != FrameResult.Accept)
            {
                Interlocked.Increment(ref _replays);
                return result;
            }
            Span<byte> nonce = stackalloc byte[12];
            ProtocolCrypto.WriteNonce(nonce, _rxSalt, _rxDirection, header.StreamId, header.CfgEpoch,
                (ushort)(candidate >> 32), header.Seq);
            var payload = new byte[header.PayloadLen];
            try
            {
                _rx.Decrypt(nonce, wire.Slice(HeaderSize, payload.Length), wire[^TagSize..], payload,
                    wire[..HeaderSize]);
            }
            catch (AuthenticationTagMismatchException)
            {
                Interlocked.Increment(ref _authFailures);
                return FrameResult.BadTag;
            }
            window.Commit(candidate);
            if (Validate(header, payload, link, _rxDirection) is not null ||
                (header.VerType == 0x10 && ValidateJson(payload) is not null))
                return FrameResult.InvalidFrame;
            frame = new(header, payload);
            return FrameResult.Accept;
        }
    }

    internal static int Budget(FrameLink link) => link == FrameLink.Stream ? StreamBudget : DatagramBudget;

    internal static MwFrameHeader ReadHeader(ReadOnlySpan<byte> src) =>
        new(src[0], src[1], src[2], src[3], BinaryPrimitives.ReadUInt32LittleEndian(src[4..]),
            BinaryPrimitives.ReadUInt32LittleEndian(src[8..]), BinaryPrimitives.ReadUInt16LittleEndian(src[12..]),
            BinaryPrimitives.ReadUInt16LittleEndian(src[14..]));

    internal static void WriteHeader(Span<byte> dst, in MwFrameHeader h)
    {
        dst[0] = h.VerType;
        dst[1] = h.Flags;
        dst[2] = h.StreamId;
        dst[3] = h.CfgEpoch;
        BinaryPrimitives.WriteUInt32LittleEndian(dst[4..], h.Seq);
        BinaryPrimitives.WriteUInt32LittleEndian(dst[8..], h.TsSamples);
        BinaryPrimitives.WriteUInt16LittleEndian(dst[12..], h.PayloadLen);
        BinaryPrimitives.WriteUInt16LittleEndian(dst[14..], h.Aux);
    }

    internal static string? Validate(in MwFrameHeader h, ReadOnlySpan<byte> payload, FrameLink link,
        WireDirection direction)
    {
        int type = h.VerType - 0x10;
        if (type is < 0 or > 4) return "ver_type";
        if (h.PayloadLen > Budget(link)) return "link_limit";
        if (h.PayloadLen != payload.Length) return "payload_size";
        bool red = (h.Flags & 1) != 0;
        if ((h.Flags & 0xf0) != 0 || (type != 1 && red)) return "flags";
        if (type is 0 or 3 or 4)
        {
            if (h.StreamId != 0 || h.Flags != 0 || h.CfgEpoch != 0 || h.TsSamples != 0 || h.Aux != 0)
                return "control_fields";
            if ((type == 3 && payload.Length != 8) || (type == 4 && payload.Length != 16)) return "keepalive_size";
            return null;
        }
        if (h.StreamId is < 1 or > 4 || (h.StreamId % 2 == 0) != (direction == WireDirection.PcToPhone))
            return "stream_id";
        if (type == 2)
        {
            if (h.Aux == 0 || payload.Length != h.Aux * 4) return "pcm_size";
            return link == FrameLink.Datagram && h.Aux > 240 ? "pcm_chunk" : null;
        }
        if (payload.IsEmpty) return "empty_opus";
        if (!red) return h.Aux != 0 ? "opus_aux" : null;
        if (h.Aux == 0 || h.Aux >= payload.Length) return "red_primary";
        int offset = h.Aux;
        int count = payload[offset++];
        if (count is < 1 or > 2) return "red_count";
        for (int i = 0; i < count; i++)
        {
            if (payload.Length - offset < 2) return "red_length";
            int size = BinaryPrimitives.ReadUInt16LittleEndian(payload[offset..]);
            offset += 2;
            if (size == 0 || size > payload.Length - offset) return "red_length";
            offset += size;
        }
        return offset == payload.Length ? null : "red_trailing";
    }

    private static string? ValidateJson(ReadOnlyMemory<byte> payload)
    {
        try
        {
            using var doc = JsonDocument.Parse(payload);
            var json = doc.RootElement;
            return json.ValueKind == JsonValueKind.Object &&
                json.TryGetProperty("v", out var version) && version.ValueKind == JsonValueKind.Number &&
                version.TryGetInt32(out int v) && v == 1 &&
                json.TryGetProperty("op", out var op) && op.ValueKind == JsonValueKind.String ? null : "control_json";
        }
        catch (JsonException) { return "control_json"; }
    }

    internal void SeedReplay(byte streamId, long high, ulong bitmap) =>
        _windows[streamId] = new ReplayWindow { High = high, Bitmap = bitmap };

    public void Dispose()
    {
        _tx.Dispose();
        _rx.Dispose();
    }
}

internal sealed class StreamFrameReader
{
    private readonly byte[] _buffer = new byte[FrameCodec.StreamBudget + FrameCodec.Overhead + 2];
    private int _used;
    private int _length;
    private bool _validated;

    internal void Feed(ReadOnlySpan<byte> chunk, Action<byte[]> receive)
    {
        while (!chunk.IsEmpty)
        {
            int until = _length == 0 ? 2 : !_validated ? 2 + FrameCodec.HeaderSize : 2 + _length;
            int take = Math.Min(chunk.Length, until - _used);
            chunk[..take].CopyTo(_buffer.AsSpan(_used));
            _used += take;
            chunk = chunk[take..];
            if (_used != until)
                continue;
            if (_length == 0)
            {
                _length = BinaryPrimitives.ReadUInt16LittleEndian(_buffer);
                if (_length is < FrameCodec.Overhead or > FrameCodec.Overhead + FrameCodec.StreamBudget)
                    throw new InvalidDataException("bad_prefix");
            }
            else if (!_validated)
            {
                if (_length != FrameCodec.ReadHeader(_buffer.AsSpan(2)).PayloadLen + FrameCodec.Overhead)
                    throw new InvalidDataException("length_mismatch");
                _validated = true;
            }
            else
            {
                byte[] frame = _buffer.AsSpan(2, _length).ToArray();
                _length = _used = 0;
                _validated = false;
                receive(frame);
            }
        }
    }

    internal void Complete()
    {
        if (_used != 0)
            throw new InvalidDataException("truncated");
    }
}
