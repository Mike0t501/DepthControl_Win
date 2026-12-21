using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using DepthControl.Core;

namespace DepthControl.Prescription;

/// <summary>Replays either "&lt;relative milliseconds&gt; TAB &lt;RMC&gt;" or plain NMEA at 1×.</summary>
public sealed class ReplayGnssSource(string path) : IGnssSource
{
    public GnssSourceKind Kind => GnssSourceKind.Replay;

    public async IAsyncEnumerable<GnssFix> ReadAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var decoder = new NmeaRmcParser(allowSimulated: true);
        long? firstRecordedMs = null;
        DateTimeOffset? firstUtc = null;
        bool? stamped = null;
        long clock = 0, previousMs = 0;
        int number = 0;
        await foreach (string line in File.ReadLinesAsync(path, cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            number++;
            int tab = line.IndexOf('\t');
            string sentence = line[(tab + 1)..];
            if (decoder.Parse(sentence, out var utc) is not { } fix) continue;

            bool hasTimestamp = tab >= 0;
            if (stamped is null)
            {
                stamped = hasTimestamp;
                clock = Stopwatch.GetTimestamp();
            }
            if (stamped != hasTimestamp)
                throw new InvalidDataException($"回放文件第 {number} 行混用了两种时间格式。");

            long dueMs = previousMs;
            if (hasTimestamp)
            {
                if (!long.TryParse(line.AsSpan(0, tab), NumberStyles.None, CultureInfo.InvariantCulture, out long recorded))
                    throw new InvalidDataException($"回放文件第 {number} 行的相对毫秒数无效。");
                firstRecordedMs ??= recorded;
                dueMs = recorded - firstRecordedMs.Value;
                if (dueMs < previousMs)
                    throw new InvalidDataException($"回放文件第 {number} 行的接收时间倒退。");
            }
            else if (utc.HasValue)
            {
                firstUtc ??= utc.Value;
                // Malformed fixes without a usable timestamp are reported immediately.
                dueMs = Math.Max(previousMs, (long)(utc.Value - firstUtc.Value).TotalMilliseconds);
            }
            previousMs = dueMs;
            // Schedule against one monotonic clock; file reads and UI work must not
            // accumulate into a timing error over the course of a long run.
            long remaining;
            while ((remaining = dueMs - (long)Stopwatch.GetElapsedTime(clock).TotalMilliseconds) > 0)
                await Task.Delay((int)Math.Min(remaining, int.MaxValue), cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            yield return fix;
        }

        if (stamped is null) throw new InvalidDataException("回放文件中未找到 GPRMC 或 GNRMC 语句。");
    }
}
