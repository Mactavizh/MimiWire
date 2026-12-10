using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using MimiWire.Core.Config;
using MimiWire.Core.Session;
using Windows.Foundation;
using Path = System.IO.Path;

namespace MimiWire.App;

public sealed partial class MainWindow
{
    private Grid? diagnosticsKpi, diagnosticCharts;
    private Border[] kpiCards = [], chartCards = [];
    private readonly TextBlock[] diagnosticValues = new TextBlock[5];
    private readonly InfoBar exportStatus = new() { IsClosable = true };
    private readonly StackPanel counters = new() { Spacing = 14 };
    private bool countersExpanded;
    private Button? diagnosticsExport;
    private DiagnosticPlot? bufferPlot, networkPlot;
    private readonly Queue<DiagnosticPoint> diagnosticSamples = new(120);
    private bool diagnosticRenderingSubscribed;
    private string? diagnosticSession;
    private record struct DiagnosticPoint(long At, double? Buffer, double? Target, double? Rtt, double? Jitter)
    {
        internal bool HasData => double.IsFinite(Buffer ?? double.NaN) || double.IsFinite(Target ?? double.NaN) ||
            double.IsFinite(Rtt ?? double.NaN) || double.IsFinite(Jitter ?? double.NaN);
    }

    private FrameworkElement BuildDiagnostics()
    {
        var body = new StackPanel { Spacing = 16 };
        var logs = Button("打开日志目录", () => OpenDirectory(Logs));
        var export = diagnosticsExport = Primary("导出诊断包 (.zip)", () => _ = ExportDiagnosticsAsync());
        body.Children.Add(Split(Label("实时诊断", 28, true), Actions(logs, export)));
        body.Children.Add(exportStatus);
        diagnosticsKpi = Columns(5, 10);
        diagnosticsKpi.RowSpacing = 10;
        diagnosticsKpi.RowDefinitions.Add(new() { Height = GridLength.Auto });
        diagnosticsKpi.RowDefinitions.Add(new() { Height = GridLength.Auto });
        string[] labels = ["RTT", "网络抖动", "缓冲水位 / 目标", "丢包 / PLC 率", "时钟漂移"];
        kpiCards = new Border[labels.Length];
        for (int i = 0; i < labels.Length; i++) Place(diagnosticsKpi, kpiCards[i] = Kpi(labels[i], out diagnosticValues[i]), i);
        body.Children.Add(diagnosticsKpi);
        diagnosticCharts = Columns(2, 12);
        diagnosticCharts.RowSpacing = 12;
        diagnosticCharts.RowDefinitions.Add(new() { Height = GridLength.Auto });
        diagnosticCharts.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var labelsInk = Brush("TextFillColorSecondaryBrush");
        bufferPlot = new DiagnosticPlot(accent, targetInk, chartGridInk, labelsInk, true);
        networkPlot = new DiagnosticPlot(accent, jitterInk, chartGridInk, labelsInk, false);
        chartCards = [Chart("缓冲水位与目标", "实际水位", "目标水位", bufferPlot), Chart("RTT 与网络抖动", "RTT", "网络抖动", networkPlot)];
        Place(diagnosticCharts, chartCards[0]);
        Place(diagnosticCharts, chartCards[1], 1);
        body.Children.Add(diagnosticCharts);
        var (counterToggle, counterViewport) = Disclosure("\uE9D9", "详细技术计数器", Card(counters), expanded =>
        {
            countersExpanded = expanded;
            if (expanded) UpdateCounters(snapshot);
        });
        body.Children.Add(counterToggle);
        body.Children.Add(counterViewport);
        return body;
    }

    private Border Kpi(string name, out TextBlock value)
    {
        value = Numeric("—", 19, true);
        return Kpi(name, value);
    }

    private Border Kpi(string name, FrameworkElement value)
    {
        var title = Secondary(name);
        title.TextWrapping = TextWrapping.Wrap;
        var panel = new StackPanel { Spacing = 5, Children = { title, value } };
        var card = Card(panel, 12);
        card.MinHeight = 78;
        return card;
    }

