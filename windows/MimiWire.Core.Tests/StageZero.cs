using System.Diagnostics;
using System.IO.Compression;
using System.Net.Sockets;
using System.Text.Json;
using MimiWire.App;
using MimiWire.Core.Audio;
using MimiWire.Core.Config;
using MimiWire.Core.Native;
using MimiWire.Core.Protocol;
using MimiWire.Core.Session;
using MimiWire.Core.Transport;

internal static partial class Program
{
    private static async Task CheckStageZeroContractsAsync()
    {
        CheckLegacyUiPreferences();
        CheckConnectionFailures();
        await CheckDiscoveryNamesAsync();
        await CheckInventoryNotificationsAsync();
        await CheckSettingsRevisionsAsync();
        await CheckPresetRetryAsync();
        CheckFlyoutProbeOwnership();
        await CheckQrOwnershipAsync();
        await CheckDiagnosticsWhitelistAsync();

        var stereo = AudioWaveformSample.Stereo(1, 0);
        Check(MathF.Abs(stereo - MathF.Sqrt(0.5f)) < 0.001f, "RMS combines stereo mean square");
        var sample = AudioWaveformSample.From(stereo, 0.25f, 0.5f, 0.5f, true);
        Equal(1f, sample.PhoneToPcRms, "combined receive waveform clips at 1");
        Equal(0.75f, sample.PcToPhoneRms, "combined send waveform is summed");
        Equal(0f, AudioWaveformSample.Stereo(float.NaN, 0), "invalid RMS samples produce zero");
        Console.WriteLine("PASS Windows Stage 0B defaults, inventory, waveform, settings revisions, QR ownership and ZIP whitelist");
    }

    private static void CheckFlyoutProbeOwnership()
    {
        var probe = new FlyoutProbe();
        using var oldRequest = probe.Start(CancellationToken.None);
        using (var current = probe.Start(CancellationToken.None))
        {
            Check(oldRequest.IsCancellationRequested && !probe.Clear(oldRequest) && probe.IsCurrent(current),
                "old enumeration completion leaves the replacement registered");
            Check(probe.Clear(current), "enumeration completion releases cancellation ownership during window teardown");
        }
        probe.Cancel(); // Delayed Closed callback must not cancel a disposed request.
        using var closingRequest = probe.Start(CancellationToken.None);
        using var onCancel = closingRequest.Token.Register(() =>
            Check(!probe.IsCurrent(closingRequest), "flyout detaches the request before cancellation callbacks"));
        probe.Cancel();
        Check(closingRequest.IsCancellationRequested, "flyout close cancels an active enumeration");
    }

    private static async Task CheckPresetRetryAsync()
    {
        string telemetry = Path.GetTempFileName();
        int updates = 0;
        bool rejectMic = true;
        try
        {
            await using var session = new MimiWireClientSession(null, telemetry, true, null, ephemeralIdentity: true,
                muteBackend: null, pendingMutePath: null, updateProfileReceiver: (receiver, config) =>
                {
                    updates++;
                    return rejectMic && updates % 2 == 0 ? MwStatus.InvalidArgument : receiver.UpdateConfig(config);
                });
            var preset = session.GetAudioSettings() with { ActivePreset = "hi_fi" };
            var first = await session.ApplyAudioSettingsWithResultAsync(preset);
            Check(first is { Saved: true, AppliedLocally: false } && updates == 2, "second receiver can fail after saving the profile");
            var stillFailing = await session.ApplyAudioSettingsWithResultAsync(preset);
            Check(stillFailing is { Saved: true, AppliedLocally: false } && updates == 4,
                "retry of the same saved profile reports an ongoing local failure");
            rejectMic = false;
            var recovered = await session.ApplyAudioSettingsWithResultAsync(preset);
            Check(recovered is { Saved: true, AppliedLocally: true } && updates == 6, "same preset retries both local receivers");
            Check((await session.ApplyAudioSettingsWithResultAsync(preset)).AppliedLocally && updates == 6,
                "success clears the pending local apply");
        }
        finally { File.Delete(telemetry); }
    }

