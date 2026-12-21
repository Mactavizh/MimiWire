using System.ComponentModel;
using System.IO.Compression;
using System.Text.Json;
using MimiWire.Core.Audio;
using MimiWire.Core.Config;

internal static partial class Program
{
    private static async Task CheckVirtualCableAsync()
    {
        Check(!JsonSerializer.Deserialize<AudioSettings>("{}")!.OnboardingCompleted &&
            JsonSerializer.Deserialize<AudioSettings>(JsonSerializer.Serialize(new AudioSettings { OnboardingCompleted = true }))!.OnboardingCompleted,
            "onboarding flag defaults to false for old settings and round-trips");

        using (var archiveRoot = new TestDirectory())
        {
            string destination = Path.Combine(archiveRoot.Path, "valid");
            using (var archive = MakeArchive([("Setup/VBCABLE_Setup_x64.exe", 0), ("Setup/Drivers/vbcable.inf", 0), ("Setup/Empty/", 0)]))
            {
                Equal(Path.Combine(destination, "Setup", "VBCABLE_Setup_x64.exe"), VirtualCableManager.ExtractSetup(archive, destination), "official x64 installer path");
                Check(File.Exists(Path.Combine(destination, "Setup", "Drivers", "vbcable.inf")), "driver files remain beside installer");
                Check(Directory.Exists(Path.Combine(destination, "Setup", "Empty")), "ZIP directory entries are extracted");
            }

            string[] illegalNames = ["../outside", "nested\\..\\outside", "/absolute", "C:/absolute", "C:driveRelative",
                "\\\\host\\share", "folder//file", "dot/./file", "NUL.txt", "foo.txt:stream", "folder./file", "folder /file",
                "VBCABLE_setup_x64.exe", "VBCABLE_Setup_x64.exe/file", "other/VBCABLE_Setup_x64.exe"];
            foreach (string illegal in illegalNames)
            {
                using var archive = MakeArchive([("VBCABLE_Setup_x64.exe", 0), (illegal, 0)]);
                CheckRejected(archive, illegal);
            }
            using var symlink = MakeArchive([("VBCABLE_Setup_x64.exe", 0), ("linked", unchecked((int)0xA1FF0000))]);
            CheckRejected(symlink, "symlink");
            using var reparsePoint = MakeArchive([("VBCABLE_Setup_x64.exe", 0), ("linked", (int)FileAttributes.ReparsePoint)]);
            CheckRejected(reparsePoint, "Windows reparse point");

            void CheckRejected(ZipArchive archive, string name)
            {
                string rejected = Path.Combine(archiveRoot.Path, "rejected");
                try { _ = VirtualCableManager.ExtractSetup(archive, rejected); }
                catch (InvalidDataException)
                {
                    Check(!Directory.Exists(rejected), $"no files extracted before rejecting {name}");
                    return;
                }
                throw new InvalidOperationException($"Unsafe archive entry was accepted: {name}");
            }
        }

        foreach (bool install in new[] { true, false })
        {
            using var state = new TestDirectory();
            string pendingPath = Path.Combine(state.Path, "pending.json");
            var backend = new FakeCableDefaults();
            var manager = new VirtualCableManager(backend, pendingPath);
            var installerExit = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var operation = manager.RunInstallerAndRestoreAsync(install, () =>
            {
                backend.Events.Add("start");
                Check(File.Exists(pendingPath), "pending state is durable before launching the installer");
                return installerExit.Task;
            }, progress => backend.Events.Add(progress.ToString()));
            Check(backend.Events.SequenceEqual(["capture", "WaitingForInstaller", "start"]) && !operation.IsCompleted,
                "snapshot both audio flows before launch and wait for installer exit");
            installerExit.SetResult(install ? 0 : 17);
            var result = await operation;
            Check(backend.Events.SequenceEqual(["capture", "WaitingForInstaller", "start", "RestoringDefaults", "restore"]),
                "restore defaults after both successful installation and unsuccessful uninstallation");
            Check(ReferenceEquals(backend.Snapshot, backend.Restored) && backend.Uninstalling == !install,
                "restore the four original flow/role pairs exactly as captured");
            Equal(install ? 0 : 17, result.ExitCode, "preserve installer exit status");
            Equal(1, result.UnrestoredDefaults, "report an endpoint that could not be restored");
            Check(File.Exists(pendingPath) && result.PendingChange?.Stage == (install ? PendingVirtualCableStage.Confirmed : PendingVirtualCableStage.RestoreOnly),
                "failed uninstall with missing defaults leaves only a recovery record");
        }

        await CheckCableVerificationAsync();
        await CheckFailedCableInstallAsync();
        await CheckInterruptedCableInstallAsync();
        await CheckLockedCableJournalAsync();

        using var cancelledState = new TestDirectory();
        string cancelledPath = Path.Combine(cancelledState.Path, "pending.json");
        var cancelledBackend = new FakeCableDefaults();
        var cancelled = await new VirtualCableManager(cancelledBackend, cancelledPath).RunInstallerAndRestoreAsync(true,
            () => Task.FromException<int>(new Win32Exception(1223)), _ => { });
        Check(cancelled.Cancelled && cancelledBackend.Events.SequenceEqual(["capture"]) && !File.Exists(cancelledPath),
            "UAC cancellation leaves defaults untouched and removes pending state");

        foreach (bool install in new[] { true, false })
        {
            using var state = new TestDirectory();
            string pendingPath = Path.Combine(state.Path, "pending.json");
            var original = new RestartCableDefaults();
            const string bootA = "11111111-2222-3333-4444-555555555555";
            const string bootB = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
            var manager = new VirtualCableManager(original, pendingPath, () => bootA);
            // Start with empty S3 (autoSelectCableMic: true), then simulate user manually picking another S3 before reboot.
            var result = await manager.RunInstallerAndRestoreAsync(install, () => Task.FromResult(3010), _ => { },
                autoSelectCableMic: true);
            Check(result.PendingChange is { RequiresReboot: true, InstallerBootSessionId: bootA } &&
                result.PendingChange.AutoSelectCableMic == install,
                "reboot-required installer result persists kernel boot session id and initial auto-select flag");

            var beforeReboot = new RestartCableDefaults();
            var sameBootManager = new VirtualCableManager(beforeReboot, pendingPath, () => bootA);
            var sameBootPending = sameBootManager.LoadPendingChange()!;
            int? held = await sameBootManager.TryCompletePendingChangeAsync(sameBootPending, install, install,
                () => throw new InvalidOperationException("must not finalize 3010 recovery before OS reboot"));
            Check(held is null && File.Exists(pendingPath) && beforeReboot.Restored.Count == 0,
                "3010 recovery record stays durable in the same kernel boot session regardless of clock changes");

            if (install)
            {
                // Verify missing boot session ID on a 3010 record backfills current boot ID and stays durable until reboot.
                using var missingBootDir = new TestDirectory();
                string missingBootPath = Path.Combine(missingBootDir.Path, "pending_legacy.json");
                var noBootMgr = new VirtualCableManager(new RestartCableDefaults(), missingBootPath, () => null);
                var noBootResult = await noBootMgr.RunInstallerAndRestoreAsync(true, () => Task.FromResult(3010), _ => { });
                Check(noBootResult.PendingChange is { RequiresReboot: true, InstallerBootSessionId: null },
                    "failed boot session read still persists RequiresReboot");
                var backfillMgr = new VirtualCableManager(new RestartCableDefaults(), missingBootPath, () => bootA);
                int? backfilled = await backfillMgr.TryCompletePendingChangeAsync(backfillMgr.LoadPendingChange()!, true, true,
                    () => throw new InvalidOperationException("must hold record and backfill boot ID instead of deleting"));
                Check(backfilled is null && backfillMgr.LoadPendingChange()?.InstallerBootSessionId == bootA,
                    "missing boot session ID backfills current boot ID on disk and preserves journal");

                // Simulate manual S3 selection queued behind an in-flight recovery observer right before shutdown.
                using var gate = new SemaphoreSlim(1);
                await gate.WaitAsync();
                bool exiting = false;
                var queuedPersist = Task.Run(async () =>
                {
                    await gate.WaitAsync();
                    try
                    {
                        var updated = sameBootManager.DisableAutoSelectCableMic(sameBootPending);
                        Check(!updated.AutoSelectCableMic, "queued manual S3 selection clears AutoSelectCableMic even after shutdown begins");
                    }
                    finally { gate.Release(); }
                });
                exiting = true;
                Check(exiting, "shutdown flagged while manual S3 persist is waiting on lock");
                gate.Release();
                await queuedPersist;
            }

            var afterRestart = new RestartCableDefaults();
            afterRestart.Current[(0, 0)] = install ? new(0, 0, "cable-render", IsVbCable: true) : null;
            afterRestart.Current[(1, 0)] = install ? new(1, 0, "cable-capture", IsVbCable: true) : null;
            afterRestart.Current[(1, 1)] = new(1, 1, "user-selected-mic");
            var restarted = new VirtualCableManager(afterRestart, pendingPath, () => bootB);
            var pending = restarted.LoadPendingChange()!;
            Check(pending.Install == install && pending.Defaults.SequenceEqual(original.Snapshot) && !pending.AutoSelectCableMic,
                "a new manager loads the operation, original defaults and persisted manual-S3 override after reboot");

            int? waiting = await restarted.TryCompletePendingChangeAsync(pending, install, !install,
                () => throw new InvalidOperationException("S3 must wait for both VB-Cable endpoints"));
            Check(waiting is null && File.Exists(pendingPath) && afterRestart.Restored.Count == 0,
                "an incomplete endpoint change leaves the journal and defaults alone");

            bool reconciledS3 = false;
            int? restored = await restarted.TryCompletePendingChangeAsync(pending, install, install, () =>
            {
                Check(afterRestart.Restored.SequenceEqual(["speakers", "mic"]) && File.Exists(pendingPath),
                    "system defaults are restored before reconciling S3 and clearing the journal");
                reconciledS3 = true;
                return Task.CompletedTask;
            });
            Check(restored == 0 && reconciledS3 && afterRestart.Current[(1, 1)]?.Id == "user-selected-mic",
                "restart recovery preserves a different default device selected by the user");
            Check(restarted.LoadPendingChange() is null && !Directory.EnumerateFileSystemEntries(state.Path).Any(),
                "completed recovery leaves no journal or temporary file");
        }
        Console.WriteLine("PASS VB-Cable signature gate, failed setup recovery, locked cleanup, 3010 cross-reboot durability, manual S3 protection, default recovery and cleanup");
    }