    private Border Chart(string title, string first, string second, DiagnosticPlot plot)
    {
        var legend = new StackPanel { Spacing = 4 };
        legend.Children.Add(Key(first, plot.PrimaryInk, false));
        legend.Children.Add(Key(second, plot.SecondaryInk, plot.Dashed));
        var panel = new StackPanel { Spacing = 10, Children = { Split(Label(title, 15, true), legend), plot } };
        return Card(panel);

        UIElement Key(string label, Brush ink, bool dashed)
        {
            var line = new Line { X2 = 15, Y1 = 3, Y2 = 3, StrokeThickness = dashed ? 1.5 : 2,
                Stroke = ink, Width = 15, Height = 6, VerticalAlignment = VerticalAlignment.Center };
            if (dashed) line.StrokeDashArray = new DoubleCollection { 2, 2 };
            return Actions(line, Secondary(label, 11));
        }
    }

    private void LayoutDiagnostics(double width)
    {
        if (diagnosticCharts is null || diagnosticsKpi is null) return;
        bool stacked = width < 1100;
        diagnosticCharts.ColumnSpacing = stacked ? 0 : 12;
        diagnosticCharts.ColumnDefinitions[1].Width = stacked ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        Grid.SetColumn(chartCards[1], stacked ? 0 : 1);
        Grid.SetRow(chartCards[1], stacked ? 1 : 0);
        int columns = width < 760 ? 3 : 5;
        if (diagnosticsKpi.ColumnDefinitions.Count == columns) return;
        diagnosticsKpi.ColumnDefinitions.Clear();
        for (int i = 0; i < columns; i++) diagnosticsKpi.ColumnDefinitions.Add(new());
        for (int i = 0; i < 5; i++)
        {
            Grid.SetColumn(kpiCards[i], i % columns);
            Grid.SetRow(kpiCards[i], i / columns);
        }
    }

    private void UpdateDiagnostics(SessionSnapshot s)
    {
        if (diagnosticCharts is null || closing || !visible || page != "diagnostics") return;
        bool live = Live(s);
        string? currentSession = live ? s.SessionId : null;
        if (diagnosticSession != currentSession || !live && diagnosticSamples.Count > 0)
        {
            ClearCharts();
            diagnosticSession = currentSession;
        }
        var receive = ReceiveBuffer(s);
        var stats = receive?.Name == "手机麦克风" ? s.MicReceiverStats : s.ReceiverStats;
        static string Ms(double? value) => value is double n && double.IsFinite(n) ? $"{n:0.#} ms" : "—";
        diagnosticValues[0].Text = Ms(s.RttMs);
        diagnosticValues[1].Text = Ms(receive is null ? null : stats.JitterMs);
        diagnosticValues[2].Text = receive is { } b ? $"{b.Actual:0.#} / {b.Target:0.#} ms" : "—";
        var packets = (double)stats.RxPackets + stats.RxLostPackets;
        diagnosticValues[3].Text = receive is not null && packets > 0 ? $"{stats.RxLostPackets / packets:P1} / {stats.PlcFrames / packets:P1}" : "—";
        diagnosticValues[4].Text = receive is not null ? $"{stats.DriftPpm:0.#} ppm" : "—";
        if (live)
        {
            var at = Stopwatch.GetTimestamp();
            while (diagnosticSamples.Count >= 120 || diagnosticSamples.TryPeek(out var oldest) && Stopwatch.GetElapsedTime(oldest.At, at).TotalSeconds > 60)
                diagnosticSamples.Dequeue();
            diagnosticSamples.Enqueue(new(at, receive?.Actual, receive?.Target, s.RttMs, receive is null ? null : stats.JitterMs));
            var buffer = new List<PlotValue>(diagnosticSamples.Count);
            var network = new List<PlotValue>(diagnosticSamples.Count);
            foreach (var point in diagnosticSamples)
            {
                double age = Stopwatch.GetElapsedTime(point.At, at).TotalSeconds;
                buffer.Add(new(age, point.Buffer, point.Target));
                network.Add(new(age, point.Rtt, point.Jitter));
            }
            bufferPlot!.SetValues(buffer, at);
            networkPlot!.SetValues(network, at);
        }
        SyncDiagnosticDrawing(s);
        if (countersExpanded) UpdateCounters(s);
    }

