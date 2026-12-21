using System.Text.Json;
using DepthControl.Core;

namespace DepthControl.Prescription;

public sealed record PrescriptionSettings
{
    public string MapPath { get; init; } = "";
    public string Field { get; init; } = "";
    public bool Centimeters { get; init; }
    public string SerialPort { get; init; } = "";
    public int Baud { get; init; } = 115200;
    public PrescriptionOptions Options { get; init; } = new(new());

    internal void Validate()
    {
        if (MapPath is null || Field is null || SerialPort is null || Options is null || Baud <= 0)
            throw new InvalidDataException("处方配置缺失或无效");
        Options.Validate();
    }
}

// Kept separate from config.json so a bad layer cannot invalidate the motor calibration.
public sealed class PrescriptionSettingsStore(string directory)
{
    private readonly string path = Path.Combine(directory, "prescription.json");

    public PrescriptionSettings Load()
    {
        if (!File.Exists(path)) return new();
        var settings = JsonSerializer.Deserialize<PrescriptionSettings>(File.ReadAllText(path))
            ?? throw new InvalidDataException("处方配置为空");
        settings.Validate();
        return settings;
    }

    public void Save(PrescriptionSettings settings)
    {
        settings.Validate();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(tmp, JsonSerializer.Serialize(settings));
            File.Move(tmp, path, true);
        }
        finally { File.Delete(tmp); }
    }
}
