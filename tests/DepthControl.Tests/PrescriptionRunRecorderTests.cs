using System.Diagnostics;
using DepthControl.Core;
using DepthControl.Prescription;

namespace DepthControl.Tests;

public sealed class PrescriptionRunRecorderTests : IDisposable
{
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("DepthControl-record-");
    private string CanPath => Path.Combine(folder.FullName, "run.csv");
    private string CsvPath => Path.ChangeExtension(CanPath, "prescription.csv");
    private string NmeaPath => Path.ChangeExtension(CanPath, "nmea");

    public void Dispose()
    {
        foreach (var file in folder.GetFiles()) file.Delete();
        folder.Delete();
    }

    private static PrescriptionObservation Sample()
    {
        const string raw = "$GNRMC,120000.00,A,3630.0000,N,11515.0000,E,3.6,090.0,010126,,,A*4C";
        var fix = new NmeaRmcParser().Parse(raw, out _)!;
        return new(Stopwatch.GetTimestamp(), fix, new(DecisionState.Ready, "已确认",
            new(1, 2), new(new(3, 4), new(5, 6)), new(ZoneStatus.Matched, "A1", 42.5), 786));
    }

    [Fact]
    public async Task NoObservationsLeaveNoFiles()
    {
        var recorder = new PrescriptionRunRecorder(CanPath);
        recorder.Feedback(1, new(0, 11));
        await recorder.DisposeAsync();
        recorder.Observe(1, GnssSourceKind.Serial, "分区", Sample());
        Assert.Empty(folder.GetFiles());
        Assert.Null(recorder.Error);
    }

    [Fact]
    public async Task DrainsDispatchFeedbackAndReplayDataForTheActiveRunOnly()
    {
        await File.WriteAllTextAsync(CanPath, "existing CAN data");
        var recorder = new PrescriptionRunRecorder(CanPath);
        var sample = Sample();
        var command = new PrescriptionDispatch(sample, sample.ReceivedTicks + Stopwatch.Frequency / 10,
            sample.ReceivedTicks + Stopwatch.Frequency / 2);
        recorder.Observe(1, GnssSourceKind.Serial, "分区,\"试验\"", sample, "map-v1", new(new(-1.5, 0.1), 1),
            "CGCS2000", new(0.4, -0.2), true);
        recorder.Sent(1, command);
        recorder.Feedback(1, new(0, 11, true, 787, 42.6, PositionAtMs: 98765));
        recorder.Observe(2, GnssSourceKind.Simulation, "演示", new(Stopwatch.GetTimestamp(),
            new(default, 0, null, false), new(DecisionState.MissingFix, "定位超时")));
        recorder.Feedback(1, new(0, 11));
        recorder.Sent(1, command);
        await recorder.DisposeAsync();
        await recorder.DisposeAsync();
        Assert.Null(recorder.Error);
        Assert.Equal("existing CAN data", await File.ReadAllTextAsync(CanPath));
        var rows = await File.ReadAllLinesAsync(CsvPath);
        Assert.Equal(5, rows.Length);
        Assert.StartsWith("observe,1,", rows[1]);
        Assert.Contains(",Serial,\"分区,\"\"试验\"\"\",0,True,115.25,36.5,", rows[1]);
        Assert.Contains(",1,2,3,4,5,6,Ready,Matched,A1,42.5,786,", rows[1]);
        Assert.StartsWith("sent,1,", rows[2]);
        Assert.EndsWith(",map-v1,-1.5,0.1,1,0.5,2500,2,CGCS2000,0.4,-0.2,True", rows[2]);
        Assert.Contains(",100,500,", rows[2]);
        Assert.StartsWith("feedback,1,", rows[3]);
        Assert.Contains(",11,True,787,42.6,0,98765,", rows[3]);
        Assert.StartsWith("observe,2,", rows[4]);
        Assert.Contains(",Simulation,演示,", rows[4]);
        Assert.Contains(",MissingFix,", rows[4]);
        Assert.Equal("0\t" + sample.Fix.Raw, Assert.Single(await File.ReadAllLinesAsync(NmeaPath)));
        await using var stream = new ReplayGnssSource(NmeaPath).ReadAsync().GetAsyncEnumerator();
        Assert.True(await stream.MoveNextAsync());
        Assert.Equal(sample.Fix, stream.Current);
        Assert.False(await stream.MoveNextAsync());
    }

    [Theory]
    [InlineData("nmea")]
    [InlineData("prescription.csv")]
    [InlineData("prescription.partial.csv")]
    [InlineData("partial.nmea")]
    public async Task ExistingFileRemainsIntactAndFailureIsReported(string extension)
    {
        string existing = Path.ChangeExtension(CanPath, extension);
        await File.WriteAllTextAsync(existing, "prior recording");
        var recorder = new PrescriptionRunRecorder(CanPath);
        recorder.Observe(1, GnssSourceKind.Serial, "分区", Sample());
        await recorder.DisposeAsync();
        Assert.NotNull(recorder.Error);
        Assert.Single(folder.GetFiles());
        Assert.Equal("prior recording", await File.ReadAllTextAsync(existing));
    }
}
