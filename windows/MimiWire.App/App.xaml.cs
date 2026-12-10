using Microsoft.UI.Xaml;
using MimiWire.Core.Config;
using MimiWire.Core.Session;
using MimiWire.Core.Transport;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
namespace MimiWire.App;
public partial class App : Application
{
    private MainWindow? mainWindow;
    private TrayHostWindow? trayHost;
    private System.Drawing.Icon? windowIcon;
    private Task pendingClipboardCleanup = Task.CompletedTask;
    private Action? finishTraySmoke;
    private bool exiting, destroying;
    internal bool Exiting => exiting;
    internal MimiWireClientSession Session { get; private set; } = null!;
    internal AppSettingsCoordinator Settings { get; private set; } = null!;
    internal bool MinimizeToTray => !Smoke && Settings.GetState().Settings.CloseBehavior == CloseBehavior.MinimizeToTray;
    internal string? SelectedEndpointId { get; set; }
    internal string? SelectedMicEndpointId { get; set; }
    internal string? SelectedPcMicEndpointId { get; set; }
    internal ConnectionTarget? ActiveTarget { get; private set; }
    internal ConnectionTarget? ReconnectTarget { get; private set; }
    internal CancellationTokenSource? ConnectionOperation { get; private set; }
    internal Guid? AcceptedSasAttempt { get; set; }
    internal string? AcceptedSasSession { get; set; }
    internal bool AboutEasterEggShown { get; set; }
    internal int SelectedTransportIndex { get; set; }
    internal int MicProcessingIndex { get; set; }
    internal bool TrayAvailable => trayHost?.Available == true;
    internal bool TrayRegistered => trayHost?.Registered == true;
    internal static bool Smoke => Environment.GetCommandLineArgs().Contains("--smoke-exit");
    internal static bool AnySmoke => Environment.GetCommandLineArgs().Any(arg => arg.StartsWith("--smoke-", StringComparison.Ordinal));
    internal static bool StartMinimized => Environment.GetCommandLineArgs().Contains("--minimized");
    internal static bool SmokeTrayDestroy => Environment.GetCommandLineArgs().Contains("--smoke-tray-destroy");
    internal static string SmokeStage { get; set; } = "launch";
    internal static WindowBackdropMode? SmokeBackdropFailure { get; } = !SmokeTrayDestroy ? null :
        Environment.GetCommandLineArgs().Contains("--smoke-acrylic-attach-failure") ? WindowBackdropMode.Acrylic :
        Environment.GetCommandLineArgs().Contains("--smoke-frosted-attach-failure") ? WindowBackdropMode.FrostedGlass : null;
    internal static string AppDirectory { get { var d = new DirectoryInfo(AppContext.BaseDirectory); while (d != null && !File.Exists(Path.Combine(d.FullName, "MimiWire.App.csproj"))) d = d.Parent; return d?.FullName ?? AppContext.BaseDirectory; } }
    internal static string LogsDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MimiWire", "logs");

