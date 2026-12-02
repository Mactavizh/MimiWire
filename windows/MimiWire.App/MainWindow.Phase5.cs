using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Polyline = Microsoft.UI.Xaml.Shapes.Polyline;
using MimiWire.Core.Audio;
using MimiWire.Core.Session;
using Windows.Foundation;

namespace MimiWire.App;

public sealed partial class MainWindow
{
    private IReadOnlyList<CaptureEndpoint> pcMicEndpoints = [];
    private bool updatingPcMic, switchingTransport, updatingAutoStart;
    private readonly Queue<(double Actual, double Target, double Rtt, double Jitter)> chartSamples = new();

    private void UpdatePhase5(SessionSnapshot s)
    {
        PcMicLeft.Value = Math.Clamp(s.PcMicPeakL, 0, 1);
        PcMicRight.Value = Math.Clamp(s.PcMicPeakR, 0, 1);
        bool active = s.PcMic is StreamFlowState.Starting or StreamFlowState.ActiveSilent or StreamFlowState.ActiveAudible;
        bool live = s.LinkState is LinkState.Connected or LinkState.Degraded;
        PcMicStatus.Text = $"状态：{s.PcMic} · 配置：{s.PcMicConfig}";
        PcMicButton.Content = active ? "停止电脑麦克风推流" : "开始电脑麦克风推流";
        PcMicButton.IsEnabled = active ? live : s.LinkState == LinkState.Connected;
        PcMicInputs.IsEnabled = !active;
        SwitchTransportButton.IsEnabled = live && !switchingTransport;
    }

    private async Task RefreshPcMic()
    {
        try
        {
            var endpoints = await session.EnumeratePcMicEndpointsAsync();
            if (closing) return;
            pcMicEndpoints = endpoints;
            updatingPcMic = true;
            try
            {
                PcMicInputs.Items.Clear(); PcMicInputs.Items.Add("跟随系统默认麦克风");
                int match = -1;
                foreach (var endpoint in endpoints)
                {
                    PcMicInputs.Items.Add($"{endpoint.FriendlyName} · {endpoint.MixSampleRate / 1000.0:0.##} kHz");
                    if (string.Equals(endpoint.EndpointId, app.SelectedPcMicEndpointId, StringComparison.OrdinalIgnoreCase)) match = PcMicInputs.Items.Count - 1;
                }
                if (app.SelectedPcMicEndpointId is null) PcMicInputs.SelectedIndex = 0;
                else if (match >= 0) PcMicInputs.SelectedIndex = match;
                else { PcMicInputs.Items.Add("已断开的电脑麦克风"); PcMicInputs.SelectedIndex = PcMicInputs.Items.Count - 1; }
            }
            finally { updatingPcMic = false; }
        }
        catch (Exception ex) { Message.Text = "电脑麦克风枚举失败：" + ex.Message; }
    }
    private async void RefreshPcMic_Click(object sender, RoutedEventArgs e) => await RefreshPcMic();
    private void PcMicInputs_Changed(object sender, SelectionChangedEventArgs e)
    {
        int index = PcMicInputs.SelectedIndex;
        if (!ready || updatingPcMic || index < 0 || index > pcMicEndpoints.Count) return;
        string? id = index == 0 ? null : pcMicEndpoints[index - 1].EndpointId;
        try { session.SetPcMicEndpoint(id); app.SelectedPcMicEndpointId = id; }
        catch (Exception ex) { Message.Text = ex.Message; }
    }
    private async void PcMic_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var state = session.GetSnapshot().PcMic;
            if (state is StreamFlowState.Starting or StreamFlowState.ActiveSilent or StreamFlowState.ActiveAudible) await session.StopPcMicAsync();
            else await session.StartPcMicAsync();
        }
        catch (Exception ex) { Message.Text = ex.Message; }
    }
    private async void SwitchTransport_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedLocator() is not { } loc) { Message.Text = "请选择有效设备并填写地址与端口。"; return; }
        switchingTransport = true; SwitchTransportButton.IsEnabled = false;
        try
        {
            Message.Text = "正在检查并切换通道…";
            await session.SwitchTransportAsync(loc.Kind, loc.Address, loc.Port, autoAcceptSas: false, CancellationToken.None);
            Message.Text = "通道切换完成。";
        }
        catch (Exception ex) { Message.Text = "通道切换失败：" + ex.Message; }
        finally { switchingTransport = false; }
    }
    private void UpdateCharts(SessionSnapshot s)
    {
        chartSamples.Enqueue((s.ReceiverStats.ActualBufMs, s.ReceiverStats.TargetBufMs, s.RttMs ?? 0, s.ReceiverStats.JitterMs));
        if (chartSamples.Count > 120) chartSamples.Dequeue();
        DrawCharts();
    }
    private void Chart_SizeChanged(object sender, SizeChangedEventArgs e) => DrawCharts();
    private void DrawCharts()
    {
        if (BufferChartCanvas is null || RttJitterChartCanvas is null || chartSamples is null) return;
        var samples = chartSamples.ToArray();
        DrawPair(BufferChartCanvas, BufferLine, TargetLine, samples.Select(s => s.Actual).ToArray(), samples.Select(s => s.Target).ToArray());
        DrawPair(RttJitterChartCanvas, RttLine, JitterLine, samples.Select(s => s.Rtt).ToArray(), samples.Select(s => s.Jitter).ToArray());
    }
    private static void DrawPair(Canvas canvas, Polyline first, Polyline second, double[] a, double[] b)
    {
        double max = Math.Max(1, a.Concat(b).DefaultIfEmpty(0).Max());
        PointCollection Points(double[] values)
        {
            var points = new PointCollection();
            for (int i = 0; i < values.Length; i++) points.Add(new Point(canvas.ActualWidth * (119 - values.Length + 1 + i) / 119, canvas.ActualHeight * (1 - Math.Clamp(values[i] / max, 0, 1))));
            return points;
        }
        first.Points = Points(a); second.Points = Points(b);
    }
    private async void ExportDiagnostics_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MimiWire", "exports");
            Directory.CreateDirectory(directory);
            string path = Path.Combine(directory, $"MimiWire-Diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.zip");
            var snapshot = session.GetSnapshot() with { SasCode = null };
            using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
            {
                var files = Directory.Exists(Logs) ? new DirectoryInfo(Logs).GetFiles("*.jsonl").OrderByDescending(f => f.LastWriteTimeUtc).Take(5) : [];
                foreach (var file in files)
                {
                    using var input = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var output = archive.CreateEntry(file.Name).Open();
                    await input.CopyToAsync(output);
                }
                using var snapshotStream = archive.CreateEntry("snapshot.json").Open();
                await JsonSerializer.SerializeAsync(snapshotStream, snapshot, new JsonSerializerOptions { WriteIndented = true });
            }
            ExportMessage.Text = "诊断包已导出：" + path;
            Process.Start(new ProcessStartInfo("explorer.exe", directory) { UseShellExecute = true });
        }
        catch (Exception ex) { ExportMessage.Text = "导出失败：" + ex.Message; }
    }
    private void AutoStart_Toggled(object sender, RoutedEventArgs e)
    {
        if (!ready || updatingAutoStart) return;
        try { StartupManager.SetEnabled(AutoStart.IsOn); }
        catch (Exception ex) { Message.Text = "设置开机启动失败：" + ex.Message; updatingAutoStart = true; try { AutoStart.IsOn = !AutoStart.IsOn; } finally { updatingAutoStart = false; } }
    }
}
