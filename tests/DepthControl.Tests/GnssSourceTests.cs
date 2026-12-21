using System.Diagnostics;
using System.Text;
using DepthControl.Core;
using DepthControl.Prescription;

namespace DepthControl.Tests;

public sealed class GnssSourceTests
{
    private const string Sample = "$GNRMC,120000.00,A,3630.0000,N,11515.0000,E,3.6,090.0,010126,,,A*4C";

    private static string Sentence(string body) => "$" + body + "*" + body.Aggregate(0, (sum, c) => sum ^ c).ToString("X2");

    [Fact]
    public void FragmentedAndJoinedRmcSentencesIgnoreNoiseAndUnsupportedMessages()
    {
        var parser = new NmeaRmcParser();
        var second = Sentence("GPRMC,120001,A,0106.0000,S,00230.0000,W,0,,010126,,,A");
        Assert.Empty(parser.Feed(Encoding.ASCII.GetBytes("noise$GNGGA,0,\r\n" + Sample[..20])));
        var fixes = parser.Feed(Encoding.ASCII.GetBytes(Sample[20..] + second + "\r\n"));
        Assert.Collection(fixes, first =>
        {
            Assert.True(first.Valid);
            Assert.Equal(new GeoPoint(115.25, 36.5), first.Position);
            Assert.Equal(6.6672, first.SpeedKmh, 5);
            Assert.Equal(90, first.CourseDeg);
            Assert.Equal(Sample, first.Raw);
        }, last =>
        {
            Assert.True(last.Valid);
            Assert.Equal(new GeoPoint(-2.5, -1.1), last.Position);
            Assert.Null(last.CourseDeg);
            Assert.Equal(0, last.SpeedKmh);
        });
    }

    [Fact]
    public void InvalidChecksumAndTruncatedDataDoNotMaskRecovery()
    {
        var parser = new NmeaRmcParser();
        string input = Sample[..^1] + "0\r\n$GNRMC," + new string('x', 300) + Sample + "\n";
        var fixes = parser.Feed(Encoding.ASCII.GetBytes(input));
        Assert.Collection(fixes, bad => Assert.False(bad.Valid), partial => Assert.False(partial.Valid),
            recovered => Assert.True(recovered.Valid));
    }

    [Theory]
    [InlineData("120000", "246060")]
    [InlineData("010126", "310226")]
    [InlineData(",A,", ",V,")]
    [InlineData("3630.0000", "3660.00")]
    [InlineData("3630.0000", "9000.0001")]
    [InlineData("11515.0000", "18000.0001")]
    [InlineData(",E,", ",N,")]
    [InlineData(",3.6,", ",-1,")]
    [InlineData(",3.6,", ",,")]
    [InlineData(",090.0,", ",361.0,")]
    [InlineData(",,,A", ",,,N")]
    [InlineData(",,,A", ",,,S")]
    public void InvalidFixesDoNotAdvanceTimeOfLastValidPosition(string find, string replacement)
    {
        var parser = new NmeaRmcParser();
        string bad = Sentence(Sample[1..^3].Replace(find, replacement));
        var invalid = Assert.IsType<GnssFix>(parser.Parse(bad, out _));
        Assert.False(invalid.Valid);
        Assert.NotNull(invalid.Error);
        Assert.Equal(bad, invalid.Raw);
        Assert.True(parser.Parse(Sample, out _)?.Valid);
    }

    [Fact]
    public void DatesPermitMidnightRolloverButStaleSamplesCannotRefreshTheClock()
    {
        var parser = new NmeaRmcParser();
        string before = Sentence("GNRMC,235959.90,A,0100,N,00200,E,2,360,311225,,,A");
        string after = Sentence("GPRMC,000000.10,A,0100,N,00200,E,2,0,010126,,,A");
        Assert.Equal(0, parser.Parse(before, out var a)?.CourseDeg);
        Assert.Null(parser.Parse(before, out _));
        Assert.True(parser.Parse(after, out var b)?.Valid);
        Assert.Equal(TimeSpan.FromMilliseconds(200), b - a);
        Assert.Null(parser.Parse(before, out _));
    }

