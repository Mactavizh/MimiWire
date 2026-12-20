using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MimiWire.Core.Audio;

namespace MimiWire.App;

public sealed partial class MainWindow
{
    private Border? virtualCableRow;
    private Button? virtualCableAction;
    private TextBlock? virtualCableStatus, virtualCableNotice;
    private HyperlinkButton? virtualCableHomepage;
    private bool? vbCableInstalled;
    private bool refreshingVirtualCable;

    private FrameworkElement BuildVirtualCableRow()
    {
        virtualCableStatus = Secondary("正在检测…");
        virtualCableStatus.VerticalAlignment = VerticalAlignment.Center;
        virtualCableAction = Button("一键安装", () => _ = ConfirmVirtualCableChangeAsync());
        virtualCableAction.IsEnabled = false;
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        actions.Children.Add(virtualCableStatus);
        actions.Children.Add(virtualCableAction);
        virtualCableRow = SettingRow("\uE720", "虚拟声卡（手机麦克风）", actions, "由第三方 VB-Audio 提供，用于将手机麦克风接入电脑");
        virtualCableNotice = Secondary("");
        virtualCableNotice.TextWrapping = TextWrapping.Wrap;
        virtualCableHomepage = VbCableHomepageLink();
        virtualCableHomepage.Padding = new Thickness(0, 4, 0, 4);
        var body = new StackPanel { Spacing = 5, Children = { virtualCableRow, virtualCableNotice, virtualCableHomepage } };
        UpdateVirtualCableRow();
        return body;
    }

    private HyperlinkButton VbCableHomepageLink() => new()
    {
        Content = "打开官网手动下载", NavigateUri = new Uri(VirtualCableManager.Homepage), Foreground = accent
    };

    private void GoToVirtualCableSettings()
    {
        Navigate("settings");
        DispatcherQueue.TryEnqueue(() =>
        {
            if (closing || page != "settings" || virtualCableRow is not { } row) return;
            row.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = !reduceMotion, VerticalAlignmentRatio = 0.15 });
            if (virtualCableAction?.IsEnabled == true) virtualCableAction.Focus(FocusState.Programmatic);
            row.BorderBrush = accentOutline;
            row.BorderThickness = new Thickness(2);
            if (!reduceMotion)
                PlayMotion(row, null, Tween(row, "Opacity", .65, 1, 210));
        });
    }

    private async Task ConfirmVirtualCableChangeAsync()
    {
        if (closing || app.VirtualCableBusy || app.VirtualCableRecoveryPending || vbCableInstalled is not bool installed) return;
        string verb = installed ? "卸载" : "安装";
        var instructions = Label($"将从 VB-Audio 官网下载安装程序并请求管理员权限。{verb}后会自动恢复当前默认扬声器、耳机和麦克风。");
        instructions.TextWrapping = TextWrapping.Wrap;
        var content = new StackPanel { Spacing = 8, Children = { instructions, VbCableHomepageLink() } };
        var dialog = new ContentDialog
        {
            Title = $"{verb}虚拟声卡？", Content = content, PrimaryButtonText = verb,
            CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close
        };
        if (await ShowDialogAsync(dialog) == ContentDialogResult.Primary && !closing)
            app.StartVirtualCableChange(!installed);
    }

    internal void RefreshAfterVirtualCable()
    {
        if (closing) return;
        UpdateVirtualCableRow();
        if (page == "settings") _ = RefreshVirtualCableRowAsync();
        if (page == "home") _ = RefreshAudioDevicesAsync();
    }

    private async Task RefreshVirtualCableRowAsync()
    {
        if (virtualCableRow is null || closing || refreshingVirtualCable) return;
        refreshingVirtualCable = true;
        try
        {
            int version;
            do
            {
                version = Volatile.Read(ref inventoryVersion);
                var endpoints = await WasapiRenderer.EnumerateEndpointsAsync(lifetime.Token);
                if (closing) return;
                if (version != Volatile.Read(ref inventoryVersion)) continue;
                vbCableInstalled = App.FindVbCable(endpoints) is not null;
            } while (!closing && version != Volatile.Read(ref inventoryVersion));
        }
        catch (Exception) { vbCableInstalled = null; }
        finally { refreshingVirtualCable = false; }
        if (!closing) UpdateVirtualCableRow();
    }

    internal void UpdateVirtualCableRow()
    {
        if (virtualCableAction is null) return;
        virtualCableStatus!.Text = app.VirtualCablePendingRestart ?
            (vbCableInstalled == app.VirtualCableInstallPending ? "正在确认变更" : "待重启电脑后生效") : vbCableInstalled switch
        {
            true => "已安装",
            false => "未安装",
            _ => refreshingVirtualCable ? "正在检测…" : "暂无法检测"
        };
        virtualCableAction.Content = vbCableInstalled == true || app.VirtualCableInstallPending ? "卸载" : "一键安装";
        virtualCableAction.IsEnabled = vbCableInstalled is not null && !app.VirtualCableBusy && !app.VirtualCableRecoveryPending;
        virtualCableNotice!.Text = app.GetVirtualCableNotice() ?? "";
        virtualCableNotice.Visibility = Show(virtualCableNotice.Text.Length > 0);
        virtualCableHomepage!.Visibility = Show(app.OfferVirtualCableHomepage);
    }
}
