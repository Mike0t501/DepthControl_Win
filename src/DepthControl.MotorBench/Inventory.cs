using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using DepthControl.Core;

namespace DepthControl.MotorBench;

internal static partial class Program
{
    private sealed record EdsEntry(ushort Index, byte Sub, string Name, int DataType, int Bytes, string Access, string? Default);
    private sealed record ObjectObservation(string Object, string Name, bool EdsDefined, int? ExpectedBytes,
        string? EdsDefault, string Status, int? ActualBytes, long? Value, string? RawValue, string? Command);

    private static List<EdsEntry> ReadEds(string file)
    {
        var sections = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, string>? current = null;
        foreach (var line in File.ReadLines(file))
        {
            var text = line.Trim();
            if (text.StartsWith('[') && text.EndsWith(']')) sections[text[1..^1]] = current = new(StringComparer.OrdinalIgnoreCase);
            else if (current != null && text.Contains('=')) { var equal = text.IndexOf('='); current[text[..equal]] = text[(equal + 1)..]; }
        }
        var result = new List<EdsEntry>();
        foreach (var (name, values) in sections)
        {
            var match = Regex.Match(name, "^([0-9A-Fa-f]{4})(?:sub([0-9A-Fa-f]+))?$");
            if (!match.Success || !values.TryGetValue("DataType", out var typeText)) continue;
            var type = Convert.ToInt32(typeText, typeText.StartsWith("0x") ? 16 : 10);
            var size = type switch { 2 or 5 => 1, 3 or 6 => 2, 4 or 7 => 4, _ => 0 };
            if (size == 0 || values.GetValueOrDefault("AccessType") == "wo") continue;
            result.Add(new(ushort.Parse(match.Groups[1].Value, NumberStyles.HexNumber),
                match.Groups[2].Success ? byte.Parse(match.Groups[2].Value, NumberStyles.HexNumber) : (byte)0,
                values.GetValueOrDefault("ParameterName", name), type, size, values.GetValueOrDefault("AccessType", ""), values.GetValueOrDefault("DefaultValue")));
        }
        return result.OrderBy(e => e.Index).ThenBy(e => e.Sub).ToList();
    }

    private static async Task InventoryAsync(uint channel, int bitrate, int node, string directory, string edsFile)
    {
        var entries = ReadEds(edsFile);
        await using var session = new BenchSession(directory);
        await session.ConnectAsync(channel, bitrate);
        var observations = new List<ObjectObservation>();
        foreach (var entry in entries)
        {
            var reply = await session.ReadAsync(node, entry.Index, entry.Sub);
            var status = reply == null ? "silent_timeout" : reply.IsAbort ? "abort" : reply.DataLength != entry.Bytes ? "width_mismatch" : "ok";
            long? value = reply == null || reply.IsAbort ? null : entry.DataType is 2 or 3 or 4
                ? reply.DataLength switch { 1 => unchecked((sbyte)reply.Value), 2 => unchecked((short)reply.Value), _ => unchecked((int)reply.Value) }
                : reply.Value;
            observations.Add(new($"{entry.Index:X4}:{entry.Sub:X2}", entry.Name, true, entry.Bytes, entry.Default, status,
                reply?.DataLength, value, reply == null ? null : $"0x{reply.Value:X8}", reply == null ? null : $"0x{reply.Command:X2}"));
            if (status != "ok") Console.WriteLine($"{entry.Index:X4}:{entry.Sub:X2} {status}, expected={entry.Bytes}, actual={reply?.DataLength}");
        }
        foreach (var index in new ushort[] { 0x1008, 0x6061, 0x6084 })
        {
            var reply = await session.ReadAsync(node, index);
            observations.Add(new($"{index:X4}:00", "Undefined-object probe", false, null, null,
                reply == null ? "silent_timeout" : reply.IsAbort ? "abort" : "responds", reply?.DataLength,
                reply?.Value, reply == null ? null : $"0x{reply.Value:X8}", reply == null ? null : $"0x{reply.Command:X2}"));
        }
        var repeat = new List<object>();
        for (var i = 0; i < 2; i++)
        {
            var positionBefore = await session.ReadAsync(node, 0x6064);
            var missing = await session.ReadAsync(node, 0x1001, timeoutMs: 500);
            var positionAfter = await session.ReadAsync(node, 0x6064);
            repeat.Add(new { index = i, positionBefore, missing, positionAfter });
        }
        var frames = session.ReceivedFrames.ToArray();
        var pdo = new[] { (uint)(0x180 + node), (uint)(0x380 + node), (uint)(0x700 + node) }.Select(id =>
        {
            var selected = frames.Where(f => f.Id == id).ToArray();
            var intervals = selected.Zip(selected.Skip(1), (a, b) => b.TimestampMs - a.TimestampMs).ToArray();
            return new { id = $"{id:X3}", count = selected.Length, lengths = selected.Select(f => f.Data.Length).Distinct(),
                meanIntervalMs = intervals.Length == 0 ? 0 : intervals.Average(), samples = selected.Take(4).Select(f => Convert.ToHexString(f.Data)) };
        }).ToArray();
        var result = new { time = DateTimeOffset.Now, node, channel, bitrate, edsFile = Path.GetFullPath(edsFile),
            edsNumericObjectCount = entries.Count, observations, repeatedMandatoryObjectProbe = repeat, pdo };
        await File.WriteAllTextAsync(Path.Combine(directory, "inventory.json"), JsonSerializer.Serialize(result, JsonOptions));
        Console.WriteLine($"Inventory complete: {entries.Count} EDS numeric entries. Report: {directory}");
    }
}
