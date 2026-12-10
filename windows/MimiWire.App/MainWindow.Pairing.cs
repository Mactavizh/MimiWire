using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using MimiWire.Core.Session;
using MimiWire.Core.Transport;
using QRCoder;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Streams;

namespace MimiWire.App;

public sealed partial class MainWindow
{
    [DllImport("user32.dll", SetLastError = true)] private static extern bool OpenClipboard(nint owner);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool CloseClipboard();
    [DllImport("user32.dll", SetLastError = true)] private static extern bool EmptyClipboard();
    [DllImport("user32.dll", SetLastError = true)] private static extern nint GetClipboardData(uint format);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern nuint GlobalSize(nint memory);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern nint GlobalLock(nint memory);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GlobalUnlock(nint memory);

    private LanQrOffer? qrOffer, copiedOffer;
    private CancellationTokenSource? qrOperation;
    private DispatcherQueueTimer? qrClock;
    private ContentDialog? sasDialog;
    private TextBlock? sasText, sasCountdown;
    private Guid? sasShown;
    private string? sasSession;
    private bool sasAccepted;
    internal Task PendingClipboardCleanup { get; private set; } = Task.CompletedTask;

    private void UpdateSas(SessionSnapshot s)
    {
        if (closing || Root.XamlRoot is null || qrOperation is not null) return;
        bool pending = s.PairingState == PairingState.PairingPending && s.SasAttemptId is not null && s.SasCode is not null;
        if (sasDialog is { } dialog)
        {
            UpdateSasCountdown(s);
            if (sasAccepted && s.SessionId == sasSession && s.PairingState == PairingState.Paired && Live(s))
            {
                sasText!.Text = "已配对";
                dialog.CloseButtonText = "完成";
            }
            else if ((!pending || s.SasAttemptId != sasShown) &&
                     (!sasAccepted || s.SessionId != sasSession || !Waiting(s) && s.PairingState != PairingState.Paired))
                HideModal();
            return;
        }
        if (modal is null && pending)
            _ = ShowSasAsync(s.SasAttemptId!.Value, s.SessionId, s.SasCode!);
        else if (modal is null && app.AcceptedSasAttempt is Guid accepted && app.AcceptedSasSession == s.SessionId && Waiting(s))
            _ = ShowSasAsync(accepted, s.SessionId, null);
    }

    private async Task ShowSasAsync(Guid attempt, string? sessionId, string? code)
    {
        sasShown = attempt;
        sasSession = sessionId;
        sasAccepted = app.AcceptedSasAttempt == attempt;
        var text = sasText = Label(sasAccepted ? "本机已确认，等待对方" : "请确认手机显示相同的六位配对码。");
        text.TextWrapping = TextWrapping.Wrap;
        string readableCode = code is { Length: 6 } ? $"{code[..3]}  {code[3..]}" : code ?? "";
        var digits = Numeric(readableCode, 36, true);
        var countdown = sasCountdown = Secondary("");
        UpdateSasCountdown(session.GetSnapshot());
        var dialog = sasDialog = new ContentDialog { Title = "核对配对码",
            Content = new StackPanel { Spacing = 10, Children = { digits, text, countdown } }, PrimaryButtonText = sasAccepted ? "" : "一致",
            CloseButtonText = sasAccepted ? "关闭" : "拒绝" };
        dialog.PrimaryButtonClick += (_, args) =>
        {
            args.Cancel = true;
            var current = session.GetSnapshot();
            if (closing || current.SasAttemptId != attempt || current.SasExpiresAtTimestamp is not long deadline ||
                Stopwatch.GetTimestamp() >= deadline) return;
            sasAccepted = true;
            app.AcceptedSasAttempt = attempt;
            app.AcceptedSasSession = sessionId;
            session.ConfirmSas(attempt, true);
            text.Text = "本机已确认，等待对方";
            countdown.Visibility = Visibility.Collapsed;
            dialog.PrimaryButtonText = "";
            dialog.CloseButtonText = "关闭";
        };
        dialog.CloseButtonClick += (_, _) =>
        {
            if (closing) return;
            if (!sasAccepted) session.ConfirmSas(attempt, false);
            if (app.AcceptedSasAttempt == attempt) app.AcceptedSasAttempt = null;
        };
        try { await ShowDialogAsync(dialog); }
        catch (COMException) when (closing) { }
        finally
        {
            if (ReferenceEquals(sasDialog, dialog))
            {
                sasDialog = null;
                sasShown = null;
                sasText = null;
                sasCountdown = null;
            }
        }
    }

