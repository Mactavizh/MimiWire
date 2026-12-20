using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using MimiWire.Core.Config;
using MimiWire.Core.Protocol;
using MimiWire.Core.Session;
using MimiWire.Core.Transport;

internal static partial class Program
{
    private enum PhoneResponse { InitialBusy, BusyThenReady, AlwaysBusy, CancelDuringBackoff, InvalidPairing, ConfigUnavailable }

    private static async Task CheckPhoneResponsesAsync()
    {
        var checks = Task.WhenAll(Enum.GetValues<PhoneResponse>().Select(CheckPhoneResponseAsync));
        try { await checks; }
        catch when (checks.Exception is not null) { throw checks.Exception; }
        Console.WriteLine("PASS initial Busy and revoked pairing stop, paired Busy retries with fresh keys, S3 off, prompt cancellation and six-retry limit");
        Console.WriteLine("PASS S1 and S3 config_unavailable retain active formats and allow new proposals and ACKs");
    }

    private static async Task CheckPhoneResponseAsync(PhoneResponse response)
    {
        string path = Path.GetTempFileName();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var ct = timeout.Token;
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            using var phone = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            await using var session = new MimiWireClientSession(null, path, true, null, ephemeralIdentity: true,
                muteBackend: null, pendingMutePath: null,
                retryDelaysMs: response == PhoneResponse.AlwaysBusy ? [10, 10, 10, 10, 10, 10] : null);
            var connecting = session.ConnectLanAsync("127.0.0.1", port, autoAcceptSas: true, ct);
            if (response == PhoneResponse.InitialBusy)
            {
                await ReplyBusyAsync(listener, PairingMode.Sas, ct);
                try
                {
                    await connecting.WaitAsync(TimeSpan.FromSeconds(2));
                    throw new InvalidDataException("initial Busy unexpectedly connected");
                }
                catch (PairingException ex) when (ex.Reason == PairingFailure.Busy) { }
                Check(!listener.Pending(), "initial Busy saw exactly one attempt");
                return;
            }

            byte[] firstEphemeral;
            using (var peer = await listener.AcceptTcpClientAsync(ct))
            using (var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            {
                var stream = peer.GetStream();
                var (handshake, _) = await BindPhaseFivePeerAsync(stream, udp, phone, ct);
                using var codec = handshake.Codec;
                firstEphemeral = handshake.ClientEphemeral;
                await connecting;
                Check(session.HasSavedPairing(TransportKind.LanUdp, "127.0.0.1", port), "LAN pin before drop");
                await session.SetVirtualMicEndpointAsync("test-cable");
                await session.StartPhoneMicAsync(ct: ct);
                await ReadControlAsync(stream, codec, "stream_request", 3, ct);
                var initial = AudioPresets.Resolve(session.GetAudioSettings(), TransportKind.LanUdp);
                await SendPhaseFiveControlAsync(stream, codec, initial.Control("stream_start", 3), ct);
                await WaitSnapshotAsync(session, s => s.PhoneMicConfig == initial, ct);
                if (response == PhoneResponse.ConfigUnavailable)
                {
                    await CheckConfigUnavailableAsync(session, stream, codec, initial, ct);
                    await session.DisconnectAsync();
                    return;
                }
            }

            if (response == PhoneResponse.InvalidPairing)
            {
                using var peer = await listener.AcceptTcpClientAsync(ct);
                using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
                await MockHandshakeAsync(peer.GetStream(), udp, phone, PairingMode.PairedResume, ct, rejectPairing: true);
                var revoked = await WaitSnapshotAsync(session, s => s.LinkState == LinkState.Disconnected, ct);
                Check(revoked.StatusMessage.Contains("no longer recognizes") && !listener.Pending(),
                    "revoked pairing stops recovery immediately");
                return;
            }

            if (response == PhoneResponse.AlwaysBusy)
            {
                for (int attempt = 0; attempt < 6; attempt++)
                    await ReplyBusyAsync(listener, PairingMode.PairedResume, ct);
                var exhausted = await WaitSnapshotAsync(session, s => s.LinkState == LinkState.Disconnected, ct);
                Check(exhausted.StatusMessage.Contains("busy", StringComparison.OrdinalIgnoreCase) &&
                    exhausted.PhoneMic == StreamFlowState.Off && !listener.Pending(),
                    "six Busy replies exhaust the reconnect budget and retain the Busy error");
                return;
            }

            await ReplyBusyAsync(listener, PairingMode.PairedResume, ct);
            var retry = await WaitSnapshotAsync(session, s => s.LinkState == LinkState.Disconnected ||
                s.LinkState == LinkState.Reconnecting && s.StatusMessage.Contains("(2/6)"), ct);
            Equal(LinkState.Reconnecting, retry.LinkState, $"{response} after paired Busy ({retry.StatusMessage})");
            Equal(StreamFlowState.Off, retry.PhoneMic, "S3 off during Busy backoff");
            if (response == PhoneResponse.CancelDuringBackoff)
            {
                await session.DisconnectAsync().WaitAsync(TimeSpan.FromMilliseconds(500));
                var stopped = session.GetSnapshot();
                Check(stopped.LinkState == LinkState.Disconnected && stopped.StatusMessage == "Disconnected" &&
                    !listener.Pending(), "disconnect cancels the Busy delay without dialing again");
                return;
            }

            var mock = RunMockPhoneAsync(listener, phone, PairingMode.PairedResume, Task.CompletedTask, ct);
            var resumed = await WaitSnapshotAsync(session, s => s.LinkState == LinkState.Connected, ct);
            Equal(StreamFlowState.Off, resumed.PhoneMic, "S3 remains off after Busy recovery");
            await session.DisconnectAsync();
            var result = await mock.WaitAsync(ct);
            Check(result.CleanDisconnect, "no S3 request on the recovered link");
            Check(!firstEphemeral.AsSpan().SequenceEqual(result.ClientEphemeral), "Busy recovery uses fresh keys");
        }
        finally { File.Delete(path); }
    }

