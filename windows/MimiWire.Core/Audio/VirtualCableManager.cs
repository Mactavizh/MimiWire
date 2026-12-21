using System.ComponentModel;
using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace MimiWire.Core.Audio;

internal enum VirtualCableVerificationFailure
{
    UntrustedSignature,
    CertificateRevoked,
    RevocationCheckUnavailable,
    PublisherMismatch
}

internal sealed class VirtualCableVerificationException(
    VirtualCableVerificationFailure failure = VirtualCableVerificationFailure.UntrustedSignature,
    int winTrustStatus = 0) : Exception
{
    internal VirtualCableVerificationFailure Failure { get; } = failure;
    internal int WinTrustStatus { get; } = winTrustStatus;
}

internal enum VirtualCableProgress { Downloading, WaitingForInstaller, RestoringDefaults }

[JsonConverter(typeof(JsonStringEnumConverter<PendingVirtualCableStage>))]
internal enum PendingVirtualCableStage { RestoreOnly, Confirmed, Completed }

internal sealed record PendingVirtualCableChange(
    bool Install,
    IReadOnlyList<DefaultAudioEndpoint> Defaults,
    bool RequiresReboot = false,
    string? InstallerBootSessionId = null,
    bool AutoSelectCableMic = true,
    PendingVirtualCableStage Stage = PendingVirtualCableStage.RestoreOnly);
internal readonly record struct VirtualCableResult(int ExitCode, bool Cancelled, int UnrestoredDefaults,
    PendingVirtualCableChange? PendingChange);

