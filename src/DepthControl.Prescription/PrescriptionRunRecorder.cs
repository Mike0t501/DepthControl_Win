using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Threading.Channels;
using DepthControl.Core;

namespace DepthControl.Prescription;

/// <summary>Sidecars for one CAN recording. The control callbacks never wait for disk I/O.</summary>
public sealed class PrescriptionRunRecorder(string canCsvPath) : IAsyncDisposable
{
    private sealed record Run(long Id, GnssSourceKind Source, string Map, string LayerVersion, PrescriptionOptions? Options,
        string SourceCrs, MapPoint Correction, bool NeedsFieldCheck);
    private sealed record Entry(Run Run, string Event, long Ticks, DateTimeOffset Utc,
        PrescriptionObservation? Sample = null, PrescriptionDispatch? Dispatch = null, ServoSnapshot? Feedback = null);

    private readonly object gate = new();
    private readonly Channel<Entry> queue = Channel.CreateBounded<Entry>(new BoundedChannelOptions(8192)
    {
        SingleReader = true,
        FullMode = BoundedChannelFullMode.Wait
    });
    private Task? worker;
    private Run? current;
    private bool closed;
    private string? error;
    public string? Error => Volatile.Read(ref error);

    public void Observe(long runId, GnssSourceKind source, string mapName, PrescriptionObservation sample,
        string layerVersion = "", PrescriptionOptions? options = null, string sourceCrs = "",
        MapPoint correction = default, bool needsFieldCheck = false)
    {
        lock (gate)
        {
            if (closed) return;
            if (current?.Id != runId) current = new(runId, source, mapName, layerVersion, options, sourceCrs, correction, needsFieldCheck);
            worker ??= Task.Run(() => WriteAsync(sample.ReceivedTicks));
            Enqueue(new(current, "observe", sample.ReceivedTicks, DateTimeOffset.UtcNow, sample));
        }
    }

    public void Sent(long runId, PrescriptionDispatch command)
    {
        lock (gate)
        {
            if (closed || current?.Id != runId) return;
            Enqueue(new(current, "sent", command.CompletedTicks, DateTimeOffset.UtcNow, command.Sample, command));
        }
    }

    public void Feedback(long runId, ServoSnapshot state)
    {
        lock (gate)
        {
            if (closed || current?.Id != runId) return;
            Enqueue(new(current, "feedback", Stopwatch.GetTimestamp(), DateTimeOffset.UtcNow, Feedback: state));
        }
    }

    private void Enqueue(Entry entry)
    {
        if (!queue.Writer.TryWrite(entry)) Close("处方记录队列已满，记录不完整。");
    }

    private void Close(string? failure = null)
    {
        if (failure != null) Volatile.Write(ref error, failure);
        closed = true;
        queue.Writer.TryComplete();
    }

    public ValueTask DisposeAsync()
    {
        lock (gate)
        {
            Close();
            return new(worker ?? Task.CompletedTask);
        }
    }

