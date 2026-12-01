using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using DepthControl.Can;
using DepthControl.Core;

namespace DepthControl.Diagnostics;

/// <summary>Normal CAN mode provides ACK; application TX targets CANBoard CFG_REQ only.</summary>
internal static class DepthNodeProbe
{
    private sealed record Check(string Name, bool Passed, object? Evidence = null);
    private sealed class Original(int baseId, DepthNodeParameterSet parameters, bool dirty)
    {
        public int BaseId { get; } = baseId;
        public DepthNodeParameterSet Parameters { get; } = parameters;
        public bool Dirty { get; } = dirty;
        public bool Touched { get; set; }
    }
    private sealed record Received(long At, int BaseId, int Offset, byte[] Data);
    private sealed record StreamEvidence(int BaseId, string Phase, int Hertz, double DurationSeconds,
        int FrameCount, double FramesPerSecond, int SequenceDiscontinuities, long MissingSamples,
        int InvalidSamples, int OtherNodeResearchFrames, int? TxDropIncrease, long StatusSequenceLossIncrease);

    public static async Task<int> RunAsync(string[] args)
    {
        var verifyConfig = args.Contains("--verify-config");
        var verifyResearch = args.Contains("--verify-research");
        var positional = args.Where(a => a is not ("--verify-config" or "--verify-research")).ToArray();
        if (positional.Length > 3 || !TryArgument(positional, 0, 10, 3, 60, out var seconds)
            || !TryArgument(positional, 1, 0, 0, 31, out var device)
            || !TryArgument(positional, 2, 0, 0, 1, out var channel))
        {
            Console.Error.WriteLine("depth-probe [seconds=10,3..60] [deviceIndex=0] [channel=0|1] [--verify-config] [--verify-research]");
            return 1;
        }

        var output = Path.GetFullPath(Path.Combine("artifacts", "hardware", "canboard-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff")));
        Directory.CreateDirectory(output);
        var logs = new ConcurrentQueue<string>();
        var received = new ConcurrentQueue<Received>();
        var tx = new ConcurrentQueue<CanLogEntry>();
        var errors = new ConcurrentQueue<string>();
        var parameters = new Dictionary<string, DepthNodeParameterSet>();
        var checks = new List<Check>();
        var streams = new List<StreamEvidence>();
        var originals = new List<Original>();
        var started = DateTimeOffset.UtcNow;
        using var cancellation = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; cancellation.Cancel(); };
        Console.CancelKeyPress += cancel;
        await using var transport = new GcanTransport();
        using var service = new DepthNodeService(transport);
        transport.FrameReceived += frame =>
        {
            var at = Stopwatch.GetTimestamp();
            logs.Enqueue($"{DateTimeOffset.Now:O} RX {frame.Id:X3} [{frame.Data.Length}] {Convert.ToHexString(frame.Data)}");
            if (DepthNodeProtocol.IsNodeFrame(frame))
            {
                var baseId = DepthNodeProtocol.BaseOf(frame.Id);
                received.Enqueue(new Received(at, baseId, (int)frame.Id - baseId, frame.Data.ToArray()));
            }
        };
        service.Log += entry =>
        {
            logs.Enqueue($"{entry.Time:O} {entry.Direction} {entry.Id:X3} [{entry.Data.Length}] {Convert.ToHexString(entry.Data)} {entry.Message}");
            if (entry.Direction == "TX") tx.Enqueue(entry);
        };
        transport.Faulted += error =>
        {
            logs.Enqueue("FAULT " + error);
            errors.Enqueue("CAN transport fault: " + error);
            cancellation.Cancel();
        };
        DepthNodeSnapshot[] before = [];
        DepthNodeSnapshot[] after = [];
        try
        {
            await transport.ConnectAsync(new((uint)device, (uint)channel, 500_000), cancellation.Token);
            service.StartSession(500_000);
            Console.WriteLine($"CANBoard probe: {transport.BoardDescription}; CAN{channel + 1}, 500 kbit/s. Normal ACK mode; no servo requests.");
            if (verifyResearch) Console.WriteLine("Research verification includes four rates, automatic/manual stop, and a 60-second 1000 Hz capture per node. Ctrl+C requests restoration.");
            await Task.Delay(2200, cancellation.Token);
            before = service.Snapshots.ToArray();
            var discovered = before.Where(s => s.LastActivityMs != 0).ToArray();
            Require(discovered.Length != 0, "CANBoard discovery", "No CANBoard frames received; check power, CAN wiring and channel.");
            // Read every node before the first mutation so existing experiments can be detected safely.
            foreach (var node in discovered)
            {
                Require(node.VersionCompatible && node.IcdVersion is not null, $"0x{node.BaseId:X3}: compatible INFO received", node.IcdVersion);
                Console.WriteLine($"0x{node.BaseId:X3}: latest={node.LatestMv:F1} mV, mean={node.MeanMv:F1} mV, flags=0x{node.Flags:X2}");
                var values = await service.ReadParametersAsync(node.BaseId, cancellation.Token);
                parameters[$"0x{node.BaseId:X3}"] = values;
                Require(values.Errors.Count == 0, $"0x{node.BaseId:X3}: all parameters and version read", values.Errors);
                originals.Add(new Original(node.BaseId, values, (Snapshot(node.BaseId).Flags & 64) != 0));
            }
            if (verifyResearch)
                foreach (var original in originals)
                    Require(original.Parameters.Channel[10] == 0 && (Snapshot(original.BaseId).Flags & 32) == 0,
                        $"0x{original.BaseId:X3}: research initially disabled",
                        "Existing research streams are preserved; stop them explicitly before running this verification.");

            foreach (var original in originals)
            {
                if (!verifyConfig && !verifyResearch) continue;
                var baseId = original.BaseId;
                var period = original.Parameters.Channel[9] == 20 ? 50u : 20u;
                original.Touched = true; // Also restore after an uncertain/lost write acknowledgement.
                await service.WriteParametersAsync(baseId, new Dictionary<byte, uint> { [9] = period }, cancellation.Token);
                // A period change takes effect only when the current, possibly 1000 ms, window ends.
                await Task.Delay(DepthNodeProtocol.ActualReportPeriod(original.Parameters.Channel[9]) + 150, cancellation.Token);
                var periodStart = Stopwatch.GetTimestamp();
                await Task.Delay(1200, cancellation.Token);
                var periodEnd = Stopwatch.GetTimestamp();
                var status = Window(periodStart, periodEnd).Where(f => f.BaseId == baseId && f.Offset == 2).ToArray();
                var actualMs = status.Length > 1 ? Stopwatch.GetElapsedTime(status[0].At, status[^1].At).TotalMilliseconds / (status.Length - 1) : double.NaN;
                var expectedMs = DepthNodeProtocol.ActualReportPeriod(period);
                Require(status.Length > 1 && Math.Abs(actualMs / expectedMs - 1) <= .1,
                    $"0x{baseId:X3}: temporary STATUS interval applied",
                    new { requestedMs = period, expectedMs, measuredMs = double.IsFinite(actualMs) ? actualMs : (double?)null, frames = status.Length });
                if (verifyResearch) await VerifyResearchAsync(original, cancellation.Token);
            }

            await Task.Delay(TimeSpan.FromSeconds(seconds), cancellation.Token);
            foreach (var original in originals)
                Require(Snapshot(original.BaseId).Online, $"0x{original.BaseId:X3}: fresh STATUS after observation", Snapshot(original.BaseId).LostFrames);
        }
        catch (Exception error)
        {
            errors.Enqueue(error.ToString());
            Console.Error.WriteLine(error.Message);
        }
        finally
        {
            // Restore all entered nodes independently. Never Burn if restoration cannot be confirmed.
            foreach (var original in originals.Where(o => o.Touched))
            {
                var baseId = original.BaseId;
                try
                {
                    if (verifyResearch) await service.StopResearchAsync(baseId, CancellationToken.None);
                }
                catch (Exception error) { CleanupFailure($"0x{baseId:X3}: research stop", error); }
                try
                {
                    var restore = new Dictionary<byte, uint> { [9] = original.Parameters.Channel[9] };
                    if (verifyResearch) restore[11] = original.Parameters.Channel[11];
                    await service.WriteParametersAsync(baseId, restore, CancellationToken.None);
                    var restored = await service.ReadParametersAsync(baseId, CancellationToken.None);
                    Require(restored.Errors.Count == 0 && restored.Channel[9] == original.Parameters.Channel[9]
                        && (!verifyResearch || restored.Channel[11] == original.Parameters.Channel[11] && restored.Channel[10] == 0),
                        $"0x{baseId:X3}: original report/timeout parameters restored; research disabled", restored);
                    if (!original.Dirty)
                    {
                        var statusBeforeBurn = Snapshot(baseId).LastStatusMs;
                        await service.SaveFlashAsync(baseId, CancellationToken.None);
                        await UntilAsync(() => Snapshot(baseId) is { } snapshot
                            && snapshot.LastStatusMs > statusBeforeBurn && (snapshot.Flags & 64) == 0,
                            Math.Max(1500, DepthNodeProtocol.ActualReportPeriod(original.Parameters.Channel[9]) * 3), CancellationToken.None);
                        Require(true, $"0x{baseId:X3}: original clean configuration saved once; explicit Burn success");
                    }
                    else Require(true, $"0x{baseId:X3}: pre-existing unsaved configuration preserved; Burn skipped");
                }
                catch (Exception error) { CleanupFailure($"0x{baseId:X3}: original configuration restoration", error); }
            }
            after = service.Snapshots.ToArray();
            var onlyBoardTx = tx.All(e => e.Id is >= 0x681 and <= 0x6C1 && (e.Id - 0x681) % 8 == 0
                && e.Data.Length == 8 && e.Data[0] is 1 or 2 or 30 or 31);
            checks.Add(new Check("Application TX contains CANBoard configuration requests only; no NMT/servo SDO/motion", onlyBoardTx, tx.Count));
            if (!onlyBoardTx) errors.Enqueue("Unexpected non-CANBoard application transmit.");
            service.StopSession();
            try { await transport.DisconnectAsync(); }
            catch (Exception error) { errors.Enqueue(error.ToString()); }
            Console.CancelKeyPress -= cancel;
        }
        await File.WriteAllLinesAsync(Path.Combine(output, "raw-can.log"), logs);
        await File.WriteAllTextAsync(Path.Combine(output, "report.json"), JsonSerializer.Serialize(new
        {
            startedUtc = started, endedUtc = DateTimeOffset.UtcNow, device, channel, bitrate = 500_000,
            verifyConfiguration = verifyConfig, verifyResearch, passed = errors.IsEmpty && checks.All(c => c.Passed),
            checks, streams, errors = errors.ToArray(), before, after, parameters,
            originals = originals.Select(o => new { o.BaseId, o.Dirty, o.Touched }), transmitted = tx.ToArray(),
            limitations = new[] { "No power-cycle, voltage reference, physical unplug, or provisioning test was performed.",
                "Research frequency and continuity use raw received CAN frames and host monotonic timestamps; this is not a measurement of ADC clock accuracy." }
        }, new JsonSerializerOptions { WriteIndented = true }));
        foreach (var check in checks) Console.WriteLine($"{(check.Passed ? "PASS" : "FAIL")} {check.Name}");
        Console.WriteLine(output);
        return errors.IsEmpty && checks.All(c => c.Passed) ? 0 : 1;

        DepthNodeSnapshot Snapshot(int baseId) => service.Snapshots.Single(s => s.BaseId == baseId);
        Received[] Window(long start, long end) => received.Where(f => f.At >= start && f.At <= end).ToArray();
        void Require(bool passed, string name, object? evidence = null)
        {
            checks.Add(new Check(name, passed, evidence));
            if (!passed) throw new InvalidOperationException(name + ": " + JsonSerializer.Serialize(evidence));
        }
        void CleanupFailure(string action, Exception error)
        {
            checks.Add(new Check(action, false, error.Message));
            errors.Enqueue(action + ": " + error);
            Console.Error.WriteLine(action + ": " + error.Message);
        }
        async Task UntilAsync(Func<bool> predicate, int timeoutMs, CancellationToken token)
        {
            var start = Stopwatch.GetTimestamp();
            while (!predicate())
            {
                if (Stopwatch.GetElapsedTime(start).TotalMilliseconds >= timeoutMs) throw new TimeoutException("Expected CANBoard state was not observed.");
                await Task.Delay(20, token);
            }
        }
        async Task ConfirmStoppedAsync(int baseId, string phase, CancellationToken token)
        {
            await UntilAsync(() => (Snapshot(baseId).Flags & 32) == 0, 1500, token);
            await Task.Delay(150, token); // Drain already queued/in-flight frames before the quiet window.
            var start = Stopwatch.GetTimestamp();
            await Task.Delay(400, token);
            var count = Window(start, Stopwatch.GetTimestamp()).Count(f => f.BaseId == baseId && f.Offset == 4);
            var values = await service.ReadParametersAsync(baseId, token);
            Require(values.Errors.Count == 0 && values.Channel[10] == 0 && count == 0,
                $"0x{baseId:X3}: {phase}; research flag/rate off and no research frames", new { frames = count, values.Errors });
        }
        async Task MeasureAsync(int baseId, string phase, byte rate, int hertz, int durationSeconds, CancellationToken token)
        {
            var initial = Snapshot(baseId);
            var start = Stopwatch.GetTimestamp();
            for (var elapsed = 0; elapsed < durationSeconds;)
            {
                var step = Math.Min(10, durationSeconds - elapsed);
                await Task.Delay(TimeSpan.FromSeconds(step), token);
                elapsed += step;
                if (durationSeconds >= 60) Console.WriteLine($"0x{baseId:X3}: 1000 Hz endurance {elapsed}/{durationSeconds}s; research frames={Snapshot(baseId).ResearchFrameCount}; board tx_drop={Snapshot(baseId).TxDrop}");
            }
            var end = Stopwatch.GetTimestamp();
            var window = Window(start, end);
            var frames = window.Where(f => f.BaseId == baseId && f.Offset == 4).ToArray();
            var discontinuities = 0;
            long missing = 0;
            var invalid = 0;
            for (var i = 0; i < frames.Length; i++)
            {
                if (i > 0)
                {
                    var delta = (BinaryPrimitives.ReadUInt16LittleEndian(frames[i].Data)
                        - BinaryPrimitives.ReadUInt16LittleEndian(frames[i - 1].Data)) & 0xFFFF;
                    if (delta != 3) { discontinuities++; if (delta > 3) missing += delta - 3; }
                }
                for (var j = 2; j < 8; j += 2)
                    if (BinaryPrimitives.ReadUInt16LittleEndian(frames[i].Data.AsSpan(j)) == ushort.MaxValue) invalid++;
            }
            var fps = frames.Length > 1 ? (frames.Length - 1) / Stopwatch.GetElapsedTime(frames[0].At, frames[^1].At).TotalSeconds : 0;
            var current = Snapshot(baseId);
            var evidence = new StreamEvidence(baseId, phase, hertz, Stopwatch.GetElapsedTime(start, end).TotalSeconds,
                frames.Length, fps, discontinuities, missing, invalid,
                window.Count(f => f.BaseId != baseId && f.Offset == 4),
                initial.TxDrop is { } old && current.TxDrop is { } latest ? (latest - old) & 255 : null,
                current.LostFrames - initial.LostFrames);
            streams.Add(evidence);
            Require(current.ResearchRate == rate && (current.Flags & 32) != 0 && current.Online,
                $"0x{baseId:X3}: {phase} research remained active", current);
            Require(Math.Abs(fps / (hertz / 3d) - 1) <= .1, $"0x{baseId:X3}: {phase} frame rate within 10%", evidence);
            Require(discontinuities == 0 && invalid == 0 && evidence.OtherNodeResearchFrames == 0,
                $"0x{baseId:X3}: {phase} continuous valid research; no competing node", evidence);
            Require(evidence.TxDropIncrease == 0 && evidence.StatusSequenceLossIncrease == 0,
                $"0x{baseId:X3}: {phase} no board queue drops or STATUS loss", evidence);
        }
        async Task VerifyResearchAsync(Original original, CancellationToken token)
        {
            var baseId = original.BaseId;
            foreach (var (rate, hertz) in new (byte, int)[] { (1, 1000), (2, 500), (3, 250), (4, 100) })
            {
                var result = await service.StartResearchAsync(baseId, rate, 120, token);
                Require(result.Rate == rate && result.TimeoutSeconds == 120,
                    $"0x{baseId:X3}: {hertz} Hz start and timeout read back", result);
                await UntilAsync(() => (Snapshot(baseId).Flags & 32) != 0, 1500, token);
                await Task.Delay(150, token);
                await MeasureAsync(baseId, $"{hertz} Hz short capture", rate, hertz, 3, token);
                await service.StopResearchAsync(baseId, token);
                await ConfirmStoppedAsync(baseId, $"{hertz} Hz manual stop", token);
            }
            await service.StartResearchAsync(baseId, 4, 2, token);
            await UntilAsync(() => (Snapshot(baseId).Flags & 32) != 0, 1000, token);
            await UntilAsync(() => (Snapshot(baseId).Flags & 32) == 0, 4000, token);
            await ConfirmStoppedAsync(baseId, "2-second automatic stop", token);

            await service.StartResearchAsync(baseId, 1, 120, token);
            await UntilAsync(() => (Snapshot(baseId).Flags & 32) != 0, 1500, token);
            await Task.Delay(150, token);
            await MeasureAsync(baseId, "1000 Hz 60-second endurance", 1, 1000, 60, token);
            await service.StopResearchAsync(baseId, token);
            await ConfirmStoppedAsync(baseId, "endurance manual stop", token);
        }
    }

    private static bool TryArgument(string[] args, int index, int fallback, int min, int max, out int value)
    {
        value = fallback;
        return index >= args.Length || int.TryParse(args[index], NumberStyles.Integer, CultureInfo.InvariantCulture, out value) && value >= min && value <= max;
    }
}
