using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace MimiWire.Core.Transport;

public sealed record AdbDeviceInfo(string Serial, string State, string? Model)
{
    public bool IsConnected => State == "device";
}

internal sealed class AdbForwardTransport(TcpClient tcp, string adb, string serial, int port) : MediaTransport(tcp)
{
    private int _forwardOwned = 1;

    internal static async Task<IReadOnlyList<AdbDeviceInfo>> ListDevicesAsync(CancellationToken ct)
    {
        string result = await RunAdbAsync(FindAdb(), ct, "devices", "-l").ConfigureAwait(false);
        var devices = new List<AdbDeviceInfo>();
        foreach (string line in result.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith("List of devices", StringComparison.Ordinal))
                continue;
            string[] tokens = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length >= 2)
                devices.Add(new AdbDeviceInfo(tokens[0], tokens[1],
                    tokens.Skip(2).FirstOrDefault(t => t.StartsWith("model:", StringComparison.Ordinal))?[6..]));
        }
        return devices.AsReadOnly();
    }

    internal static async Task<AdbForwardTransport> ConnectAsync(string serial, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serial);
        string adb = FindAdb();
        ct.ThrowIfCancellationRequested();
        // Let ADB return the allocated port even if the caller cancels while it installs the rule.
        string output = await RunAdbAsync(adb, CancellationToken.None, "-s", serial, "forward", "tcp:0",
            "tcp:49160").ConfigureAwait(false);
        if (!int.TryParse(output.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int port) ||
            port is < 1 or > 65535)
            throw new IOException("ADB did not return the assigned local TCP port.");

        var tcp = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true, SendBufferSize = 32768 };
        try
        {
            await tcp.ConnectAsync(IPAddress.Loopback, port, ct).ConfigureAwait(false);
            return new AdbForwardTransport(tcp, adb, serial, port);
        }
        catch
        {
            tcp.Dispose();
            await RemoveAsync(adb, serial, port).ConfigureAwait(false);
            throw;
        }
    }

    private static string FindAdb()
    {
        foreach (string entry in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (string.IsNullOrWhiteSpace(entry))
                continue;
            string candidate = Path.Combine(entry.Trim().Trim('"'), "adb.exe");
            if (File.Exists(candidate))
                return candidate;
        }
        const string fallback = @"E:\DevTools\AndroidSDK\platform-tools\adb.exe";
        return File.Exists(fallback) ? fallback : throw new FileNotFoundException("adb.exe was not found.");
    }

    private static async Task<string> RunAdbAsync(string adb, CancellationToken ct, params string[] arguments)
    {
        var info = new ProcessStartInfo(adb)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (string argument in arguments)
            info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new IOException("Could not start adb.exe.");
        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try { await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            try { process.Kill(); }
            catch (InvalidOperationException) { }
            await process.WaitForExitAsync().ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            throw new TimeoutException("adb.exe did not respond within 15 seconds.");
        }

        if (process.ExitCode != 0)
            throw new IOException("ADB failed: " + (await stderr.ConfigureAwait(false)).Trim());
        return await stdout.ConfigureAwait(false);
    }

    private static Task<string> RemoveAsync(string adb, string serial, int port) =>
        RunAdbAsync(adb, CancellationToken.None, "-s", serial, "forward", "--remove",
            "tcp:" + port.ToString(CultureInfo.InvariantCulture));

    public override async ValueTask DisposeAsync()
    {
        try { await base.DisposeAsync().ConfigureAwait(false); }
        finally
        {
            if (Interlocked.Exchange(ref _forwardOwned, 0) == 1)
                await RemoveAsync(adb, serial, port).ConfigureAwait(false);
        }
    }
}
