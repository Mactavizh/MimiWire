using System.Collections.Concurrent;
using System.Text.Json;
using MimiWire.Core.Audio;
using MimiWire.Core.Config;
using MimiWire.Core.Native;
using MimiWire.Core.Session;

internal static partial class Program
{
    private static void CheckSoftClipAndGain()
    {
        foreach (float sample in new[] { -0.85f, -0.25f, -float.Epsilon, -0f, 0f, float.Epsilon, 0.5f, 0.85f })
            Equal(BitConverter.SingleToInt32Bits(sample), BitConverter.SingleToInt32Bits(AudioOutputPump.SoftClip(sample)),
                $"bit-transparent soft clip at {sample}");
        float previous = 0.85f;
        foreach (float sample in new[] { 0.8501f, 0.9f, 1f, 1.2f, 1.5f, 2f, 3f, float.MaxValue })
        {
            float clipped = AudioOutputPump.SoftClip(sample);
            Check(clipped >= previous && clipped <= 1f && clipped <= sample, $"monotonic compression at {sample}");
            Equal(-clipped, AudioOutputPump.SoftClip(-sample), $"symmetric soft clip at {sample}");
            previous = clipped;
        }
        Check(MathF.Abs(AudioOutputPump.SoftClip(0.8501f) - 0.8501f) < 1e-7f, "soft knee meets unity slope");
        Check(AudioOutputPump.SoftClip(1.2f) is > 0.99f and < 1f, "soft knee compresses without a hard cutoff");
        foreach (float sample in new[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity })
            Equal(0f, AudioOutputPump.SoftClip(sample), $"non-finite sample {sample}");

        var config = new MwReceiverConfig(30, 20, 60, 0, 0, 0);
        using var reference = new CoreReceiver(config);
        using var zeroReceiver = new CoreReceiver(config);
        using var boostReceiver = new CoreReceiver(config);
        using var encoder = new CoreEncoder(new(MwCodec.Pcm16, MwOpusApp.Audio, 10, 160_000, 0, 1, 0));
        var zero = new AudioOutputPump(zeroReceiver) { Active = true, Gain = 0f };
        var boost = new AudioOutputPump(boostReceiver) { Active = true, Gain = 1.5f };
        float[] input = new float[960], decoded = new float[960], silenced = new float[960], boosted = new float[960];
        byte[] payload = new byte[1920];
        for (int i = 0; i < input.Length; i += 2)
        {
            input[i] = 0.8f;
            input[i + 1] = -0.4f;
        }
        for (uint i = 0; i < 12; i++)
        {
            ulong now = i * 10_000UL;
            ulong timestamp = i * 480UL;
            Equal(MwStatus.Ok, encoder.Encode(input, timestamp, i, payload, out var header), "encode gain test PCM");
            foreach (var receiver in new[] { reference, zeroReceiver, boostReceiver })
            {
                Equal(MwStatus.Ok, receiver.Push(header, payload.AsSpan(0, header.PayloadLen), now), "push gain test PCM");
                Equal(MwStatus.Ok, receiver.Process(now), "process gain test PCM");
            }
            if (i < 3)
                continue;
            ulong clock = timestamp - 1440;
            Equal(MwStatus.Ok, reference.Pull(decoded, clock, now), "pull unscaled reference PCM");
            zero.Fill(silenced, clock, now);
            boost.Fill(boosted, clock, now);
        }
        Equal(0f, zero.Gain, "zero gain readback");
        Equal(1.5f, boost.Gain, "boost gain readback");
        Check(silenced.All(sample => sample == 0), "zero gain silences every sample");
        Equal((0f, 0f), zero.Peaks, "zero gain peak meter");
        Check(zero.Rms is (> 0.7f, > 0.3f), "zero gain retains incoming RMS in both channels");
        Equal(zero.Rms, boost.Rms, "incoming RMS is independent of gain");
        for (int i = 0; i < boosted.Length; i++)
            Equal(AudioOutputPump.SoftClip(decoded[i] * 1.5f), boosted[i], $"post-gain sample {i}");
        Check(boost.Peaks is (> 0.99f and < 1f, > 0.5f and < 0.7f), "boosted peaks reflect both post-gain channels");
        Console.WriteLine("PASS soft-clip knee, finite output, and pre-gain receiver RMS with post-gain peak metering");
    }

