using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using MimiWire.Core.Protocol;
using MimiWire.Core.Transport;

namespace MimiWire.Core.Session;

public sealed partial class MimiWireClientSession
{
    private QrOffer? _qrOffer;

    private sealed class QrOffer
    {
        internal readonly byte[] Secret = RandomNumberGenerator.GetBytes(32);
        internal readonly long Started = Stopwatch.GetTimestamp();
        internal readonly CancellationTokenSource Invalidated = new();
        internal Timer? Timer;
    }

    private sealed record QrAttempt(QrOffer Offer, byte[] Secret, CancellationToken Invalidated);

    public string CreateLanQrOffer(IEnumerable<string> ips, int port = 49160)
    {
        ArgumentNullException.ThrowIfNull(ips);
        ArgumentOutOfRangeException.ThrowIfLessThan(port, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, 65535);
        string[] addresses = ips.Select(ip => IPAddress.TryParse(ip, out var parsed) ? parsed.ToString() :
            throw new ArgumentException("QR addresses must be IP address literals.", nameof(ips))).ToArray();
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var (id, key) = _identity.Open();
            using var identity = key;
            string fingerprint = ProtocolCrypto.Fingerprint(ProtocolCrypto.ExportPoint(identity.ExportParameters(false)));
            ClearQrOffer();
            var offer = new QrOffer();
            _qrOffer = offer;
            offer.Timer = new Timer(_ =>
            {
                lock (_sync)
                    if (ReferenceEquals(_qrOffer, offer))
                        ClearQrOffer();
            }, null, TimeSpan.FromSeconds(120), Timeout.InfiniteTimeSpan);
            return JsonSerializer.Serialize(new
            {
                v = 2, id, pub_fp_sha256_b64 = fingerprint, qr_secret_b64 = Convert.ToBase64String(offer.Secret),
                ips = addresses, port
            });
        }
    }

    public void CancelLanQrOffer()
    {
        lock (_sync) ClearQrOffer();
    }

    public Task ConnectLanQrAsync(string host, int port, CancellationToken ct) =>
        ConnectQrAsync(TransportKind.LanUdp, host, port, ct);

    public Task ConnectRndisQrAsync(string host, int tcpPort, CancellationToken ct) =>
        ConnectQrAsync(TransportKind.UsbRndis, host, tcpPort, ct);

    private async Task ConnectQrAsync(TransportKind kind, string host, int port, CancellationToken ct)
    {
        var target = SplitUdpTarget(kind, host, port);
        QrAttempt attempt;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_qrOffer is { } expired && !IsQrCurrent(expired))
                ClearQrOffer();
            var offer = _qrOffer ?? throw new InvalidOperationException("Create a current QR offer first.");
            attempt = new QrAttempt(offer, (byte[])offer.Secret.Clone(), offer.Invalidated.Token);
        }
        try { await ConnectAsync(target, false, attempt, ct).ConfigureAwait(false); }
        finally { CryptographicOperations.ZeroMemory(attempt.Secret); }
    }

    private bool IsQrCurrent(QrOffer offer) => ReferenceEquals(_qrOffer, offer) &&
        Stopwatch.GetElapsedTime(offer.Started) < TimeSpan.FromSeconds(120);

    private void ClearQrOffer()
    {
        if (_qrOffer is not { } offer)
            return;
        _qrOffer = null;
        CryptographicOperations.ZeroMemory(offer.Secret);
        offer.Timer?.Dispose();
        offer.Invalidated.Cancel();
        offer.Invalidated.Dispose();
    }
}
