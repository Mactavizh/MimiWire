using System.Buffers.Binary;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace MimiWire.Core.Protocol;

internal enum PairingFailure { Other, InvalidPairing, PhoneDeclined, PcDeclined, QrExpired, Busy, Incompatible }

internal sealed class PairingException(string message, PairingFailure reason = PairingFailure.Other) : IOException(message)
{
    internal PairingFailure Reason { get; } = reason;
}

internal sealed class SasConnectionClosedException(Exception inner)
    : EndOfStreamException("The phone closed the link while the PC was confirming the pairing code.", inner);

internal sealed record HandshakeResult(FrameCodec Codec, ushort ServerUdpPort, string PeerFingerprint);

internal static class HandshakeClient
{
    internal static async Task<HandshakeResult> ConnectAsync(Stream stream, ECDsa identity,
        TransportMode transport, PairingMode mode, string? pinnedFingerprint, ReadOnlyMemory<byte> qrSecret,
        Func<string, CancellationToken, Task<bool>> confirmSas, CancellationToken ct)
    {
        if (qrSecret.Length != (mode == PairingMode.Qr ? 32 : 0) ||
            (mode == PairingMode.PairedResume && pinnedFingerprint is null))
            throw new ArgumentException("Invalid pairing inputs.");

        using var ephemeral = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        byte[] nonce = RandomNumberGenerator.GetBytes(32);
        byte[] ephemeralPoint = ProtocolCrypto.ExportPoint(ephemeral.ExportParameters(false));
        byte[] identityPoint = ProtocolCrypto.ExportPoint(identity.ExportParameters(false));
        byte[] commit = new byte[36];
        commit[0] = 1;
        commit[1] = 2;
        commit[2] = (byte)mode;
        commit[3] = (byte)transport;
        ProtocolCrypto.ClientCommit(mode, transport, nonce, ephemeralPoint, identityPoint).CopyTo(commit, 4);
        await WriteMessageAsync(stream, commit, ct).ConfigureAwait(false);

        byte[] hello = await ReadReplyAsync(stream, 2, 166, ct).ConfigureAwait(false);
        if (hello[1] != 0)
            throw new PairingException(hello[1] switch
            {
                3 => "The phone rejected protocol version 2.",
                4 => "The phone is busy.",
                _ => "The phone returned an unknown handshake error."
            }, hello[1] switch { 3 => PairingFailure.Incompatible, 4 => PairingFailure.Busy, _ => PairingFailure.Other });
        ushort udpPort = BinaryPrimitives.ReadUInt16LittleEndian(hello.AsSpan(164));
        if ((transport == TransportMode.StreamMultiplex) != (udpPort == 0))
            throw new PairingException("Invalid phone UDP port for the selected transport.");

        byte[] phoneEphemeral = hello[34..99];
        byte[] phoneIdentity = hello[99..164];
        string fingerprint;
        try
        {
            _ = ProtocolCrypto.ImportPoint(phoneEphemeral);
            fingerprint = ProtocolCrypto.Fingerprint(phoneIdentity);
        }
        catch (CryptographicException)
        {
            throw new PairingException("Invalid P-256 point in phone hello.");
        }

        byte[] reveal = new byte[163];
        reveal[0] = 3;
        nonce.CopyTo(reveal, 1);
        ephemeralPoint.CopyTo(reveal, 33);
        identityPoint.CopyTo(reveal, 98);
        await WriteMessageAsync(stream, reveal, ct).ConfigureAwait(false);
        byte[] auth = await ReadReplyAsync(stream, 4, 66, ct).ConfigureAwait(false);
        if (auth[1] != 0)
            throw new PairingException(auth[1] switch
            {
                1 => "The phone no longer recognizes this pairing.",
                2 => "The phone has no matching, active QR offer.",
                5 => "The phone rejected the commitment opening.",
                _ => "The phone returned an unknown handshake error."
            }, auth[1] switch { 1 => PairingFailure.InvalidPairing, 2 => PairingFailure.QrExpired, _ => PairingFailure.Other });

        byte[] transcript = ProtocolCrypto.Transcript(mode, transport, udpPort, nonce, ephemeralPoint, identityPoint,
            hello.AsSpan(2, 32), phoneEphemeral, phoneIdentity, qrSecret.Span);
        byte[] hash;
        try { hash = SHA256.HashData(transcript); }
        finally { CryptographicOperations.ZeroMemory(transcript); }
        try
        {
            if (!ProtocolCrypto.Verify(phoneIdentity, client: false, hash, auth.AsSpan(2)) ||
                (mode == PairingMode.PairedResume && pinnedFingerprint != fingerprint))
                throw new CryptographicException("Unverified phone identity.");
        }
        catch (CryptographicException)
        {
            await WriteMessageAsync(stream, new byte[] { 5, 2 }, ct).ConfigureAwait(false);
            throw new PairingException("The phone's identity signature or pinned fingerprint could not be verified.", PairingFailure.InvalidPairing);
        }

        byte[] finish = new byte[66];
        finish[0] = 5;
        ProtocolCrypto.Sign(identity, client: true, hash).CopyTo(finish, 2);
        byte[] ready;
        if (mode == PairingMode.Sas)
            ready = await FinishSasAsync(stream, finish, ProtocolCrypto.SasCode(hash), confirmSas, ct).ConfigureAwait(false);
        else
        {
            await WriteMessageAsync(stream, finish, ct).ConfigureAwait(false);
            ready = await ReadReplyAsync(stream, 6, 2, ct).ConfigureAwait(false);
        }
        if (ready[1] != 0)
            throw new PairingException(ready[1] switch
            {
                1 => "The phone rejected the PC's signature.",
                2 => "SAS pairing was declined on the phone.",
                3 => "The phone's QR offer expired or was replaced.",
                _ => "The phone returned an unknown pairing decision."
            }, ready[1] switch
            {
                1 => PairingFailure.InvalidPairing, 2 => PairingFailure.PhoneDeclined,
                3 => PairingFailure.QrExpired, _ => PairingFailure.Other
            });

        byte[] secret = ProtocolCrypto.DeriveSharedSecret(ephemeral, phoneEphemeral);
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

    private static async Task<byte[]> FinishSasAsync(Stream stream, byte[] finish, string code,
        Func<string, CancellationToken, Task<bool>> confirmSas, CancellationToken ct)
    {
        using var pending = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task<bool> confirmation = confirmSas(code, pending.Token);
        // The same read detects EOF during local confirmation and receives READY after FINISH.
        Task<byte[]> ready = ReadReplyAsync(stream, 6, 2, pending.Token);
        try
        {
            if (await Task.WhenAny(confirmation, ready).ConfigureAwait(false) == ready)
            {
                // Before FINISH, the phone can reject by closing the connection without a READY status.
                try { await ready.ConfigureAwait(false); }
                catch (IOException error) when (error is EndOfStreamException ||
                    error.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionReset })
                {
                    throw new SasConnectionClosedException(error);
                }
                throw new PairingException("The phone sent READY before SAS confirmation.");
            }
            if (!await confirmation.ConfigureAwait(false))
            {
                await WriteMessageAsync(stream, new byte[] { 5, 1 }, ct).ConfigureAwait(false);
                throw new PairingException("SAS pairing was declined.", PairingFailure.PcDeclined);
            }
            await WriteMessageAsync(stream, finish, ct).ConfigureAwait(false);
            return await ready.ConfigureAwait(false);
        }
        finally
        {
            await pending.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(confirmation, ready).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private static async Task<byte[]> ReadReplyAsync(Stream stream, byte type, int successSize, CancellationToken ct)
    {
        var prefix = new byte[2];
        await stream.ReadExactlyAsync(prefix, ct).ConfigureAwait(false);
        int length = BinaryPrimitives.ReadUInt16LittleEndian(prefix);
        if (length != 2 && length != successSize)
            throw new PairingException("Invalid handshake reply length.");
        var message = new byte[length];
        await stream.ReadExactlyAsync(message, ct).ConfigureAwait(false);
        if (message[0] != type || length != (message[1] == 0 ? successSize : 2))
            throw new PairingException("Unexpected handshake reply.");
        return message;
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
