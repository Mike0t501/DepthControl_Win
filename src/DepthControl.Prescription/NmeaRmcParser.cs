using System.Globalization;
using System.Text;
using DepthControl.Core;

namespace DepthControl.Prescription;

/// <summary>One decoder per connection. Ignore unrelated sentences and stale fixes, but
/// surface invalid RMC sentences so the controller can enter hold mode immediately.</summary>
public sealed class NmeaRmcParser(bool allowSimulated = false)
{
    private const int MaxLength = 256;
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private readonly StringBuilder pending = new(MaxLength);
    private DateTimeOffset? lastUtc;

    public IReadOnlyList<GnssFix> Feed(ReadOnlySpan<byte> bytes)
    {
        List<GnssFix> fixes = [];
        foreach (byte value in bytes)
        {
            // A new '$' resynchronizes the stream even after a lost line terminator.
            if (value is (byte)'$' or (byte)'\r' or (byte)'\n' || pending.Length >= MaxLength)
            {
                if (pending.Length != 0 && Parse(pending.ToString(), out _) is { } fix)
                    fixes.Add(fix);
                pending.Clear();
            }
            if (value == '$' || pending.Length != 0)
                pending.Append((char)value);
        }
        return fixes;
    }

    public GnssFix? Parse(string sentence, out DateTimeOffset? utc)
    {
        utc = null;
        string raw = sentence.TrimEnd('\r', '\n');
        if (!raw.StartsWith("$GPRMC,", StringComparison.Ordinal) &&
            !raw.StartsWith("$GNRMC,", StringComparison.Ordinal)) return null;

        GnssFix Invalid(string message) => new(default, 0, null, false, raw, message);
        int star = raw.IndexOf('*');
        if (raw.Length > MaxLength || star < 0 || star != raw.Length - 3 ||
            !byte.TryParse(raw.AsSpan(star + 1), NumberStyles.AllowHexSpecifier, Invariant, out byte checksum) ||
            raw.Any(c => c is < ' ' or > '~') || Checksum(raw.AsSpan(1, star - 1)) != checksum)
            return Invalid("RMC 校验失败");

        var fields = raw[..star].Split(',');
        if (fields.Length < 10 || !TryUtc(fields[9], fields[1], out var timestamp))
            return Invalid("RMC 日期或时间无效");
        utc = timestamp;
        if (fields[2] is not ("A" or "D")) return Invalid("RMC 定位无效");
        if (fields.Length > 12 && (fields[12] is "N" or "M" or "E" || (!allowSimulated && fields[12] == "S")))
            return Invalid("RMC 模式不支持实时定位");
        if (!TryCoordinate(fields[3], fields[4], true, out double latitude) ||
            !TryCoordinate(fields[5], fields[6], false, out double longitude))
            return Invalid("RMC 经纬度无效");
        if (!TryNumber(fields[7], out double knots) || !double.IsFinite(knots * 1.852))
            return Invalid("RMC 对地速度无效");

        double? course = null;
        if (fields[8].Length != 0)
        {
            if (!TryNumber(fields[8], out double angle) || angle > 360)
                return Invalid("RMC 航迹角无效");
            course = angle == 360 ? 0 : angle;
        }

        // A GNSS may report GP and GN for the same fix. Neither duplicates nor older
        // coordinates may refresh the host's freshness timer.
        if (timestamp <= lastUtc) return null;
        lastUtc = timestamp;
        return new(new(longitude, latitude), knots * 1.852, course, true, raw);
    }

    private static bool TryCoordinate(string text, string hemisphere, bool latitude, out double coordinate)
    {
        coordinate = 0;
        int digits = latitude ? 2 : 3;
        if (latitude ? hemisphere is not ("N" or "S") : hemisphere is not ("E" or "W")) return false;
        if (text.Length < digits + 2 || (text.Length > digits + 2 && text[digits + 2] != '.') ||
            !int.TryParse(text.AsSpan(0, digits), NumberStyles.None, Invariant, out int degrees) ||
            !TryNumber(text.AsSpan(digits), out double minutes) || minutes >= 60) return false;
        coordinate = degrees + minutes / 60;
        if (coordinate > (latitude ? 90 : 180)) return false;
        if (hemisphere is "S" or "W") coordinate = -coordinate;
        return true;
    }

    private static bool TryNumber(ReadOnlySpan<char> value, out double result)
    {
        result = 0;
        return !value.IsEmpty && char.IsAsciiDigit(value[0]) && char.IsAsciiDigit(value[^1]) &&
            double.TryParse(value, NumberStyles.AllowDecimalPoint, Invariant, out result) &&
            double.IsFinite(result);
    }

    private static bool TryUtc(string date, string time, out DateTimeOffset utc)
    {
        utc = default;
        if (date.Length != 6 || time.Length < 6 || date.Any(c => !char.IsAsciiDigit(c)) ||
            (time.Length > 6 && (time.Length < 8 || time[6] != '.'))) return false;
        // Use an explicit NMEA epoch instead of the host's two-digit year setting.
        string century = date[4] >= '8' ? "19" : "20";
        return DateTimeOffset.TryParseExact(date[..4] + century + date[4..] + time,
            time.Length == 6 ? "ddMMyyyyHHmmss" : "ddMMyyyyHHmmss.FFFFFFF",
            Invariant, DateTimeStyles.AssumeUniversal, out utc);
    }

    internal static byte Checksum(ReadOnlySpan<char> body)
    {
        byte checksum = 0;
        foreach (char c in body) checksum ^= (byte)c;
        return checksum;
    }
}
