using System.Text.Json;
using DepthControl.Core;
using Xunit;

namespace DepthControl.Tests;

public sealed class CalibrationTests
{
    private static ServoCalibration KnownCalibration() => new()
    {
        MotorIndex = 2, NodeId = 13, Label = "原始单体", Mode = CalibrationMode.Indirect,
        LimitMin = 0, LimitMax = 80_000, LimitsSet = true,
        CalibrationPoints = [new(0, 20), new(20_000, 40), new(40_000, 60), new(60_000, 80)],
        IndirectPoints = [new(20, 0), new(40, 20_000), new(60), new(80, 60_000), new(100)],
        FitA = .001, FitB = 20, FitValid = true
    };

    [Fact]
    public void FitIsStableNearInt32Maximum()
    {
        var points = Enumerable.Range(0, 5)
            .Select(i => new CalibrationPoint(int.MaxValue - 400 + i * 100, 20 + i * 10)).ToList();
        var fit = CalibrationMath.Fit(points);
        Assert.Equal(.1, fit.A, 12);
        Assert.Equal(1, fit.RSquared, 12);
        Assert.Equal(0, fit.MaxResidualMm, 12);
        foreach (var point in points) Assert.Equal(point.DepthMm, fit.A * point.EncoderPos + fit.B, 6);
    }

    [Fact]
    public void FitReturnsResidualAndAcceptsNegativeSlope()
    {
        var fit = CalibrationMath.Fit([new(0, 100), new(1000, 81), new(2000, 60)]);
        Assert.Equal(-.02, fit.A, 12);
        Assert.True(fit.RSquared > .99);
        Assert.InRange(fit.MaxResidualMm, .6, .7);
    }

    [Fact]
    public void FitRejectsInsufficientDegenerateAndNonfiniteInputs()
    {
        Assert.Throws<ArgumentException>(() => CalibrationMath.Fit([new(1, 20)]));
        Assert.Throws<ArgumentException>(() => CalibrationMath.Fit([new(1, 20), new(1, 30)]));
        Assert.Throws<ArgumentException>(() => CalibrationMath.Fit([new(1, 20), new(2, 20)]));
        Assert.Throws<ArgumentException>(() => CalibrationMath.Fit([new(1, 20), new(2, double.NaN)]));
        Assert.Throws<ArgumentException>(() => CalibrationMath.Fit([new(1, 20), new(2, double.PositiveInfinity)]));
        Assert.Throws<ArgumentException>(() => CalibrationMath.Fit([new(1, 0), new(2, 20)]));
    }

    [Fact]
    public void DirectPositionsSupportDescendingLimitsAndAvoidIntegerOverflow()
    {
        Assert.Equal(new[] { 100, 75, 50, 25, 0 }, CalibrationMath.DirectPositions(new()
        {
            LimitMin = 100, LimitMax = 0, LimitsSet = true
        }));
        var positions = CalibrationMath.DirectPositions(new()
        {
            LimitMin = int.MinValue, LimitMax = int.MaxValue, LimitsSet = true
        });
        Assert.Equal(int.MinValue, positions[0]);
        Assert.Equal(int.MaxValue, positions[4]);
        Assert.Equal(-1, positions[2]);
        Assert.Throws<ArgumentException>(() => CalibrationMath.DirectPositions(new()));
    }

    [Theory]
    [InlineData(6_400_003, 6_481_920)]
    [InlineData(6_481_920, 6_400_003)]
    [InlineData(-100, 7)]
    public void DirectPositionsMatchAndroidIntegerDivisionForNormalEncoderSpans(int shallow, int deep)
    {
        var expected = Enumerable.Range(0, 5)
            .Select(i => unchecked(shallow + (deep - shallow) * i / 4)).ToArray();
        Assert.Equal(expected, CalibrationMath.DirectPositions(new()
        {
            LimitMin = shallow, LimitMax = deep, LimitsSet = true
        }));
    }

