using System.Text;
using System.Text.Json;
using MimiWire.Core.Session;
using MimiWire.Core.Telemetry;
using MimiWire.Core.Transport;

internal static partial class Program
{
    private sealed class TelemetryStream(Action<int> write, Action? close = null) : MemoryStream
    {
        private int _writes;

        public override void Write(byte[] buffer, int offset, int count)
        {
            write(++_writes);
            base.Write(buffer, offset, count);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) close?.Invoke();
            base.Dispose(disposing);
        }
    }

    private static void Emit(JsonlTelemetryWriter writer, string detail) =>
        writer.Transition("link", LinkState.Idle, LinkState.Connecting, detail);

    private static async Task CheckTelemetryWriterAsync()
    {
        string dir = Directory.CreateTempSubdirectory().FullName;
        string path = Path.Combine(dir, "events.jsonl");
        try
        {
            var denied = new JsonlTelemetryWriter(path, openStream: _ => throw new UnauthorizedAccessException());
            using (denied)
            {
                Emit(denied, "first");
                Emit(denied, "second");
            }
            Equal(2L, denied.DroppedCount, "open failure counts all records");

            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var stream = new TelemetryStream(n =>
            {
                if (n == 2) throw new IOException("disk full");
            }, () => closed.TrySetResult());
            var faulted = new JsonlTelemetryWriter(path, openStream: _ => stream);
            using (faulted)
            {
                Emit(faulted, "saved");
                Emit(faulted, "failed");
                Emit(faulted, "backlog");
                await closed.Task.WaitAsync(TimeSpan.FromSeconds(2));
                Emit(faulted, "after fault");
                Equal(3L, faulted.DroppedCount, "write fault counts failed, pending and subsequent events");
            }
            Equal("saved", JsonSerializer.Deserialize<JsonElement>(stream.ToArray()).GetProperty("detail").GetString(),
                "successful record survives a later write fault");

            await CheckTelemetryBackpressureAsync(path);
            await Task.WhenAll(CheckTelemetryShutdownAsync(path), CheckAbortedStartupAsync(dir));
            CheckTelemetryRotation(path);
            CheckMetricsDrain(Path.Combine(dir, "metrics.jsonl"));
        }
        finally { Directory.Delete(dir, recursive: true); }
        Console.WriteLine("PASS telemetry open/write faults, FIFO overflow, bounded shutdown and rotation");
    }

    private static async Task CheckTelemetryBackpressureAsync(string path)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stream = new TelemetryStream(_ =>
        {
            entered.TrySetResult();
            if (!release.Task.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
        });
        var writer = new JsonlTelemetryWriter(path, capacity: 2, openStream: _ => stream);
        using (writer)
        {
            try
            {
                await Task.Run(async () =>
                {
                    Emit(writer, "first");
                    await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
                    Emit(writer, "second");
                    Emit(writer, "third");
                    Emit(writer, "overflow");
                }).WaitAsync(TimeSpan.FromSeconds(3));
                Equal(1L, writer.DroppedCount, "full queue rejects the newest event without waiting");
            }
            finally { release.SetResult(); }
        }
        Check(!stream.CanWrite, "normal disposal closes the stream before returning");
        var details = Encoding.UTF8.GetString(stream.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonSerializer.Deserialize<JsonElement>(line).GetProperty("detail").GetString());
        Check(details.SequenceEqual(["first", "second", "third"]), "accepted events drain in submission order");
    }

    private static async Task CheckAbortedStartupAsync(string dir)
    {
        string parent = Path.Combine(dir, "late");
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool opened = false;
        var writer = new JsonlTelemetryWriter(Path.Combine(parent, "events.jsonl"),
            openStream: path => { opened = true; return File.Create(path); }, consumerStart: start.Task);
        try
        {
            Emit(writer, "never consumed");
            await writer.DisposeAsync();
            Equal(1L, writer.DroppedCount, "aborted startup counts queued records immediately");
        }
        finally { start.SetResult(); }
        await writer.Completion.WaitAsync(TimeSpan.FromSeconds(2));
        Check(!opened && !Directory.Exists(parent), "aborted consumer creates neither directory nor file");
        Equal(1L, writer.DroppedCount, "late consumer does not recount the backlog");
    }

    private static async Task CheckTelemetryShutdownAsync(string path)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stream = new TelemetryStream(_ =>
        {
            entered.TrySetResult();
            release.Task.Wait(TimeSpan.FromSeconds(5));
        }, () =>
        {
            closing.TrySetResult();
            release.Task.Wait(TimeSpan.FromSeconds(5));
        });
        var writer = new JsonlTelemetryWriter(path, openStream: _ => stream);
        try
        {
            Emit(writer, "blocked");
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Emit(writer, "backlog 1");
            Emit(writer, "backlog 2");
            await Task.Run(writer.Dispose).WaitAsync(TimeSpan.FromSeconds(2));
            Equal(2L, writer.DroppedCount, "timeout immediately accounts for the unread backlog");
            Check(!closing.Task.IsCompleted, "timeout does not close a stream during a write");
        }
        finally { release.SetResult(); }
        await writer.Completion.WaitAsync(TimeSpan.FromSeconds(2));
        Check(closing.Task.IsCompleted, "consumer closes the stream when the write returns");
        Equal(2L, writer.DroppedCount, "in-flight write completes without double-counting dropped items");
        Equal("blocked", JsonSerializer.Deserialize<JsonElement>(stream.ToArray()).GetProperty("detail").GetString(),
            "only the in-flight record is written");
    }

    private static void CheckMetricsDrain(string path)
    {
        foreach (var kind in new[] { TransportKind.UsbRndis, TransportKind.BtRfcomm })
        {
            using var writer = new JsonlTelemetryWriter(path);
            writer.Metrics(new SessionSnapshot { TransportKind = kind, PhoneMedia = StreamFlowState.ActiveAudible });
        }
        var transports = File.ReadLines(path).Select(line => JsonSerializer.Deserialize<JsonElement>(line))
            .Select(record => Str(record, "transport"));
        Check(transports.SequenceEqual(["usb_rndis", "bt_rfcomm"]), "metrics flushed before reopening in append mode");
    }

    private static void CheckTelemetryRotation(string path)
    {
        const int limit = 512;
        var writer = new JsonlTelemetryWriter(path, maxBytes: limit);
        using (writer)
        {
            Emit(writer, new string('x', limit));
            for (int i = 0; i < 40; i++) Emit(writer, i.ToString());
        }
        Equal(1L, writer.DroppedCount, "oversized event dropped without disabling later writes");
        Equal(2, Directory.GetFiles(Path.GetDirectoryName(path)!).Length, "one bounded backup");
        var retained = new List<int>();
        foreach (string file in new[] { path + ".1", path })
        {
            using var exclusive = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.None);
            Check(exclusive.Length is > 0 and <= limit, "each rotated file respects its byte budget");
            using var reader = new StreamReader(exclusive);
            while (reader.ReadLine() is string line)
                retained.Add(int.Parse(JsonSerializer.Deserialize<JsonElement>(line).GetProperty("detail").GetString()!));
        }
        Check(retained.SequenceEqual(Enumerable.Range(40 - retained.Count, retained.Count)), "rotation keeps a complete FIFO suffix");

        using var blockRotation = File.Open(path + ".1", FileMode.Open, FileAccess.Read, FileShare.Read);
        var blocked = new JsonlTelemetryWriter(path, maxBytes: limit);
        using (blocked)
            for (int i = 0; i < 10; i++) Emit(blocked, "cannot rotate");
        Check(blocked.DroppedCount > 0 && new FileInfo(path).Length <= limit, "rotation failure stops growth");
    }
}
