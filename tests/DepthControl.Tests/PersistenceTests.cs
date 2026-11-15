using DepthControl.Core;
using System.Text.Json;
using Xunit;

namespace DepthControl.Tests;

public sealed class PersistenceTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "DepthControl.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public void FirstLoadUsesSafeDefaultsAndDoesNotCreateAFile()
    {
        var store = new SettingsStore(directory);
        var settings = store.Load();
        Assert.Equal(8, settings.Motors.Count);
        Assert.Equal(Enumerable.Range(11, 8), settings.Motors.Select(m => m.NodeId));
        Assert.Equal(500_000, settings.Bitrate);
        Assert.False(Directory.Exists(directory));
    }

    [Fact]
    public void AtomicSaveRoundTripAndReplacementPreservePersistentSettings()
    {
        var store = new SettingsStore(directory);
        var motors = new AppSettings().Motors;
        motors[3] = new() { MotorIndex = 3, NodeId = 14, Label = "第四行", Enabled = false,
            LimitMin = -1000, LimitMax = 1000, LimitsSet = true,
            FitA = .01, FitB = 30, FitValid = true,
            CalibrationPoints = [new(-1000, 20), new(1000, 40)] };
        var settings = new AppSettings
        {
            Channel = 1, DeviceIndex = 2, TriggerMode = PositionTriggerMode.Bit4Edge,
            JogSpeed = 30, PositionSpeed = 100, Acceleration = 1000,
            Motors = motors
        };
        store.Save(settings);
        var restored = new SettingsStore(directory).Load();
        Assert.Equal(settings.Channel, restored.Channel);
        Assert.Equal(settings.DeviceIndex, restored.DeviceIndex);
        Assert.Equal(settings.TriggerMode, restored.TriggerMode);
        Assert.Equal(30, restored.JogSpeed);
        Assert.Equal("第四行", restored.Motors[3].Label);
        Assert.False(restored.Motors[3].Enabled);
        Assert.Equal(settings.Motors[3].CalibrationPoints, restored.Motors[3].CalibrationPoints);
        store.Save(settings with { JogSpeed = 40 });
        Assert.Equal(40, store.Load().JogSpeed);
        Assert.Single(Directory.GetFiles(directory));
        string json = File.ReadAllText(Path.Combine(directory, "config.json"));
        Assert.DoesNotContain("masterEnabled", json);
        Assert.DoesNotContain("isOnline", json);
    }

    [Theory]
    [InlineData("not JSON")]
    [InlineData("{}")]
    [InlineData("{\"schemaVersion\":2}")]
    [InlineData("{\"schemaVersion\":1,\"motors\":null}")]
    public void CorruptConfigurationIsBackedUpAndNeverSilentlyReset(string json)
    {
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "config.json");
        File.WriteAllText(path, json);
        var error = Assert.Throws<InvalidDataException>(() => new SettingsStore(directory).Load());
        Assert.Contains("备份", error.Message);
        Assert.Equal(json, File.ReadAllText(path));
        string backup = Assert.Single(Directory.GetFiles(directory, "config.corrupt-*.json"));
        Assert.Equal(json, File.ReadAllText(backup));
        Assert.Contains(backup, error.Message);
    }

    [Fact]
    public void InvalidSaveDoesNotReplaceKnownGoodConfiguration()
    {
        var store = new SettingsStore(directory);
        store.Save(new AppSettings());
        string before = File.ReadAllText(Path.Combine(directory, "config.json"));
        Assert.Throws<ArgumentException>(() => store.Save(new AppSettings { Channel = 2 }));
        Assert.Throws<ArgumentException>(() => store.Save(new AppSettings { Motors = [new(), new()] }));
        Assert.Throws<ArgumentException>(() => store.Save(new AppSettings { JogSpeed = 0 }));
        Assert.Equal(before, File.ReadAllText(Path.Combine(directory, "config.json")));
        Assert.Single(Directory.GetFiles(directory));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PartialOrPermutedMotorConfigurationsAreRejectedAndBackedUpOnLoad(bool permuted)
    {
        var store = new SettingsStore(directory);
        var defaults = new AppSettings();
        var invalid = defaults with
        {
            Motors = permuted ? defaults.Motors.AsEnumerable().Reverse().ToList() : defaults.Motors.Take(4).ToList()
        };
        Assert.Throws<ArgumentException>(() => store.Save(invalid));
        Directory.CreateDirectory(directory);
        string json = JsonSerializer.Serialize(invalid, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        string path = Path.Combine(directory, "config.json");
        File.WriteAllText(path, json);
        Assert.Throws<InvalidDataException>(() => store.Load());
        Assert.Equal(json, File.ReadAllText(path));
        string backup = Assert.Single(Directory.GetFiles(directory, "config.corrupt-*.json"));
        Assert.Equal(json, File.ReadAllText(backup));
    }

    [Theory]
    [InlineData("deviceIndex", 32)]
    [InlineData("jogSpeed", 0)]
    [InlineData("jogSpeed", 3001)]
    [InlineData("positionSpeed", 0)]
    [InlineData("positionSpeed", 3001)]
    [InlineData("acceleration", 999)]
    [InlineData("acceleration", 60001)]
    [InlineData("bitrate", 100000)]
    [InlineData("bitrate", 800000)]
    public void SettingsOutsideDesktopParameterContractAreRejectedAndBackedUp(string field, int value)
    {
        var defaults = new AppSettings();
        var invalid = field switch
        {
            "deviceIndex" => defaults with { DeviceIndex = (uint)value },
            "jogSpeed" => defaults with { JogSpeed = value },
            "positionSpeed" => defaults with { PositionSpeed = value },
            "acceleration" => defaults with { Acceleration = value },
            "bitrate" => defaults with { Bitrate = value },
            _ => throw new ArgumentException("测试参数无效")
        };
        var store = new SettingsStore(directory);
        Assert.Throws<ArgumentException>(() => store.Save(invalid));
        Directory.CreateDirectory(directory);
        string json = JsonSerializer.Serialize(invalid, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        string path = Path.Combine(directory, "config.json");
        File.WriteAllText(path, json);
        Assert.Throws<InvalidDataException>(() => store.Load());
        Assert.Equal(json, File.ReadAllText(path));
        Assert.Single(Directory.GetFiles(directory, "config.corrupt-*.json"));
    }

    [Theory]
    [InlineData(125000, 1, 1000, 0u)]
    [InlineData(250000, 3000, 60000, 31u)]
    [InlineData(500000, 1, 60000, 31u)]
    [InlineData(1000000, 3000, 1000, 0u)]
    public void AllDesktopBitratesAndParameterEndpointsCanBePersisted(int bitrate, int speed, int acceleration, uint deviceIndex)
    {
        var settings = new AppSettings
        {
            Bitrate = bitrate, JogSpeed = speed, PositionSpeed = speed,
            Acceleration = acceleration, DeviceIndex = deviceIndex
        };
        var store = new SettingsStore(directory);
        store.Save(settings);
        var restored = store.Load();
        Assert.Equal(bitrate, restored.Bitrate);
        Assert.Equal(speed, restored.JogSpeed);
        Assert.Equal(speed, restored.PositionSpeed);
        Assert.Equal(acceleration, restored.Acceleration);
        Assert.Equal(deviceIndex, restored.DeviceIndex);
        Assert.Equal(Enumerable.Range(0, 8), restored.Motors.Select(motor => motor.MotorIndex));
    }

    public void Dispose()
    {
        // Only remove this test's unique child of the explicitly designated temp directory.
        string expectedRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "DepthControl.Tests")) + Path.DirectorySeparatorChar;
        string resolved = Path.GetFullPath(directory);
        if (resolved.StartsWith(expectedRoot, StringComparison.OrdinalIgnoreCase) && Directory.Exists(resolved))
            Directory.Delete(resolved, recursive: true);
    }
}