    private static async Task CheckCableVerificationAsync()
    {
        foreach (string entity in new[] { "BUREL VINCENT Entrepreneur individuel", "VB-Audio Software" })
            Check(VirtualCableManager.IsVbAudioPublisher(new($"CN={entity}, O={entity}, C=FR")),
                $"accept the authenticated French publisher {entity}");
        const string valid = "CN=VB-Audio Software, O=VB-Audio Software, C=FR";
        foreach (string subject in new[]
        {
            "CN=VB-Audio", "CN=VB-Audio, O=Other Corp, C=US", "CN=VB-Audio, O=VB-Audio, C=FR",
            "CN=VB-Audio Software, C=FR", "CN=VB-Audio Software, O=VB-Audio Software",
            "CN=VB-Audio Software, O=VB-Audio Software, C=US", "O=VB-Audio Software, C=FR",
            "CN=VB-Audio Software, O=BUREL VINCENT Entrepreneur individuel, C=FR",
            "CN=Other VB-Audio Software, OU=VB-Audio", "CN=Microsoft Corporation",
            valid + ", CN=Other", valid + ", O=Other", valid + ", C=US", valid + ", OU=Test + O=Other"
        })
            Check(!VirtualCableManager.IsVbAudioPublisher(new(subject)), $"reject ambiguous or incomplete subject {subject}");

        Equal(VirtualCableVerificationFailure.CertificateRevoked,
            VirtualCableManager.ClassifyWinTrustStatus(unchecked((int)0x800B010C)), "classify CERT_E_REVOKED");
        Equal(VirtualCableVerificationFailure.RevocationCheckUnavailable,
            VirtualCableManager.ClassifyWinTrustStatus(unchecked((int)0x80092013)), "classify CRYPT_E_REVOCATION_OFFLINE");
        Equal(VirtualCableVerificationFailure.RevocationCheckUnavailable,
            VirtualCableManager.ClassifyWinTrustStatus(unchecked((int)0x800B010E)), "classify CERT_E_REVOCATION_FAILURE");
        Equal(VirtualCableVerificationFailure.UntrustedSignature,
            VirtualCableManager.ClassifyWinTrustStatus(unchecked((int)0x800B0100)), "classify TRUST_E_NOSIGNATURE");

        foreach (bool? trusted in new bool?[] { null, false, true })
        {
            using var state = new TestDirectory();
            string path = Path.Combine(state.Path, "pending.json");
            var events = new List<string>();
            string? setup = null;
            FileStream? locked = null;
            var manager = new VirtualCableManager(new RestartCableDefaults(), path,
                downloadSetup: root =>
                {
                    using var archive = MakeArchive([("VBCABLE_Setup_x64.exe", 0)]);
                    setup = VirtualCableManager.ExtractSetup(archive, root);
                    events.Add("extracted");
                    return Task.FromResult(setup);
                },
                verifySetup: trusted is null ? null : file =>
                {
                    Check(file == setup && File.Exists(file), "verify the extracted executable");
                    events.Add("verified");
                    return trusted.Value;
                },
                launchInstaller: info =>
                {
                    events.Add("launch");
                    Check(info.FileName == setup && info.Verb == "runas" && info.UseShellExecute,
                        "only elevate the verified executable");
                    locked = File.OpenRead(info.FileName);
                    return Task.FromResult(31);
                });
            try
            {
                var result = await manager.ChangeAsync(true, _ => { });
                Check(trusted == true && events.SequenceEqual(["extracted", "verified", "launch"]),
                    "verify before requesting elevation");
                Check(result is { ExitCode: 31, Cancelled: false, UnrestoredDefaults: 0, PendingChange: null } &&
                    File.Exists(setup), "locked extraction directory cannot mask the installer result");
            }
            catch (VirtualCableVerificationException) when (trusted != true)
            {
                Check(events.SequenceEqual(trusted is null ? ["extracted"] : ["extracted", "verified"]) &&
                    !File.Exists(path) && !File.Exists(setup),
                    "real WinVerifyTrust on unsigned EXE and injected rejection both prevent launch and journaling");
            }
            finally
            {
                if (locked is not null)
                {
                    locked.Dispose();
                    Directory.Delete(Path.GetDirectoryName(setup!)!, recursive: true);
                }
            }
        }
    }

