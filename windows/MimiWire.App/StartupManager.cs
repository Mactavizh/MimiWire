using Microsoft.Win32;

namespace MimiWire.App;

internal static class StartupManager
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    internal static bool IsEnabled() => Registry.CurrentUser.OpenSubKey(RunKey)?.GetValue("MimiWire") is not null;
    internal static void SetEnabled(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled) key.SetValue("MimiWire", $"\"{GetStartupExecutable()}\" --minimized");
        else key.DeleteValue("MimiWire", false);
    }

    private static string GetStartupExecutable()
    {
        string executable = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "MimiWire.App.exe");
        var directory = Directory.GetParent(executable);
        if (directory?.Name.Equals("app", StringComparison.OrdinalIgnoreCase) == true && directory.Parent is { } root)
        {
            string launcher = Path.Combine(root.FullName, "MimiWire.exe");
            if (File.Exists(launcher)) return launcher;
        }
        return executable;
    }
}
