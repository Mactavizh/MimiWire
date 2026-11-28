using Microsoft.UI.Xaml;
using System.Text.Json;
namespace MimiWire.App;
public partial class App : Application
{
    private MainWindow? window;
    internal static bool Smoke => Environment.GetCommandLineArgs().Contains("--smoke-exit");
    internal static string AppDirectory { get { var d = new DirectoryInfo(AppContext.BaseDirectory); while (d != null && !File.Exists(Path.Combine(d.FullName, "MimiWire.App.csproj"))) d = d.Parent; return d?.FullName ?? AppContext.BaseDirectory; } }
    public App() { if (Smoke) UnhandledException += (_, e) => { WriteSmoke(new { passed = false, error = e.Exception.ToString() }); Environment.Exit(1); }; InitializeComponent(); }
    protected override void OnLaunched(LaunchActivatedEventArgs args) { window = new MainWindow(Smoke); window.Activate(); }
    internal static void WriteSmoke(object result) => File.WriteAllText(Path.Combine(AppDirectory, "smoke_result.json"), JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
}
