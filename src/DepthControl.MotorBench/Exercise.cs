using System.Text.Json;
using DepthControl.Can;
using DepthControl.Core;

namespace DepthControl.MotorBench;

internal static partial class Program
{
    private sealed record ExerciseCase(string Name, bool Passed, object? Evidence, string? Error);
    private static CanOpenProtocol.SdoResponse Require(CanOpenProtocol.SdoResponse? reply, string name)
    {
        if (reply == null || reply.IsAbort) throw new IOException($"{name}: " + (reply == null ? "timeout" : $"abort 0x{reply.Value:X8}"));
        return reply;
    }
    private static async Task ExerciseAsync(uint channel, int bitrate, int node, string directory, bool includeLegacy)
    {
        int origin;
        Dictionary<ushort, CanOpenProtocol.SdoResponse?> original = [];
        await using (var initial = new BenchSession(Path.Combine(CreateSubdirectory(directory, "before"))))
        {
            await initial.ConnectAsync(channel, bitrate);
            origin = unchecked((int)Require(await initial.ReadAsync(node, 0x6064), "initial position").Value);
            foreach (var index in new ushort[] { 0x6060, 0x6081, 0x6083 }) original[index] = await initial.ReadAsync(node, index);
            await File.WriteAllTextAsync(Path.Combine(directory, "original.json"), JsonSerializer.Serialize(new { origin, objects = original.ToDictionary(p => $"{p.Key:X4}", p => p.Value) }, JsonOptions));
        }
        var cal = new ServoCalibration { MotorIndex = 0, NodeId = node, LimitMin = checked(origin - 20000), LimitMax = checked(origin + 20000),
            LimitsSet = true, FitValid = true, FitA = 0.01, FitB = 50 - 0.01 * origin,
            CalibrationPoints = [new(origin - 1000, 40), new(origin + 1000, 60)] };
        var settings = new AppSettings { Motors = [cal], JogSpeed = 30, PositionSpeed = 30, Acceleration = 1000 };
        var cases = new List<ExerciseCase>();
        var errors = new List<string>();
        var logSync = new object();
        using var log = new StreamWriter(Path.Combine(directory, "controller-can.jsonl"), false) { AutoFlush = true };
        await using var controller = new ServoController(new GcanTransport(), settings);
        controller.Log += entry => { lock (logSync) log.WriteLine(JsonSerializer.Serialize(new { entry.Time, entry.Direction, id = $"{entry.Id:X3}", data = Convert.ToHexString(entry.Data) })); };
        controller.Error += error => { lock (errors) errors.Add(error); Console.WriteLine("Controller: " + error); };
        async Task RunCase(string name, Func<Task<object>> run)
        {
            Console.WriteLine("RUN " + name);
            try { var evidence = await run(); cases.Add(new(name, true, evidence, null)); Console.WriteLine("PASS " + name); }
            catch (Exception e) { cases.Add(new(name, false, null, e.Message)); Console.WriteLine("FAIL " + name + ": " + e.Message); }
            finally { await controller.StopAllAsync(); }
            await File.WriteAllTextAsync(Path.Combine(directory, "exercise.json"), JsonSerializer.Serialize(new
            { time = DateTimeOffset.Now, node, origin, speedRpm = 30, acceleration = 1000, syntheticDepthMapping = true, cases, errors }, JsonOptions));
        }
        int Position() => controller.Snapshots[0].Position ?? throw new IOException("No position");
        async Task WaitTarget(int target)
        {
            var until = Environment.TickCount64 + 2500;
            while (Math.Abs((long)Position() - target) > 50)
            {
                if (Environment.TickCount64 >= until) throw new TimeoutException($"target {target}, actual {Position()}");
                await Task.Delay(25);
            }
            await Task.Delay(150);
        }
        try
        {
            await controller.StartAsync(new(0, channel, bitrate));
            await WaitUntilAsync(() => controller.Snapshots[0].Online && controller.Snapshots[0].Position.HasValue, 3000);
            foreach (var direction in new[] { 1, -1 }) await RunCase($"jog_{direction:+0;-0}", async () =>
            {
                await controller.BeginCalibrationAsync(0);
                var before = Position();
                await controller.JogAsync(0, direction);
                await Task.Delay(400);
                var moving = Position();
                await controller.StopJogAsync(0);
                await Task.Delay(200); var stopped = Position();
                await Task.Delay(400); var after = Position();
                if ((moving - (long)before) * direction <= 50) throw new IOException("Position did not change in the commanded direction.");
                if (Math.Abs((long)after - stopped) > 15) throw new IOException("Position is not stable after stop.");
                return new { before, moving, stopped, after, delta = moving - before, stopDrift = after - stopped };
            });
            foreach (var mode in includeLegacy ? new[] { PositionTriggerMode.AndroidCompatible, PositionTriggerMode.Bit4Edge } : new[] { PositionTriggerMode.Bit4Edge })
            {
                await RunCase("absolute_" + mode, async () =>
                {
                    settings = settings with { TriggerMode = mode }; controller.UpdateSettings(settings);
                    await controller.BeginCalibrationAsync(0);
                    var results = new List<object>();
                    foreach (var offset in new[] { 1200, -1200, 0, 0, 2400, 0 })
                    {
                        var target = origin + offset; var before = Position(); var started = Environment.TickCount64;
                        await controller.MovePositionAsync(0, target); await WaitTarget(target);
                        results.Add(new { target, before, actual = Position(), elapsedMs = Environment.TickCount64 - started });
                    }
                    return new { mode, results };
                });
            }
            await RunCase("depth_conversion_Bit4Edge", async () =>
            {
                settings = settings with { TriggerMode = PositionTriggerMode.Bit4Edge }; controller.UpdateSettings(settings);
                await controller.SetMasterEnabledAsync(true);
                var results = new List<object>();
                foreach (var depth in new[] { 55d, 45d, 50d })
                {
                    var target = CalibrationMath.ToPulse(depth, cal).SafePulse;
                    await controller.MoveDepthAsync(0, depth); await WaitTarget(target);
                    results.Add(new { syntheticDepthMm = depth, target, actual = Position() });
                }
                return results;
            });
            await RunCase("stop_all_during_jog_and_no_automatic_restart", async () =>
            {
                await controller.BeginCalibrationAsync(0); await controller.JogAsync(0, 1); await Task.Delay(300);
                await controller.StopAllAsync(); await Task.Delay(400); var stopped = Position();
                await controller.SetMasterEnabledAsync(true); await Task.Delay(500); var after = Position();
                if (Math.Abs((long)after - stopped) > 50) throw new IOException($"Unexpected motion after stop/rearm: {after - stopped} pulses.");
                return new { stopped, after, drift = after - stopped, onlyRearmed = controller.MasterEnabled };
            });
            await RunCase("stop_all_during_position_and_no_automatic_restart", async () =>
            {
                settings = settings with { TriggerMode = PositionTriggerMode.Bit4Edge }; controller.UpdateSettings(settings);
                await controller.BeginCalibrationAsync(0);
                await controller.MovePositionAsync(0, origin); await WaitTarget(origin);
                var distant = origin + 18000;
                await controller.MovePositionAsync(0, distant); await Task.Delay(100);
                var beforeStop = Position(); await controller.StopAllAsync(); await Task.Delay(400); var stopped = Position();
                await controller.SetMasterEnabledAsync(true); await Task.Delay(500); var after = Position();
                if (Math.Abs((long)after - stopped) > 50 || Math.Abs((long)after - distant) <= 50)
                    throw new IOException($"Position stop/rearm failed: before={beforeStop}, stopped={stopped}, after={after}, target={distant}");
                return new { beforeStop, distant, stopped, after, drift = after - stopped };
            });
        }
        finally
        {
            await controller.DisconnectAsync();
            await using var cleanup = new BenchSession(CreateSubdirectory(directory, "cleanup"));
            await cleanup.ConnectAsync(channel, bitrate);
            for (var i = 0; i < 3; i++) { await cleanup.WriteAsync(node, 0x60FF, 4, 0); await Task.Delay(50); }
            await cleanup.WriteAsync(node, 0x6040, 2, 6);
            foreach (var (index, reply) in original) if (reply is { IsAbort: false })
                await cleanup.WriteAsync(node, index, reply.DataLength, reply.Value);
            await cleanup.WriteAsync(node, 0x6040, 2, 6);
            var finalPosition = await cleanup.ReadAsync(node, 0x6064); var finalControl = await cleanup.ReadAsync(node, 0x6040);
            var finalSpeed = await cleanup.ReadAsync(node, 0x606C);
            await File.WriteAllTextAsync(Path.Combine(directory, "cleanup.json"), JsonSerializer.Serialize(new { finalPosition, finalControl, finalSpeed, restored = original.Keys.Select(k => $"{k:X4}") }, JsonOptions));
            Console.WriteLine($"Final control={finalControl?.Value:X4}, velocity={finalSpeed?.Value}, position={unchecked((int)(finalPosition?.Value ?? 0))}");
        }
        if (cases.Any(test => !test.Passed)) throw new IOException("One or more hardware cases failed; see exercise.json. Cleanup has completed.");
    }
    private static string CreateSubdirectory(string parent, string child) { var path = Path.Combine(parent, child); Directory.CreateDirectory(path); return path; }
    private static async Task WaitUntilAsync(Func<bool> predicate, int timeout)
    {
        var until = Environment.TickCount64 + timeout;
        while (!predicate()) { if (Environment.TickCount64 >= until) throw new TimeoutException("Feedback timeout"); await Task.Delay(25); }
    }
}