    private async Task WriteAsync(long origin)
    {
        try
        {
            string path = Path.GetFullPath(canCsvPath);
            string csv = Path.ChangeExtension(path, "prescription.csv");
            string nmea = Path.ChangeExtension(path, "nmea");
            string tempCsv = Path.ChangeExtension(csv, "partial.csv");
            string tempNmea = Path.ChangeExtension(nmea, "partial.nmea");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            foreach (string target in new[] { csv, nmea, tempCsv, tempNmea })
                if (File.Exists(target)) throw new IOException($"记录文件已存在：{target}");

            await using (var log = Open(tempCsv, bom: true))
            await using (var raw = Open(tempNmea, bom: false))
            {
                await log.WriteLineAsync("event,run_id,utc,event_ms,source,map,fix_ms,valid,longitude,latitude,speed_kmh,course_deg," +
                    "antenna_east_m,antenna_north_m,row_east_m,row_north_m,ahead_east_m,ahead_north_m,decision,zone_status," +
                    "zone_id,target_depth_mm,target_pulse,started_ms,completed_ms,node_id,online,position,feedback_depth_mm," +
                    "status_word,position_tick_ms,message,layer_version,forward_m,right_m,lag_s,min_speed_kmh,timeout_ms,stable_fixes," +
                    "source_crs,correction_east_m,correction_north_m,needs_field_check").ConfigureAwait(false);
                long lastFlush = Stopwatch.GetTimestamp();
                await foreach (var item in queue.Reader.ReadAllAsync().ConfigureAwait(false))
                {
                    await log.WriteLineAsync(FormatRow(item, origin)).ConfigureAwait(false);
                    if (item.Dispatch == null && item.Sample?.Fix.Raw is { Length: > 0 } sentence)
                    {
                        long ms = Elapsed(origin, item.Ticks);
                        await raw.WriteLineAsync(FormattableString.Invariant($"{ms}\t{sentence.TrimEnd('\r', '\n')}"))
                            .ConfigureAwait(false);
                    }
                    if (Stopwatch.GetElapsedTime(lastFlush).TotalSeconds >= 1)
                    {
                        await log.FlushAsync().ConfigureAwait(false);
                        await raw.FlushAsync().ConfigureAwait(false);
                        lastFlush = Stopwatch.GetTimestamp();
                    }
                }
            }
            if (Error != null) return;
            File.Move(tempNmea, nmea);
            File.Move(tempCsv, csv);
        }
        catch (Exception ex)
        {
            lock (gate) Close("处方记录写入失败：" + ex.Message);
        }
    }

    private static StreamWriter Open(string path, bool bom) =>
        new(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 16384,
            FileOptions.Asynchronous | FileOptions.SequentialScan), new UTF8Encoding(bom));

    private static long Elapsed(long origin, long ticks) => (long)Stopwatch.GetElapsedTime(origin, ticks).TotalMilliseconds;

    private static string FormatRow(Entry entry, long origin)
    {
        var sample = entry.Sample;
        var fix = sample?.Fix;
        var pos = fix is { Valid: true } ? fix : null;
        var decision = sample?.Decision;
        var command = entry.Dispatch;
        var feedback = entry.Feedback;
        var options = entry.Run.Options;
        long? Time(long? ticks) => ticks.HasValue ? Elapsed(origin, ticks.Value) : null;
        object?[] fields =
        [
            entry.Event, entry.Run.Id, entry.Utc.ToString("O", CultureInfo.InvariantCulture), Time(entry.Ticks),
            entry.Run.Source, entry.Run.Map, Time(sample?.ReceivedTicks), fix?.Valid, pos?.Position.Longitude,
            pos?.Position.Latitude, pos?.SpeedKmh, pos?.CourseDeg, decision?.Antenna?.East, decision?.Antenna?.North,
            decision?.Points?.Current.East, decision?.Points?.Current.North, decision?.Points?.Ahead.East,
            decision?.Points?.Ahead.North, decision?.State, decision?.Zone?.Status, decision?.Zone?.ZoneId,
            decision?.Zone?.DepthMm, decision?.Pulse, Time(command?.StartedTicks), Time(command?.CompletedTicks),
            feedback?.NodeId, feedback?.Online, feedback?.Position, feedback?.DepthMm, feedback?.StatusWord,
            feedback?.PositionAtMs, decision?.Message ?? feedback?.CommandStatus, entry.Run.LayerVersion,
            options?.Row.ForwardM, options?.Row.RightM, options?.LagSeconds, options?.MinSpeedKmh,
            options?.FixTimeoutMs, options?.StableFixes, entry.Run.SourceCrs, entry.Run.Correction.East,
            entry.Run.Correction.North, entry.Run.NeedsFieldCheck
        ];
        return string.Join(',', fields.Select(CsvField));
    }

    private static string CsvField(object? value)
    {
        string field = Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
        return field.IndexOfAny([',', '"', '\r', '\n']) < 0 ? field : "\"" + field.Replace("\"", "\"\"") + "\"";
    }
}
