using System.Drawing;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using MimiWire.Core.Audio;
using MimiWire.Core.Session;

namespace MimiWire.App;

internal sealed class TrayHostWindow
{
    internal const int ShowCommand = 1, ExitCommand = 2, FirstPresetCommand = 100;
    private const int ConnectionCommand = 3, StopAllCommand = 4, FirstStreamCommand = 10;
    private const uint TrayCallback = 0x8001, ContextMenu = 0x007B, LeftButtonUp = 0x0202,
        LeftButtonDoubleClick = 0x0203, RightButtonUp = 0x0205, Select = 0x0400, KeySelect = 0x0401;
    private const uint IconAdd = 0, IconModify = 1, IconDelete = 2, IconSetVersion = 4;
    private const uint MenuGrayed = 1, MenuPopup = 0x10, MenuSeparator = 0x800;
    private const uint ReturnCommand = 0x100, RightButton = 2;
    private const string WindowClassName = "MimiWire.NativeTray";
    private readonly App app;
    private readonly WindowProc windowProc;
    private readonly nint module = GetModuleHandleW(null);
    private readonly uint taskbarCreated = RegisterWindowMessageW("TaskbarCreated");
    private nint hwnd;
    private Icon? currentIcon;
    private (TrayBadge Badge, bool Light)? iconState;
    private string? menuMessage;
    private string tooltip = "MimiWire";
    private bool trackingMenu, version4;
    internal DispatcherQueue DispatcherQueue { get; } = DispatcherQueue.GetForCurrentThread();
    internal bool NativeWindowCreated => hwnd != 0;
    internal bool Registered { get; private set; }
    internal bool Available => Registered;

    internal TrayHostWindow(App app)
    {
        this.app = app;
        windowProc = HandleMessage;
        var windowClass = new WindowClass
        {
            Procedure = Marshal.GetFunctionPointerForDelegate(windowProc),
            Instance = module,
            ClassName = WindowClassName,
        };
        if (RegisterClassW(ref windowClass) == 0) return;
        // Use a hidden top-level window so it can own the menu and receive TaskbarCreated broadcasts.
        hwnd = CreateWindowExW(0x80, WindowClassName, "", 0x80000000, 0, 0, 0, 0, 0, 0, module, 0);
        if (hwnd == 0)
        {
            UnregisterClassW(WindowClassName, module);
            return;
        }
        // MimiWire targets Windows 11, where ordinal 135 is SetPreferredAppMode.
        try { SetPreferredAppMode(1); } // AllowDark
        catch (EntryPointNotFoundException) { }
        UpdateState(app.Session.GetTrayState());
    }

    internal void UpdateState(SessionTrayState state)
    {
        if (hwnd == 0) return;
        string nextTooltip = $"MimiWire · {StatusSummary(state)}";
        var badge = state.RestorePendingReason != PcSpeakerRestorePendingReason.None ||
            state.SpeakerMuteConflict || state.LinkState == LinkState.Degraded ? TrayBadge.Warning : state.LinkState switch
        {
            LinkState.Connected => TrayBadge.Active,
            LinkState.Connecting or LinkState.Handshaking or LinkState.Reconnecting => TrayBadge.Waiting,
            _ => TrayBadge.Inactive
        };
        bool light = Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
            "SystemUsesLightTheme", 0) is 1;
        bool iconChanged = iconState != (badge, light);
        if (iconChanged)
        {
            var previous = currentIcon;
            currentIcon = TrayBrand.Draw(badge, light);
            previous?.Dispose();
            iconState = (badge, light);
        }