    public App()
    {
        UnhandledException += (_, e) =>
        {
            RecordUnhandledException("WinUI", e.Exception);
            if (Smoke || SmokeTrayDestroy) Environment.Exit(1);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception error) RecordUnhandledException(".NET", error);
        };
        InitializeComponent();
    }

    private static void RecordUnhandledException(string source, Exception error)
    {
        try
        {
            string entry = $"{DateTimeOffset.UtcNow:O} {source} {error.GetType().FullName} (0x{error.HResult:X8}){Environment.NewLine}" +
                new StackTrace(error, fNeedFileInfo: false);
            if (Smoke || SmokeTrayDestroy)
                WriteResult(Smoke ? "smoke_result.json" : "smoke_tray_result.json", new
                {
                    passed = false, stage = SmokeStage, error = entry, message = error.Message
                });
            Directory.CreateDirectory(LogsDirectory);
            File.AppendAllText(Path.Combine(LogsDirectory, "unhandled-exceptions.log"), entry + Environment.NewLine);
        }
        catch (Exception) { }
    }
    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        DispatcherShutdownMode = DispatcherShutdownMode.OnExplicitShutdown;
        bool smoke = AnySmoke;
        Session = new MimiWireClientSession(identityPath: null, telemetryPath: smoke ? Path.Combine(AppDirectory, "obj", "smoke.jsonl") : null,
            silentSink: false, settingsPath: null, ephemeralIdentity: smoke);
        Settings = new AppSettingsCoordinator(Session);
        trayHost = new TrayHostWindow(this);
        Session.TrayStateChanged += OnTrayStateChanged;
        if (!smoke) InitializeVirtualCableRecovery();
        if (SmokeBackdropFailure is null && (!StartMinimized || smoke || !TrayAvailable)) ShowMainWindow();
        if (SmokeTrayDestroy) _ = RunTraySmokeAsync();
    }

    internal Task<AppSettingsCommitResult> SelectPresetAsync(string presetId, long? revision = null)
    {
        var state = Session.GetTrayState();
        if (IsBluetoothConnected(state) && presetId == "uncompressed_pcm")
            return Task.FromResult(new AppSettingsCommitResult(Settings.GetState().Revision, AppSettingsSubmission.Invalid,
                false, false, default, default, new ArgumentException("蓝牙连接期间无法选择 PCM。")));
        return Settings.SubmitAsync(new AppSettingsPatch(ActivePreset: presetId), revision);
    }

    internal static bool IsBluetoothConnected(SessionTrayState state) =>
        state.TransportKind == TransportKind.BtRfcomm && state.LinkState is LinkState.Connected or LinkState.Degraded;

    internal Task StopAllStreamsAsync() => Session.StopAllStreamsAsync();

    internal async Task<ConnectionFailure?> ConnectAsync(ConnectionTarget target, bool switching, Guid? offer, CancellationToken qrToken)
    {
        if (exiting || ConnectionOperation is not null) return null;
        var original = ActiveTarget;
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(qrToken);
        ConnectionOperation = operation;
        var token = operation.Token;
        try
        {
            if (offer is Guid offerId)
            {
                if (target.Kind == TransportKind.UsbRndis) await Session.ConnectRndisQrAsync(target.Address, target.Port, offerId, token);
                else await Session.ConnectLanQrAsync(target.Address, target.Port, offerId, token);
            }
            else if (switching) await Session.SwitchTransportAsync(target.Kind, target.Address, target.Port, ct: token);
            else await (target.Kind switch
            {
                TransportKind.UsbAdb => Session.ConnectAdbAsync(target.Address, false, token),
                TransportKind.BtRfcomm => Session.ConnectBluetoothAsync(target.Address, false, token),
                TransportKind.UsbRndis => Session.ConnectRndisAsync(target.Address, target.Port, false, token),
                _ => Session.ConnectLanAsync(target.Address, target.Port, false, token)
            });
            ActiveTarget = target;
            ReconnectTarget = null;
            return null;
        }
        catch (Exception error)
        {
            if (exiting) return null;
            bool connected = MainWindow.Live(Session.GetSnapshot());
            if (switching && !connected) ReconnectTarget = original;
            var failure = ConnectionFailure.FromException(error, target.Kind, token.IsCancellationRequested);
            return failure is not null && switching && connected
                ? failure with { Message = $"{failure.Message}。原连接仍在使用" } : failure;
        }
        finally { ConnectionOperation = null; }
    }

    private void OnTrayStateChanged(object? sender, SessionTrayState state)
    {
        trayHost?.DispatcherQueue.TryEnqueue(() =>
        {
            if (exiting)
                return;
            trayHost?.UpdateState(Session.GetTrayState());
            mainWindow?.SyncPresetSelection();
        });
    }
    internal void ShowMainWindow()
    {
        if (exiting) return;
        if (mainWindow is null) mainWindow = new MainWindow(this);
        else mainWindow.AppWindow.Show();
        mainWindow.Activate();
    }

    [DllImport("user32.dll", EntryPoint = "SendMessageW", ExactSpelling = true)]
    private static extern nint SendMessage(nint window, uint message, nint parameter, nint icon);

    internal void SetWindowIcon(Window window)
    {
        windowIcon ??= TrayBrand.Draw(TrayBadge.Active, false, application: true);
        nint handle = WinRT.Interop.WindowNative.GetWindowHandle(window);
        const uint setIcon = 0x0080;
        SendMessage(handle, setIcon, 0, windowIcon.Handle);
        SendMessage(handle, setIcon, 1, windowIcon.Handle);
    }
    internal void ShowHomeWindow()
    {
        ShowMainWindow();
        mainWindow?.ShowHome();
    }
    internal void OnMainWindowClosed(MainWindow window)
    {
        if (!window.PendingClipboardCleanup.IsCompleted)
            pendingClipboardCleanup = window.PendingClipboardCleanup;
        if (ReferenceEquals(mainWindow, window)) mainWindow = null;
        if (!exiting)
        {
            trayHost?.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                _ = Task.Run(async () =>
                {
                    await Task.Delay(350).ConfigureAwait(false);
                    GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                    GC.WaitForPendingFinalizers();
                    GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                    trayHost?.DispatcherQueue.TryEnqueue(TrimIdleWorkingSet);
                });
            });
        }
    }
    internal void DestroyMainWindowToTray()
    {
        destroying = true;
        try { mainWindow?.DestroyToTray(); } finally { destroying = false; }
    }
    internal bool Destroying => destroying;
    internal async Task ExitApplicationAsync()
    {
        if (exiting) return;
        exiting = true;
        ConnectionOperation?.Cancel();
        var window = mainWindow;
        try { window?.DestroyToTray(); } catch { }
        if (virtualCableOperation is { } cableOperation) await cableOperation;
        Session.AudioDeviceInventoryChanged -= OnVirtualCableInventoryChanged;
        await pendingManualMicPersist;
        await virtualCableRecovery.WaitAsync();
        virtualCableRecovery.Release();
        Task cleanup = window is not null && !window.PendingClipboardCleanup.IsCompleted
            ? window.PendingClipboardCleanup : pendingClipboardCleanup;
        Session.TrayStateChanged -= OnTrayStateChanged;
        try { await Settings.DisposeAsync(); } catch { Environment.ExitCode = 1; }
        try { await Session.DisposeAsync(); } catch { Environment.ExitCode = 1; }
        if (!cleanup.IsCompleted)
            await Task.WhenAny(cleanup, Task.Delay(400));
        trayHost?.Shutdown(); trayHost = null;
        windowIcon?.Dispose();
        windowIcon = null;
        finishTraySmoke?.Invoke();
        Exit();
    }

    [DllImport("kernel32.dll", EntryPoint = "K32EmptyWorkingSet")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EmptyWorkingSet(nint process);

    private void TrimIdleWorkingSet()
    {
        if (exiting || mainWindow is not null || ConnectionOperation is not null) return;
        if (Session.GetTrayState().LinkState is not (LinkState.Idle or LinkState.Disconnected)) return;
        using var process = Process.GetCurrentProcess();
        if (PrivateWorkingSetMb(process) > 25)
            _ = EmptyWorkingSet(process.Handle);
    }
    private async Task RunTraySmokeAsync()
    {
        var mode = SmokeBackdropFailure ?? WindowBackdropMode.FrostedGlass;
        bool forcedFailure = SmokeBackdropFailure is not null;
        var appearance = new AppSettingsPatch(ThemeMode: ThemeMode.Dark, DarkContrastMode: DarkContrastMode.Enhanced,
            WindowBackdropMode: mode, MotionStyle: MotionStyle.Playful);
        bool seeded = false;
        if (forcedFailure)
        {
            var result = await Settings.SubmitAsync(appearance);
            seeded = result.Saved && result.AppliedLocally;
            ShowMainWindow();
        }
        await Task.Delay(1000);
        bool initialFallback = mainWindow?.HasOpaqueBackdropFallback(mode) == true;
        bool appearanceApplied = forcedFailure
            ? seeded && mainWindow?.IsUiLoaded == true && initialFallback
            : mainWindow is not null && await mainWindow.SetSmokeAppearanceAsync(appearance);
        using var process = Process.GetCurrentProcess();
        double workingSetBeforeMb = process.WorkingSet64 / (1024.0 * 1024.0), managedBeforeMb = GC.GetTotalMemory(false) / (1024.0 * 1024.0);
        double? privateWorkingSetBeforeMb = PrivateWorkingSetMb(process);
        var oldWindow = WindowReference();
        var backdrop = mainWindow?.Material;
        DestroyMainWindowToTray();
        bool backdropDisposed = backdrop is null || !backdrop.IsAttached;
        backdrop = null;
        bool destroyedToNull = mainWindow is null;
        await Task.Delay(1600);
        process.Refresh();
        double workingSetTrayMb = process.WorkingSet64 / (1024.0 * 1024.0), managedTrayMb = GC.GetTotalMemory(false) / (1024.0 * 1024.0);
        double? privateWorkingSetTrayMb = PrivateWorkingSetMb(process);
        bool windowCollected = oldWindow is not null && !oldWindow.IsAlive;
        bool sessionAliveWhileDestroyed; try { _ = Session.GetSnapshot(); sessionAliveWhileDestroyed = true; } catch { sessionAliveWhileDestroyed = false; }
        var tray = trayHost!;
        bool nativeTrayWindowCreated = tray.NativeWindowCreated;
        bool trayRegistered = tray.Registered;
        int presetIndex = Array.FindIndex(MainWindow.Presets, preset => preset.Id != Settings.GetState().Settings.ActivePreset);
        await tray.ExecuteTrayCommand(TrayHostWindow.FirstPresetCommand + presetIndex);
        bool presetChanged = Settings.GetState().Settings.ActivePreset == MainWindow.Presets[presetIndex].Id;
        await tray.ExecuteTrayCommand(TrayHostWindow.ShowCommand);
        await Task.Delay(800);
        bool recreatedLoaded = mainWindow?.IsUiLoaded == true;
        bool recreatedFallback = mainWindow?.HasOpaqueBackdropFallback(mode) == true;
        bool recreatedBackdrop = forcedFailure ? recreatedFallback :
            mainWindow?.HasBackdrop(mode) == true || !WindowMaterial.IsSupported(mode) && mainWindow?.Material is null;
        bool idleMemoryWithinBudget = privateWorkingSetTrayMb is < 25;
        bool passed = appearanceApplied && backdropDisposed && recreatedBackdrop && destroyedToNull && sessionAliveWhileDestroyed &&
            recreatedLoaded && windowCollected && idleMemoryWithinBudget && presetChanged && nativeTrayWindowCreated;
        finishTraySmoke = () =>
        {
            bool exitCommandCompleted = exiting && trayHost is null && !tray.NativeWindowCreated && !tray.Registered;
            passed &= exitCommandCompleted && Environment.ExitCode == 0;
            WriteResult("smoke_tray_result.json", new { passed, destroyedToNull, sessionAliveWhileDestroyed, recreatedLoaded, windowCollected,
                nativeTrayWindowCreated, trayRegistered, presetChanged, exitCommandCompleted, appearanceApplied, backdropDisposed, backdropMode = mode.ToString(),
                recreatedBackdrop, forcedAttachFailure = forcedFailure, initialFallback, recreatedFallback, idleMemoryWithinBudget,
                workingSetBeforeMb, workingSetTrayMb, privateWorkingSetBeforeMb, privateWorkingSetTrayMb, managedBeforeMb, managedTrayMb });
            Environment.ExitCode = passed ? 0 : 1;
        };
        await tray.ExecuteTrayCommand(TrayHostWindow.ExitCommand);
    }
    private WeakReference? WindowReference() => mainWindow is { } window ? new WeakReference(window) : null;

    [DllImport("kernel32.dll", EntryPoint = "K32GetProcessMemoryInfo")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessMemoryInfo(nint process, out ProcessMemoryCounters counters, uint size);

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessMemoryCounters
    {
        internal uint Size, PageFaultCount;
        internal nuint PeakWorkingSet, WorkingSet, PeakPagedPool, PagedPool, PeakNonPagedPool, NonPagedPool,
            Pagefile, PeakPagefile, PrivateUsage, PrivateWorkingSet;
        internal ulong SharedCommit;
    }

    private static double? PrivateWorkingSetMb(Process process) =>
        GetProcessMemoryInfo(process.Handle, out var counters, (uint)Marshal.SizeOf<ProcessMemoryCounters>()) &&
        counters.PrivateWorkingSet > 0 ? (double)counters.PrivateWorkingSet / (1024 * 1024) : null;
    internal static void WriteSmoke(object result) => WriteResult("smoke_result.json", result);
    private static void WriteResult(string name, object result) => File.WriteAllText(Path.Combine(AppDirectory, name), JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
}