    private static async Task CheckFailedCableInstallAsync()
    {
        using var state = new TestDirectory();
        string path = Path.Combine(state.Path, "pending.json");
        var manager = new VirtualCableManager(new RestartCableDefaults(), path);
        var clean = await manager.RunInstallerAndRestoreAsync(true, () => Task.FromResult(17), _ => { });
        Check(clean is { ExitCode: 17, Cancelled: false, UnrestoredDefaults: 0, PendingChange: null } &&
            !File.Exists(path), "failed installation with restored defaults clears the journal");

        var original = new FakeCableDefaults();
        var failed = await new VirtualCableManager(original, path)
            .RunInstallerAndRestoreAsync(true, () => Task.FromResult(23), _ => { });
        Check(failed is { ExitCode: 23, Cancelled: false, UnrestoredDefaults: 1 } && File.Exists(path),
            "failed installation must preserve both the error and the recovery journal");
        var devices = new RestartCableDefaults();
        devices.Current[(0, 0)] = null;
        devices.Current[(1, 1)] = new(1, 1, "manual mic");
        var restarted = new VirtualCableManager(devices, path);
        var recovery = restarted.LoadPendingChange()!;
        Check(failed.PendingChange is { Stage: PendingVirtualCableStage.RestoreOnly, AutoSelectCableMic: false } &&
            recovery.Stage == PendingVirtualCableStage.RestoreOnly && recovery.Defaults.SequenceEqual(original.Snapshot) && !recovery.RequiresReboot &&
            !recovery.AutoSelectCableMic, "failed setup only retries original defaults after restart");
        static Task NoSelection() => throw new InvalidOperationException("failed setup must never reconcile S3");
        int? waiting = await new VirtualCableManager(original, path)
            .TryCompletePendingChangeAsync(recovery, true, true, NoSelection);
        Check(waiting == 1 && File.Exists(path), "retry missing defaults even if both cable endpoints appear");
        int? restored = await restarted.TryCompletePendingChangeAsync(recovery, false, false, NoSelection);
        Check(restored == 0 && devices.Restored.SequenceEqual(["speakers"]) &&
            devices.Current[(1, 1)]?.Id == "manual mic" && !File.Exists(path),
            "recover without cable endpoints, preserve manual choices and clear the record");
    }