    private void ClearCharts()
    {
        StopDiagnosticDrawing();
        lastChart = 0;
        diagnosticSamples.Clear();
        bufferPlot?.SetValues([]);
        networkPlot?.SetValues([]);
    }

    private void SyncDiagnosticDrawing(SessionSnapshot s)
    {
        if (page != "diagnostics" || !visible || closing || !Live(s) || diagnosticSession != s.SessionId)
        {
            if (diagnosticSamples.Count > 0) ClearCharts();
            else StopDiagnosticDrawing();
            return;
        }
        if (!PlayfulMotion || diagnosticCharts?.IsLoaded != true || !diagnosticSamples.Any(point => point.HasData))
        {
            StopDiagnosticDrawing();
            return;
        }
        if (diagnosticRenderingSubscribed) return;
        bufferPlot!.UseSmoothMotion(true);
        networkPlot!.UseSmoothMotion(true);
        CompositionTarget.Rendering += DrawDiagnosticFrame;
        diagnosticRenderingSubscribed = true;
    }

    private void DrawDiagnosticFrame(object? sender, object args)
    {
        if (!diagnosticRenderingSubscribed) return;
        if (!PlayfulMotion || page != "diagnostics" || diagnosticCharts?.IsLoaded != true)
        {
            StopDiagnosticDrawing();
            return;
        }
        var state = smokeAudio?.LinkState ?? session.GetTrayState().LinkState;
        if (state is not (LinkState.Connected or LinkState.Degraded))
        {
            ClearCharts();
            return;
        }
        bufferPlot!.Draw();
        networkPlot!.Draw();
    }

    private void StopDiagnosticDrawing()
    {
        if (!diagnosticRenderingSubscribed) return;
        CompositionTarget.Rendering -= DrawDiagnosticFrame;
        diagnosticRenderingSubscribed = false;
        bufferPlot?.UseSmoothMotion(false);
        networkPlot?.UseSmoothMotion(false);
    }

    private bool CheckSmokeChartsClearOnDisconnect()
    {
        var connected = new SessionSnapshot
        {
            LinkState = LinkState.Connected, SessionId = "smoke-diagnostics", RttMs = 15,
            PhoneMedia = StreamFlowState.ActiveAudible, ReceiverStats = new() { ActualBufMs = 28, TargetBufMs = 40, JitterMs = 3 }
        };
        UpdateDiagnostics(connected);
        bool drewBoth = HasCurves(bufferPlot!) && HasCurves(networkPlot!);
        UpdateDiagnostics(connected with { LinkState = LinkState.Disconnected });
        return drewBoth && !diagnosticRenderingSubscribed && diagnosticSamples.Count == 0 &&
            !HasCurves(bufferPlot!) && !HasCurves(networkPlot!);

        static bool HasCurves(DiagnosticPlot plot) =>
            plot.Children.OfType<Polyline>().Any(line => line.Visibility == Visibility.Visible);
    }

