using System.Text.Json;
using Microsoft.UI.Xaml;

namespace WinUiSpike;

public partial class App : Application
{
    private MainWindow? window;
    private static bool Smoke => Environment.GetCommandLineArgs().Contains("--smoke-exit");

    public App()
    {
        if (Smoke)
            UnhandledException += (_, args) => FailSmoke(args.Exception, args.Message);
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        window = new MainWindow(Smoke);
        window.Activate();
    }

    internal static void WriteSmoke(object result)
    {
        // The standard publish directory is a descendant of the spike directory.
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !Directory.Exists(Path.Combine(directory.FullName, "WinUiSpike")))
            directory = directory.Parent;
        string path = Path.Combine(directory?.FullName ?? Environment.CurrentDirectory, "s4_result.json");
        File.WriteAllText(path, JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static void FailSmoke(Exception error, string message)
    {
        WriteSmoke(new { passed = false, error = error.ToString(), message, hresult = $"0x{error.HResult:X8}" });
        Environment.Exit(1);
    }
}
