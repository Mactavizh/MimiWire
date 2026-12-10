using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using MimiWire.Core.Protocol;
using MimiWire.Core.Transport;

namespace MimiWire.Core.Session;

public sealed record LanQrOffer(Guid OfferId, long ExpiresAtTimestamp, string PairingText);

public sealed partial class MimiWireClientSession
{
    private static readonly TimeSpan QrOfferLifetime = TimeSpan.FromSeconds(120);
    private QrOffer? _qrOffer;

    private sealed class QrOffer
    {
        internal readonly byte[] Secret = RandomNumberGenerator.GetBytes(32);
        internal readonly Guid Id = Guid.NewGuid();
        internal readonly long ExpiresAtTimestamp = Stopwatch.GetTimestamp() + 120 * Stopwatch.Frequency;
        internal readonly CancellationTokenSource Invalidated = new();
        internal Timer? Timer;
    }

    private sealed record QrAttempt(QrOffer Offer, byte[] Secret, CancellationToken Invalidated);

    public string CreateLanQrOffer(IEnumerable<string> ips, int port = 49160) => CreateLanQrOfferDetails(ips, port).PairingText;

    public LanQrOffer CreateLanQrOfferDetails(IEnumerable<string> ips, int port = 49160)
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
            }, null, QrOfferLifetime, Timeout.InfiniteTimeSpan);
            string pairingText = JsonSerializer.Serialize(new
            {
                v = 2, id, pub_fp_sha256_b64 = fingerprint, qr_secret_b64 = Convert.ToBase64String(offer.Secret),
                ips = addresses, port
            });
            return new LanQrOffer(offer.Id, offer.ExpiresAtTimestamp, pairingText);
        }
    }

    public bool IsLanQrOfferCurrent(Guid offerId)
    {
        lock (_sync) return _qrOffer is { } offer && offer.Id == offerId && IsQrCurrent(offer);
    }

    public void CancelLanQrOffer(Guid offerId)
    {
        lock (_sync)
            if (_qrOffer?.Id == offerId)
                ClearQrOffer();
    }

    public Task ConnectLanQrAsync(string host, int port, CancellationToken ct) =>
        ConnectQrAsync(TransportKind.LanUdp, host, port, null, ct);

    public Task ConnectLanQrAsync(string host, int port, Guid offerId, CancellationToken ct) =>
        ConnectQrAsync(TransportKind.LanUdp, host, port, offerId, ct);

    public Task ConnectRndisQrAsync(string host, int tcpPort, CancellationToken ct) =>
        ConnectQrAsync(TransportKind.UsbRndis, host, tcpPort, null, ct);

    public Task ConnectRndisQrAsync(string host, int tcpPort, Guid offerId, CancellationToken ct) =>
        ConnectQrAsync(TransportKind.UsbRndis, host, tcpPort, offerId, ct);

    private async Task ConnectQrAsync(TransportKind kind, string host, int port, Guid? offerId, CancellationToken ct)
    {
        var target = SplitUdpTarget(kind, host, port);
        QrAttempt attempt;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_qrOffer is { } expired && !IsQrCurrent(expired))
                ClearQrOffer();
            var offer = _qrOffer ?? throw new InvalidOperationException("Create a current QR offer first.");
            if (offerId is not null && offerId != offer.Id)
                throw new InvalidOperationException("The QR offer was replaced.");
            attempt = new QrAttempt(offer, (byte[])offer.Secret.Clone(), offer.Invalidated.Token);
        }
        try { await ConnectAsync(target, false, attempt, ct).ConfigureAwait(false); }
        finally { CryptographicOperations.ZeroMemory(attempt.Secret); }
    }

    private bool IsQrCurrent(QrOffer offer) => ReferenceEquals(_qrOffer, offer) &&
        Stopwatch.GetTimestamp() < offer.ExpiresAtTimestamp;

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