    private void UpdateCounters(SessionSnapshot s)
    {
        counters.Children.Clear();
        var receive = ReceiveBuffer(s);
        var stats = receive?.Name == "手机麦克风" ? s.MicReceiverStats : s.ReceiverStats;
        counters.Children.Add(Group("网络收发", ("接收数据包", stats.RxPackets), ("迟到数据包", stats.RxLatePackets),
            ("丢失数据包", stats.RxLostPackets), ("发送过期包", s.TxDroppedExpired)));
        counters.Children.Add(Group("缓冲与重采样", ("欠载", stats.Underruns), ("溢出", stats.Overruns),
            ("重采样比", $"{stats.ResampleRatio:F6}"), ("补偿帧", stats.PlcFrames)));
        counters.Children.Add(Group("麦克风通道", ("手机麦克风", Active(s.PhoneMic) ? "传输中" : "未开启"),
            ("电脑麦克风", Active(s.PcMic) ? "传输中" : "未开启")));
        counters.Children.Add(Group("验证与阻塞", ("验证失败", s.AuthFailures), ("重复数据包", s.ReplaysDropped),
            ("发送阻塞时间（99%）", $"{s.TxWriteBlockP99Ms:0.#} ms")));

        StackPanel Group(string title, params (string Label, object Data)[] items)
        {
            var panel = new StackPanel { Spacing = 5, Children = { Label(title, 14, true) } };
            foreach (var item in items)
            {
                var value = Numeric($"{item.Data}");
                value.Foreground = Brush("TextFillColorSecondaryBrush");
                panel.Children.Add(new Border { Padding = new Thickness(6, 5, 6, 0),
                    BorderThickness = new Thickness(0, 1, 0, 0), BorderBrush = Brush("CardStrokeColorDefaultBrush"),
                    Child = Split(Label(item.Label, 13), value) });
            }
            return panel;
        }
    }

    private async Task ExportDiagnosticsAsync()
    {
        if (closing) return;
        try
        {
            string directory = Path.Combine(Path.GetDirectoryName(Logs)!, "exports");
            Directory.CreateDirectory(directory);
            string file = Path.Combine(directory, $"MimiWire-Diagnostics-{DateTime.Now:yyyyMMdd-HHmmss-fff}.zip");
            var version = typeof(App).Assembly.GetName().Version ?? new Version(0, 0);
            await using (var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await DiagnosticSnapshotExport.WriteZipAsync(output, session.GetSnapshot(), version);
            if (closing) return;
            exportStatus.Title = "诊断包已导出";
            exportStatus.Message = Path.GetFileName(file);
            exportStatus.ActionButton = Button("打开目录", () => OpenDirectory(directory));
            exportStatus.Severity = InfoBarSeverity.Success;
            exportStatus.IsOpen = true;
        }
        catch (Exception)
        {
            if (closing) return;
            exportStatus.Title = "暂时无法导出诊断包";
            exportStatus.Message = "";
            exportStatus.ActionButton = null;
            exportStatus.Severity = InfoBarSeverity.Warning;
            exportStatus.IsOpen = true;
        }
    }

    private void OpenDirectory(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
            Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true });
        }
        catch (Exception) { ShowFeedback("暂时无法打开目录", InfoBarSeverity.Warning); }
    }
}

internal readonly record struct PlotValue(double Age, double? Primary, double? Secondary);

internal sealed class DiagnosticPlot : Canvas
{
    private readonly Line[] grid = new Line[3];
    private readonly TextBlock[] labels = new TextBlock[3];
    private readonly TextBlock[] times = new TextBlock[3];
    private readonly List<Polyline>[] curves = [[], []];
    private IReadOnlyList<PlotValue> history = [];
    private long sampledAt;
    private bool smooth;
    internal bool Dashed { get; }
    internal Brush PrimaryInk { get; }
    internal Brush SecondaryInk { get; }

    internal DiagnosticPlot(Brush first, Brush second, Brush gridInk, Brush labelInk, bool dashed)
    {
        PrimaryInk = first;
        SecondaryInk = second;
        Dashed = dashed;
        Height = 164;
        for (int i = 0; i < 3; i++)
        {
            Children.Add(grid[i] = new Line { Stroke = gridInk, StrokeThickness = 1 });
            Children.Add(labels[i] = new TextBlock { FontSize = 10, Foreground = labelInk });
            Children.Add(times[i] = new TextBlock { FontSize = 10, Foreground = labelInk, Text = new[] { "−60s", "−30s", "现在" }[i] });
            Typography.SetNumeralAlignment(labels[i], FontNumeralAlignment.Tabular);
        }
        Children.Add(new TextBlock { FontSize = 10, Foreground = labelInk, Text = "ms" });
        SizeChanged += (_, _) => Draw();
    }

