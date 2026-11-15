using System.Text.Json;
using DepthControl.Core;

namespace DepthControl.MotorBench;

internal static partial class Program
{
    private static async Task MatrixAsync(uint channel, int bitrate, int node, string directory)
    {
        await using var session = new BenchSession(directory);
        await session.ConnectAsync(channel, bitrate);
        var original = new Dictionary<ushort, CanOpenProtocol.SdoResponse?>();
        foreach (var index in new ushort[] { 0x6060, 0x6081, 0x6083 }) original[index] = await session.ReadAsync(node, index);
        var results = new List<object>();
        var stateSamples = new List<object>();
        async Task Write(ushort index, int size, long value) => Require(await session.WriteAsync(node, index, size, value), $"write {index:X4}");
        async Task<int> Position() => unchecked((int)Require(await session.ReadAsync(node, 0x6064), "position").Value);
        async Task SafeStop()
        {
            for (var i = 0; i < 3; i++) { await Write(0x60FF, 4, 0); await Task.Delay(50); }
            await Write(0x6060, 1, 3); await Write(0x6040, 2, 6); await Task.Delay(200);
        }
        async Task Save() => await File.WriteAllTextAsync(Path.Combine(directory, "matrix.json"),
            JsonSerializer.Serialize(new { time = DateTimeOffset.Now, node, channel, bitrate, results, stateSamples }, JsonOptions));
        try
        {
            await session.SendAsync(CanOpenProtocol.StartNode(node));
            await SafeStop(); await Write(0x6083, 4, 1000);
            foreach (var control in new ushort[] { 6, 7, 15 })
            {
                await Write(0x6040, 2, control); await Task.Delay(100);
                var sw = Require(await session.ReadAsync(node, 0x6041), "status");
                stateSamples.Add(new { control = $"0x{control:X4}", status = $"0x{sw.Value:X4}", standardStateMask = $"0x{sw.Value & 0x6F:X2}" });
            }
            foreach (var control in new ushort[] { 0x000B, 0x0006, 0x0007, 0x010F })
            {
                await SafeStop(); await Write(0x6040, 2, 6); await Write(0x6040, 2, 7);
                await Write(0x6060, 1, 3); await Write(0x60FF, 4, 30); await Write(0x6040, 2, 15);
                await Task.Delay(250);
                var movingVelocity = await session.ReadAsync(node, 0x606C);
                var before = await Position();
                await Write(0x6040, 2, control); await Task.Delay(400);
                var after = await Position(); var velocityAfter = await session.ReadAsync(node, 0x606C);
                var statusAfter = await session.ReadAsync(node, 0x6041);
                results.Add(new { test = "velocity_control_word_stop", control = $"0x{control:X4}", before, after,
                    delta = after - before, movingVelocity, velocityAfter, statusAfter });
                await SafeStop(); var stop1 = await Position(); await Task.Delay(300); var stop2 = await Position();
                results.Add(new { test = "zero_speed_mode3_stop", controlBefore = $"0x{control:X4}", stop1, stop2, drift = stop2 - stop1 });
                await Save();
            }
            foreach (var initialControl in new ushort[] { 7, 15 })
            foreach (var mode in new[] { PositionTriggerMode.AndroidCompatible, PositionTriggerMode.Bit4Edge })
            {
                await SafeStop(); await Write(0x6060, 1, 1); await Write(0x6040, 2, 6); await Write(0x6040, 2, 7);
                if (initialControl == 15) await Write(0x6040, 2, 15);
                var before = await Position(); var target = before + 2000;
                var settings = new AppSettings { PositionSpeed = 30, Acceleration = 1000, TriggerMode = mode };
                var started = Environment.TickCount64;
                // Byte-for-byte production sequence, no SDO-ACK waits, paced by the same >=20ms rule.
                foreach (var frame in CanOpenProtocol.PositionSequence(node, target, settings)) await session.SendAsync(frame);
                await Task.Delay(500); var after = await Position();
                results.Add(new { test = "full_production_replay_20ms", initialControl = $"0x{initialControl:X4}", mode = mode.ToString(),
                    before, target, after, error = after - target, reached = Math.Abs((long)after - target) <= 50, elapsedMs = Environment.TickCount64 - started });
                await Save();
            }
            await SafeStop(); await Write(0x6060, 1, 1); await Write(0x6040, 2, 6); await Write(0x6040, 2, 7); await Write(0x6040, 2, 15);
            var p0 = await Position();
            foreach (var frame in CanOpenProtocol.PositionSequence(node, p0 + 20000,
                new AppSettings { PositionSpeed = 30, Acceleration = 1000, TriggerMode = PositionTriggerMode.Bit4Edge })) await session.SendAsync(frame);
            await Task.Delay(100); var pMoving = await Position();
            await Write(0x60FF, 4, 0); await Write(0x6060, 1, 3); await Write(0x6040, 2, 11); await Write(0x6040, 2, 6);
            await Task.Delay(200); var pStopped = await Position(); await Task.Delay(400); var pAfter = await Position();
            results.Add(new { test = "position_stop_via_zero_speed_and_mode3", p0, pMoving, pStopped, pAfter, drift = pAfter - pStopped,
                targetNotReached = Math.Abs((long)pAfter - (p0 + 20000)) > 50 });
            await Save();
        }
        finally
        {
            await SafeStop();
            foreach (var (index, value) in original) if (value is { IsAbort: false }) await Write(index, value.DataLength, value.Value);
            await Write(0x6040, 2, 6); await Task.Delay(200);
            var finalPosition = await Position(); var finalVelocity = await session.ReadAsync(node, 0x606C); var finalControl = await session.ReadAsync(node, 0x6040);
            await File.WriteAllTextAsync(Path.Combine(directory, "cleanup.json"), JsonSerializer.Serialize(new { finalPosition, finalVelocity, finalControl }, JsonOptions));
            Console.WriteLine($"Matrix complete, final control={finalControl?.Value:X4}, speed raw={finalVelocity?.Value}, position={finalPosition}");
        }
    }
}