    private static async Task CheckInterruptedCableInstallAsync()
    {
        using var state = new TestDirectory();
        string path = Path.Combine(state.Path, "pending_vb_cable.json");
        var defaults = new RestartCableDefaults();
        async Task Recover()
        {
            var devices = new RestartCableDefaults();
            devices.Current[(0, 0)] = null;
            var restarted = new VirtualCableManager(devices, path);
            var pending = restarted.LoadPendingChange()!;
            Check(pending is { Stage: PendingVirtualCableStage.RestoreOnly, AutoSelectCableMic: false,
                RequiresReboot: false }, "unconfirmed installer can only restore defaults");
            int? result = await restarted.TryCompletePendingChangeAsync(pending, true, true,
                () => throw new InvalidOperationException("unconfirmed setup must never select CABLE Input"));
            Check(result == 0 && devices.Restored.SequenceEqual(["speakers"]) && !File.Exists(path),
                "recover the original default even when cable endpoints exist");
        }

        File.WriteAllText(path, $$"""{"Install":true,"Defaults":{{JsonSerializer.Serialize(defaults.Snapshot)}},"AutoSelectCableMic":true}""");
        await Recover();
        File.WriteAllText(path, JsonSerializer.Serialize(new PendingVirtualCableChange(true, defaults.Snapshot,
            RequiresReboot: true, InstallerBootSessionId: "old-boot")));
        await Recover();

        // Legacy v2.0.1 boolean JSON must map accurately to the 3-state enum.
        File.WriteAllText(path, $$"""{"Install":true,"Defaults":{{JsonSerializer.Serialize(defaults.Snapshot)}},"AutoSelectCableMic":true,"RestoreDefaultsOnly":false,"InstallerConfirmed":true,"Completed":false}""");
        Check(new VirtualCableManager(defaults, path).LoadPendingChange() is { Stage: PendingVirtualCableStage.Confirmed, AutoSelectCableMic: true },
            "legacy confirmed boolean journal migrates to Confirmed stage");
        File.WriteAllText(path, $$"""{"Install":true,"Defaults":{{JsonSerializer.Serialize(defaults.Snapshot)}},"AutoSelectCableMic":false,"RestoreDefaultsOnly":true,"InstallerConfirmed":false,"Completed":true}""");
        Check(new VirtualCableManager(defaults, path).LoadPendingChange() is null && !File.Exists(path),
            "legacy completed boolean journal is cleaned up on load");

        string livePath = Path.Combine(state.Path, "live.json");
        var manager = new VirtualCableManager(defaults, livePath);
        await manager.RunInstallerAndRestoreAsync(true, () =>
        {
            File.Copy(livePath, path); // Snapshot exactly what survives a crash during setup.
            Check(JsonSerializer.Deserialize<PendingVirtualCableChange>(File.ReadAllText(path)) is
                { Stage: PendingVirtualCableStage.RestoreOnly, AutoSelectCableMic: false },
                "pre-launch journal is restore-only on disk");
            return Task.FromResult(0);
        }, _ => { });
        Check(manager.LoadPendingChange() is { Stage: PendingVirtualCableStage.Confirmed, AutoSelectCableMic: true },
            "only successful exit enables auto-selection");
        await Recover();
    }

