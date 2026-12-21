using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using DepthControl.Core;
using Microsoft.Win32;

namespace DepthControl.Desktop;

public partial class MainWindow
{
    private readonly CanFileRecorder _fileRecorder = new();
    private readonly CanTrafficStatistics _trafficStatistics = new();
    private readonly ObservableCollection<CanTrafficRow> _trafficRows = [];
    private readonly Dictionary<(uint, bool, bool), CanTrafficRow> _trafficRowById = [];
    private ICanTrafficSource? _trafficSource;
    private bool _loggingReady, _recordingCommandPending;

    private void InitializeCanLogging()
    {
        TrafficGrid.ItemsSource = _trafficRows;
        var view = CollectionViewSource.GetDefaultView(_trafficRows);
        view.SortDescriptions.Add(new(nameof(CanTrafficRow.Id), ListSortDirection.Ascending));
        if (view is ICollectionViewLiveShaping { CanChangeLiveSorting: true } live) live.IsLiveSorting = true;
        view.Filter = item =>
        {
            var filter = TrafficFilterBox.Text.Trim();
            if (filter.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) filter = filter[2..];
            return filter.Length == 0 || item is CanTrafficRow row &&
                uint.TryParse(filter, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var id) && row.Id == id;
        };
        _loggingReady = true;
        RefreshRecordingBanner();
    }

    private void AttachTrafficSource(ICanTransport transport)
    {
        DetachTrafficSource();
        _trafficSource = (ICanTrafficSource)transport;
        _trafficSource.TrafficObserved += OnTrafficObserved;
    }

    private void DetachTrafficSource()
    {
        if (_trafficSource != null) _trafficSource.TrafficObserved -= OnTrafficObserved;
        _trafficSource = null;
    }

    // Called on CAN threads: no file I/O, UI dispatch, or waits here.
    private void OnTrafficObserved(CanTrafficEntry entry)
    {
        _fileRecorder.Observe(entry);
        _trafficStatistics.Observe(entry);
        var prefix = $"{entry.Time.ToLocalTime():yyyy-MM-dd HH:mm:ss.fff} {entry.Kind,-12}";
        if (entry.Frame is { } frame)
        {
            var bytes = frame.Remote ? "" : Convert.ToHexString(frame.Data);
            EnqueueDisplayLog($"{prefix} 0x{frame.Id.ToString(frame.Extended ? "X8" : "X3")} {(frame.Extended ? "EXT" : "STD")} {(frame.Remote ? "RTR" : "DATA")} [{frame.Data.Length}] {bytes} {entry.Message}");
        }
        else EnqueueDisplayLog($"{prefix} {entry.Backend} CAN{entry.Options.Channel + 1} {entry.Message}");
    }

    private void EnqueueDisplayLog(string text)
    {
        _pendingLogs.Enqueue(text);
        // Display is intentionally bounded; the independent recorder never uses this queue.
        while (_pendingLogs.Count > 2000) _pendingLogs.TryDequeue(out _);
    }

    private void QueueBusinessLog(CanLogEntry entry)
    {
        // Raw frames are observed once at the transport, shared by both device services.
        if (entry.Direction is "TX" or "RX") return;
        EnqueueDisplayLog($"{entry.Time:yyyy-MM-dd HH:mm:ss.fff} {entry.Direction} {entry.Message}");
    }

    private async void Record_Click(object sender, RoutedEventArgs e)
    {
        if (_recordingCommandPending) return;
        _recordingCommandPending = true;
        try
        {
            await Run(async () =>
            {
                if (_fileRecorder.Snapshot.State is CanRecordingState.Recording or CanRecordingState.WaitingForConnection)
                {
                    var stop = StopRecordingAsync();
                    RefreshRecordingBanner();
                    await stop;
                    return;
                }
                var directory = Path.Combine(_store.DirectoryPath, "logs");
                Directory.CreateDirectory(directory);
                var dialog = new SaveFileDialog
                {
                    Title = "开始完整 CAN 文件记录", Filter = "CAN 数据记录 CSV|*.csv",
                    InitialDirectory = directory, FileName = $"depth_can_{DateTime.Now:yyyyMMdd_HHmmss_fff}.csv",
                    AddExtension = true, DefaultExt = ".csv"
                };
                if (dialog.ShowDialog(this) == true) await StartCanRecordingAsync(dialog.FileName);
            });
        }
        finally { _recordingCommandPending = false; RefreshRecordingBanner(); }
    }

    private async Task StartCanRecordingAsync(string path)
    {
        await StopRecordingAsync();
        _fileRecorder.Start(path);
        _rxRecordingError = null;
        Volatile.Write(ref _rxRecorder, new DepthControl.Prescription.PrescriptionRunRecorder(path));
        RefreshRecordingBanner();
    }

