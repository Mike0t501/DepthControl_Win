using DepthControl.Core;
using DepthControl.Prescription;

namespace DepthControl.Tests;

public sealed class PrescriptionReplayTests
{
    [Fact]
    public void Wgs84RmcFollowsTheGridAndHoldsOnZeroInBothDirections()
    {
        var path = ArcGisPrescriptionMapTests.FieldPath();
        var original = File.Exists(path);
        using var layer = original ? ShapefileLoader.Load(path, "Depth", true) : ShapefileLoader.Demo();
        var map = new FieldAlignment(layer, default, false);
        var motor = new ServoCalibration { LimitsSet = true, FitValid = true, FitA = 0.01, LimitMax = 10000 };
        var decoder = new NmeaRmcParser(allowSimulated: true);
        var (start, end) = layer.SuggestedTrack;
        var source = new SimulatedGnssSource(map.Unproject(start), map.Unproject(end), 7.2, 100, true);
        var policy = new PrescriptionPolicy(map, new(new()), motor);
        List<double> changes = [];
        int? pulse = null;
        var turn = false;
        var holds = 0;
        foreach (var fix in source.Generate().Take(5000))
        {
            var d = policy.Evaluate(decoder.Parse(fix.Raw!, out _)!);
            if (d.State == DecisionState.NoPrescription)
            {
                Assert.Null(d.Pulse);
                Assert.Null(d.Zone?.DepthMm);
                if (pulse.HasValue) holds++;
            }
            if (d.Ready && pulse != d.Pulse)
            {
                changes.Add(d.Zone!.DepthMm!.Value);
                pulse = d.Pulse;
            }
            if (fix.Position == map.Unproject(end)) turn = true;
            if (turn && fix.Position == map.Unproject(start)) break;
        }
        Assert.True(turn);
        if (original)
        {
            Assert.True(holds > 950);
            Assert.Equal(new double[] { 25, 50, 75, 100, 50, 100, 75, 50, 25 }, changes);
        }
        else Assert.Equal(new double[] { 30, 50, 30 }, changes);
    }

    [Fact]
    public async Task ReturnTripHoldsOutsideAndDropsDuplicateFixesBeforeResuming()
    {
        // Timestamped RMC replay with one outdated A fix in B and a short excursion past B.
        using var map = ShapefileLoader.Load(Path.Combine(AppContext.BaseDirectory, "samples", "prescription", "DepthDemo.shp"), "播深", false);
        var path = Path.GetTempFileName();
        var motor = new ServoCalibration { LimitsSet = true, FitValid = true, FitA = 0.01, LimitMax = 10000 };
        try
        {
            var track = new SimulatedGnssSource(map.Unproject(new(-10, 0)), map.Unproject(new(18, 0)), 72, 100, true);
            var lines = new List<string>();
            int n = 0;
            await foreach (var fix in track.ReadAsync(default))
            {
                if (n == 11) lines.Add(lines[1]);
                lines.Add($"{n++ * 50}\t{fix.Raw}");
                if (n == 29) break;
            }
            await File.WriteAllLinesAsync(path, lines);
            var runner = new PrescriptionRunner(new ReplayGnssSource(path), map, new(new()), motor,
                (_, valid) => Task.FromResult(valid()));
            var decisions = new List<PrescriptionObservation>();
            var sent = new List<PrescriptionDispatch>();
            runner.Observed += decisions.Add;
            runner.Dispatched += sent.Add;
            await runner.RunAsync(default).WaitAsync(TimeSpan.FromSeconds(8));
            Assert.Equal(n, decisions.Count);
            Assert.Contains(decisions, d => d.Decision.State == DecisionState.Outside);
            Assert.Equal(new double?[] { 30, 50, 30 }, sent.Select(d => d.Sample.Decision.Zone?.DepthMm));
            Assert.All(sent, d =>
            {
                Assert.True(d.Sample.Decision.Ready);
                Assert.True(d.Sample.ReceivedTicks <= d.StartedTicks && d.StartedTicks <= d.CompletedTicks);
            });
        }
        finally { File.Delete(path); }
    }
}
