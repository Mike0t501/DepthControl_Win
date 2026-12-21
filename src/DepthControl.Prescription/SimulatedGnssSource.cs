using System.Globalization;
using System.Runtime.CompilerServices;
using DepthControl.Core;

namespace DepthControl.Prescription;

/// <summary>Straight field-scale track. A return leg reverses the course, not just the coordinates.</summary>
public sealed class SimulatedGnssSource(GeoPoint start, GeoPoint end, double speedKmh, int intervalMs, bool repeat)
    : IGnssSource
{
    public GnssSourceKind Kind => GnssSourceKind.Simulation;

    public async IAsyncEnumerable<GnssFix> ReadAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var fixes = Generate(cancellationToken).GetEnumerator();
        if (!fixes.MoveNext()) yield break;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(intervalMs));
        yield return fixes.Current;
        while (fixes.MoveNext() && await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            yield return fixes.Current;
    }

    /// <summary>The same stamped trajectory without wall-clock waits for offline verification.
    /// A repeating route is unbounded, so callers must limit it or supply a cancellation token.</summary>
    public IEnumerable<GnssFix> Generate(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!InRange(start) || !InRange(end)) throw new ArgumentException("模拟轨迹起终点经纬度无效。");
        if (!double.IsFinite(speedKmh) || speedKmh <= 0 || intervalMs <= 0)
            throw new ArgumentException("模拟速度和定位间隔均须大于零。");

        // Local WGS84 east/north distances at the track midpoint.
        const double radians = Math.PI / 180, radius = 6378137, eccentricitySquared = 0.00669437999014;
        double lat = (start.Latitude + end.Latitude) * 0.5 * radians;
        double w = Math.Sqrt(1 - eccentricitySquared * Math.Pow(Math.Sin(lat), 2));
        double dLon = Math.IEEERemainder(end.Longitude - start.Longitude, 360);
        double dLat = end.Latitude - start.Latitude;
        double east = radius / w * Math.Cos(lat) * dLon * radians;
        double north = radius * (1 - eccentricitySquared) / (w * w * w) * dLat * radians;
        double distance = Math.Sqrt(east * east + north * north);
        if (distance < 0.001) throw new ArgumentException("模拟轨迹起点和终点不能重合。");
        double forward = (Math.Atan2(east, north) / radians + 360) % 360;
        double fractionPerStep = speedKmh / 3.6 * (intervalMs / 1000.0) / distance;
        bool returning = false;
        long step = 0;
        var utc = DateTimeOffset.UtcNow;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            double fraction = step == 0 ? 0 : Math.Min(1, step * fractionPerStep);
            double along = returning ? 1 - fraction : fraction;
            var point = along switch
            {
                0 => start,
                1 => end,
                _ => new GeoPoint(Math.IEEERemainder(start.Longitude + dLon * along, 360), start.Latitude + dLat * along)
            };
            double course = returning ? (forward + 180) % 360 : forward;
            yield return new(point, speedKmh, course, true, ToRmc(utc, point, course));
            if (fraction >= 1)
            {
                if (!repeat) yield break;
                returning = !returning;
                step = 0;
            }
            step++;
            utc = utc.AddMilliseconds(intervalMs);
        }
    }

    private static bool InRange(GeoPoint point) =>
        point.Latitude is >= -90 and <= 90 && point.Longitude is >= -180 and <= 180;

    private string ToRmc(DateTimeOffset utc, GeoPoint point, double course)
    {
        static string Coordinate(double value, bool latitude)
        {
            double totalMinutes = Math.Round(Math.Abs(value) * 60, 7);
            int degrees = (int)(totalMinutes / 60);
            string hemisphere = latitude ? (value >= 0 ? "N" : "S") : (value >= 0 ? "E" : "W");
            return degrees.ToString(latitude ? "00" : "000", CultureInfo.InvariantCulture)
                + (totalMinutes - degrees * 60).ToString("00.0000000", CultureInfo.InvariantCulture) + "," + hemisphere;
        }

        string body = FormattableString.Invariant(
            $"GNRMC,{utc:HHmmss.fff},A,{Coordinate(point.Latitude, true)},{Coordinate(point.Longitude, false)},{speedKmh / 1.852:0.################},{course:F5},{utc:ddMMyy},,,S");
        return $"${body}*{NmeaRmcParser.Checksum(body):X2}";
    }
}
