using System.ComponentModel;
using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MimiWire.Core.Audio;

internal sealed class VirtualCableVerificationException : Exception { }
internal enum VirtualCableProgress { Downloading, WaitingForInstaller, RestoringDefaults }
internal sealed record PendingVirtualCableChange(
    bool Install,
    IReadOnlyList<DefaultAudioEndpoint> Defaults,
    bool RequiresReboot = false,
    string? InstallerBootSessionId = null,
    bool AutoSelectCableMic = true,
    bool RestoreDefaultsOnly = false);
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
            if (!(verifySetup ?? VerifySetup)(setup)) throw new VirtualCableVerificationException();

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
        foreach (var attribute in subject.EnumerateRelativeDistinguishedNames())
        {
            if (attribute.HasMultipleElements || attribute.GetSingleElementType().Value != "2.5.4.3") continue;
            string? cn = attribute.GetSingleElementValue();
            // VB-Audio signs driver packages under its registered business name.
            return string.Equals(cn, "BUREL VINCENT Entrepreneur individuel", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(cn, "VB-Audio Software", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(cn, "VB-Audio", StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }

    private static unsafe bool VerifySetup(string path)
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
                if (WinVerifyTrust(-1, &action, &data) != 0 || data.State == 0) return false;
                // Read the exact leaf authenticated by WinTrust, including for multi-signed files.
                nint provider = WTHelperProvDataFromStateData(data.State);
                if (provider == 0) return false;
                nint signer = WTHelperGetProvSignerFromChain(provider, 0, 0, 0);
                if (signer == 0) return false;
                var leaf = WTHelperGetProvCertFromChain(signer, 0);
                if (leaf == null || leaf->Certificate == 0) return false;
                using var certificate = new X509Certificate2(leaf->Certificate);
                return IsVbAudioPublisher(certificate.SubjectName);
            }
            catch (CryptographicException) { return false; }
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
            AutoSelectCableMic: false, RestoreDefaultsOnly: true);
        SavePendingChange(pending);
        bool cancelled = false;
        int exitCode = -1, unrestored = 0;
        try
        {
            report(VirtualCableProgress.WaitingForInstaller);
            exitCode = await runInstaller().ConfigureAwait(false);
            if (InstallerSucceeded(exitCode))
            {
                bool reboot = exitCode is 1641 or 3010;
                pending = pending with
                {
                    RestoreDefaultsOnly = false,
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
            if (pending.RestoreDefaultsOnly && unrestored == 0) DeletePendingChange();
        }
        return new(exitCode, cancelled, unrestored, pending.RestoreDefaultsOnly && unrestored == 0 ? null : pending);
    }

    internal PendingVirtualCableChange? LoadPendingChange()
    {
        try
        {
            using var file = File.OpenRead(_pendingPath);
            return JsonSerializer.Deserialize<PendingVirtualCableChange>(file);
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

    internal async Task<int?> TryCompletePendingChangeAsync(PendingVirtualCableChange pending,
        bool renderPresent, bool capturePresent, Func<Task> reconcileMicSelection)
    {
        if (!pending.RestoreDefaultsOnly && (renderPresent != pending.Install || capturePresent != pending.Install))
            return null;
        if (!pending.RestoreDefaultsOnly && pending.RequiresReboot)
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
        if (!pending.RestoreDefaultsOnly) await reconcileMicSelection();
        if (unrestored == 0) DeletePendingChange();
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

    private void DeletePendingChange() => TryCleanup(() => File.Delete(_pendingPath));

    private static void TryCleanup(Action cleanup)
    {
        try { cleanup(); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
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
