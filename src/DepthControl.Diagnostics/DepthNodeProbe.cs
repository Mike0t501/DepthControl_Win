using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using DepthControl.Can;
using DepthControl.Core;

namespace DepthControl.Diagnostics;

/// <summary>Normal CAN mode provides ACK, but every application TX targets only a CANBoard CFG_REQ.</summary>
internal static class DepthNodeProbe
{
    public static async Task<int> RunAsync(string[] args)
    {
        var verify = args.Contains("--verify-config");
        var positional = args.Where(a => a != "--verify-config").ToArray();
        if (positional.Length > 3 || !TryArgument(positional, 0, 10, 3, 60, out var seconds)
            || !TryArgument(positional, 1, 0, 0, 31, out var device)
            || !TryArgument(positional, 2, 0, 0, 1, out var channel))
        {
            Console.Error.WriteLine("depth-probe [seconds=10,3..60] [deviceIndex=0] [channel=0|1] [--verify-config]");
            return 1;
        }

        var output = Path.GetFullPath(Path.Combine("artifacts", "hardware", "canboard-" + DateTime.Now.ToString("yyyyMMdd-HHmmss")));
        Directory.CreateDirectory(output);
        var logs = new ConcurrentQueue<string>();
        var tx = new ConcurrentQueue<CanLogEntry>();
        var errors = new List<string>();
        var parameters = new Dictionary<string, DepthNodeParameterSet>();
        var checks = new List<string>();
        var started = DateTimeOffset.UtcNow;
        await using var transport = new GcanTransport();
        using var service = new DepthNodeService(transport);
        transport.FrameReceived += frame => logs.Enqueue($"{DateTimeOffset.Now:O} RX {frame.Id:X3} [{frame.Data.Length}] {Convert.ToHexString(frame.Data)}");
        service.Log += entry =>
        {
            logs.Enqueue($"{entry.Time:O} {entry.Direction} {entry.Id:X3} [{entry.Data.Length}] {Convert.ToHexString(entry.Data)} {entry.Message}");
            if (entry.Direction == "TX") tx.Enqueue(entry);
        };
        transport.Faulted += error => logs.Enqueue("FAULT " + error);
        DepthNodeSnapshot[] before = [];
        DepthNodeSnapshot[] after = [];
        try
        {
            await transport.ConnectAsync(new((uint)device, (uint)channel, 500_000));
            service.StartSession(500_000);
            Console.WriteLine($"CANBoard probe: {transport.BoardDescription}; CAN{channel + 1}, 500 kbit/s. Normal ACK mode; no servo requests.");
            await Task.Delay(2200);
            before = service.Snapshots.ToArray();
            var discovered = before.Where(s => s.LastActivityMs != 0).ToArray();
            if (discovered.Length == 0) throw new IOException("No CANBoard frames received; check power, CAN wiring and channel.");
            foreach (var node in discovered)
            {
                if (!node.VersionCompatible) throw new IOException($"0x{node.BaseId:X3}: incompatible ICD version.");
                Console.WriteLine($"0x{node.BaseId:X3}: latest={node.LatestMv:F1} mV, mean={node.MeanMv:F1} mV, flags=0x{node.Flags:X2}");
                var values = await service.ReadParametersAsync(node.BaseId);
                parameters[$"0x{node.BaseId:X3}"] = values;
                if (values.Errors.Count != 0) throw new IOException(string.Join("; ", values.Errors));
                checks.Add($"0x{node.BaseId:X3}: all device/channel parameters and version read");
                if (!verify) continue;

                var original = values.Channel[9];
                var temporary = original == 20 ? 50u : 20u;
                var wasDirty = (node.Flags & 64) != 0;
                var changed = false;
                try
                {
                    // Restore in finally even if a lost ACK makes the temporary change uncertain.
                    changed = true;
                    await service.WriteParametersAsync(node.BaseId, new Dictionary<byte, uint> { [9] = temporary });
                    await Task.Delay(300);
                    checks.Add($"0x{node.BaseId:X3}: temporary report_ms={temporary} written and read back");
                }
                finally
                {
                    if (changed)
                    {
                        await service.WriteParametersAsync(node.BaseId, new Dictionary<byte, uint> { [9] = original });
                        checks.Add($"0x{node.BaseId:X3}: original report_ms={original} restored and read back");
                    }
                }
                if (!wasDirty)
                {
                    await service.SaveFlashAsync(node.BaseId);
                    checks.Add($"0x{node.BaseId:X3}: original clean configuration saved; explicit Burn success");
                }
                else checks.Add($"0x{node.BaseId:X3}: existing unsaved configuration preserved; Burn intentionally skipped");
            }
            await Task.Delay(TimeSpan.FromSeconds(seconds));
            after = service.Snapshots.ToArray();
            foreach (var originalNode in discovered)
            {
                var current = after.Single(s => s.BaseId == originalNode.BaseId);
                if (!current.Online) throw new IOException($"0x{current.BaseId:X3}: STATUS stale after observation.");
                checks.Add($"0x{current.BaseId:X3}: fresh STATUS after observation, total detected sequence loss={current.LostFrames}");
            }
            if (tx.Any(e => e.Id < 0x681 || e.Id > 0x6C1 || (e.Id - 0x681) % 8 != 0))
                throw new InvalidOperationException("Unexpected non-CANBoard transmit ID.");
            checks.Add("All transmitted application frames addressed CANBoard configuration only; no NMT/servo SDO/motion");
        }
        catch (Exception error)
        {
            errors.Add(error.ToString());
            Console.Error.WriteLine(error.Message);
        }
        finally
        {
            service.StopSession();
            try { await transport.DisconnectAsync(); }
            catch (Exception error) { errors.Add(error.ToString()); }
        }
        await File.WriteAllLinesAsync(Path.Combine(output, "raw-can.log"), logs);
        await File.WriteAllTextAsync(Path.Combine(output, "report.json"), JsonSerializer.Serialize(new
        {
            startedUtc = started, endedUtc = DateTimeOffset.UtcNow, device, channel, bitrate = 500_000,
            verifyConfiguration = verify, passed = errors.Count == 0, checks, errors, before, after, parameters,
            transmitted = tx.ToArray(), limitations = new[] { "No power-cycle, voltage reference, physical unplug, or provisioning test was performed." }
        }, new JsonSerializerOptions { WriteIndented = true }));
        foreach (var check in checks) Console.WriteLine(check);
        Console.WriteLine(output);
        return errors.Count == 0 ? 0 : 1;
    }

    private static bool TryArgument(string[] args, int index, int fallback, int min, int max, out int value)
    {
        value = fallback;
        return index >= args.Length || int.TryParse(args[index], NumberStyles.Integer, CultureInfo.InvariantCulture, out value) && value >= min && value <= max;
    }
}