    [Fact]
    public void DirectPositionsIntentionallyAvoidAndroidInt32Overflow()
    {
        int shallow = -1_000_000_000, deep = 1_000_000_000;
        var positions = CalibrationMath.DirectPositions(new()
        {
            LimitMin = shallow, LimitMax = deep, LimitsSet = true
        });
        Assert.Equal(new[] { shallow, -500_000_000, 0, 500_000_000, deep }, positions);
        Assert.NotEqual(positions[4], unchecked(shallow + (deep - shallow) * 4 / 4));
    }

    [Fact]
    public void ConversionTruncatesLikeAndroidAndClampsEitherLimitOrder()
    {
        var cal = KnownCalibration();
        Assert.Equal((45_500, 45_500), CalibrationMath.ToPulse(65.5, cal));
        Assert.Equal((100_000, 80_000), CalibrationMath.ToPulse(120, cal));
        Assert.Equal((-10_500, 0), CalibrationMath.ToPulse(9.5, cal));
        Assert.Equal(65.5, CalibrationMath.DepthAt(45_500, cal), 10);
        var descending = new ServoCalibration
        {
            LimitMin = 100, LimitMax = -100, LimitsSet = true,
            FitA = -.5, FitB = 80, FitValid = true
        };
        Assert.Equal((-200, -100), CalibrationMath.ToPulse(180, descending));
        Assert.Equal((-1, -1), CalibrationMath.ToPulse(80.9, descending));
    }

    [Fact]
    public void ConversionRejectsMissingCalibrationAndOverflow()
    {
        var cal = KnownCalibration();
        Assert.Throws<ArgumentException>(() => CalibrationMath.ToPulse(50, cal with { LimitsSet = false }));
        Assert.Throws<ArgumentException>(() => CalibrationMath.ToPulse(50, cal with { FitValid = false }));
        Assert.Throws<ArgumentException>(() => CalibrationMath.ToPulse(double.NaN, cal));
        Assert.Throws<ArgumentException>(() => CalibrationMath.ToPulse(0, cal));
        Assert.Throws<ArgumentException>(() => CalibrationMath.ToPulse(double.MaxValue, cal));
    }

    [Fact]
    public void AndroidJsonRoundTripKeepsPointsAndUppercaseMode()
    {
        string json = CalibrationFile.Export([KnownCalibration()]);
        using var document = JsonDocument.Parse(json);
        Assert.Equal("vfremake.servoCalibration", document.RootElement.GetProperty("format").GetString());
        Assert.Equal("INDIRECT", document.RootElement.GetProperty("units")[0].GetProperty("calibrationMode").GetString());
        var imported = Assert.Single(CalibrationFile.Import(json));
        var target = new ServoCalibration { MotorIndex = 5, NodeId = 16, Enabled = false, Label = "目标行" };
        var applied = CalibrationFile.Apply(imported, target);
        Assert.Equal(5, applied.MotorIndex);
        Assert.Equal(16, applied.NodeId);
        Assert.False(applied.Enabled);
        Assert.Equal("目标行", applied.Label);
        Assert.Equal(KnownCalibration().CalibrationPoints, applied.CalibrationPoints);
        Assert.Equal(KnownCalibration().IndirectPoints, applied.IndirectPoints);
        Assert.Equal(.001, applied.FitA);
        Assert.Equal(20, applied.FitB);
        applied.CalibrationPoints.Clear();
        Assert.Equal(4, imported.CalibrationPoints.Count);
        Assert.DoesNotContain("currentPosition", json);
        Assert.DoesNotContain("isOnline", json);
    }

