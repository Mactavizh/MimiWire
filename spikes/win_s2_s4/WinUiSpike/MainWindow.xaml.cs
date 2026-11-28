using System.Diagnostics;
using System.Runtime.InteropServices;
using H.NotifyIcon;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace WinUiSpike;

public sealed partial class MainWindow : Window
{
    [DllImport("mw_spike.dll", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern int mw_spike_add(int a, int b);

    [DllImport("mw_spike.dll", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern uint mw_spike_abi_ver();

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint FindWindowW(string className, string? windowName);

    public string NativeResult { get; }

    private static void Mark(string stage)
    {
        if (Environment.GetEnvironmentVariable("MW_SPIKE_TRACE") is string path)
            File.AppendAllText(path, stage + Environment.NewLine);
    }

    public MainWindow(bool smoke)
    {
        Mark("constructor");
        int sum = mw_spike_add(19, 23);
        uint abiVersion = mw_spike_abi_ver();
        NativeResult = $"Zig DLL · 19 + 23 = {sum} · ABI {abiVersion}";
        InitializeComponent();
        Mark("xaml");

        SpikeTray.IconSource = new GeneratedIconSource
        {
            Text = "M",
            Foreground = new SolidColorBrush(Colors.White),
            Background = new SolidColorBrush(Colors.DarkSlateBlue)
        };
        Mark("iconSource");
        bool trayControlInitialized = SpikeTray.NoLeftClickDelay;
        Mark($"trayControlInitialized={trayControlInitialized}");
        bool trayShellAvailable = FindWindowW("Shell_TrayWnd", null) != 0;
        Mark($"trayShellAvailable={trayShellAvailable}");
        if (trayShellAvailable)
            SpikeTray.ForceCreate(false);
        else
            Root.Children.RemoveAt(0); // The first child is the tray control, which auto-registers when loaded.
        Mark("tray branch done");
        Closed += (_, _) => SpikeTray.Dispose();

        if (smoke)
        {
            Root.Loaded += (_, _) =>
            {
                Mark("loaded");
                var elapsed = Stopwatch.StartNew();
                var timer = DispatcherQueue.CreateTimer();
                timer.IsRepeating = false;
                timer.Interval = TimeSpan.FromSeconds(1.5);
                timer.Tick += (_, _) =>
                {
                    Mark("tick");
                    bool xBind = ResultText.Text == NativeResult;
                    bool resources = ResultText.FontSize == 24;
                    bool mica = SystemBackdrop is MicaBackdrop;
                    bool trayRegistered = SpikeTray.IsCreated;
                    bool passed = xBind && resources && mica && trayControlInitialized
                        && (!trayShellAvailable || trayRegistered) && sum == 42 && abiVersion == 1;
                    App.WriteSmoke(new
                    {
                        passed, xBind, resources, mica, trayControlInitialized, trayShellAvailable, trayRegistered,
                        bindingText = ResultText.Text, sum, abiVersion,
                        dispatcherElapsedMs = elapsed.Elapsed.TotalMilliseconds,
                        architecture = RuntimeInformation.ProcessArchitecture.ToString()
                    });
                    Environment.ExitCode = passed ? 0 : 1;
                    Mark("closing");
                    Close();
                    Mark("closed");
                };
                timer.Start();
            };
        }
    }
}