        if (Registered && !iconChanged && tooltip == nextTooltip) return;
        tooltip = nextTooltip;
        var data = IconData();
        if (Registered && Shell_NotifyIconW(IconModify, ref data)) return;
        Registered = Shell_NotifyIconW(IconAdd, ref data);
        if (!Registered) return;
        data.Version = 4;
        version4 = Shell_NotifyIconW(IconSetVersion, ref data);
    }

    private NotifyIconData IconData() => new()
    {
        Size = (uint)Marshal.SizeOf<NotifyIconData>(), Window = hwnd, Id = 1,
        Flags = 0x01 | 0x02 | 0x04 | 0x80, Callback = TrayCallback, Icon = currentIcon?.Handle ?? 0,
        Tip = tooltip, Info = "", InfoTitle = ""
    };

    private nint HandleMessage(nint window, uint message, nuint wParam, nint lParam)
    {
        if (message == TrayCallback)
        {
            uint notification = (uint)lParam & 0xffff;
            if (notification == ContextMenu || !version4 && notification == RightButtonUp)
            {
                var point = new Point { X = unchecked((short)wParam), Y = unchecked((short)(wParam >> 16)) };
                if (!version4 || point is { X: -1, Y: -1 }) GetCursorPos(out point);
                ShowMenu(point);
            }
            else if (notification is Select or KeySelect or LeftButtonUp or LeftButtonDoubleClick)
                _ = ExecuteTrayCommand(ShowCommand);
            return 0;
        }
        if (taskbarCreated != 0 && message == taskbarCreated)
        {
            Registered = false;
            UpdateState(app.Session.GetTrayState());
            return 0;
        }
        if (message == 0x001A) UpdateState(app.Session.GetTrayState()); // WM_SETTINGCHANGE
        return DefWindowProcW(window, message, wParam, lParam);
    }

    private void ShowMenu(Point point)
    {
        if (trackingMenu || app.Exiting) return;
        nint menu = CreatePopupMenu();
        if (menu == 0) return;
        trackingMenu = true;
        int command;
        var streamCommands = new TrayStreamCommand?[4];
        try
        {
            PopulateMenu(menu, streamCommands);
            SetForegroundWindow(hwnd);
            command = TrackPopupMenuEx(menu, RightButton | ReturnCommand, point.X, point.Y, hwnd, 0);
            PostMessageW(hwnd, 0, 0, 0); // WM_NULL lets Explorer release menu focus.
        }
        finally
        {
            DestroyMenu(menu);
            trackingMenu = false;
        }
        if (command != 0)
        {
            int index = command - FirstStreamCommand;
            var streamCommand = index >= 0 && index < streamCommands.Length ? streamCommands[index] : null;
            _ = ExecuteTrayCommand(command, streamCommand);
        }
    }

    private void PopulateMenu(nint menu, TrayStreamCommand?[] streamCommands)
    {
        var s = app.Session.GetSnapshot();
        var state = SessionTrayState.From(s);
        string status = StatusSummary(state);
        if (menuMessage is not null) status += $" · {menuMessage}";
        AppendMenuW(menu, MenuGrayed, 0, status);
        AddItem(menu, ShowCommand, "显示主窗口");
        AppendMenuW(menu, MenuSeparator, 0, null);
        bool live = MainWindow.Live(s);
        var flows = new[] { s.PhoneMedia, s.PhoneMic, s.PcSystem, s.PcMic };
        for (int index = 0; index < flows.Length; index++)
        {
            var streamCommand = TrayStreamCommand.From(s, index);
            bool on = streamCommand.Action == TrayStreamAction.Stop;
            string name = MainWindow.StreamNames[index];
            string label = index == 0 && !on ? $"{name} · 请在手机上开启" : $"{(on ? "停止" : "开启")}{name}";
            if (flows[index] == StreamFlowState.WaitingAuth && on) label += " · 等待手机授权";
            bool enabled = live && (index != 0 || on) &&
                (index != 1 || on || s.VirtualMicEndpointState == VirtualMicEndpointState.Ready);
            if (enabled) streamCommands[index] = streamCommand;
            AddItem(menu, FirstStreamCommand + index, label, enabled);
        }

        nint presets = CreatePopupMenu();
        if (presets != 0)
        {
            string active = app.Settings.GetState().Settings.ActivePreset;
            int selected = -1;
            for (int i = 0; i < MainWindow.Presets.Length; i++)
            {
                var (id, label, _) = MainWindow.Presets[i];
                AddItem(presets, FirstPresetCommand + i, label, id != "uncompressed_pcm" || !App.IsBluetoothConnected(state));
                if (id == active) selected = i;
            }
            if (selected >= 0)
                CheckMenuRadioItem(presets, FirstPresetCommand, (uint)(FirstPresetCommand + MainWindow.Presets.Length - 1),
                    (uint)(FirstPresetCommand + selected), 0);
            if (!AppendMenuW(menu, MenuPopup, (nuint)presets, "快速切换预设")) DestroyMenu(presets);
        }

        AddItem(menu, StopAllCommand, "停止全部音频");
        bool connecting = MainWindow.Waiting(s) || app.ConnectionOperation is not null;
        AddItem(menu, ConnectionCommand, connecting ? "取消连接" : live ? "断开连接" : "连接手机");
        AppendMenuW(menu, MenuSeparator, 0, null);
        AddItem(menu, ExitCommand, "退出 MimiWire");
    }

    private static void AddItem(nint menu, int command, string label, bool enabled = true) =>
        AppendMenuW(menu, enabled ? 0 : MenuGrayed, (nuint)command, label);

    private static string StatusSummary(SessionTrayState state)
    {
        string link = state.LinkState switch
        {
            LinkState.Connected => "已连接",
            LinkState.Degraded => "信号不稳",
            LinkState.Connecting or LinkState.Handshaking or LinkState.Reconnecting => "等待手机",
            _ => "未连接"
        };
        string? speaker = state.RestorePendingReason != PcSpeakerRestorePendingReason.None ? "扬声器恢复待确认" :
            state.SpeakerMuteConflict ? "扬声器静音已暂停" : state.SpeakerMuted ? "已静音电脑扬声器" : null;
        return speaker is null ? link : $"{link} · {speaker}";
    }

    internal Task ExecuteTrayCommand(int commandId, TrayStreamCommand? streamCommand = null)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                if (!app.Exiting) await DispatchCommandAsync(commandId, streamCommand);
                completion.TrySetResult();
            }
            catch (Exception error)
            {
                menuMessage = "暂时无法执行此操作";
                if (App.SmokeTrayDestroy) completion.TrySetException(error);
                else completion.TrySetResult();
            }
        })) completion.TrySetCanceled();
        return completion.Task;
    }

    private async Task DispatchCommandAsync(int commandId, TrayStreamCommand? streamCommand)
    {
        switch (commandId)
        {
            case ShowCommand: app.ShowMainWindow(); break;
            case ExitCommand: await app.ExitApplicationAsync(); break;
            case StopAllCommand: await RunAsync(app.StopAllStreamsAsync, "部分音频暂时无法停止"); break;
            case ConnectionCommand:
                if (app.ConnectionOperation is { } operation) operation.Cancel();
                else if (app.Session.GetSnapshot() is var s && (MainWindow.Live(s) || MainWindow.Waiting(s)))
                    await RunAsync(app.Session.DisconnectAsync, "暂时无法断开连接");
                else app.ShowHomeWindow();
                break;
            case >= FirstStreamCommand and < FirstStreamCommand + 4 when streamCommand is { } bound:
                await RunAsync(() => app.Session.ExecuteTrayStreamCommandAsync(bound, app.MicProcessingIndex == 0 ? "voice" : "raw"),
                    $"暂时无法调整{MainWindow.StreamNames[bound.StreamIndex]}");
                break;
            case >= FirstPresetCommand when commandId - FirstPresetCommand < MainWindow.Presets.Length:
                var result = await app.SelectPresetAsync(MainWindow.Presets[commandId - FirstPresetCommand].Id);
                menuMessage = !result.Saved ? "预设未保存" : !result.AppliedLocally ? "预设已保存，暂未应用到本机" : null;
                break;
        }
    }

    private async Task RunAsync(Func<Task> action, string failure)
    {
        try { await action(); menuMessage = null; }
        catch (Exception) { menuMessage = failure; }
    }

    internal void Shutdown()
    {
        if (hwnd == 0) return;
        if (Registered)
        {
            var data = IconData();
            Shell_NotifyIconW(IconDelete, ref data);
            Registered = false;
        }
        DestroyWindow(hwnd);
        hwnd = 0;
        UnregisterClassW(WindowClassName, module);
        currentIcon?.Dispose();
        currentIcon = null;
    }

    private delegate nint WindowProc(nint window, uint message, nuint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WindowClass
    {
        internal uint Style;
        internal nint Procedure;
        internal int ClassExtra, WindowExtra;
        internal nint Instance, Icon, Cursor, Background;
        internal string? MenuName;
        internal string ClassName;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        internal uint Size;
        internal nint Window;
        internal uint Id, Flags, Callback;
        internal nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] internal string Tip;
        internal uint State, StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] internal string Info;
        internal uint Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] internal string InfoTitle;
        internal uint InfoFlags;
        internal Guid Guid;
        internal nint BalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point { internal int X, Y; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern nint GetModuleHandleW(string? name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern ushort RegisterClassW(ref WindowClass windowClass);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern bool UnregisterClassW(string className, nint instance);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern uint RegisterWindowMessageW(string name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint CreateWindowExW(uint exStyle, string className, string title, uint style, int x, int y,
        int width, int height, nint parent, nint menu, nint instance, nint parameter);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern bool DestroyWindow(nint window);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern nint DefWindowProcW(nint window, uint message, nuint wParam, nint lParam);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern bool Shell_NotifyIconW(uint message, ref NotifyIconData data);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern nint CreatePopupMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern bool AppendMenuW(nint menu, uint flags, nuint id, string? text);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern bool CheckMenuRadioItem(nint menu, uint first, uint last, uint check, uint flags);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern bool DestroyMenu(nint menu);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern int TrackPopupMenuEx(nint menu, uint flags, int x, int y, nint window, nint parameters);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern bool PostMessageW(nint window, uint message, nuint wParam, nint lParam);
    [DllImport("uxtheme.dll", EntryPoint = "#135", ExactSpelling = true)] private static extern int SetPreferredAppMode(int mode);
}
