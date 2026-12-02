using System.Runtime.InteropServices;
using System.Windows.Input;
using H.NotifyIcon;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace MimiWire.App;
internal sealed class TrayHostWindow : Window
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern nint FindWindowW(string className, string? title);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern nint GetWindowLongPtr(nint hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern nint SetWindowLongPtr(nint hwnd, int index, nint value);
    private readonly TaskbarIcon? tray;
    internal bool Available { get; }
    internal bool Registered => tray?.IsCreated == true;
    internal TrayHostWindow(App app)
    {
        var root = new Grid(); Content = root;
        try { AppWindow.IsShownInSwitchers = false; }
        catch (NotImplementedException)
        {
            nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            nint style = GetWindowLongPtr(hwnd, -20);
            SetWindowLongPtr(hwnd, -20, (style | 0x80) & ~0x40000);
        }
        AppWindow.Hide();
        Available = FindWindowW("Shell_TrayWnd", null) != 0;
        if (!Available) return;
        tray = new TaskbarIcon { ToolTipText = "MimiWire", NoLeftClickDelay = true, IconSource = new GeneratedIconSource { Text = "M", Foreground = new SolidColorBrush(Colors.White), Background = new SolidColorBrush(Colors.DarkSlateBlue) } };
        var showCommand = new ActionCommand(app.ShowMainWindow); tray.LeftClickCommand = showCommand; tray.DoubleClickCommand = showCommand;
        var menu = new MenuFlyout();
        var show = new MenuFlyoutItem { Text = "显示主窗口" }; show.Click += (_, _) => app.ShowMainWindow(); menu.Items.Add(show);
        var mute = new MenuFlyoutItem { Text = "静音切换（手机媒体）" }; mute.Click += (_, _) => app.Session.SetLocalMuted(!app.Session.GetSnapshot().LocalMuted); menu.Items.Add(mute);
        var presets = new MenuFlyoutSubItem { Text = "快速切换预设" };
        foreach (var (id, label) in new[] { ("ultra_low_latency", "超低延迟"), ("balanced", "均衡推荐"), ("hi_fi", "高保真音乐"), ("uncompressed_pcm", "未压缩 PCM"), ("bt_stable", "蓝牙抗卡顿") })
        {
            var item = new MenuFlyoutItem { Text = label }; item.Click += async (_, _) => { try { await app.Session.ApplyAudioSettingsAsync(app.Session.GetAudioSettings() with { ActivePreset = id }); } catch { } }; presets.Items.Add(item);
        }
        menu.Items.Add(presets);
        var stop = new MenuFlyoutItem { Text = "停止全部音频" }; stop.Click += async (_, _) => { try { await app.Session.StopPhoneMediaAsync(); } catch { } try { await app.Session.StopPcAudioAsync(); } catch { } try { await app.Session.StopPhoneMicAsync(); } catch { } try { await app.Session.StopPcMicAsync(); } catch { } }; menu.Items.Add(stop);
        var exit = new MenuFlyoutItem { Text = "退出 MimiWire" }; exit.Click += async (_, _) => await app.ExitApplicationAsync(); menu.Items.Add(exit);
        tray.ContextFlyout = menu; root.Children.Add(tray); tray.ForceCreate(false);
    }
    internal void Shutdown() { tray?.Dispose(); Close(); }
    private sealed class ActionCommand(Action action) : ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => true;
        public void Execute(object? parameter) => action();
    }
}