    [Fact]
    public async Task OneWaySimulationYieldsBothEndpointsAndReplayableRmc()
    {
        var start = new GeoPoint(-115, -36);
        var end = new GeoPoint(-115, -35.9999999);
        var simulation = new SimulatedGnssSource(start, end, 7.2, 10, repeat: false);
        var parser = new NmeaRmcParser(allowSimulated: true);
        List<GeoPoint> points = [];
        await foreach (var fix in simulation.ReadAsync())
        {
            Assert.True(fix.Valid);
            Assert.Equal(0, fix.CourseDeg);
            var parsed = Assert.IsType<GnssFix>(parser.Parse(fix.Raw!, out _));
            Assert.True(parsed.Valid);
            Assert.Equal(fix.SpeedKmh, parsed.SpeedKmh, 8);
            Assert.Equal(fix.Position.Latitude, parsed.Position.Latitude, 8);
            Assert.Equal(fix.Position.Longitude, parsed.Position.Longitude, 8);
            points.Add(fix.Position);
        }
        Assert.Equal([start, end], points);
    }

    [Fact]
    public async Task RoundTripSimulationReversesBearingAndCanBeCancelled()
    {
        var simulation = new SimulatedGnssSource(new(115, 36), new(115.0000001, 36), 7.2, 10, repeat: true);
        using var cancel = new CancellationTokenSource();
        await using var stream = simulation.ReadAsync(cancel.Token).GetAsyncEnumerator();
        Assert.True(await stream.MoveNextAsync());
        Assert.Equal(90, stream.Current.CourseDeg);
        Assert.True(await stream.MoveNextAsync());
        Assert.Equal(115.0000001, stream.Current.Position.Longitude);
        Assert.True(await stream.MoveNextAsync());
        Assert.Equal(270, stream.Current.CourseDeg);
        Assert.Equal(115, stream.Current.Position.Longitude);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stream.MoveNextAsync().AsTask());
    }

    [Fact]
    public async Task InvalidInputsFailBeforeStartingReads()
    {
        var serial = new SerialGnssSource("", 0);
        var simulation = new SimulatedGnssSource(new(115, 36), new(115, 36), 7.2, 10, true);
        foreach (IGnssSource source in new IGnssSource[] { serial, simulation })
        {
            await using var stream = source.ReadAsync(default).GetAsyncEnumerator();
            await Assert.ThrowsAsync<ArgumentException>(() => stream.MoveNextAsync().AsTask());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReplaySchedulesFromRmcOrRecordedTimeAndCancelsLongGaps(bool stamped)
    {
        string second = Sentence(Sample[1..^3].Replace("120000.00", stamped ? "130000.00" : "120000.06"));
        string third = Sentence(Sample[1..^3].Replace("120000.00", "140000.00"));
        string path = Path.GetTempFileName();
        try
        {
            await File.WriteAllLinesAsync(path, stamped
                ? ["2010\t" + Sample, "2070\t" + second, "90000\t" + third]
                : ["$GNGGA,0", Sample, second, third]);
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await using var stream = new ReplayGnssSource(path).ReadAsync(cancel.Token).GetAsyncEnumerator();
            long start = Stopwatch.GetTimestamp();
            Assert.True(await stream.MoveNextAsync());
            Assert.Equal(Sample, stream.Current.Raw);
            Assert.True(await stream.MoveNextAsync());
            Assert.Equal(second, stream.Current.Raw);
            Assert.True(Stopwatch.GetElapsedTime(start).TotalMilliseconds >= 45);
            var pending = stream.MoveNextAsync().AsTask();
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task ReplayRejectsDecreasingHostTimestamps()
    {
        string path = Path.GetTempFileName();
        try
        {
            string second = Sentence(Sample[1..^3].Replace("120000.00", "120000.10"));
            await File.WriteAllLinesAsync(path, ["100\t" + Sample, "0\t" + second]);
            await using var stream = new ReplayGnssSource(path).ReadAsync().GetAsyncEnumerator();
            Assert.True(await stream.MoveNextAsync());
            await Assert.ThrowsAsync<InvalidDataException>(() => stream.MoveNextAsync().AsTask());
        }
        finally { File.Delete(path); }
    }
}
