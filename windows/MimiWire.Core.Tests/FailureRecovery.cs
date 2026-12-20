using System.Net;
using System.Net.Sockets;
using MimiWire.App;
using MimiWire.Core.Config;
using MimiWire.Core.Protocol;
using MimiWire.Core.Session;

internal static partial class Program
{
    private static async Task CheckFailureRecoveryAsync()
    {
        var checks = Task.WhenAll(CheckTelemetryTeardownAsync(cancel: false),
            CheckTelemetryTeardownAsync(cancel: true), CheckLateCancellationAsync(), CheckConfirmationFailureAsync());
        try { await checks; }
        catch when (checks.Exception is not null) { throw checks.Exception; }
        Console.WriteLine("PASS telemetry faults during startup, cancellation ordering and settings confirmation failure");
    }

    private static async Task CheckLateCancellationAsync()
    {
        string path = Path.GetTempFileName();
        try
        {
            await using var session = new MimiWireClientSession(null, path, true, null, ephemeralIdentity: true);
            using var caller = new CancellationTokenSource();
            var failure = new IOException("connection failed before cancellation");
            var ready = Task.FromException(failure);
            caller.Cancel();
            try
            {
                await session.WaitForReadyAsync(ready, Task.CompletedTask, caller.Token);
                throw new InvalidDataException("Expected the original connection failure");
            }
            catch (IOException ex) when (ex == failure) { }
        }
        finally { File.Delete(path); }
    }

    // Pause connection setup before dialing, so the test controls the first failure and cancellation order.
    private sealed class FailingSetupClock : TimeProvider
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly IOException Failure = new("connection setup failed");

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Entered.TrySetResult();
            if (!Release.Task.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("setup gate");
            throw Failure;
        }
    }

    private static async Task CheckTelemetryTeardownAsync(bool cancel)
    {
        var deadline = TimeSpan.FromSeconds(3);
        var clock = new FailingSetupClock();
        string path = Path.GetTempFileName();
        try
        {
            var session = new MimiWireClientSession(null, path, silentSink: true, null, ephemeralIdentity: true,
                muteBackend: null, pendingMutePath: null, setupTimeProvider: clock);
            using var caller = new CancellationTokenSource();
            using var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            try
            {
                var connecting = session.ConnectLanAsync("127.0.0.1", 49160, false, caller.Token);
                await clock.Entered.Task.WaitAsync(deadline);
                locked.Lock(0, long.MaxValue);
                if (cancel) caller.Cancel();
                clock.Release.SetResult();
                if (cancel)
                {
                    try
                    {
                        await connecting.WaitAsync(deadline);
                        throw new InvalidDataException("Expected caller cancellation");
                    }
                    catch (OperationCanceledException ex) when (ex.CancellationToken == caller.Token) { }
                    connecting = session.ConnectLanAsync("127.0.0.1", 49160, false, default);
                }
                try
                {
                    await connecting.WaitAsync(deadline);
                    throw new InvalidDataException("Expected setup failure");
                }
                catch (IOException ex) when (ex == clock.Failure) { }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"A05 {(cancel ? "cancel" : "setup")} connection result: {ex.GetType().Name}");
                throw;
            }
            finally
            {
                clock.Release.TrySetResult();
                await session.DisposeAsync().AsTask().WaitAsync(deadline);
            }
        }
        finally { File.Delete(path); }
    }

    private static async Task CheckHandshakeTelemetryFaultAsync()
    {
        var deadline = TimeSpan.FromSeconds(3);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        string path = Path.GetTempFileName();
        try
        {
            var session = new MimiWireClientSession(null, path, silentSink: true, null, ephemeralIdentity: true);
            using var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            try
            {
                var connecting = session.ConnectLanAsync("127.0.0.1", port, false, default);
                using var peer = await listener.AcceptTcpClientAsync().WaitAsync(deadline);
                await HandshakeClient.ReadMessageAsync(peer.GetStream(), 36, default).WaitAsync(deadline);
                locked.Lock(0, long.MaxValue);
                peer.Client.Shutdown(SocketShutdown.Send);
                await ExpectFailureAsync<EndOfStreamException>(connecting.WaitAsync(deadline), "handshake EOF");
            }
            finally { await session.DisposeAsync().AsTask().WaitAsync(deadline); }
        }
        finally { File.Delete(path); }
    }

    private static async Task CheckConfirmationFailureAsync()
    {
        var deadline = TimeSpan.FromSeconds(2);
        var confirmationError = new InvalidOperationException("confirmations unavailable");
        var saveError = new IOException("save failed");
        var firstApply = new TaskCompletionSource<AudioSettingsApplyResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        int writes = 0;
        var coordinator = new AppSettingsCoordinator(new(), _ => ++writes == 1
            ? firstApply.Task : Task.FromResult(new AudioSettingsApplyResult(false, false, saveError)),
            () => writes == 1 ? throw confirmationError : (default, default));

        var first = coordinator.SubmitAsync(new(ActivePreset: "hi_fi"));
        var second = coordinator.SubmitAsync(new(ThemeMode: ThemeMode.Dark));
        firstApply.SetResult(new(Saved: true, AppliedLocally: true, Error: null));
        var dispose = coordinator.DisposeAsync().AsTask();
        try { await Task.WhenAll(first, second, dispose).WaitAsync(deadline); }
        catch (TimeoutException)
        {
            throw new TimeoutException($"HIGH-08 first={first.Status}, second={second.Status}, dispose={dispose.Status}");
        }
        var saved = await first;
        Check(saved.Saved && saved.AppliedLocally && saved.Error == confirmationError &&
            saved.S1Confirmation == default && saved.S3Confirmation == default, "confirmation failure retains apply result");
        var failed = await second;
        Check(!failed.Saved && failed.Error == saveError, "queued save runs after confirmation failure");
        Equal(new AudioSettings { ActivePreset = "hi_fi" }, coordinator.GetState().Settings,
            "failed save rolls back to the last successful save");
    }
}