    private static async Task CheckAudioSettingsAndSessionLevelsAsync()
    {
        string directory = Directory.CreateTempSubdirectory("mimiwire-levels-").FullName;
        try
        {
            string path = Path.Combine(directory, "settings.json");
            string log = Path.Combine(directory, "telemetry.jsonl");
            var store = new SettingsStore(path, ephemeral: false);
            File.WriteAllText(path, """{"v":1,"active_preset":"hi_fi","custom":{"gain_db":0}}""");
            var oldSettings = store.Load();
            Equal("hi_fi", oldSettings.ActivePreset, "v1.0 settings loaded from disk");
            Equal((1f, 1f, false), (oldSettings.PhoneMediaVolume, oldSettings.PhoneMicVolume, oldSettings.MutePcSpeakersWhenStreaming),
                "v1.0 receiver and mute defaults");
            var saved = oldSettings with { PhoneMediaVolume = 0.7f, PhoneMicVolume = 1.4f, MutePcSpeakersWhenStreaming = true };
            store.Save(saved);
            Equal(saved, store.Load(), "round-trip receiver volumes and mute flag");
            using (var json = JsonDocument.Parse(File.ReadAllBytes(path)))
            {
                Equal(1, Int(json.RootElement, "v"), "backward-compatible settings version");
                Equal(0.7f, json.RootElement.GetProperty("phone_media_volume").GetSingle(), "serialized media volume");
                Equal(1.4f, json.RootElement.GetProperty("phone_mic_volume").GetSingle(), "serialized mic volume");
                Check(json.RootElement.GetProperty("mute_pc_speakers_when_streaming").GetBoolean(), "serialized source mute preference");
            }
            foreach (float value in new[] { -0.1f, 2.5f, float.NaN, float.PositiveInfinity })
            {
                ExpectArgument(() => AudioPresets.Validate(saved with { PhoneMediaVolume = value }), "invalid media volume");
                ExpectArgument(() => AudioPresets.Validate(saved with { PhoneMicVolume = value }), "invalid mic volume");
            }
            AudioPresets.Validate(saved with { PhoneMediaVolume = 0f, PhoneMicVolume = 2f });

            await using (var session = new MimiWireClientSession(null, log, silentSink: true, path))
            {
                Check(session.GetSnapshot() is { LocalVolume: 0.7f, MicVolume: 1.4f, MutePcSpeakersWhenStreaming: true },
                    "session startup publishes settings");
                session.SetLocalVolume(4f);
                session.SetMicVolume(0f);
                Check(session.GetSnapshot() is { LocalVolume: 4f, MicVolume: 0f }, "runtime gains are published immediately");
                Equal(saved, store.Load(), "dragging levels defers disk writes");
                session.PersistAudioLevels();
                Equal(saved with { PhoneMediaVolume = 2f, PhoneMicVolume = 0f }, store.Load(), "stored gain caps legacy 400% values");
                session.SetMicVolume(1.25f, persist: true);
                Equal(1.25f, store.Load().PhoneMicVolume, "mic persistence on request");
                session.SetLocalVolume(0.55f, persist: true);
                Equal(0.55f, store.Load().PhoneMediaVolume, "media persistence on request");
                session.SetMutePcSpeakersWhenStreaming(false);
                Check(!session.GetSnapshot().MutePcSpeakersWhenStreaming && !store.Load().MutePcSpeakersWhenStreaming,
                    "source mute toggle publishes and persists");
                ExpectArgument(() => session.SetLocalVolume(4.1f), "runtime media cap");
                ExpectArgument(() => session.SetMicVolume(float.NaN), "runtime mic rejects NaN");

                var applied = session.GetAudioSettings() with { ActivePreset = "balanced", PhoneMediaVolume = 1.2f,
                    PhoneMicVolume = 1.5f, MutePcSpeakersWhenStreaming = true };
                await session.ApplyAudioSettingsAsync(applied);
                Check(session.GetSnapshot() is { LocalVolume: 1.2f, MicVolume: 1.5f, MutePcSpeakersWhenStreaming: true },
                    "applying audio settings publishes new volumes and mute preference");
                await session.ApplyAudioSettingsAsync(session.GetAudioSettings() with { ActivePreset = "hi_fi" });
                Equal(applied with { ActivePreset = "hi_fi" }, store.Load(), "preset changes retain volumes and mute preference");
                session.SetLocalVolume(0.4f);
                Equal(1.2f, store.Load().PhoneMediaVolume, "last level is deferred until disposal");
            }
            Equal(0.4f, store.Load().PhoneMediaVolume, "session disposal flushes pending levels");
            await using (var ephemeral = new MimiWireClientSession(null, log, silentSink: true, path, ephemeralIdentity: true))
            {
                ephemeral.SetLocalVolume(1.9f);
                ephemeral.SetMicVolume(0.2f, persist: true);
                ephemeral.PersistAudioLevels();
                ephemeral.SetMutePcSpeakersWhenStreaming(false);
            }
            Check(store.Load() is { PhoneMediaVolume: 0.4f, PhoneMicVolume: 1.5f, MutePcSpeakersWhenStreaming: true },
                "ephemeral audio changes stay in memory");
            Console.WriteLine("PASS v1.0 settings compatibility, validated receiver levels, session snapshots and persistence");
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static void ExpectArgument(Action action, string detail)
    {
        try { action(); }
        catch (ArgumentException) { return; }
        throw new InvalidDataException(detail);
    }

    private static async Task CheckSpeakerMuteControllerAsync()
    {
        string directory = Directory.CreateTempSubdirectory("mimiwire-mute-").FullName;
        try
        {
            string path = Path.Combine(directory, "pending_pc_mute.json");
            var backend = new FakeEndpointMuteBackend(path);
            using (var controller = new PcSpeakerMuteController(backend, path))
            {
                int changes = 0;
                var switched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                controller.StateChanged += () =>
                {
                    Interlocked.Increment(ref changes);
                    if (controller.MutedEndpointId == "headphones")
                        switched.TrySetResult();
                };
                controller.SetDesiredMuted(true);
                Check(controller.IsMutedByController && backend.IsMuted("speaker"), "mute is owned by controller");
                Equal("speaker", controller.MutedEndpointId, "initial mute endpoint ID");
                Equal(("speaker", true, "speaker"), backend.Calls.Single(), "pending file exists before mute");
                controller.SetDesiredMuted(true);
                Equal(1, backend.Calls.Count, "repeated mute is a no-op");

                backend.SwitchDefault("headphones");
                await switched.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Check(!backend.IsMuted("speaker") && backend.IsMuted("headphones"), "switch restores old device and mutes new one");
                Equal(("speaker", false, "speaker"), backend.Calls.ToArray()[1], "restore old endpoint before replacing journal");
                Equal(("headphones", true, "headphones"), backend.Calls.ToArray()[2], "journal names new endpoint before mute");

                controller.SetDesiredMuted(false);
                Check(!controller.IsMutedByController && !backend.IsMuted("headphones") && !File.Exists(path), "unmute deletes recovery file");
                Equal(("headphones", false, "headphones"), backend.Calls.Last(), "journal remains until the restore call");
                Equal(3, changes, "ownership change notifications");
            }
            Check(backend.Disposed, "controller disposes backend");

            File.WriteAllText(path, """{"endpoint_id":"headphones"}""");
            backend = new FakeEndpointMuteBackend(path);
            backend.SetManualMute("headphones");
            using (var recovered = new PcSpeakerMuteController(backend, path))
                Check(!recovered.IsMutedByController && !backend.IsMuted("headphones") && !File.Exists(path), "startup crash recovery");
            Equal(("headphones", false, "headphones"), backend.Calls.Single(), "startup restores the recorded non-default endpoint");

            backend = new FakeEndpointMuteBackend(path);
            backend.SetManualMute("speaker");
            using (var manual = new PcSpeakerMuteController(backend, path))
            {
                manual.SetDesiredMuted(true);
                Check(!manual.IsMutedByController && !File.Exists(path), "manual mute is never recorded");
                manual.SetDesiredMuted(false);
            }
            Check(backend.IsMuted("speaker") && backend.Calls.IsEmpty, "manual mute survives stop and disposal");

            backend = new FakeEndpointMuteBackend(path) { FailMute = true };
            using (var failed = new PcSpeakerMuteController(backend, path))
            {
                failed.SetDesiredMuted(true);
                Check(!failed.IsMutedByController && !File.Exists(path), "failed mute deletes pending record");
            }
            backend = new FakeEndpointMuteBackend(path) { FailUnmute = true };
            using (var retry = new PcSpeakerMuteController(backend, path))
            {
                retry.SetDesiredMuted(true);
                retry.SetDesiredMuted(false);
                Check(retry.IsMutedByController && retry.IsRestorePending && File.Exists(path),
                    "failed live restoration stays visibly muted and pending");
                Equal(PcSpeakerRestorePendingReason.UnmuteFailed, retry.RestorePendingReason, "failed unmute has its own reason");
                backend.FailUnmute = false;
            }
            Check(!backend.IsMuted("speaker") && !File.Exists(path), "disposal retries failed restoration");

            backend = new FakeEndpointMuteBackend(path);
            using (var cleanup = new PcSpeakerMuteController(backend, path))
            {
                cleanup.SetDesiredMuted(true);
                using (var blockCleanup = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    cleanup.SetDesiredMuted(false);
                    Check(!backend.IsMuted("speaker") && !cleanup.IsMutedByController,
                        "journal cleanup failure does not imply the speaker is still muted");
                    Equal(PcSpeakerRestorePendingReason.JournalCleanupFailed, cleanup.RestorePendingReason,
                        "locked journal reports cleanup pending after successful unmute");
                }
                cleanup.SetDesiredMuted(false);
                Equal(PcSpeakerRestorePendingReason.None, cleanup.RestorePendingReason, "journal cleanup retry clears only recovered work");
            }

            // P0 #1: Failed startup recovery retains journal and retries on device arrival.
            File.WriteAllText(path, """{"endpoint_id":"usb_dac"}""");
            backend = new FakeEndpointMuteBackend(path) { FailUnmute = true };
            backend.SetManualMute("usb_dac");
            using (var failedStart = new PcSpeakerMuteController(backend, path))
            {
                Check(failedStart.IsMutedByController && failedStart.IsRestorePending && File.Exists(path),
                    "failed startup recovery retains unresolved journal");
                var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                failedStart.StateChanged += () =>
                {
                    if (!failedStart.IsRestorePending && !failedStart.IsMutedByController)
                        arrived.TrySetResult();
                };
                backend.FailUnmute = false;
                backend.TriggerEndpointsChanged();
                await arrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Check(!backend.IsMuted("usb_dac") && !File.Exists(path), "device arrival completes deferred startup recovery");
            }

            // P0 #2: Cross-session mutex prevents a second controller from recovering or deleting live journal.
            var ownerBackend = new FakeEndpointMuteBackend(path);
            var secondBackend = new FakeEndpointMuteBackend(path);
            using (var owner = new PcSpeakerMuteController(ownerBackend, path))
            {
                owner.SetDesiredMuted(true);
                Check(owner.IsMutedByController && File.Exists(path), "primary owner mutes speaker");
                using (var secondary = new PcSpeakerMuteController(secondBackend, path))
                {
                    Check(!secondary.OwnsJournal && !secondary.IsMutedByController && File.Exists(path),
                        "second controller yields ownership and does not recover live journal");
                    secondary.SetDesiredMuted(true);
                    Check(!secondary.IsMutedByController && secondBackend.Calls.IsEmpty,
                        "second controller refuses to mute while primary holds journal");
                }
                Check(owner.IsMutedByController && File.Exists(path), "second controller disposal leaves primary journal intact");
            }
            Check(!ownerBackend.IsMuted("speaker") && !File.Exists(path), "primary disposal restores and cleans journal");

            // P1 #4: Backend with unavailable notifications refuses new mutes while allowing restores.
            var unreadyBackend = new FakeEndpointMuteBackend(path) { Ready = false };
            using (var unready = new PcSpeakerMuteController(unreadyBackend, path))
            {
                unready.SetDesiredMuted(true);
                Check(!unready.IsMutedByController && !File.Exists(path), "unready backend refuses source mute");
            }

            // P1 #5: Cleared tombstone is never replayed on restart.
            File.WriteAllText(path, """{"endpoint_id":null,"cleared":true}""");
            backend = new FakeEndpointMuteBackend(path);
            backend.SetManualMute("speaker");
            using (var tombstone = new PcSpeakerMuteController(backend, path))
                Check(!tombstone.IsMutedByController && backend.IsMuted("speaker") && !File.Exists(path),
                    "cleared tombstone does not replay obsolete restore");

            // P0 #1 (read failure): Unreadable journal blocks overwriting with a new mute until read succeeds.
            File.WriteAllText(path, """{"endpoint_id":"old_dac"}""");
            backend = new FakeEndpointMuteBackend(path);
            backend.SetManualMute("old_dac");
            using (var exclusiveReadBlock = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            using (var unreadable = new PcSpeakerMuteController(backend, path))
            {
                Check(unreadable.IsRestorePending && !unreadable.IsMutedByController,
                    "unreadable startup journal stays restore-pending");
                Equal(PcSpeakerRestorePendingReason.JournalCleanupFailed, unreadable.RestorePendingReason, "journal failure has its own reason");
                unreadable.SetDesiredMuted(true);
                Check(!unreadable.IsMutedByController && !backend.IsMuted("speaker") && backend.IsMuted("old_dac"),
                    "unreadable journal refuses to overwrite or mute a new endpoint");
                exclusiveReadBlock.Dispose();
                unreadable.SetDesiredMuted(true);
                Check(!backend.IsMuted("old_dac") && backend.IsMuted("speaker") && unreadable.IsMutedByController && !unreadable.IsRestorePending,
                    "after read obstruction clears, old endpoint is recovered before muting new endpoint");
            }

            // P1 #3 (migration failure): Failed restore during A->B migration sets IsRestorePending even while _desiredMute is true.
            backend = new FakeEndpointMuteBackend(path);
            using (var mig = new PcSpeakerMuteController(backend, path))
            {
                mig.SetDesiredMuted(true);
                backend.FailUnmute = true;
                mig.SetDesiredMuted(true, "headphones");
                Check(mig.IsMutedByController && mig.IsRestorePending && !backend.IsMuted("headphones"),
                    "failed migration restore reports IsRestorePending while desiredMute remains true");
                backend.FailUnmute = false;
            }

            Console.WriteLine("PASS speaker mute journal ordering, crash recovery, cross-session mutex, device arrival retry, manual guard, migration pending and tombstones");
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private sealed class FakeEndpointMuteBackend(string journalPath) : IEndpointMuteBackend
    {
        private readonly ConcurrentDictionary<string, bool> _muted = new();
        private string _defaultId = "speaker";
        internal ConcurrentQueue<(string Id, bool Mute, string? JournalEndpoint)> Calls { get; } = new();
        internal bool FailMute { get; set; }
        internal bool FailUnmute { get; set; }
        internal bool Ready { get; set; } = true;
        internal bool Disposed { get; private set; }

        public bool IsReady => Ready;
        public event Action? DefaultRenderEndpointChanged;
        public event Action? EndpointsChanged;
        public string GetDefaultMultimediaRenderEndpointId() => Volatile.Read(ref _defaultId);
        internal void TriggerEndpointsChanged() => EndpointsChanged?.Invoke();

        public bool TryGetMute(string endpointId, out bool muted)
        {
            muted = IsMuted(endpointId);
            return true;
        }

        public bool TrySetMute(string endpointId, bool muted)
        {
            string? recorded = null;
            if (File.Exists(journalPath))
            {
                using var journal = JsonDocument.Parse(File.ReadAllBytes(journalPath));
                recorded = Str(journal.RootElement, "endpoint_id");
            }
            Calls.Enqueue((endpointId, muted, recorded));
            if (muted ? FailMute : FailUnmute)
                return false;
            _muted[endpointId] = muted;
            return true;
        }

        internal bool IsMuted(string endpointId) => _muted.GetValueOrDefault(endpointId);
        internal void SetManualMute(string endpointId) => _muted[endpointId] = true;

        internal void SwitchDefault(string endpointId)
        {
            Volatile.Write(ref _defaultId, endpointId);
            DefaultRenderEndpointChanged?.Invoke();
        }

        public void Dispose() => Disposed = true;
    }
}
