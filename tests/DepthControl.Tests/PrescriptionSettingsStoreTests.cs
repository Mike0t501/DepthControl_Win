using System.Text.Json;
using DepthControl.Core;
using DepthControl.Prescription;

namespace DepthControl.Tests;

public sealed class PrescriptionSettingsStoreTests : IDisposable
{
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("DepthControl-Prescription-");
    private static PrescriptionSettings Saved => new()
    {
        MapPath = @"D:\处方\地块 01.shp", Field = "DEPTH_CM", Centimeters = true,
        SerialPort = "COM17", Baud = 9600, Options = new(new(-1.25, 0.3), 0.8, 1.2, 1400, 3)
    };
    private string PathTo(string fileName) => Path.Combine(folder.FullName, fileName);

    [Fact]
    public void PersistsInputsSeparatelyFromCalibrationAndNeverRestoresAnArmedState()
    {
        var store = new PrescriptionSettingsStore(folder.FullName);
        Assert.Equal(new PrescriptionSettings(), store.Load());
        File.WriteAllText(PathTo("config.json"), "existing calibration");
        store.Save(Saved);
        Assert.Equal(Saved, new PrescriptionSettingsStore(folder.FullName).Load());
        var updated = Saved with { Field = "DEPTH_MM", Centimeters = false };
        store.Save(updated);
        Assert.Equal(updated, store.Load());
        Assert.Empty(folder.EnumerateFiles("*.tmp"));
        Assert.Equal("existing calibration", File.ReadAllText(PathTo("config.json")));
        using var contents = JsonDocument.Parse(File.ReadAllText(PathTo("prescription.json")));
        var fields = contents.RootElement.EnumerateObject().Select(p => p.Name).Order().ToArray();
        Assert.Equal(new[] { "Baud", "Centimeters", "Field", "MapPath", "Options", "SerialPort" }, fields);
    }

    [Fact]
    public void InvalidOptionsNeverOverwriteTheLastUsableConfiguration()
    {
        var store = new PrescriptionSettingsStore(folder.FullName);
        store.Save(Saved);
        Assert.Throws<InvalidDataException>(() => store.Save(Saved with { Baud = 0 }));
        var valid = Saved.Options;
        PrescriptionOptions[] invalid =
        [
            valid with { Row = new(double.NaN, 0) }, valid with { Row = new(0, double.PositiveInfinity) },
            valid with { LagSeconds = -0.01 }, valid with { LagSeconds = double.NaN },
            valid with { MinSpeedKmh = 0 }, valid with { MinSpeedKmh = double.PositiveInfinity },
            valid with { FixTimeoutMs = 0 }, valid with { StableFixes = 0 }
        ];
        foreach (var options in invalid)
            Assert.Throws<ArgumentException>(() => store.Save(Saved with { Options = options }));
        Assert.Equal(Saved, store.Load());
        Assert.Empty(folder.EnumerateFiles("*.tmp"));
    }

    [Fact]
    public void BrokenSettingsAreReportedWithoutModifyingTheMotorFile()
    {
        var store = new PrescriptionSettingsStore(folder.FullName);
        File.WriteAllText(PathTo("config.json"), "existing calibration");
        var path = PathTo("prescription.json");
        File.WriteAllText(path, "{");
        Assert.Throws<JsonException>(() => store.Load());
        File.WriteAllText(path, """{"Options":null}""");
        Assert.Throws<InvalidDataException>(() => store.Load());
        File.WriteAllText(path, """{"Baud":-1}""");
        Assert.Throws<InvalidDataException>(() => store.Load());
        Assert.Equal("existing calibration", File.ReadAllText(PathTo("config.json")));
        store.Save(Saved);
        Assert.Equal(Saved, store.Load());
    }

    public void Dispose() => folder.Delete(recursive: true);
}
