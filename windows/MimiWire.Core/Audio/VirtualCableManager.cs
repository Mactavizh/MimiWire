using System.ComponentModel;
using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MimiWire.Core.Audio;

internal enum VirtualCableProgress { Downloading, WaitingForInstaller, RestoringDefaults }
internal sealed record PendingVirtualCableChange(
    bool Install,
    IReadOnlyList<DefaultAudioEndpoint> Defaults,
    bool RequiresReboot = false,
    string? InstallerBootSessionId = null,
    bool AutoSelectCableMic = true);
internal readonly record struct VirtualCableResult(int ExitCode, bool Cancelled, int UnrestoredDefaults,
    PendingVirtualCableChange? PendingChange);

internal sealed class VirtualCableManager(
    IDefaultAudioDeviceRestorer defaults,
    string? pendingPath = null,
    Func<string?>? bootSessionId = null)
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
            string setup = await DownloadSetupAsync(temp.FullName).ConfigureAwait(false);
            return await RunInstallerAndRestoreAsync(install, async () =>
            {
                using var installer = Process.Start(new ProcessStartInfo(setup, install ? "-i -h" : "-u -h")
                {
                    UseShellExecute = true,
                    Verb = "runas",
                    WorkingDirectory = Path.GetDirectoryName(setup)!
                }) ?? throw new InvalidOperationException("VB-Cable setup did not start.");
                await installer.WaitForExitAsync().ConfigureAwait(false);
                return installer.ExitCode;
            }, report, autoSelectCableMic).ConfigureAwait(false);
        }
        finally { temp.Delete(recursive: true); }
    }

    internal async Task<VirtualCableResult> RunInstallerAndRestoreAsync(bool install, Func<Task<int>> runInstaller,
        Action<VirtualCableProgress> report, bool autoSelectCableMic = true)
    {
        var pending = new PendingVirtualCableChange(install, defaults.CaptureDefaults(),
            AutoSelectCableMic: install && autoSelectCableMic);
        SavePendingChange(pending);
        bool cancelled = false;
        int exitCode = -1, unrestored = 0;
        try
        {
            report(VirtualCableProgress.WaitingForInstaller);
            exitCode = await runInstaller().ConfigureAwait(false);
            if (exitCode is 1641 or 3010)
            {
                pending = pending with { RequiresReboot = true, InstallerBootSessionId = _bootSessionId() };
                SavePendingChange(pending);
            }
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 1223) { cancelled = true; }
        finally
        {
            try
            {
                if (!cancelled)
                {
                    report(VirtualCableProgress.RestoringDefaults);
                    unrestored = RestoreDefaults(pending);
                }
            }
            finally { if (!InstallerSucceeded(exitCode)) File.Delete(_pendingPath); }
        }
        return new(exitCode, cancelled, unrestored, InstallerSucceeded(exitCode) ? pending : null);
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
        if (renderPresent != pending.Install || capturePresent != pending.Install) return null;
        if (pending.RequiresReboot)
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
        await reconcileMicSelection();
        if (unrestored == 0) File.Delete(_pendingPath);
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
        finally { File.Delete(temp); }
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
