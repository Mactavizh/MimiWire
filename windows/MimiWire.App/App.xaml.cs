using Microsoft.UI.Xaml;
using MimiWire.Core.Session;
using System.Diagnostics;
using System.Text.Json;
namespace MimiWire.App;
public partial class App : Application
{
    private MainWindow? mainWindow;
    private TrayHostWindow? trayHost;
    private Task pendingClipboardCleanup = Task.CompletedTask;
    private bool exiting, destroying;
    internal bool Exiting => exiting;
    internal MimiWireClientSession Session { get; private set; } = null!;
    internal bool MinimizeToTray { get; set; } = !Smoke;
    internal string? SelectedEndpointId { get; set; }
    internal string? SelectedMicEndpointId { get; set; }
    internal string? SelectedPcMicEndpointId { get; set; }
    internal int SelectedTransportIndex { get; set; }
    internal string LanHost { get; set; } = "";
    internal string LanPort { get; set; } = "49160";
    internal string RndisHost { get; set; } = "";
    internal string RndisPort { get; set; } = "49160";
    internal string BtAddress { get; set; } = "";
    internal int MicProcessingIndex { get; set; }
    internal bool TrayAvailable => trayHost?.Available == true;
    internal bool TrayRegistered => trayHost?.Registered == true;
    internal static bool Smoke => Environment.GetCommandLineArgs().Contains("--smoke-exit");
    internal static bool StartMinimized => Environment.GetCommandLineArgs().Contains("--minimized");
    internal static bool SmokeTrayDestroy => Environment.GetCommandLineArgs().Contains("--smoke-tray-destroy");
    internal static string AppDirectory { get { var d = new DirectoryInfo(AppContext.BaseDirectory); while (d != null && !File.Exists(Path.Combine(d.FullName, "MimiWire.App.csproj"))) d = d.Parent; return d?.FullName ?? AppContext.BaseDirectory; } }
    public App()
    {
        if (Smoke || SmokeTrayDestroy) UnhandledException += (_, e) => { WriteResult(Smoke ? "smoke_result.json" : "smoke_tray_result.json", new { passed = false, error = e.Exception.ToString() }); Environment.Exit(1); };
        InitializeComponent();
    }
    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        bool smoke = Smoke || SmokeTrayDestroy;
        Session = new MimiWireClientSession(smoke ? Path.Combine(AppDirectory, "obj", "smoke-identity.json") : null, smoke ? Path.Combine(AppDirectory, "obj", "smoke.jsonl") : null);
        trayHost = new TrayHostWindow(this);
        if (!StartMinimized || smoke || !TrayAvailable) ShowMainWindow();
        if (SmokeTrayDestroy) _ = RunTraySmokeAsync();
    }
    internal void ShowMainWindow()
    {
        if (exiting) return;
        if (mainWindow is null) mainWindow = new MainWindow(this);
        else mainWindow.AppWindow.Show();
        mainWindow.Activate();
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
        var window = mainWindow;
        try { window?.DestroyToTray(); } catch { }
        Task cleanup = window is not null && !window.PendingClipboardCleanup.IsCompleted
            ? window.PendingClipboardCleanup : pendingClipboardCleanup;
        try { await Session.DisposeAsync(); } catch { Environment.ExitCode = 1; }
        if (!cleanup.IsCompleted)
            await Task.WhenAny(cleanup, Task.Delay(400));
        trayHost?.Shutdown(); trayHost = null;
        Exit();
    }
    private async Task RunTraySmokeAsync()
    {
        await Task.Delay(1000);
        double workingSetBeforeMb = Process.GetCurrentProcess().WorkingSet64 / (1024.0 * 1024.0), managedBeforeMb = GC.GetTotalMemory(false) / (1024.0 * 1024.0);
        DestroyMainWindowToTray(); bool destroyedToNull = mainWindow is null;
        await Task.Delay(1200);
        double workingSetTrayMb = Process.GetCurrentProcess().WorkingSet64 / (1024.0 * 1024.0), managedTrayMb = GC.GetTotalMemory(false) / (1024.0 * 1024.0);
        bool sessionAliveWhileDestroyed; try { _ = Session.GetSnapshot(); sessionAliveWhileDestroyed = true; } catch { sessionAliveWhileDestroyed = false; }
        ShowMainWindow(); await Task.Delay(800); bool recreatedLoaded = mainWindow?.IsUiLoaded == true;
        bool passed = destroyedToNull && sessionAliveWhileDestroyed && recreatedLoaded;
        WriteResult("smoke_tray_result.json", new { passed, destroyedToNull, sessionAliveWhileDestroyed, recreatedLoaded, workingSetBeforeMb, workingSetTrayMb, managedBeforeMb, managedTrayMb });
        Environment.ExitCode = passed ? 0 : 1; await ExitApplicationAsync();
    }
    internal static void WriteSmoke(object result) => WriteResult("smoke_result.json", result);
    private static void WriteResult(string name, object result) => File.WriteAllText(Path.Combine(AppDirectory, name), JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
}
