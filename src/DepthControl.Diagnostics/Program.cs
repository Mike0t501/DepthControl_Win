using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using DepthControl.Can;
using DepthControl.Core;

namespace DepthControl.Diagnostics;

/// <summary>Passive CAN listener and CANBoard-only diagnostics. Never starts a servo controller.</summary>
internal static class Program
{
    private sealed record FrameExample(double ElapsedMs, string Id, int Dlc, string Data, bool Extended, bool Remote);
    private sealed record IdStatistics(string Id, bool Extended, bool Remote, long Count, int[] Dlcs);
    private sealed record ListenReport(DateTimeOffset StartedUtc, double RequestedDurationSeconds,
        double DurationSeconds, uint DeviceIndex, uint Channel, int Bitrate, bool ListenOnly,
        string Board, long FrameCount, IdStatistics[] Ids, FrameExample[] FirstFrames,
        bool ConnectionSucceeded, bool DisconnectSucceeded, string[] Errors, string Conclusion);

    public static async Task<int> Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "depth-probe") return await DepthNodeProbe.RunAsync(args[1..]);
        if (args.Length is < 1 or > 5 || args[0] != "listen")
        {
            Console.Error.WriteLine("Usage: DepthControl.Diagnostics listen [seconds=3] [deviceIndex=0] [channel=0] [bitrate=500000]");
            Console.Error.WriteLine("       DepthControl.Diagnostics depth-probe [seconds=10] [deviceIndex=0] [channel=0] [--verify-config] [--verify-research]");
            return 1;
        }
        int seconds, device, channel, bitrate;
        try
        {
            seconds = Parse(args, 1, 3, 1, 60, "seconds");
            device = Parse(args, 2, 0, 0, 31, "deviceIndex");
            channel = Parse(args, 3, 0, 0, 1, "channel");
            bitrate = Parse(args, 4, 500_000, 5_000, 1_000_000, "bitrate");
            _ = GcanTransport.BitTiming(bitrate);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }

        var started = DateTimeOffset.UtcNow;
        var stopwatch = Stopwatch.StartNew();
        var sync = new object();
        var examples = new List<FrameExample>();
        var ids = new Dictionary<(uint Id, bool Extended, bool Remote), (long Count, HashSet<int> Dlcs)>();
        var errors = new List<string>();
        long count = 0;
        var transport = new GcanTransport();
        var board = "未连接";
        var connectionSucceeded = false;
        var disconnectSucceeded = false;
        using var faultCancellation = new CancellationTokenSource();
        transport.FrameReceived += frame =>
        {
            lock (sync)
            {
                count++;
                var key = (frame.Id, frame.Extended, frame.Remote);
                if (!ids.TryGetValue(key, out var value)) value = (0, []);
                value.Count++;
                value.Dlcs.Add(frame.Data.Length);
                ids[key] = value;
                if (examples.Count < 20)
                    examples.Add(new FrameExample(Math.Round(stopwatch.Elapsed.TotalMilliseconds, 3),
                        $"0x{frame.Id:X3}", frame.Data.Length, Convert.ToHexString(frame.Data), frame.Extended, frame.Remote));
            }
        };
        transport.Faulted += message =>
        {
            lock (sync) errors.Add(message);
            faultCancellation.Cancel();
        };
        try
        {
            Console.WriteLine($"Listening only: device={device}, channel={channel}, bitrate={bitrate}, seconds={seconds}. No CAN frames will be transmitted.");
            await transport.ConnectAsync(new CanConnectionOptions((uint)device, (uint)channel, bitrate, ListenOnly: true));
            connectionSucceeded = true;
            board = transport.BoardDescription;
            Console.WriteLine(board);
            await Task.Delay(TimeSpan.FromSeconds(seconds), faultCancellation.Token);
            if (!transport.IsConnected) throw new IOException("Adapter disconnected during the listen interval.");
        }
        catch (Exception ex)
        {
            lock (sync) errors.Add(ex.Message);
            Console.Error.WriteLine(ex.Message);
        }
        finally
        {
            stopwatch.Stop();
            try
            {
                await transport.DisconnectAsync(CancellationToken.None);
                disconnectSucceeded = true;
            }
            catch (Exception ex)
            {
                lock (sync) errors.Add("Disconnect failed: " + ex.Message);
                Console.Error.WriteLine("Disconnect failed: " + ex.Message);
            }
        }

        ListenReport report;
        lock (sync)
        {
            var conclusion = errors.Count != 0 ? "监听检查未完成，详见错误。"
                : count == 0 ? "只听通道成功打开；未收到 CAN 帧，尚未验证外部总线通信。"
                : "只听收到原始 CAN 帧；未验证 CANopen 应答、运动下发或机械动作。";
            report = new ListenReport(started, seconds, Math.Round(stopwatch.Elapsed.TotalSeconds, 3),
                (uint)device, (uint)channel, bitrate, true, board, count,
                ids.OrderBy(p => p.Key.Id).ThenBy(p => p.Key.Extended).ThenBy(p => p.Key.Remote)
                    .Select(p => new IdStatistics($"0x{p.Key.Id:X3}", p.Key.Extended, p.Key.Remote,
                        p.Value.Count, p.Value.Dlcs.Order().ToArray())).ToArray(),
                examples.ToArray(), connectionSucceeded, disconnectSucceeded, errors.ToArray(), conclusion);
        }
        try
        {
            var path = Path.GetFullPath(Path.Combine("artifacts", "hardware-listen.json"));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine($"Frames={report.FrameCount}; unique IDs={report.Ids.Length}; duration={report.DurationSeconds:F3}s");
            foreach (var example in report.FirstFrames)
                Console.WriteLine($"{example.ElapsedMs,9:F3}ms {example.Id} [{example.Dlc}] {example.Data}");
            Console.WriteLine(report.Conclusion);
            Console.WriteLine(path);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("Writing diagnostic report failed: " + ex.Message);
            return 1;
        }
        return errors.Count == 0 ? 0 : 1;
    }

    private static int Parse(string[] args, int index, int fallback, int min, int max, string name)
    {
        if (args.Length <= index) return fallback;
        if (!int.TryParse(args[index], NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            || value < min || value > max)
            throw new ArgumentException($"{name} must be an integer between {min} and {max}.");
        return value;
    }
}
