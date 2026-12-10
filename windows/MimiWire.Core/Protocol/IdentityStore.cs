using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MimiWire.Core.Session;
using MimiWire.Core.Transport;

namespace MimiWire.Core.Protocol;

internal sealed class IdentityStore
{
    private readonly string _path;
    private readonly string _mutexName;
    private readonly object _memoryLock = new();
    private StoredIdentity? _ephemeralData;
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private sealed record PeerDetails(string Name, DateTimeOffset LastConnectedAt, TransportKind Transport);
    private sealed record StoredIdentity(int V, Guid DeviceId, byte[] PrivateKey, Dictionary<string, string> Peers,
        Dictionary<string, PeerDetails>? Details = null);

    internal static string DefaultPath => Path.GetFullPath(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MimiWire", "identity.json"));

    internal bool IsEphemeral { get; }

    internal IdentityStore(string? path, bool ephemeral = false)
    {
        IsEphemeral = ephemeral;
        _path = ephemeral ? string.Empty : Path.GetFullPath(path ?? DefaultPath);
        _mutexName = ephemeral ? string.Empty : @"Local\MimiWire.Identity." + Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(_path.ToUpperInvariant())));
    }

    internal (Guid DeviceId, ECDsa Key) Open() => Access(data =>
    {
        byte[] key = UserData.Unprotect(data.PrivateKey);
        var identity = ECDsa.Create();
        try
        {
            identity.ImportPkcs8PrivateKey(key, out int consumed);
            if (consumed != key.Length)
                throw new CryptographicException("Unexpected data in the local identity key.");
            return (data.DeviceId, identity);
        }
        catch
        {
            identity.Dispose();
            throw;
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    });

    internal string? PinFor(string locator) => Access(data => data.Peers.GetValueOrDefault(locator));

    internal (bool IsPaired, string? Name) PairedNameFor(string locator) => Access(data =>
        data.Peers.TryGetValue(locator, out var fingerprint)
            ? (true, data.Details?.GetValueOrDefault(fingerprint)?.Name)
            : (false, (string?)null));

    internal string? Pin(string locator, string fingerprint, string? name = null, TransportKind transport = default) => Access(data =>
    {
        if (data.Peers.TryGetValue(locator, out string? existing) && existing != fingerprint)
            throw new CryptographicException("The peer's identity changed. Revoke the saved pairing before pairing again.");
        data.Peers[locator] = fingerprint;
        string? knownName = data.Details?.GetValueOrDefault(fingerprint)?.Name;
        if (name is not null)
        {
            knownName = DiscoveredDevice.SpecificName(name) ?? knownName;
            data = data with { Details = data.Details ?? new() };
            data.Details[fingerprint] = new(knownName ?? "", DateTimeOffset.UtcNow, transport);
        }
        Save(data);
        return knownName;
    });

    internal void Revoke(string locator) => Access(data =>
    {
        return data.Peers.TryGetValue(locator, out string? fingerprint) && RemovePeer(data, fingerprint);
    });

    internal bool RevokeFingerprint(string fingerprint) => Access(data => RemovePeer(data, fingerprint));

    internal IReadOnlyList<PairedDevice> ListPeers() => Access(data => data.Peers.Values.Distinct(StringComparer.Ordinal)
        .Select(fingerprint =>
        {
            var detail = data.Details?.GetValueOrDefault(fingerprint);
            return new PairedDevice(fingerprint, detail?.Name, detail?.LastConnectedAt, detail?.Transport);
        }).OrderByDescending(peer => peer.LastConnectedAt).ToArray());

    private bool RemovePeer(StoredIdentity data, string fingerprint)
    {
        var aliases = data.Peers.Where(peer => peer.Value == fingerprint).Select(peer => peer.Key).ToArray();
        if (aliases.Length == 0) return false;
        foreach (string alias in aliases) data.Peers.Remove(alias);
        data.Details?.Remove(fingerprint);
        Save(data);
        return true;
    }

    private T Access<T>(Func<StoredIdentity, T> action)
    {
        if (IsEphemeral)
        {
            lock (_memoryLock)
            {
                if (_ephemeralData is null)
                {
                    using var identity = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                    byte[] key = identity.ExportPkcs8PrivateKey();
                    try { _ephemeralData = new StoredIdentity(1, Guid.NewGuid(), UserData.Protect(key), new()); }
                    finally { CryptographicOperations.ZeroMemory(key); }
                }
                return action(_ephemeralData);
            }
        }
        using var gate = new Mutex(false, _mutexName);
        try { gate.WaitOne(); }
        catch (AbandonedMutexException) { }
        try
        {
            if (File.Exists(_path))
            {
                var stored = JsonSerializer.Deserialize<StoredIdentity>(File.ReadAllBytes(_path), Json);
                if (stored is not { V: 1 } || stored.DeviceId == Guid.Empty ||
                    stored.PrivateKey is null || stored.Peers is null)
                    throw new InvalidDataException("Invalid MimiWire identity file.");
                return action(stored);
            }
            using var identity = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            byte[] key = identity.ExportPkcs8PrivateKey();
            try
            {
                var stored = new StoredIdentity(1, Guid.NewGuid(), UserData.Protect(key), new());
                Save(stored);
                return action(stored);
            }
            finally { CryptographicOperations.ZeroMemory(key); }
        }
        finally { gate.ReleaseMutex(); }
    }

    private void Save(StoredIdentity data)
    {
        if (IsEphemeral)
        {
            _ephemeralData = data;
            return;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        string temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            byte[] payload = JsonSerializer.SerializeToUtf8Bytes(data, Json);
            using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(payload);
                fs.Flush(flushToDisk: true);
            }
            File.Move(temp, _path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }
}

internal static unsafe partial class UserData
{
    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob { internal int Length; internal byte* Data; }

    [LibraryImport("crypt32.dll", SetLastError = true)]
    private static partial int CryptProtectData(in DataBlob input, nint description, nint entropy,
        nint reserved, nint prompt, uint flags, out DataBlob result);

    [LibraryImport("crypt32.dll", SetLastError = true)]
    private static partial int CryptUnprotectData(in DataBlob input, nint description, nint entropy,
        nint reserved, nint prompt, uint flags, out DataBlob result);

    [LibraryImport("kernel32.dll")]
    private static partial nint LocalFree(nint memory);

    internal static byte[] Protect(byte[] bytes) => Transform(bytes, protect: true);
    internal static byte[] Unprotect(byte[] bytes) => Transform(bytes, protect: false);

    private static byte[] Transform(byte[] bytes, bool protect)
    {
        fixed (byte* address = bytes)
        {
            var input = new DataBlob { Length = bytes.Length, Data = address };
            const uint noUi = 1;
            int ok = protect
                ? CryptProtectData(in input, 0, 0, 0, 0, noUi, out var result)
                : CryptUnprotectData(in input, 0, 0, 0, 0, noUi, out result);
            if (ok == 0)
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
            var span = new Span<byte>(result.Data, result.Length);
            try { return span.ToArray(); }
            finally
            {
                CryptographicOperations.ZeroMemory(span);
                LocalFree((nint)result.Data);
            }
        }
    }
}