    private void RefreshRecordingBanner()
    {
        if (!_loggingReady) return;
        var state = _fileRecorder.Snapshot;
        var (text, foreground, background) = state.State switch
        {
            CanRecordingState.Recording => ("● 正在记录", "#116B57", "#E1F4E9"),
            CanRecordingState.WaitingForConnection => ("● 记录已开启，等待 CAN 连接", "#8A5700", "#FFF2CD"),
            CanRecordingState.Stopping => ("● 正在完成保存", "#285D90", "#E5EFFA"),
            CanRecordingState.Faulted => ("● 记录中断，文件不完整", "#A82323", "#FCE9E7"),
            _ => ("● 未开启文件记录", "#A82323", "#FCE9E7")
        };
        if ((_rxRecorder?.Error ?? _rxRecordingError) is not null)
        {
            text += " · 处方记录不完整";
            foreground = "#A82323";
            background = "#FCE9E7";
        }
        RecordingStateText.Text = text;
        RecordingStateText.Foreground = (Brush)new BrushConverter().ConvertFromString(foreground)!;
        RecordingBanner.BorderBrush = RecordingStateText.Foreground;
        RecordingBanner.Background = (Brush)new BrushConverter().ConvertFromString(background)!;
        var elapsed = state.Elapsed;
        var duration = $"{(long)elapsed.TotalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}";
        RecordingDetailsText.Text = state.State switch
        {
            CanRecordingState.Idle => "实验前请点击“开始文件记录”，确认此处显示“正在记录”。",
            CanRecordingState.Completed => $"上次已保存 {state.WrittenFrames:N0} 帧 · {duration}。下次实验请重新开启文件记录。",
            CanRecordingState.Faulted => state.Error,
            _ => $"已写入 {state.WrittenFrames:N0} / 已采集 {state.ObservedFrames:N0} 帧 · {duration} · 清空显示不影响文件记录"
        };
        RecordingPathText.Text = string.IsNullOrEmpty(state.FilePath) ? "" : $"文件：{state.FilePath}";
        if ((_rxRecorder?.Error ?? _rxRecordingError) is string error) RecordingDetailsText.Text = error;
        RecordButton.Content = state.State switch
        {
            CanRecordingState.Recording or CanRecordingState.WaitingForConnection => "停止文件记录",
            CanRecordingState.Stopping => "正在保存…",
            _ => "开始文件记录"
        };
        RecordButton.IsEnabled = !_recordingCommandPending && !_closing && state.State != CanRecordingState.Stopping;
    }

    private void RefreshLogView()
    {
        if (!_loggingReady || MainTabs.SelectedIndex != 3) return;
        var statistics = LogModeBox.SelectedIndex == 1;
        LogBox.Visibility = statistics ? Visibility.Collapsed : Visibility.Visible;
        TrafficGrid.Visibility = statistics ? Visibility.Visible : Visibility.Collapsed;
        TrafficFilterPanel.Visibility = statistics ? Visibility.Visible : Visibility.Collapsed;
        LogHelpText.Text = statistics
            ? "本次连接累计；间隔与Hz按RX计算，最新数据优先显示RX。重置统计、筛选均不影响CSV；重连重新计数。"
            : "逐条显示最近2000条；完整CSV请使用顶部文件记录。清空显示不影响文件记录。";
        if (!statistics) { LogBox.Text = string.Join(Environment.NewLine, _logs); LogBox.ScrollToEnd(); return; }
        var snapshots = _trafficStatistics.Snapshot();
        var keys = snapshots.Select(s => (s.Id, s.Extended, s.Remote)).ToHashSet();
        foreach (var key in _trafficRowById.Keys.Where(k => !keys.Contains(k)).ToArray())
        {
            _trafficRows.Remove(_trafficRowById[key]);
            _trafficRowById.Remove(key);
        }
        foreach (var snapshot in snapshots)
        {
            var key = (snapshot.Id, snapshot.Extended, snapshot.Remote);
            if (!_trafficRowById.TryGetValue(key, out var row))
            {
                row = new CanTrafficRow(snapshot);
                _trafficRowById.Add(key, row);
                _trafficRows.Add(row);
            }
            else row.Update(snapshot);
        }
    }

    private void LogMode_Changed(object sender, SelectionChangedEventArgs e) { if (_loggingReady) FlushLogs(); }
    private void TrafficFilter_Changed(object sender, TextChangedEventArgs e)
    {
        if (_loggingReady) CollectionViewSource.GetDefaultView(_trafficRows).Refresh();
    }
    private void ResetStatistics_Click(object sender, RoutedEventArgs e) { _trafficStatistics.Reset(); RefreshLogView(); }
}

public sealed class CanTrafficRow(CanTrafficSummary summary) : NotifyModel
{
    private CanTrafficSummary _summary = summary;
    public uint Id => _summary.Id;
    public string IdText => "0x" + Id.ToString(_summary.Extended ? "X8" : "X3");
    public string FrameType => $"{(_summary.Extended ? "扩展" : "标准")}/{(_summary.Remote ? "远程" : "数据")}";
    public string NodeLabel => _summary.NodeLabel;
    public long RxCount => _summary.RxCount;
    public long TxCount => _summary.TxCount;
    public string LastRxText => _summary.LastRxTime?.ToLocalTime().ToString("HH:mm:ss.fff") ?? "—";
    public double? LastRxIntervalMs => _summary.LastRxIntervalMs;
    public string IntervalText => LastRxIntervalMs?.ToString("F3") ?? "—";
    public double RxRateHz => _summary.RxRateHz;
    public int Dlc => _summary.Dlc;
    public string DataHex => _summary.DataHex;
    public void Update(CanTrafficSummary snapshot)
    {
        _summary = snapshot;
        foreach (var name in new[] { nameof(NodeLabel), nameof(RxCount), nameof(TxCount), nameof(LastRxText),
            nameof(LastRxIntervalMs), nameof(IntervalText), nameof(RxRateHz), nameof(Dlc), nameof(DataHex) }) Notify(name);
    }
}
