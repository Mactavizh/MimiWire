using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;

namespace MimiWire.Core.Protocol;

public enum PairingMode : byte { PairedResume, Qr, Sas }
public enum WireDirection : byte { PcToPhone, PhoneToPc }

public static class ProtocolCrypto
{
    public static byte[] ExportPoint(ECParameters parameters)
    {
        if (parameters.Curve.Oid.Value != ECCurve.NamedCurves.nistP256.Oid.Value ||
            parameters.Q.X?.Length != 32 || parameters.Q.Y?.Length != 32)
            throw new CryptographicException("Expected a P-256 public key.");
        var point = new byte[65];
        point[0] = 4;
        parameters.Q.X.CopyTo(point, 1);
        parameters.Q.Y.CopyTo(point, 33);
        return point;
    }

    public static ECParameters ImportPoint(ReadOnlySpan<byte> point)
    {
        if (point.Length != 65 || point[0] != 4)
            throw new CryptographicException("Expected an uncompressed SEC1 P-256 point.");
        var parameters = new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = point[1..33].ToArray(), Y = point[33..65].ToArray() }
        };
        using var validated = ECDsa.Create(parameters);
        return parameters;
    }

    public static byte[] DeriveSharedSecret(ECDiffieHellman local, ReadOnlySpan<byte> remotePoint)
    {
        using var remote = ECDiffieHellman.Create(ImportPoint(remotePoint));
        byte[] secret = local.DeriveRawSecretAgreement(remote.PublicKey);
        if (secret.Length == 32)
            return secret;
        if (secret.Length is > 0 and < 32)
        {
            var padded = new byte[32];
            secret.CopyTo(padded, 32 - secret.Length);
            CryptographicOperations.ZeroMemory(secret);
            return padded;
        }
        CryptographicOperations.ZeroMemory(secret);
        throw new CryptographicException("Invalid P-256 shared secret length.");
    }

    public static byte[] Transcript(PairingMode mode, ReadOnlySpan<byte> clientNonce,
        ReadOnlySpan<byte> clientEphemeral, ReadOnlySpan<byte> clientIdentity, ReadOnlySpan<byte> serverNonce,
        ReadOnlySpan<byte> serverEphemeral, ReadOnlySpan<byte> serverIdentity, ReadOnlySpan<byte> qrToken)
    {
        if (mode > PairingMode.Sas || clientNonce.Length != 32 || serverNonce.Length != 32 ||
            qrToken.Length != (mode == PairingMode.Qr ? 16 : 0))
            throw new CryptographicException("Invalid handshake transcript fields.");
        _ = ImportPoint(clientEphemeral);
        _ = ImportPoint(clientIdentity);
        _ = ImportPoint(serverEphemeral);
        _ = ImportPoint(serverIdentity);
        var result = new byte[347 + qrToken.Length];
        "MimiWire-v1-Handshake"u8.CopyTo(result);
        result[21] = 1;
        result[22] = (byte)mode;
        clientNonce.CopyTo(result.AsSpan(23));
        clientEphemeral.CopyTo(result.AsSpan(55));
        clientIdentity.CopyTo(result.AsSpan(120));
        serverNonce.CopyTo(result.AsSpan(185));
        serverEphemeral.CopyTo(result.AsSpan(217));
        serverIdentity.CopyTo(result.AsSpan(282));
        qrToken.CopyTo(result.AsSpan(347));
        return result;
    }

    public static byte[] Sign(ECDsa identity, bool client, ReadOnlySpan<byte> hash) =>
        identity.SignData(SignatureInput(client, hash), HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

    public static bool Verify(ReadOnlySpan<byte> point, bool client, ReadOnlySpan<byte> hash, ReadOnlySpan<byte> sig)
    {
        if (sig.Length != 64)
            return false;
        using var identity = ECDsa.Create(ImportPoint(point));
        return identity.VerifyData(SignatureInput(client, hash), sig, HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }

    private static byte[] SignatureInput(bool client, ReadOnlySpan<byte> hash)
    {
        if (hash.Length != 32)
            throw new ArgumentException("Expected a SHA-256 hash.", nameof(hash));
        var domain = client ? "MimiWire-v1-ClientSig"u8 : "MimiWire-v1-ServerSig"u8;
        var input = new byte[domain.Length + hash.Length];
        domain.CopyTo(input);
        hash.CopyTo(input.AsSpan(domain.Length));
        return input;
    }

    public static byte[] KeySchedule(ReadOnlySpan<byte> secret, ReadOnlySpan<byte> hash)
    {
        if (secret.Length != 32 || hash.Length != 32)
            throw new CryptographicException("Invalid key schedule input.");
        var keys = new byte[72];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, keys, hash, "MimiWire-v1-Keys"u8);
        return keys;
    }

    internal static byte[] SasDigest(ReadOnlySpan<byte> hash)
    {
        if (hash.Length != 32)
            throw new ArgumentException("Expected a SHA-256 hash.", nameof(hash));
        var suffix = "MimiWire-v1-SAS"u8;
        Span<byte> input = stackalloc byte[32 + suffix.Length];
        hash.CopyTo(input);
        suffix.CopyTo(input[32..]);
        return SHA256.HashData(input);
    }

    public static string SasCode(ReadOnlySpan<byte> hash) =>
        ((BinaryPrimitives.ReadUInt32BigEndian(SasDigest(hash)) & 0x7fffffff) % 1_000_000)
            .ToString("D6", CultureInfo.InvariantCulture);

    public static string Fingerprint(ReadOnlySpan<byte> point)
    {
        _ = ImportPoint(point);
        return Convert.ToBase64String(SHA256.HashData(point));
    }

    public static void WriteNonce(Span<byte> nonce, ReadOnlySpan<byte> salt, WireDirection direction,
        byte streamId, byte configEpoch, ushort wrapEpoch, uint sequence)
    {
        salt.CopyTo(nonce[..4]);
        nonce[4] = (byte)(((byte)direction << 7) | (streamId & 15));
        nonce[5] = configEpoch;
        BinaryPrimitives.WriteUInt16LittleEndian(nonce[6..], wrapEpoch);
        BinaryPrimitives.WriteUInt32LittleEndian(nonce[8..], sequence);
    }
}
