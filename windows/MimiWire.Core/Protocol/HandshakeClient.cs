using System.Buffers.Binary;
using System.Security.Cryptography;

namespace MimiWire.Core.Protocol;

internal enum TransportMode : byte { StreamMultiplex, LanSplitUdp }

internal sealed class PairingException(string message) : IOException(message);

internal sealed record HandshakeResult(FrameCodec Codec, ushort ServerUdpPort, string PeerFingerprint);

internal static class HandshakeClient
{
    internal static async Task<HandshakeResult> ConnectAsync(Stream stream, ECDsa identity,
        TransportMode transport, PairingMode mode, string? pinnedFingerprint, ReadOnlyMemory<byte> qrToken,
        Func<string, CancellationToken, Task<bool>> confirmSas, CancellationToken ct)
    {
        if (qrToken.Length != (mode == PairingMode.Qr ? 16 : 0) ||
            (mode == PairingMode.PairedResume && pinnedFingerprint is null))
            throw new ArgumentException("Invalid pairing inputs.");
        if (mode == PairingMode.Qr && pinnedFingerprint is null)
            throw new PairingException("First-use QR pairing is disabled in v0.1 pending Phase 2 mutual-authentication handshake; use SAS pairing.");

        using var ephemeral = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        byte[] nonce = RandomNumberGenerator.GetBytes(32);
        byte[] ephemeralPoint = ProtocolCrypto.ExportPoint(ephemeral.ExportParameters(false));
        byte[] identityPoint = ProtocolCrypto.ExportPoint(identity.ExportParameters(false));
        byte[] clientHello = new byte[166 + qrToken.Length];
        clientHello[0] = clientHello[1] = 1;
        clientHello[2] = (byte)mode;
        clientHello[3] = (byte)transport;
        nonce.CopyTo(clientHello, 4);
        ephemeralPoint.CopyTo(clientHello, 36);
        identityPoint.CopyTo(clientHello, 101);
        qrToken.CopyTo(clientHello.AsMemory(166));
        await WriteMessageAsync(stream, clientHello, ct).ConfigureAwait(false);

        byte[] hello = await ReadMessageAsync(stream, 230, ct).ConfigureAwait(false);
        if (hello[0] != 2 || (hello[1] == 0 ? hello.Length != 230 : hello.Length != 2))
            throw new PairingException("Malformed phone handshake hello.");
        if (hello[1] != 0)
            throw new PairingException(hello[1] switch
            {
                1 => "The phone no longer recognizes this pairing.",
                2 => "The phone rejected the QR token.",
                3 => "The phone rejected protocol version 1.",
                4 => "The phone is busy.",
                _ => "The phone returned an unknown handshake error."
            });
        ushort udpPort = BinaryPrimitives.ReadUInt16LittleEndian(hello.AsSpan(228));
        if ((transport == TransportMode.StreamMultiplex) != (udpPort == 0))
            throw new PairingException("Invalid phone UDP port for the selected transport.");

        byte[] hash;
        string fingerprint;
        byte[] phoneIdentity = hello[99..164];
        try
        {
            hash = SHA256.HashData(ProtocolCrypto.Transcript(mode, nonce, ephemeralPoint, identityPoint,
                hello.AsSpan(2, 32), hello.AsSpan(34, 65), phoneIdentity, qrToken.Span));
            fingerprint = ProtocolCrypto.Fingerprint(phoneIdentity);
            if (!ProtocolCrypto.Verify(phoneIdentity, client: false, hash, hello.AsSpan(164, 64)) ||
                (pinnedFingerprint is not null && pinnedFingerprint != fingerprint))
                throw new CryptographicException("Unverified phone identity.");
        }
        catch (CryptographicException)
        {
            await WriteMessageAsync(stream, new byte[] { 3, 2 }, ct).ConfigureAwait(false);
            throw new PairingException("The phone's identity signature or pinned fingerprint could not be verified.");
        }

        if (mode == PairingMode.Sas &&
            !await confirmSas(ProtocolCrypto.SasCode(hash), ct).ConfigureAwait(false))
        {
            await WriteMessageAsync(stream, new byte[] { 3, 1 }, ct).ConfigureAwait(false);
            throw new PairingException("SAS pairing was declined.");
        }

        byte[] finish = new byte[66];
        finish[0] = 3;
        ProtocolCrypto.Sign(identity, client: true, hash).CopyTo(finish, 2);
        await WriteMessageAsync(stream, finish, ct).ConfigureAwait(false);
        byte[] ready = await ReadMessageAsync(stream, 2, ct).ConfigureAwait(false);
        if (ready[0] != 4 || ready[1] != 0)
            throw new PairingException("The phone did not accept the pairing.");

        byte[] secret = ProtocolCrypto.DeriveSharedSecret(ephemeral, hello.AsSpan(34, 65));
        byte[]? keys = null;
        try
        {
            keys = ProtocolCrypto.KeySchedule(secret, hash);
            return new HandshakeResult(new FrameCodec(keys, WireDirection.PcToPhone), udpPort, fingerprint);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
            if (keys is not null)
                CryptographicOperations.ZeroMemory(keys);
        }
    }

    internal static async Task<byte[]> ReadMessageAsync(Stream stream, int max, CancellationToken ct)
    {
        var prefix = new byte[2];
        await stream.ReadExactlyAsync(prefix, ct).ConfigureAwait(false);
        int length = BinaryPrimitives.ReadUInt16LittleEndian(prefix);
        if (length < 2 || length > max)
            throw new PairingException("Invalid handshake message length.");
        var message = new byte[length];
        await stream.ReadExactlyAsync(message, ct).ConfigureAwait(false);
        return message;
    }

    internal static Task WriteMessageAsync(Stream stream, ReadOnlyMemory<byte> body, CancellationToken ct)
    {
        var message = new byte[body.Length + 2];
        BinaryPrimitives.WriteUInt16LittleEndian(message, checked((ushort)body.Length));
        body.CopyTo(message.AsMemory(2));
        return stream.WriteAsync(message, ct).AsTask();
    }
}