    private static async Task CheckLockedCableJournalAsync()
    {
        using var state = new TestDirectory();
        string path = Path.Combine(state.Path, "pending_vb_cable.json");
        var devices = new RestartCableDefaults();
        var manager = new VirtualCableManager(devices, path);
        static Task NoSelection() => throw new InvalidOperationException("cleanup must never replay S3");
        FileStream? locked = null;
        try
        {
            var result = await manager.RunInstallerAndRestoreAsync(true, () =>
            {
                locked = File.OpenRead(path);
                return Task.FromResult(29);
            }, _ => { });
            Check(result is { ExitCode: 29, Cancelled: false, UnrestoredDefaults: 0,
                PendingChange: { Stage: PendingVirtualCableStage.Completed, AutoSelectCableMic: false } } &&
                File.Exists(path), "preserve installer failure and retry only cleanup while locked");
        }
        finally { locked?.Dispose(); }
        Check(new VirtualCableManager(devices, path).LoadPendingChange() is null && !File.Exists(path),
            "relaunch retires the locked failed-install journal without restoring again");

        foreach (var share in new[] { FileShare.ReadWrite, FileShare.Read })
        {
            manager = new VirtualCableManager(devices, path);
            var result = await manager.RunInstallerAndRestoreAsync(true, () => Task.FromResult(0), _ => { });
            Check(result is { ExitCode: 0, PendingChange: { Stage: PendingVirtualCableStage.Confirmed, AutoSelectCableMic: true } },
                "successful installer arms one S3 selection");
            var pending = result.PendingChange!;
            int selections = 0;
            int restores = devices.RestoreCalls;
            PendingVirtualCableChange cleanup;
            using (File.Open(path, FileMode.Open, FileAccess.Read, share))
            {
                int? completed = await manager.TryCompletePendingChangeAsync(pending, true, true, () =>
                {
                    selections++;
                    return Task.CompletedTask;
                });
                Check(completed is null && File.Exists(path) && File.Exists(path + ".completed") &&
                    selections == 1 && devices.RestoreCalls == restores + 1,
                    "perform recovery once and write completion marker when journal cannot be deleted");
                var restarted = new VirtualCableManager(devices, path);
                cleanup = manager.LoadPendingChange()!;
                Check(cleanup is { Stage: PendingVirtualCableStage.Completed, AutoSelectCableMic: false } &&
                    restarted.LoadPendingChange() is { Stage: PendingVirtualCableStage.Completed, AutoSelectCableMic: false },
                    "locked journal exposes Completed cleanup state across restarts");
                Check(await manager.TryCompletePendingChangeAsync(pending, true, true, NoSelection) is null,
                    "a repeated observation cannot replay the original pending action");
            }
            Check(await manager.TryCompletePendingChangeAsync(cleanup, false, false, NoSelection) == 0,
                "unlock allows cleanup without requiring cable endpoints");
            Check(new VirtualCableManager(devices, path).LoadPendingChange() is null &&
                !Directory.EnumerateFileSystemEntries(state.Path).Any() && devices.RestoreCalls == restores + 1 && selections == 1,
                "relaunch never repeats restored defaults or auto-selection and retires completion markers");
        }

        // Stale Completed state from install A must never delete install B's live RestoreOnly journal during B.
        const string bootA = "11111111-2222-3333-4444-555555555555";
        var raceManager = new VirtualCableManager(devices, path, () => bootA);
        PendingVirtualCableChange staleCompleted;
        FileStream? lockA = null;
        try
        {
            var failedA = await raceManager.RunInstallerAndRestoreAsync(true, () =>
            {
                lockA = File.OpenRead(path);
                return Task.FromResult(29);
            }, _ => { });
            staleCompleted = failedA.PendingChange!;
            Check(staleCompleted is { Stage: PendingVirtualCableStage.Completed } && File.Exists(path + ".completed"),
                "failed install A while locked leaves Completed state and marker");
        }
        finally { lockA?.Dispose(); }

        var installerB = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var runB = raceManager.RunInstallerAndRestoreAsync(true, () => installerB.Task, _ => { });
        Check(File.Exists(path) && !File.Exists(path + ".completed"),
            "starting install B retires A's marker and writes B's RestoreOnly journal");

        // Simulate a stale device-change callback passing A's Completed state while B is waiting for installer exit.
        Check(await raceManager.TryCompletePendingChangeAsync(staleCompleted, false, false, NoSelection) is null,
            "stale Completed state must not claim cleanup over B's live journal");
        Check(File.Exists(path) && new VirtualCableManager(devices, path, () => bootA).LoadPendingChange() is
            { Stage: PendingVirtualCableStage.RestoreOnly, Install: true } &&
            new VirtualCableManager(devices, path, () => bootA).LoadPendingChange()!.Defaults.SequenceEqual(devices.Snapshot),
            "simulated restart mid-install still reads back B's RestoreOnly snapshot");

        installerB.SetResult(3010);
        var resultB = await runB;
        Check(resultB is { ExitCode: 3010, PendingChange: { Stage: PendingVirtualCableStage.Confirmed, RequiresReboot: true, InstallerBootSessionId: bootA } } &&
            new VirtualCableManager(devices, path, () => bootA).LoadPendingChange() is
            { Stage: PendingVirtualCableStage.Confirmed, RequiresReboot: true, InstallerBootSessionId: bootA },
            "install B exiting with 3010 preserves Confirmed reboot journal");
    }