    private static void CheckConnectionFailures()
    {
        const TransportKind lan = TransportKind.LanUdp;
        Equal(new ConnectionFailure("无法连接手机，请确认手机端已开启监听"),
            ConnectionFailure.FromException(new IOException("wrapped", new SocketException((int)SocketError.ConnectionRefused)), lan),
            "wrapped socket refused");
        foreach (var error in new Exception[] { new SocketException((int)SocketError.TimedOut), new TimeoutException() })
            Equal(new ConnectionFailure("连接超时，请确认手机与电脑在同一局域网，或检查 Windows 防火墙"),
                ConnectionFailure.FromException(error, lan), "connection timeout");
        Equal(new ConnectionFailure("配对信息已失效，请重新扫码配对", PairAgain: true),
            ConnectionFailure.FromException(new PairingException("internal detail", PairingFailure.InvalidPairing), lan),
            "invalid pairing gives the QR action");
        Equal(new ConnectionFailure("手机端已取消本次连接"),
            ConnectionFailure.FromException(new PairingException("internal detail", PairingFailure.PhoneDeclined), lan),
            "phone declined SAS");
        Equal(new ConnectionFailure("手机端在核码时结束了连接，请确认是否在手机上取消了配对"),
            ConnectionFailure.FromException(new SasConnectionClosedException(new EndOfStreamException()), lan),
            "phone closed the link before confirming SAS");
        foreach (string status in new[] { "device unauthorized", "device offline" })
        {
            Check(AdbAuthorizationException.IsAuthorizationFailure(status), "ADB recognizes " + status);
            Equal(new ConnectionFailure("请确认手机已允许 USB 调试授权"),
                ConnectionFailure.FromException(new AdbAuthorizationException(status), TransportKind.UsbAdb), "ADB authorization");
        }
        Equal(new ConnectionFailure("蓝牙连接失败，请确认手机已开启监听且蓝牙已配对"),
            ConnectionFailure.FromException(new SocketException((int)SocketError.ConnectionRefused), TransportKind.BtRfcomm),
            "Bluetooth transport failure");
        Equal(new ConnectionFailure("连接失败，请确认手机仍在监听后重试"),
            ConnectionFailure.FromException(new IOException("raw diagnostic"), lan), "safe generic error");
        Check(ConnectionFailure.FromException(new TimeoutException(), lan, cancelled: true) is null &&
            ConnectionFailure.FromException(new PairingException("PC declined", PairingFailure.PcDeclined), lan) is null,
            "user cancellation does not show an error");
        Console.WriteLine("PASS Windows connection failure messages and cancellation");
    }