internal sealed class VirtualCableManager(
    IDefaultAudioDeviceRestorer defaults,
    string? pendingPath = null,
    Func<string?>? bootSessionId = null,
    Func<string, Task<string>>? downloadSetup = null,
    Func<string, bool>? verifySetup = null,
    Func<ProcessStartInfo, Task<int>>? launchInstaller = null)
{
    private const int SystemBootEnvironmentInformation = 90;
    internal const string Homepage = "https://vb-audio.com/Cable/";
    private const string SetupFile = "VBCABLE_Setup_x64.exe";
    private const string DownloadRoot = "https://download.vb-audio.com/Download_CABLE/VBCABLE_Driver_Pack";
    private readonly string _pendingPath = pendingPath ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MimiWire", "pending_vb_cable.json");
    private readonly Func<string?> _bootSessionId = bootSessionId ?? DefaultBootSessionId;
    private string CompletionMarker => _pendingPath + ".completed";

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(int infoClass, byte[] buffer, int length, out int returnLength);

    private static string? DefaultBootSessionId()
    {
        byte[] buffer = new byte[32];
        int status = NtQuerySystemInformation(SystemBootEnvironmentInformation, buffer, buffer.Length, out int returnLength);
        return status == 0 && returnLength >= 16 ? new Guid(buffer.AsSpan(0, 16)).ToString("D") : null;
    }
    private static readonly HttpClient DownloadClient = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(30),
        MaxResponseContentBufferSize = 16 * 1024 * 1024
    };

    internal async Task<VirtualCableResult> ChangeAsync(bool install, Action<VirtualCableProgress> report,
        bool autoSelectCableMic = true)
    {
        report(VirtualCableProgress.Downloading);
        var temp = Directory.CreateTempSubdirectory("MimiWire-VBCable-");
        try
        {
            string setup = await (downloadSetup ?? DownloadSetupAsync)(temp.FullName).ConfigureAwait(false);
            // Deny changes to the executable between verification and elevation.
            using var guard = File.OpenRead(setup);
            if (verifySetup is not null)
            {
                if (!verifySetup(setup)) throw new VirtualCableVerificationException();
            }
            else
                VerifySetupOrThrow(setup);

            var info = new ProcessStartInfo(setup, install ? "-i -h" : "-u -h")
            {
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = Path.GetDirectoryName(setup)!
            };
            return await RunInstallerAndRestoreAsync(install, () => (launchInstaller ?? LaunchInstallerAsync)(info),
                report, autoSelectCableMic).ConfigureAwait(false);
        }
        finally { TryCleanup(() => temp.Delete(recursive: true)); }
    }

    private static async Task<int> LaunchInstallerAsync(ProcessStartInfo info)
    {
        using var installer = Process.Start(info) ?? throw new InvalidOperationException("VB-Cable setup did not start.");
        await installer.WaitForExitAsync().ConfigureAwait(false);
        return installer.ExitCode;
    }

    internal static bool IsVbAudioPublisher(X500DistinguishedName subject)
    {
        const string cn = "2.5.4.3", organization = "2.5.4.10", country = "2.5.4.6";
        var fields = new Dictionary<string, string>();
        foreach (var attribute in subject.EnumerateRelativeDistinguishedNames())
        {
            if (attribute.HasMultipleElements) return false;
            string? oid = attribute.GetSingleElementType().Value;
            if (oid is not (cn or organization or country)) continue;
            if (attribute.GetSingleElementValue() is not { } value || !fields.TryAdd(oid, value)) return false;
        }
        return fields.GetValueOrDefault(country) == "FR" && fields.TryGetValue(cn, out string? name) &&
            name.Equals(fields.GetValueOrDefault(organization), StringComparison.OrdinalIgnoreCase) &&
            (name.Equals("BUREL VINCENT Entrepreneur individuel", StringComparison.OrdinalIgnoreCase) ||
             name.Equals("VB-Audio Software", StringComparison.OrdinalIgnoreCase));
    }

    internal static VirtualCableVerificationFailure ClassifyWinTrustStatus(int status) => status switch
    {
        unchecked((int)0x800B010C) => VirtualCableVerificationFailure.CertificateRevoked, // CERT_E_REVOKED
        unchecked((int)0x80092013) or unchecked((int)0x800B010E) or unchecked((int)0x80092012)
            => VirtualCableVerificationFailure.RevocationCheckUnavailable, // CRYPT_E_REVOCATION_OFFLINE / CERT_E_REVOCATION_FAILURE / CRYPT_E_NO_REVOCATION_CHECK
        _ => VirtualCableVerificationFailure.UntrustedSignature
    };

    private static unsafe void VerifySetupOrThrow(string path)
    {
        Guid action = new("00AAC56B-CD44-11D0-8CC2-00C04FC295EE"); // WINTRUST_ACTION_GENERIC_VERIFY_V2
        fixed (char* name = path)
        {
            var file = new WinTrustFileInfo { Size = (uint)sizeof(WinTrustFileInfo), Path = name };
            var data = new WinTrustData
            {
                Size = (uint)sizeof(WinTrustData),
                UiChoice = 2, // WTD_UI_NONE
                UnionChoice = 1, // WTD_CHOICE_FILE
                File = &file,
                StateAction = 1, // WTD_STATEACTION_VERIFY
                ProviderFlags = 0x80 // WTD_REVOCATION_CHECK_CHAIN_EXCLUDE_ROOT
            };
            try
            {
                int status = WinVerifyTrust(-1, &action, &data);
                if (status != 0)
                    throw new VirtualCableVerificationException(ClassifyWinTrustStatus(status), status);
                if (data.State == 0)
                    throw new VirtualCableVerificationException(VirtualCableVerificationFailure.UntrustedSignature);
                // Read the exact leaf authenticated by WinTrust, including for multi-signed files.
                nint provider = WTHelperProvDataFromStateData(data.State);
                if (provider == 0)
                    throw new VirtualCableVerificationException(VirtualCableVerificationFailure.UntrustedSignature);
                nint signer = WTHelperGetProvSignerFromChain(provider, 0, 0, 0);
                if (signer == 0)
                    throw new VirtualCableVerificationException(VirtualCableVerificationFailure.UntrustedSignature);
                var leaf = WTHelperGetProvCertFromChain(signer, 0);
                if (leaf == null || leaf->Certificate == 0)
                    throw new VirtualCableVerificationException(VirtualCableVerificationFailure.UntrustedSignature);
                using var certificate = new X509Certificate2(leaf->Certificate);
                if (!IsVbAudioPublisher(certificate.SubjectName))
                    throw new VirtualCableVerificationException(VirtualCableVerificationFailure.PublisherMismatch);
            }
            catch (CryptographicException)
            {
                throw new VirtualCableVerificationException(VirtualCableVerificationFailure.UntrustedSignature);
            }
            finally
            {
                data.StateAction = 2; // WTD_STATEACTION_CLOSE
                WinVerifyTrust(-1, &action, &data);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct WinTrustFileInfo
    {
        public uint Size;
        public char* Path;
        public nint File, KnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct WinTrustData
    {
        public uint Size;
        public nint PolicyCallbackData, SipClientData;
        public uint UiChoice, RevocationChecks, UnionChoice;
        public WinTrustFileInfo* File;
        public uint StateAction;
        public nint State, UrlReference;
        public uint ProviderFlags, UiContext;
        public nint SignatureSettings;
    }

    // Only the initial fields of the provider-owned CRYPT_PROVIDER_CERT are read.
    [StructLayout(LayoutKind.Sequential)]
    private struct ProviderCert
    {
        public uint Size;
        public nint Certificate;
    }

    [DllImport("wintrust.dll")]
    private static extern unsafe int WinVerifyTrust(nint window, Guid* action, WinTrustData* data);
    [DllImport("wintrust.dll")]
    private static extern nint WTHelperProvDataFromStateData(nint state);
    [DllImport("wintrust.dll")]
    private static extern nint WTHelperGetProvSignerFromChain(nint provider, uint index, int counterSigner, uint counterIndex);
    [DllImport("wintrust.dll")]
    private static extern unsafe ProviderCert* WTHelperGetProvCertFromChain(nint signer, uint index);

    internal async Task<VirtualCableResult> RunInstallerAndRestoreAsync(bool install, Func<Task<int>> runInstaller,
        Action<VirtualCableProgress> report, bool autoSelectCableMic = true)
    {
        // Until success is confirmed, even an undeletable journal may only restore defaults.
        var pending = new PendingVirtualCableChange(install, defaults.CaptureDefaults(),
            AutoSelectCableMic: false, Stage: PendingVirtualCableStage.RestoreOnly);
        // Never discard the restart guard while a previous journal is still locked.
        if (File.Exists(CompletionMarker))
        {
            File.Delete(_pendingPath);
            File.Delete(CompletionMarker);
        }
        SavePendingChange(pending);
        bool cancelled = false;
        int exitCode = -1, unrestored = 0;
        PendingVirtualCableChange? remaining = null;
        try
        {
            report(VirtualCableProgress.WaitingForInstaller);
            exitCode = await runInstaller().ConfigureAwait(false);
            if (InstallerSucceeded(exitCode))
            {
                bool reboot = exitCode is 1641 or 3010;
                pending = pending with
                {
                    Stage = PendingVirtualCableStage.Confirmed,
                    AutoSelectCableMic = install && autoSelectCableMic,
                    RequiresReboot = reboot,
                    InstallerBootSessionId = reboot ? _bootSessionId() : null
                };
                SavePendingChange(pending);
            }
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 1223) { cancelled = true; }
        finally
        {
            if (!cancelled)
            {
                report(VirtualCableProgress.RestoringDefaults);
                unrestored = RestoreDefaults(pending);
            }
            remaining = pending.Stage == PendingVirtualCableStage.RestoreOnly && unrestored == 0
                ? (FinishRecovery() ? null : AsCompleted(pending))
                : pending;
        }
        return new(exitCode, cancelled, unrestored, remaining);
    }

    internal static PendingVirtualCableChange? DeserializePendingChange(byte[] utf8)
    {
        var pending = JsonSerializer.Deserialize<PendingVirtualCableChange>(utf8);
        if (pending is null) return null;
        using var doc = JsonDocument.Parse(utf8);
        var root = doc.RootElement;
        if (!root.TryGetProperty(nameof(PendingVirtualCableChange.Stage), out _))
        {
            bool completed = root.TryGetProperty("Completed", out var c) && c.ValueKind == JsonValueKind.True;
            bool confirmed = root.TryGetProperty("InstallerConfirmed", out var ic) && ic.ValueKind == JsonValueKind.True;
            bool restoreOnly = root.TryGetProperty("RestoreDefaultsOnly", out var r) && r.ValueKind == JsonValueKind.True;
            var stage = completed ? PendingVirtualCableStage.Completed
                : confirmed && !restoreOnly ? PendingVirtualCableStage.Confirmed
                : PendingVirtualCableStage.RestoreOnly;
            pending = pending with { Stage = stage };
        }
        return pending;
    }

    internal PendingVirtualCableChange? LoadPendingChange()
    {
        try
        {
            var pending = DeserializePendingChange(File.ReadAllBytes(_pendingPath));
            if (pending is null) return null;
            if (pending.Stage == PendingVirtualCableStage.Completed || File.Exists(CompletionMarker))
                return FinishRecovery() ? null : AsCompleted(pending);
            return pending.Stage == PendingVirtualCableStage.Confirmed ? pending : pending with
            {
                AutoSelectCableMic = false, RequiresReboot = false, InstallerBootSessionId = null
            };
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    internal PendingVirtualCableChange DisableAutoSelectCableMic(PendingVirtualCableChange pending)
    {
        if (!pending.AutoSelectCableMic) return pending;
        var updated = pending with { AutoSelectCableMic = false };
        SavePendingChange(updated);
        return updated;
    }

    private PendingVirtualCableChange? DeserializePendingChangeOrNull()
    {
        try { return DeserializePendingChange(File.ReadAllBytes(_pendingPath)); }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
        catch (JsonException) { return null; }
    }

    internal async Task<int?> TryCompletePendingChangeAsync(PendingVirtualCableChange pending,
        bool renderPresent, bool capturePresent, Func<Task> reconcileMicSelection)
    {
        if (pending.Stage == PendingVirtualCableStage.Completed)
        {
            if (File.Exists(CompletionMarker))
                return FinishRecovery() ? 0 : null;
            if (!File.Exists(_pendingPath))
                return 0;
            return DeserializePendingChangeOrNull() is { Stage: PendingVirtualCableStage.Completed }
                ? (FinishRecovery() ? 0 : null)
                : null;
        }
        if (File.Exists(CompletionMarker))
            return FinishRecovery() ? 0 : null;
        if (pending.Stage == PendingVirtualCableStage.Confirmed &&
            (renderPresent != pending.Install || capturePresent != pending.Install))
            return null;
        if (pending.Stage == PendingVirtualCableStage.Confirmed && pending.RequiresReboot)
        {
            string? currentBootId = _bootSessionId();
            if (string.IsNullOrEmpty(pending.InstallerBootSessionId))
            {
                if (!string.IsNullOrEmpty(currentBootId))
                    SavePendingChange(pending with { InstallerBootSessionId = currentBootId });
                return null;
            }
            if (string.IsNullOrEmpty(currentBootId) ||
                string.Equals(currentBootId, pending.InstallerBootSessionId, StringComparison.OrdinalIgnoreCase))
            {
                // Keep durable journal until the OS actually boots into a new kernel boot session.
                return null;
            }
        }

        int unrestored = await Task.Run(() => RestoreDefaults(pending));
        if (pending.Stage == PendingVirtualCableStage.Confirmed) await reconcileMicSelection();
        if (unrestored == 0 && !FinishRecovery()) return null;
        return unrestored;
    }

    private static bool InstallerSucceeded(int exitCode) => exitCode is 0 or 1641 or 3010;

    private int RestoreDefaults(PendingVirtualCableChange pending)
    {
        try { return defaults.RestoreDefaults(pending.Defaults, uninstalling: !pending.Install); }
        catch (COMException) { return pending.Defaults.Count; }
    }

    private void SavePendingChange(PendingVirtualCableChange pending)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_pendingPath)!);
        string temp = _pendingPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, pending);
                file.Flush(flushToDisk: true);
            }
            File.Move(temp, _pendingPath, overwrite: true);
        }
        finally { TryCleanup(() => File.Delete(temp)); }
    }

    private bool DeletePendingChange()
    {
        if (!TryCleanup(() => File.Delete(_pendingPath))) return false;
        TryCleanup(() => File.Delete(CompletionMarker));
        return true;
    }

    private bool FinishRecovery()
    {
        if (DeletePendingChange()) return true;
        // Keep a sibling completion marker so restarts never replay an already-finished journal.
        if (!File.Exists(CompletionMarker))
            TryCleanup(() => File.Open(CompletionMarker, FileMode.CreateNew, FileAccess.Write).Dispose());
        return false;
    }

    private static PendingVirtualCableChange AsCompleted(PendingVirtualCableChange pending) => pending with
    {
        Stage = PendingVirtualCableStage.Completed,
        AutoSelectCableMic = false,
        RequiresReboot = false,
        InstallerBootSessionId = null
    };

    private static bool TryCleanup(Action cleanup)
    {
        try { cleanup(); return true; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static async Task<string> DownloadSetupAsync(string root)
    {
        foreach (int version in new[] { 46, 45 })
        {
            try
            {
                byte[] bytes = await DownloadClient.GetByteArrayAsync($"{DownloadRoot}{version}.zip").ConfigureAwait(false);
                using var stream = new MemoryStream(bytes, writable: false);
                using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
                return ExtractSetup(zip, Path.Combine(root, $"Pack{version}"));
            }
            catch (Exception error) when (version == 46 &&
                error is HttpRequestException or TaskCanceledException or InvalidDataException)
            { }
        }
        throw new InvalidOperationException("No VB-Cable setup package was downloaded.");
    }

    internal static string ExtractSetup(ZipArchive zip, string destination)
    {
        string root = Path.GetFullPath(destination);
        string prefix = Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar;
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new List<(ZipArchiveEntry Entry, string Path, bool IsDirectory)>();
        string? setup = null;
        long extractedLength = 0;
        foreach (var entry in zip.Entries)
        {
            string name = entry.FullName.Replace('\\', '/');
            uint attributes = (uint)entry.ExternalAttributes;
            uint unixType = (attributes >> 16) & 0xF000;
            bool isDirectory = name.EndsWith('/') || unixType == 0x4000 || (attributes & 0x10) != 0;
            if ((attributes & (uint)FileAttributes.ReparsePoint) != 0 ||
                unixType is not (0 or 0x4000 or 0x8000) || isDirectory && (entry.Length != 0 || unixType == 0x8000))
                throw new InvalidDataException("Illegal VB-Cable ZIP entry type.");
            string[] components = (name.EndsWith('/') ? name[..^1] : name).Split('/');
            if (components.Any(InvalidWindowsComponent))
                throw new InvalidDataException("Illegal VB-Cable ZIP entry path.");
            string path = Path.GetFullPath(Path.Combine(root, Path.Combine(components)));
            if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || !paths.Add(path))
                throw new InvalidDataException("Unsafe or duplicate VB-Cable ZIP entry.");
            extractedLength += entry.Length;
            if (extractedLength > 64L * 1024 * 1024)
                throw new InvalidDataException("VB-Cable ZIP exceeds the extraction limit.");
            files.Add((entry, path, isDirectory));
            if (isDirectory || !components[^1].Equals(SetupFile, StringComparison.OrdinalIgnoreCase)) continue;
            if (setup is not null || entry.Length == 0)
                throw new InvalidDataException("Ambiguous or empty VB-Cable setup executable.");
            setup = path;
        }
        if (setup is null) throw new InvalidDataException("VB-Cable setup executable is missing.");
        var filePaths = files.Where(item => !item.IsDirectory).Select(item => item.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var item in files)
        {
            string? parent = Path.GetDirectoryName(item.Path);
            while (parent?.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) == true)
            {
                if (filePaths.Contains(parent)) throw new InvalidDataException("VB-Cable ZIP contains conflicting paths.");
                parent = Path.GetDirectoryName(parent);
            }
        }
        foreach (var item in files)
        {
            Directory.CreateDirectory(item.IsDirectory ? item.Path : Path.GetDirectoryName(item.Path)!);
            if (!item.IsDirectory) item.Entry.ExtractToFile(item.Path);
        }
        return setup;
    }

    private static bool InvalidWindowsComponent(string component)
    {
        if (component.Length == 0 || component.EndsWith('.') || component.EndsWith(' ') ||
            component.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return true;
        string stem = component.Split('.')[0].TrimEnd();
        return Regex.IsMatch(stem, "^(CON|PRN|AUX|NUL|CONIN\\$|CONOUT\\$|COM[1-9¹²³]|LPT[1-9¹²³])$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }
}