    private sealed class RestartCableDefaults : IDefaultAudioDeviceRestorer
    {
        internal IReadOnlyList<DefaultAudioEndpoint> Snapshot { get; } =
            [new(0, 0, "speakers"), new(0, 1, "headphones"), new(1, 0, "mic"), new(1, 1, "headset mic")];
        internal Dictionary<(int, int), DefaultAudioEndpoint?> Current { get; }
        internal List<string> Restored { get; } = [];
        internal int RestoreCalls { get; private set; }

        internal RestartCableDefaults() => Current = Snapshot.ToDictionary(endpoint => (endpoint.Flow, endpoint.Role),
            endpoint => (DefaultAudioEndpoint?)endpoint);

        public IReadOnlyList<DefaultAudioEndpoint> CaptureDefaults() => Snapshot;

        public int RestoreDefaults(IReadOnlyList<DefaultAudioEndpoint> snapshot, bool uninstalling)
        {
            RestoreCalls++;
            return DefaultAudioDeviceRestorer.RestoreDefaults(snapshot, uninstalling,
                (flow, role) => Current[(flow, role)], _ => true, endpoint =>
                {
                    Current[(endpoint.Flow, endpoint.Role)] = endpoint;
                    Restored.Add(endpoint.Id);
                });
        }
    }