    internal void SetValues(IReadOnlyList<PlotValue> values, long sampleTimestamp = 0)
    {
        history = values;
        sampledAt = sampleTimestamp;
        if (IsLoaded) Draw();
    }

    internal void UseSmoothMotion(bool enabled)
    {
        smooth = enabled;
        if (IsLoaded) Draw();
    }

    internal void Draw()
    {
        if (ActualWidth < 100) return;
        double elapsed = smooth && sampledAt != 0 ? Stopwatch.GetElapsedTime(sampledAt).TotalSeconds : 0;
        double easing = smooth ? 1 - Math.Pow(1 - Math.Clamp(elapsed / .34, 0, 1), 3) : 1;
        const double left = 39, top = 19, height = 122;
        double width = ActualWidth - left - 5;
        double minimum = double.PositiveInfinity, maximum = 0;
        for (int i = 0; i < history.Count; i++)
        {
            Range(ValueAt(i, 0));
            Range(ValueAt(i, 1));
        }
        if (!double.IsFinite(minimum)) minimum = 0;
        double pad = Math.Max(2, (maximum - minimum) * .1);
        double low = Math.Max(0, Math.Floor(minimum - pad));
        double high = Math.Max(low + 10, Math.Ceiling(maximum + pad));
        for (int i = 0; i < 3; i++)
        {
            double fraction = i / 2d;
            var line = grid[i];
            line.X1 = left;
            line.X2 = left + width;
            line.Y1 = line.Y2 = top + height * fraction;
            labels[i].Text = $"{high - (high - low) * fraction:0.#}";
            SetTop(labels[i], line.Y1 - 7);
            SetLeft(times[i], left + width * fraction - (i == 0 ? 0 : i == 1 ? 12 : 22));
            SetTop(times[i], top + height + 5);
        }
        DrawPath(0);
        DrawPath(1);

        double? ValueAt(int index, int series)
        {
            double? raw = series == 0 ? history[index].Primary : history[index].Secondary;
            if (easing == 1 || index == 0 || index != history.Count - 1 || raw is not double end || !double.IsFinite(end))
                return raw;
            var previous = history[index - 1];
            double? start = series == 0 ? previous.Primary : previous.Secondary;
            return start is double value && double.IsFinite(value) ? value + (end - value) * easing : raw;
        }

        void Range(double? number)
        {
            if (number is not double value || !double.IsFinite(value)) return;
            minimum = Math.Min(minimum, value);
            maximum = Math.Max(maximum, value);
        }

        void DrawPath(int series)
        {
            var lines = curves[series];
            int count = 0;
            PointCollection? points = null;
            for (int i = 0; i < history.Count; i++)
            {
                double age = history[i].Age + elapsed;
                if (age > 60) continue;
                var candidate = ValueAt(i, series);
                if (candidate is not double value || !double.IsFinite(value))
                {
                    Flush();
                    continue;
                }
                points ??= new PointCollection();
                points.Add(new Point(left + width * (1 - age / 60),
                    top + height * (1 - (value - low) / (high - low))));
            }
            Flush();
            for (int i = count; i < lines.Count; i++) lines[i].Visibility = Visibility.Collapsed;

            void Flush()
            {
                if (points is null) return;
                if (count == lines.Count)
                {
                    var line = new Polyline { Stroke = series == 0 ? PrimaryInk : SecondaryInk,
                        StrokeThickness = series == 1 && Dashed ? 1.5 : 2 };
                    if (series == 1 && Dashed) line.StrokeDashArray = new DoubleCollection { 4, 3 };
                    Children.Add(line);
                    lines.Add(line);
                }
                if (points.Count == 1) points.Add(new Point(points[0].X + .5, points[0].Y));
                lines[count].Points = points;
                lines[count].Visibility = Visibility.Visible;
                count++;
                points = null;
            }
        }
    }
}