    private static void CheckLegacyUiPreferences()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, """{"v":1,"active_preset":"uncompressed_pcm","phone_media_volume":1.3}""");
            var store = new SettingsStore(path, ephemeral: false);
            var settings = store.Load();
            Equal("uncompressed_pcm", settings.ActivePreset, "v1 preference survives migration");
            Equal(1.3f, settings.PhoneMediaVolume, "v1 volume survives migration");
            Check(settings is { ThemeMode: ThemeMode.System, AccentMode: AccentMode.Iris, ShowBrandDecoration: true,
                DarkContrastMode: DarkContrastMode.Soft, WindowBackdropMode: WindowBackdropMode.Acrylic, MotionStyle: MotionStyle.Playful,
                CardCornerRadiusMode: CardCornerRadiusMode.Rounded,
                CloseBehavior: CloseBehavior.MinimizeToTray, ExplicitOutputDisconnectBehavior: ExplicitOutputDisconnectBehavior.Stop },
                "missing v2 UI preferences use independent defaults");
            var appearance = new AppSettingsPatch(ThemeMode: ThemeMode.Dark, AccentMode: AccentMode.Coral,
                DarkContrastMode: DarkContrastMode.Default, WindowBackdropMode: WindowBackdropMode.Mica, MotionStyle: MotionStyle.Standard);
            var changed = appearance.Apply(settings) with { ShowBrandDecoration = false,
                CloseBehavior = CloseBehavior.Exit, ExplicitOutputDisconnectBehavior = ExplicitOutputDisconnectBehavior.FallbackToSystemDefault };
            File.WriteAllText(path, """{"v":1,"accent_mode":"System","card_corner_radius_mode":"Default","show_brand_decoration":false}""");
            Check(store.Load() is { AccentMode: AccentMode.System, CardCornerRadiusMode: CardCornerRadiusMode.Default,
                ShowBrandDecoration: false, WindowBackdropMode: WindowBackdropMode.Acrylic }, "explicit old defaults survive alongside missing fields");
            store.Save(changed);
            Equal(changed, store.Load(), "UI preferences round trip");
            foreach (var radius in Enum.GetValues<CardCornerRadiusMode>())
            {
                var patch = new AppSettingsPatch(CardCornerRadiusMode: radius);
                Check(patch.ChangesAppearance, "corner radius triggers appearance refresh");
                store.Save(patch.Apply(changed));
                Equal(changed with { CardCornerRadiusMode = radius }, store.Load(), "corner radius round trip");
            }
            Equal("opus", AudioPresets.ResolveForTransport(changed, TransportKind.BtRfcomm).Codec, "RFCOMM resolves PCM to Opus");
            Equal("uncompressed_pcm", store.Load().ActivePreset, "RFCOMM does not overwrite saved PCM");
            Equal("pcm16", AudioPresets.ResolveForTransport(store.Load(), TransportKind.LanUdp).Codec, "LAN still uses saved PCM");
            Check(WasapiRenderer.VirtualCableFamily("VB-Audio Virtual Cable") is not null &&
                WasapiRenderer.VirtualCableFamily("Realtek(R) Audio") is null, "S3 recognizes the adapter, not the endpoint label");
        }
        finally { File.Delete(path); }
    }

    private static async Task CheckDiscoveryNamesAsync()
    {
        var devices = AdbForwardTransport.ParseDevices("""
            * daemon started successfully
            List of devices attached
            sample-adb-1    device product:sample_a model:__Sample_Phone_A_ device:sample_a transport_id:2
            sample-adb-2    device product:sample_b model:SAMPLE-B device:sample_b transport_id:3
            sample-adb-3    unauthorized usb:2-4 transport_id:4
            sample-adb-4    offline model:___ transport_id:5
            """);
        Equal(4, devices.Count, "ADB parser ignores headers and daemon output");
        Equal("Sample Phone A", devices[0].Model, "ADB model separates underscores and trims empty tokens");
        Equal("SAMPLE-B", devices[1].DisplayName, "ADB model is available for an unpaired phone");
        Equal("sample-adb-3", devices[2].DisplayName, "missing ADB model falls back to serial");
        Check(!devices[2].IsConnected && devices[3] is { IsConnected: false, Model: null },
            "ADB unauthorized and offline devices retain their state");

        string path = Path.Combine(Path.GetTempPath(), $"mimiwire-names-{Guid.NewGuid():N}");
        string telemetry = path + ".jsonl";
        try
        {
            var identity = new IdentityStore(path);
            identity.Pin("adb:sample-adb-1", "adb-fingerprint", "SAMPLE-A", TransportKind.UsbAdb);
            identity.Pin("lan:192.0.2.8:49160", "lan-fingerprint", "  SAMPLE-B  ", TransportKind.LanUdp);
            identity.Pin("rndis:192.0.2.8:49160", "rndis-fingerprint", "SAMPLE-A", TransportKind.UsbRndis);
            identity.Pin("lan:192.0.2.9:49160", "legacy-fingerprint");
            await using var session = new MimiWireClientSession(path, telemetry, silentSink: true);
            Equal("SAMPLE-A", session.ResolveAdbDevice(devices[0]).DisplayName, "paired name takes priority over ADB model");
            var announce = new DiscoveredDevice(Guid.NewGuid(), "Broadcast model", "192.0.2.8", 49160, 49161, []);
            var lan = session.ResolveNetworkDevice(announce, TransportKind.LanUdp);
            Check(lan.IsPaired && lan.DeviceName == "SAMPLE-B", "authenticated LAN name takes priority over announcement");
            Equal("SAMPLE-A", session.DescribeRndisGateway(announce.Host).DeviceName, "USB sharing uses its own pairing");
            var otherPort = session.ResolveNetworkDevice(announce with { TcpPort = 49162 }, TransportKind.LanUdp);
            Check(!otherPort.IsPaired && otherPort.DeviceName == "Broadcast model", "pairing must match the port");
            var legacy = session.ResolveNetworkDevice(announce with { Host = "192.0.2.9" }, TransportKind.LanUdp);
            Check(legacy.IsPaired && legacy.DeviceName == "Broadcast model", "legacy pin without a name falls back to announcement");
            var generic = session.ResolveNetworkDevice(announce with { Host = "192.0.2.10", DeviceName = " MimiWire Android " },
                TransportKind.LanUdp);
            Check(!generic.IsPaired && generic.DeviceName == "局域网中的手机", "generic announcement falls back to localized name");
            Check(identity.RevokeFingerprint("lan-fingerprint"), "remove LAN pairing");
            Check(!session.ResolveNetworkDevice(announce, TransportKind.LanUdp).IsPaired,
                "revoked pairing no longer supplies a name");
        }
        finally
        {
            File.Delete(path);
            File.Delete(telemetry);
        }
        Console.WriteLine("PASS Windows USB ADB model parsing and authenticated LAN/USB sharing names");
    }

    private static async Task CheckInventoryNotificationsAsync()
    {
        var clock = new ManualTimerProvider();
        var changes = new List<AudioDeviceInventoryChange>();
        var monitor = new AudioDeviceInventoryMonitor(changes.Add, clock);
        var callback = new DefaultRenderNotification(() => { }, () => { },
            (id, _) => monitor.Signal(id == "render" ? AudioDeviceInventoryChange.Render : AudioDeviceInventoryChange.Capture),
            monitor.Signal);
        SignalInventory(callback);
        Equal(0, changes.Count, "WASAPI burst is deferred");
        clock.Fire();
        Equal(AudioDeviceInventoryChange.All, changes.Single(), "different endpoint categories merge in a single notification");
        SignalInventory(callback, capture: false);
        clock.Fire();
        Equal(AudioDeviceInventoryChange.Render, changes.Last(), "a later render burst reports just render");
        SignalInventory(callback);
        await monitor.DisposeAsync();
        clock.Fire();
        Equal(2, changes.Count, "disposal cancels queued inventory work");
    }

    private static unsafe void SignalInventory(DefaultRenderNotification callback, bool capture = true)
    {
        fixed (char* render = "render", input = "capture")
        {
            callback.OnDeviceStateChanged(render, 8);
            callback.OnDeviceAdded(render);
            callback.OnPropertyValueChanged(render, default);
            if (capture)
            {
                callback.OnDeviceRemoved(input);
                callback.OnDefaultDeviceChanged(1, 1, input);
            }
        }
    }

    private static async Task CheckSettingsRevisionsAsync()
    {
        var clock = new ManualTimerProvider();
        var writes = new List<AudioSettings>();
        var firstWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishFirstWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var coordinator = new AppSettingsCoordinator(new(), async settings =>
        {
            writes.Add(settings);
            if (writes.Count == 1)
            {
                firstWrite.SetResult();
                await finishFirstWrite.Task;
            }
            return new(true, settings.ThemeMode != ThemeMode.Dark,
                settings.ThemeMode == ThemeMode.Dark ? new InvalidOperationException("local apply failed") : null);
        }, () => (RemoteConfigConfirmation.Pending, RemoteConfigConfirmation.Rejected), clock);

        var original = coordinator.GetState();
        var window = coordinator.SubmitAsync(new(Custom: new(BitrateKbps: 240)), original.Revision, debounce: true);
        var secondWindow = coordinator.SubmitAsync(new(Custom: new(RedDepthUdp: 2)),
            coordinator.GetState().Revision, debounce: true);
        Check(!window.IsCompleted && !secondWindow.IsCompleted && writes.Count == 0, "window edits wait for debounce");
        var tray = coordinator.SubmitAsync(new(ActivePreset: "hi_fi"));
        await firstWrite.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stale = await coordinator.SubmitAsync(new(ActivePreset: "custom"), original.Revision, debounce: true);
        Equal(AppSettingsSubmission.StaleRevision, stale.Submission, "late old-window revision cannot replace tray preset");
        var invalid = await coordinator.SubmitAsync(new(Custom: new(TargetBufMs: 999)));
        Equal(AppSettingsSubmission.Invalid, invalid.Submission, "invalid patch is rejected before writing");
        var newer = coordinator.SubmitAsync(new(ThemeMode: ThemeMode.Dark));
        Check(!newer.IsCompleted, "a new revision waits for the current writer");
        finishFirstWrite.SetResult();
        var coalesced = await tray.WaitAsync(TimeSpan.FromSeconds(5));
        Equal(coalesced.Revision, (await window).Revision, "coalesced edits report the committed revision");
        await secondWindow;
        var localFailure = await newer.WaitAsync(TimeSpan.FromSeconds(5));
        Check(coalesced is { Saved: true, AppliedLocally: true, S1Confirmation: RemoteConfigConfirmation.Pending,
            S3Confirmation: RemoteConfigConfirmation.Rejected }, "commit reports save, local apply and phone state separately");
        Check(localFailure is { Saved: true, AppliedLocally: false } && localFailure.Revision > coalesced.Revision,
            "a successful save and a local apply error are reported independently");
        Equal(2, writes.Count, "one writer commits each batch once");
        Check(writes.All(s => s is { ActivePreset: "hi_fi", Custom.BitrateKbps: 240, Custom.RedDepthUdp: 2 }),
            "field patches merge without overwriting the newer preset");
    }

    private static async Task CheckQrOwnershipAsync()
    {
        string telemetry = Path.GetTempFileName();
        try
        {
            await using var session = new MimiWireClientSession(null, telemetry, true, null, ephemeralIdentity: true);
            Check(session.GetSnapshot().VirtualMicEndpointState == VirtualMicEndpointState.NotSelected,
                "S3 has no default before a selection");
            var first = session.CreateLanQrOfferDetails(["127.0.0.1"]);
            var second = session.CreateLanQrOfferDetails(["127.0.0.1"]);
            Check(first.OfferId != second.OfferId && Stopwatch.GetTimestamp() < second.ExpiresAtTimestamp,
                "QR offers have unique IDs and monotonic deadlines");
            session.CancelLanQrOffer(first.OfferId);
            Check(!session.IsLanQrOfferCurrent(first.OfferId) && session.IsLanQrOfferCurrent(second.OfferId),
                "cancel from an older dialog leaves the current offer usable");
            await ExpectFailureAsync<InvalidOperationException>(
                session.ConnectLanQrAsync("127.0.0.1", 49160, first.OfferId, CancellationToken.None), "stale QR connection");
            session.CancelLanQrOffer(second.OfferId);
            Check(!session.IsLanQrOfferCurrent(second.OfferId), "cancel retires matching QR");
            using var json = JsonDocument.Parse(second.PairingText);
            Equal(6, json.RootElement.EnumerateObject().Count(), "local QR metadata is outside the frozen payload");
        }
        finally { File.Delete(telemetry); }
    }

    private static async Task CheckDiagnosticsWhitelistAsync()
    {
        var snapshot = new SessionSnapshot
        {
            SasCode = "SECRET_SAS", SasAttemptId = Guid.NewGuid(), SessionId = "SECRET_SESSION",
            ConnectedDevice = new("SECRET_DEVICE_ID", "SECRET_ALIAS", "SECRET_FINGERPRINT"),
            ActiveOutputEndpoint = new("SECRET_ENDPOINT", "SECRET_ENDPOINT_NAME", true, 48000, 2),
            StatusMessage = "SECRET_IP_QR_CLIPBOARD", SelectedVirtualMicEndpointId = "SECRET_MIC_ENDPOINT",
            ActivePresetId = "SECRET_PRESET", TransportKind = TransportKind.BtRfcomm, RttMs = 31.5,
            PhoneMediaConfig = new("opus", 20, 112, 0, "audio"), PhoneMedia = StreamFlowState.ActiveAudible,
            PhoneMic = StreamFlowState.WaitingAuth, PeerMicAuthState = PeerCaptureAuthState.DeniedPermanent
        };
        using var zip = new MemoryStream();
        await DiagnosticSnapshotExport.WriteZipAsync(zip, snapshot, new Version(2, 0));
        zip.Position = 0;
        using var archive = new ZipArchive(zip, ZipArchiveMode.Read);
        var entry = archive.Entries.Single();
        Equal("snapshot.json", entry.FullName, "ZIP contains one allowed entry");
        using var reader = new StreamReader(entry.Open());
        string text = await reader.ReadToEndAsync();
        Check(!text.Contains("SECRET_", StringComparison.Ordinal), "diagnostics omit all identifying and arbitrary text");
        using var json = JsonDocument.Parse(text);
        string[] keys = ["BuildVersion", "TransportKind", "LinkState", "RttMs", "AuthFailures", "ReplaysDropped",
            "TxDroppedExpired", "TxWriteBlockP99Ms", "S1", "S2", "S3", "S4"];
        Check(json.RootElement.EnumerateObject().Select(p => p.Name).Order().SequenceEqual(keys.Order()),
            "diagnostics root properties use the exact allowlist");
        Equal("opus", json.RootElement.GetProperty("S1").GetProperty("Config").GetProperty("Codec").GetString(),
            "diagnostics retain the effective audio config");
        var mic = json.RootElement.GetProperty("S3");
        Check(!mic.GetProperty("IsActive").GetBoolean() && !mic.TryGetProperty("Flow", out _),
            "diagnostics omit authorization-specific flow states");
    }

    private sealed class ManualTimerProvider : TimeProvider
    {
        private ManualTimer? _timer;
        internal TimeSpan InitialDelay { get; private set; }
        internal TimeSpan CurrentDelay => _timer!.Delay;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            InitialDelay = dueTime;
            return _timer = new ManualTimer(callback, state, dueTime);
        }

        internal void Fire() => _timer!.Fire();

        private sealed class ManualTimer(TimerCallback callback, object? state, TimeSpan dueTime) : ITimer
        {
            internal TimeSpan Delay { get; private set; } = dueTime;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                Delay = dueTime;
                return true;
            }

            internal void Fire()
            {
                if (Delay == Timeout.InfiniteTimeSpan) return;
                Delay = Timeout.InfiniteTimeSpan;
                callback(state);
            }

            public void Dispose() => Delay = Timeout.InfiniteTimeSpan;
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
}