    private static ZipArchive MakeArchive((string Name, int Attributes)[] entries)
    {
        var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, attributes) in entries)
            {
                var entry = archive.CreateEntry(name);
                entry.ExternalAttributes = attributes;
                if (!name.EndsWith('/'))
                {
                    using var file = entry.Open();
                    file.WriteByte(42);
                }
            }
        }
        stream.Position = 0;
        return new ZipArchive(stream, ZipArchiveMode.Read);
    }

    private sealed class TestDirectory : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("MimiWire-VBCable-Test-");
        internal string Path => directory.FullName;
        public void Dispose() => directory.Delete(recursive: true);
    }

    private sealed class FakeCableDefaults : IDefaultAudioDeviceRestorer
    {
        internal readonly List<string> Events = [];
        internal readonly DefaultAudioEndpoint[] Snapshot =
            [new(0, 0, "speakers"), new(0, 1, "headphones"), new(1, 0, "mic"), new(1, 1, "headset mic")];
        internal IReadOnlyList<DefaultAudioEndpoint>? Restored;
        internal bool Uninstalling;

        public IReadOnlyList<DefaultAudioEndpoint> CaptureDefaults()
        {
            Events.Add("capture");
            return Snapshot;
        }

        public int RestoreDefaults(IReadOnlyList<DefaultAudioEndpoint> snapshot, bool uninstalling)
        {
            Events.Add("restore");
            Restored = snapshot;
            Uninstalling = uninstalling;
            return 1;
        }
    }
}
