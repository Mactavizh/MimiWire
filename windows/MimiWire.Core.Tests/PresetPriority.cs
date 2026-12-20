using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using MimiWire.App;
using MimiWire.Core.Config;
using MimiWire.Core.Protocol;
using MimiWire.Core.Session;
using MimiWire.Core.Transport;

internal static partial class Program
{
    private static async Task CheckPresetPriorityAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = timeout.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var phone = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string log = Path.GetTempFileName();
        try
        {
            using var directory = new TestDirectory();
            string settingsPath = Path.Combine(directory.Path, "settings.json");
            await using var session = new MimiWireClientSession(null, log, true, null, ephemeralIdentity: true,
                muteBackend: null, pendingMutePath: null, settingsStore: new SettingsStore(settingsPath, ephemeral: false));
            await session.SetVirtualMicEndpointAsync("test-cable");
            var saved = new AudioSettings { ActivePreset = "hi_fi" };
            var preferred = AudioPresets.Resolve(saved, TransportKind.LanUdp);
            var declared = new AudioStreamConfig("opus", 10, 128, 1, "audio", 7);
            // CLI --preset runs before Connect. Only an explicit connected action can negotiate.
            await session.ApplyAudioSettingsAsync(saved, ct);
            await using var coordinator = new AppSettingsCoordinator(session, new ManualTimerProvider());
            Task<AppSettingsCommitResult>? queued = null;
            long? originalId = null;
            foreach (var mode in new[] { PairingMode.Sas, PairingMode.PairedResume })
            {
                var connecting = session.ConnectLanAsync("127.0.0.1", port, autoAcceptSas: true, ct);
                var accepting = listener.AcceptTcpClientAsync(ct).AsTask();
                if (await Task.WhenAny(accepting, connecting) == connecting) await connecting;
                using var peer = await accepting;
                using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
                var stream = peer.GetStream();
                var (handshake, _) = await BindPhaseFivePeerAsync(stream, udp, phone, ct, mode);
                using var codec = handshake.Codec;
                await connecting;
                Task Send(object message) => SendPhaseFiveControlAsync(stream, codec, message, ct);
                async Task OpenBoth()
                {
                    foreach (int id in new[] { 1, 3 })
                        await Send(declared.Control("stream_start", id));
                    await WaitSnapshotAsync(session, s => s.PhoneMediaConfig == declared && s.PhoneMicConfig == declared, ct);
                }
                async Task StopBoth()
                {
                    foreach (int id in new[] { 1, 3 })
                        await Send(new { v = 1, op = "stream_stop", stream_id = id, reason = "user_stop" });
                    await WaitSnapshotAsync(session, s => s.PhoneMediaConfig == null && s.PhoneMicConfig == null, ct);
                }
                async Task ConfirmBoth(AudioStreamConfig requested)
                {
                    var actual = requested with { ConfigEpoch = declared.ConfigEpoch };
                    foreach (int id in new[] { 1, 3 })
                    {
                        var proposal = await ReadControlAsync(stream, codec, "config_propose", id, ct);
                        Equal(requested.BitrateKbps, Int(proposal, "bitrate_kbps"), $"S{id} explicit proposal");
                        Equal(requested.FrameMs, Int(proposal, "frame_ms"), $"S{id} frame duration");
                        await Send(actual.Control("config_ack", id));
                    }
                    await WaitSnapshotAsync(session, s => s.PhoneMediaConfig == actual && s.PhoneMicConfig == actual &&
                        s.S1ConfigConfirmation == RemoteConfigConfirmation.Confirmed &&
                        s.S3ConfigConfirmation == RemoteConfigConfirmation.Confirmed, ct);
                }
                void AssertAdopted()
                {
                    var snap = session.GetSnapshot();
                    Check(snap.S1ConfigConfirmation == RemoteConfigConfirmation.NotRequired &&
                        snap.S3ConfigConfirmation == RemoteConfigConfirmation.NotRequired,
                        "S1/S3 must not reverse-propose saved, consumed or previous-session presets");
                    Equal(saved, session.GetAudioSettings(), "peer start preserves local preference");
                }

                if (mode == PairingMode.PairedResume)
                {
                    Check(session.ActiveConnectionId > originalId && !queued!.IsCompleted,
                        "preset submitted on A is still queued after B connects");
                    await Send(declared.Control("stream_start", 1));
                    await WaitSnapshotAsync(session, s => s.PhoneMediaConfig == declared, ct);
                    await coordinator.FlushAsync()!.WaitAsync(ct);
                    Check(await queued! is { Saved: true, AppliedLocally: true, Error: null },
                        "persist A's queued preset without proposing it on B");
                    saved = saved with { ActivePreset = "ultra_low_latency" };
                    Equal(saved, new SettingsStore(settingsPath, ephemeral: false).Load(), "queued preset saved to disk");
                    AssertAdopted();
                    await Send(declared.Control("stream_start", 3));
                    await WaitSnapshotAsync(session, s => s.PhoneMicConfig == declared, ct);
                }
                else await OpenBoth();
                AssertAdopted();
                if (mode == PairingMode.Sas)
                {
                    // Re-selecting the same preset in the UI is an explicit action too.
                    await coordinator.SubmitAsync(new(ActivePreset: saved.ActivePreset));
                    await ConfirmBoth(preferred);
                    await Send(declared.Control("config_ack", 3));
                    await WaitSnapshotAsync(session, s => s.PhoneMicConfig == declared &&
                        s.PhoneMediaConfig?.BitrateKbps == 320, ct);
                    Equal(saved, session.GetAudioSettings(), "independent sender ACK preserves local preference");
                    await StopBoth();
                    await session.ApplyAudioSettingsAsync(saved, ct);
                    await OpenBoth();
                    await ConfirmBoth(preferred);
                    await StopBoth();
                    await OpenBoth();
                    AssertAdopted();
                    var changed = saved with { ActivePreset = "ultra_low_latency" };
                    await session.ApplyAudioSettingsAsync(changed, ct);
                    await ConfirmBoth(AudioPresets.Resolve(changed, TransportKind.LanUdp));
                    await StopBoth();
                    await session.ApplyAudioSettingsAsync(saved, ct);
                    originalId = session.ActiveConnectionId;
                    queued = coordinator.SubmitAsync(new(ActivePreset: "ultra_low_latency"), debounce: true);
                }
                await session.DisconnectAsync();
            }
        }
        finally { File.Delete(log); }
        Console.WriteLine("PASS S1/S3 sender defaults, explicit active and one-shot selections, ACK isolation and queued preset across reconnect");
    }
}