    [Fact]
    public void ImportsAndroidLimitsOnlyWithAbsentOptionalFitCoefficients()
    {
        const string json = """
            {"format":"vfremake.servoCalibration","version":1,"units":[{
              "sourceMotorIndex":0,"sourceNodeId":11,"limitMin":-100,"limitMax":50000,
              "limitsSet":true,"calibrationMode":"DIRECT","fitValid":false
            }]}
            """;
        var imported = Assert.Single(CalibrationFile.Import(json));
        Assert.True(imported.LimitsSet);
        Assert.False(imported.FitValid);
        Assert.Equal(5, imported.IndirectPoints.Count);
    }

    [Fact]
    public void RealisticAbsoluteEncoderCalibrationSurvivesAndroidFloatRoundTrip()
    {
        var points = Enumerable.Range(0, 5)
            .Select(i => new CalibrationPoint(6_400_003 + i * 20_480, 20 + i * 20)).ToList();
        var fit = CalibrationMath.Fit(points);
        var calibration = new ServoCalibration
        {
            LimitMin = points[0].EncoderPos, LimitMax = points[^1].EncoderPos, LimitsSet = true,
            CalibrationPoints = points, FitA = fit.A, FitB = fit.B, FitValid = true
        };
        string json = CalibrationFile.Export([calibration]);
        var imported = Assert.Single(CalibrationFile.Import(json));
        foreach (var point in points)
        {
            float product = (float)imported.FitA * (float)point.EncoderPos;
            float androidDepth = product + (float)imported.FitB;
            Assert.InRange(Math.Abs(androidDepth - point.DepthMm), 0, .5);
        }
    }

    [Fact]
    public void ExportRejectsLargeEncoderFitThatAndroidWouldRejectInsteadOfChangingItsCurve()
    {
        var points = Enumerable.Range(0, 5)
            .Select(i => new CalibrationPoint(157_773_762 + i * 90, (float)(20 + i * 11.789949600952653))).ToList();
        var fit = CalibrationMath.Fit(points);
        var calibration = new ServoCalibration
        {
            LimitMin = points[0].EncoderPos, LimitMax = points[^1].EncoderPos, LimitsSet = true,
            CalibrationPoints = points, FitA = fit.A, FitB = fit.B, FitValid = true
        };
        var exception = Assert.Throws<ArgumentException>(() => CalibrationFile.Export([calibration]));
        Assert.Contains("安卓 Float", exception.Message);
        Assert.Contains("0.5 mm", exception.Message);
        Assert.Equal(fit.A, calibration.FitA);
        Assert.Equal(fit.B, calibration.FitB);
    }

    [Theory]
    [InlineData("\"version\": 1", "\"version\": 2")]
    [InlineData("vfremake.servoCalibration", "other")]
    [InlineData("\"INDIRECT\"", "\"Indirect\"")]
    [InlineData("\"fitA\": 0.001", "\"fitA\": 0.003")]
    [InlineData("\"fitA\": 0.001", "\"fitA\": 0")]
    [InlineData("\"fitA\": 0.001", "\"fitA\": 1e999")]
    [InlineData("\"limitMax\": 80000", "\"limitMax\": 0")]
    public void RejectsMalformedOrInconsistentAndroidFiles(string original, string replacement)
    {
        string json = CalibrationFile.Export([KnownCalibration()]);
        Assert.Contains(original, json);
        Assert.Throws<ArgumentException>(() => CalibrationFile.Import(json.Replace(original, replacement)));
    }

    [Fact]
    public void RejectsMoreThanFivePointsButAllowsAnUncalibratedConfiguration()
    {
        CalibrationMath.ValidateCalibration(new ServoCalibration());
        Assert.Throws<ArgumentException>(() => CalibrationMath.ValidateCalibration(KnownCalibration() with
        {
            CalibrationPoints = Enumerable.Range(0, 6).Select(i => new CalibrationPoint(i * 1000, i + 20)).ToList()
        }));
        Assert.Throws<ArgumentException>(() => CalibrationFile.Import("not json"));
        Assert.Throws<ArgumentException>(() => CalibrationFile.Import("[]"));
    }
}
