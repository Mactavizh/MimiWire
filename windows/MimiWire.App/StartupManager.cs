using Microsoft.Win32;

namespace MimiWire.App;

internal static class StartupManager
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    internal static bool IsEnabled() => Registry.CurrentUser.OpenSubKey(RunKey)?.GetValue("MimiWire") is not null;
    internal static void SetEnabled(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled) key.SetValue("MimiWire", $"\"{Environment.ProcessPath}\" --minimized");
        else key.DeleteValue("MimiWire", false);
    }
}
