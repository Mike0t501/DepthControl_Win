using System.Collections.Concurrent;
using System.Text.Json;
using DepthControl.Can;
using DepthControl.Core;

namespace DepthControl.MotorBench;

internal static partial class Program
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    public static async Task<int> Main(string[] args)
    {
        if (args.Length < 1) { Console.Error.WriteLine("probe|inventory|exercise|matrix|status [channel=0] [bitrate=500000] [node=12] [outputDirectory]"); return 1; }
        var channel = args.Length > 1 ? uint.Parse(args[1]) : 0;
        var bitrate = args.Length > 2 ? int.Parse(args[2]) : 500_000;
        var node = args.Length > 3 ? int.Parse(args[3]) : 12;
        var directory = Path.GetFullPath(args.Length > 4 ? args[4] : $"artifacts/hardware/{DateTime.Now:yyyyMMdd_HHmmss}_{args[0]}_can{channel + 1}");
        Directory.CreateDirectory(directory);
        try
        {
            if (args[0] == "probe") await ProbeAsync(channel, bitrate, directory);
            else if (args[0] == "inventory") await InventoryAsync(channel, bitrate, node, directory,
                args.Length > 5 ? args[5] : Path.Combine(AppContext.BaseDirectory, "reference", "YZ_MOTOR_SN2.eds"));
            else if (args[0] == "exercise") await ExerciseAsync(channel, bitrate, node, directory, args.Length <= 5 || args[5] != "verified");
            else if (args[0] == "matrix") await MatrixAsync(channel, bitrate, node, directory);
            else if (args[0] == "status") await FinalStatusAsync(channel, bitrate, node, directory);
            else throw new ArgumentException("Unknown command: " + args[0]);
            return 0;
        }
        catch (Exception e) { await File.WriteAllTextAsync(Path.Combine(directory, "error.txt"), e.ToString()); Console.Error.WriteLine(e); return 1; }
    }

    private static async Task FinalStatusAsync(uint channel, int bitrate, int node, string directory)
    {
        await using var session = new BenchSession(directory);
        await session.ConnectAsync(channel, bitrate);
        var parameters = new Dictionary<string, CanOpenProtocol.SdoResponse?>();
        foreach (var index in new ushort[] { 0x6040, 0x6041, 0x6060, 0x6081, 0x6083, 0x60FF })
            parameters[$"{index:X4}"] = await session.ReadAsync(node, index);
        var samples = new List<object>();
        for (var i = 0; i < 4; i++)
        {
            var position = await session.ReadAsync(node, 0x6064); var velocity = await session.ReadAsync(node, 0x606C);
            samples.Add(new { time = DateTimeOffset.Now, position, velocity }); await Task.Delay(500);
        }
        await File.WriteAllTextAsync(Path.Combine(directory, "status.json"), JsonSerializer.Serialize(new { parameters, samples }, JsonOptions));
        Console.WriteLine(JsonSerializer.Serialize(new { parameters, samples }, JsonOptions));
    }

    private static async Task ProbeAsync(uint channel, int bitrate, string directory)
    {
        await using var session = new BenchSession(directory);
        await session.ConnectAsync(channel, bitrate);
        Console.WriteLine(session.Transport.BoardDescription);
        await Task.Delay(300);
        var nodes = new List<object>();
        var candidates = Enumerable.Range(11, 8).Concat(Enumerable.Range(1, 127)).Distinct();
        foreach (var node in candidates)
        {
            var reply = await session.ReadAsync(node, 0x6064, timeoutMs: 100);
            if (reply is { IsAbort: false, DataLength: 4 })
            {
                var found = new { nodeId = node, position = unchecked((int)reply.Value), reply.Command, reply.DataLength };
                nodes.Add(found); Console.WriteLine(JsonSerializer.Serialize(found));
            }
        }
        var result = new { time = DateTimeOffset.Now, channel, bitrate, board = session.Transport.BoardDescription,
            observedIds = session.ReceivedIds.Keys.Order().Select(id => $"{id:X3}").ToArray(), nodes };
        await File.WriteAllTextAsync(Path.Combine(directory, "probe.json"), JsonSerializer.Serialize(result, JsonOptions));
        Console.WriteLine("Report: " + directory);
        if (nodes.Count == 0) throw new IOException("No CANopen position response found.");
    }
}

internal sealed class BenchSession : IAsyncDisposable
{
    private readonly object sync = new();
    private readonly StreamWriter log;
    private TaskCompletionSource<CanOpenProtocol.SdoResponse>? waiter;
    private (int Node, ushort Index, byte Sub)? expected;
    private long lastSend;
    public GcanTransport Transport { get; } = new();
    public ConcurrentDictionary<uint, int> ReceivedIds { get; } = new();
    public ConcurrentQueue<CanFrame> ReceivedFrames { get; } = new();
    public BenchSession(string directory)
    {
        log = new StreamWriter(Path.Combine(directory, "can.jsonl"), false) { AutoFlush = true };
        Transport.FrameReceived += frame =>
        {
            ReceivedIds.AddOrUpdate(frame.Id, 1, (_, n) => n + 1); ReceivedFrames.Enqueue(frame);
            Record("RX", frame);
            if (!CanOpenProtocol.TryParseSdo(frame, out var response) || response == null) return;
            lock (sync) if (expected == (response.NodeId, response.Index, response.SubIndex)) waiter?.TrySetResult(response);
        };
        Transport.Faulted += message => { lock (sync) waiter?.TrySetException(new IOException(message)); };
    }
    public Task ConnectAsync(uint channel, int bitrate) => Transport.ConnectAsync(new(0, channel, bitrate));
    public async Task SendAsync(CanFrame frame)
    {
        var delay = 20 - (Environment.TickCount64 - lastSend);
        if (delay > 0) await Task.Delay((int)delay);
        await Transport.SendAsync(frame); lastSend = Environment.TickCount64; Record("TX", frame);
    }
    public Task<CanOpenProtocol.SdoResponse?> ReadAsync(int node, ushort index, byte sub = 0, int timeoutMs = 350) =>
        RequestAsync(CanOpenProtocol.Read(node, index, sub), timeoutMs);
    public Task<CanOpenProtocol.SdoResponse?> WriteAsync(int node, ushort index, int length, long value, byte sub = 0, int timeoutMs = 350) =>
        RequestAsync(CanOpenProtocol.Write(node, index, length, value, sub), timeoutMs);
    private async Task<CanOpenProtocol.SdoResponse?> RequestAsync(CanFrame frame, int timeoutMs)
    {
        TaskCompletionSource<CanOpenProtocol.SdoResponse> pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (sync)
        {
            expected = ((int)frame.Id - 0x600, (ushort)(frame.Data[1] | frame.Data[2] << 8), frame.Data[3]); waiter = pending;
        }
        try
        {
            await SendAsync(frame);
            try { return await pending.Task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs)); }
            catch (TimeoutException) { return null; }
        }
        finally { lock (sync) { expected = null; waiter = null; } }
    }
    private void Record(string direction, CanFrame frame)
    {
        lock (sync) log.WriteLine(JsonSerializer.Serialize(new { utc = DateTimeOffset.UtcNow, ms = Environment.TickCount64, direction,
            id = $"{frame.Id:X3}", dlc = frame.Data.Length, data = Convert.ToHexString(frame.Data), frame.Extended, frame.Remote }));
    }
    public async ValueTask DisposeAsync() { await Transport.DisposeAsync(); log.Dispose(); }
}