    private void UpdateSasCountdown(SessionSnapshot snapshot)
    {
        if (sasCountdown is not { } countdown) return;
        bool pending = !sasAccepted && snapshot.SasAttemptId == sasShown && snapshot.SasExpiresAtTimestamp is not null;
        countdown.Visibility = Show(pending);
        if (pending)
        {
            double seconds = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), snapshot.SasExpiresAtTimestamp!.Value).TotalSeconds;
            countdown.Text = $"剩余 {Math.Max(0, Math.Ceiling(seconds)):0} 秒";
        }
    }

    private async Task ShowQrAsync()
    {
        if (closing || modal is not null || qrOperation is not null || app.ConnectionOperation is not null) return;
        try
        {
            if (Live(session.GetSnapshot()))
            {
                var result = await ShowDialogAsync(new ContentDialog { Title = "扫码前需要断开当前连接",
                    PrimaryButtonText = "断开并继续", CloseButtonText = "取消" });
                if (closing || result != ContentDialogResult.Primary) return;
                await session.DisconnectAsync();
                if (closing) return;
            }
            await RunQrDialogAsync();
        }
        catch (Exception)
        {
            if (!closing) ShowFeedback("暂时无法打开扫码配对", InfoBarSeverity.Warning);
        }
    }

    private async Task RunQrDialogAsync()
    {
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        qrOperation = operation;
        LanQrOffer? offer = null;
        try
        {
            var addresses = NetworkInterface.GetAllNetworkInterfaces()
                .Where(adapter => adapter.OperationalStatus == OperationalStatus.Up && adapter.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .SelectMany(adapter => adapter.GetIPProperties().UnicastAddresses)
                .Select(address => address.Address)
                .Where(address => address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(address))
                .Select(address => address.ToString()).Distinct();
            var target = selectedTarget is { Kind: TransportKind.LanUdp or TransportKind.UsbRndis } chosen ? chosen : null;
            int port = target?.Port ?? 49160;
            offer = qrOffer = session.CreateLanQrOfferDetails(addresses, port);
            var owned = offer;
            bool Valid() => !closing && !operation.IsCancellationRequested && session.IsLanQrOfferCurrent(owned.OfferId);
            using var generator = new QRCodeGenerator();
            using var data = generator.CreateQrCode(owned.PairingText, QRCodeGenerator.ECCLevel.M);
            using var png = new PngByteQRCode(data);
            using var stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream))
            {
                writer.WriteBytes(png.GetGraphic(8));
                await writer.StoreAsync();
                if (!Valid()) return;
                writer.DetachStream();
            }
            stream.Seek(0);
            var bitmap = new BitmapImage();
            await bitmap.SetSourceAsync(stream);
            if (!Valid()) return;

            var countdown = Numeric("");
            var hint = Secondary(target is null ? "请用手机上的 MimiWire 扫描二维码" : "已找到你的手机");
            var targets = Combo([], "选择扫码的手机");
            targets.PlaceholderText = "选择手机";
            targets.Visibility = Visibility.Collapsed;
            var address = WithNativeAccent(new TextBox { Header = "手机地址", Visibility = Visibility.Collapsed }, "TextControl");
            var copy = Button("复制配对文本", () =>
            {
                if (!Valid()) return;
                var package = new DataPackage();
                package.SetText(owned.PairingText);
                if (Clipboard.SetContentWithOptions(package, new() { IsAllowedInHistory = false, IsRoamable = false }))
                    copiedOffer = owned;
            });
            ToolTipService.SetToolTip(copy, "配对文本不进入剪贴板历史，也不同步到云端。");
            var image = new Border { Background = new SolidColorBrush(Microsoft.UI.Colors.White), CornerRadius = new CornerRadius(10),
                Width = 220, Height = 220, Padding = new Thickness(8), Child = new Image { Source = bitmap } };
            var panel = new StackPanel { Spacing = 10, Children = { image, countdown, hint, targets, address, copy } };
            var dialog = new ContentDialog { Title = "扫码配对", PrimaryButtonText = "我已扫码，立即连接", CloseButtonText = "关闭", Content = panel };
            IReadOnlyList<ConnectionTarget> found = [];
            async Task DiscoverPhoneAsync()
            {
                try
                {
                    found = await FindTargetsAsync(TransportKind.LanUdp, operation.Token);
                    if (!Valid() || target is not null) return;
                    if (found.Count == 1)
                    {
                        target = found[0];
                        hint.Text = "已找到你的手机";
                        ToolTipService.SetToolTip(hint, $"{target.Address} · {target.Port}");
                    }
                    else if (found.Count > 1)
                    {
                        targets.ItemsSource = found.Select(TargetItem).ToArray();
                        targets.Visibility = Visibility.Visible;
                        hint.Text = "请选择扫码的手机";
                    }
                    else
                    {
                        hint.Text = "未找到手机，可输入手机地址";
                        address.Visibility = Visibility.Visible;
                    }
                }
                catch (Exception)
                {
                    if (Valid()) address.Visibility = Visibility.Visible;
                }
            }
            targets.SelectionChanged += (_, _) =>
            {
                if (targets.SelectedIndex >= 0) target = found[targets.SelectedIndex];
            };
            void TickQr(DispatcherQueueTimer sender, object args)
            {
                int remaining = Valid() ? Math.Max(0, (int)Math.Ceiling(Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), owned.ExpiresAtTimestamp).TotalSeconds)) : 0;
                countdown.Text = remaining > 0 ? $"有效 {remaining} 秒" : "配对码已过期";
                if (remaining > 0) return;
                sender.Stop();
                copy.IsEnabled = dialog.IsPrimaryButtonEnabled = false;
                ClearCopied(owned.OfferId);
            }
            var clock = qrClock = DispatcherQueue.CreateTimer();
            clock.Interval = TimeSpan.FromMilliseconds(250);
            clock.Tick += TickQr;
            dialog.PrimaryButtonClick += async (_, args) =>
            {
                var deferral = args.GetDeferral();
                try
                {
                    args.Cancel = true;
                    if (!Valid()) return;
                    if (target is null && Uri.CheckHostName(address.Text.Trim()) != UriHostNameType.Unknown)
                        target = new(TransportKind.LanUdp, "手机", address.Text.Trim(), port);
                    if (target is null)
                    {
                        hint.Text = "请选择手机或输入手机地址";
                        address.Visibility = Visibility.Visible;
                        return;
                    }
                    hint.Text = "正在连接…";
                    await ConnectTargetAsync(target, false, owned.OfferId, operation.Token);
                    if (closing || operation.IsCancellationRequested) return;
                    args.Cancel = !Live(session.GetSnapshot());
                    if (args.Cancel) hint.Text = connectionFailure?.Message ?? "未能连接，请确认手机已扫码后重试";
                }
                finally { deferral.Complete(); }
            };
            dialog.CloseButtonClick += (_, _) => operation.Cancel();
            try
            {
                TickQr(clock, EventArgs.Empty);
                clock.Start();
                if (target is null) _ = DiscoverPhoneAsync();
                await ShowDialogAsync(dialog);
            }
            finally { clock.Stop(); clock.Tick -= TickQr; qrClock = null; }
        }
        finally
        {
            operation.Cancel();
            if (offer is not null)
            {
                session.CancelLanQrOffer(offer.OfferId);
                ClearCopied(offer.OfferId);
            }
            qrOffer = null;
            qrOperation = null;
        }
    }

    private void CancelQrDialog()
    {
        qrClock?.Stop();
        qrOperation?.Cancel();
        if (qrOffer is not { } offer) return;
        session.CancelLanQrOffer(offer.OfferId);
        ClearCopied(offer.OfferId);
    }

    private void ClearCopied(Guid id)
    {
        if (copiedOffer is not { } offer || offer.OfferId != id) return;
        copiedOffer = null;
        if (!TryClearClipboard(offer.PairingText))
            PendingClipboardCleanup = RetryClipboardAsync(offer.PairingText);
    }

    private static async Task RetryClipboardAsync(string text)
    {
        for (int retry = 0; retry < 6; retry++)
        {
            await Task.Delay(50).ConfigureAwait(false);
            if (TryClearClipboard(text)) return;
        }
    }

    private static bool TryClearClipboard(string text)
    {
        if (!OpenClipboard(0)) return false;
        try
        {
            nint handle = GetClipboardData(13);
            if (handle == 0 || GlobalSize(handle) < ((nuint)text.Length + 1) * 2) return true;
            nint data = GlobalLock(handle);
            if (data == 0) return false;
            bool matches;
            try { matches = Marshal.ReadInt16(data + text.Length * 2) == 0 && Marshal.PtrToStringUni(data, text.Length) == text; }
            finally { GlobalUnlock(handle); }
            return !matches || EmptyClipboard();
        }
        finally { CloseClipboard(); }
    }
}