    private static async Task ReplyBusyAsync(TcpListener listener, PairingMode mode, CancellationToken ct)
    {
        using var peer = await listener.AcceptTcpClientAsync(ct);
        var stream = peer.GetStream();
        byte[] commit = await HandshakeClient.ReadMessageAsync(stream, 36, ct);
        Bytes([1, 2, (byte)mode, 1], commit.AsSpan(0, 4), "Busy handshake mode");
        await HandshakeClient.WriteMessageAsync(stream, new byte[] { 2, 4 }, ct);
    }

    private static async Task CheckConfigUnavailableAsync(MimiWireClientSession session, Stream stream,
        FrameCodec codec, AudioStreamConfig initial, CancellationToken ct)
    {
        Task Send(object control) => SendPhaseFiveControlAsync(stream, codec, control, ct);
        async Task Apply(string preset)
        {
            var result = await session.ApplyAudioSettingsWithResultAsync(
                session.GetAudioSettings() with { ActivePreset = preset }, ct);
            Check(result.AppliedLocally && result.Error is null, $"apply {preset}");
        }

        await Send(initial.Control("stream_start", 1));
        await WaitSnapshotAsync(session, s => s.PhoneMediaConfig == initial && s.PhoneMicConfig == initial, ct);
        await Apply("hi_fi");
        int[] ids = [1, 3];
        foreach (int id in ids)
        {
            var proposal = await ReadControlAsync(stream, codec, "config_propose", id, ct);
            Equal(320, Int(proposal, "bitrate_kbps"), $"S{id} first proposal");
        }
        var pending = session.GetSnapshot();
        Check(pending.S1ConfigConfirmation == RemoteConfigConfirmation.Pending &&
            pending.S3ConfigConfirmation == RemoteConfigConfirmation.Pending, "both proposals awaiting reply");
        foreach (int id in ids)
            await Send(new { v = 1, op = "error", stream_id = id, code = "config_unavailable",
                message = "No Android sender for this proposal or sender busy", recoverable = true });

        // A later control on the same TCP stream proves both errors have been processed.
        await Send(new { v = 1, op = "stream_state", stream_id = 1, state = "active", detail = "root_submix" });
        var rejected = await WaitSnapshotAsync(session, s => s.PeerCaptureState == PeerCaptureAuthState.AuthorizedPersistent, ct);
        Check(rejected.PhoneMediaConfig == initial && rejected.PhoneMicConfig == initial,
            "config_unavailable preserves both active formats");
        string states = $"config_unavailable expected Rejected, got S1={rejected.S1ConfigConfirmation}, S3={rejected.S3ConfigConfirmation}";
        await Apply("uncompressed_pcm");
        var next = AudioPresets.Resolve(session.GetAudioSettings(), TransportKind.LanUdp) with { ConfigEpoch = 1 };
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        foreach (int id in ids)
        {
            try
            {
                var proposal = await ReadControlAsync(stream, codec, "config_propose", id, deadline.Token);
                Equal(next.Codec, Str(proposal, "codec"), $"S{id} next proposal");
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                throw new TimeoutException($"{states}. No follow-up S{id} proposal received.");
            }
            await Send(next.Control("config_ack", id));
        }
        Check(rejected.S1ConfigConfirmation == RemoteConfigConfirmation.Rejected &&
            rejected.S3ConfigConfirmation == RemoteConfigConfirmation.Rejected, states);
        await WaitSnapshotAsync(session, s => s.PhoneMediaConfig == next && s.PhoneMicConfig == next &&
            s.S1ConfigConfirmation == RemoteConfigConfirmation.Confirmed &&
            s.S3ConfigConfirmation == RemoteConfigConfirmation.Confirmed, ct);
    }
}
