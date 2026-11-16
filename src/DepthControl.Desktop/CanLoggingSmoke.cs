using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Data;
using System.Windows.Threading;
using DepthControl.Core;

namespace DepthControl.Desktop;

public partial class MainWindow
{
    private async Task CheckCanLoggingAsync(string output, List<string> checks)
    {
        // Unknown synthetic IDs exercise recording capacity without issuing motor commands.
        for (var i = 0; i < 2105; i++)
            await _canTransport!.SendAsync(new CanFrame(0x555, [(byte)i, (byte)(i >> 8), 0xAA]));
        await _canTransport!.SendAsync(new CanFrame(0x1234567, [0, 1, 2], Extended: true));
        await _canTransport.SendAsync(new CanFrame(0x555, new byte[4], Remote: true));
        MainTabs.SelectedIndex = 3;
        LogModeBox.SelectedIndex = 1;
        FlushLogs();
        Check(TrafficGrid.Visibility == Visibility.Visible && _trafficRows.Any(row => row.Id == 0x555 && row.TxCount == 2105),
            "statistics show complete CAN ID counts");
        Check(_trafficRows.Any(row => row.RxCount > 0 && row.NodeLabel.Contains("CANBoard", StringComparison.Ordinal)),
            "statistics show received voltage node frames");
        var view = CollectionViewSource.GetDefaultView(_trafficRows);
        view.SortDescriptions.Clear();
        view.SortDescriptions.Add(new SortDescription(nameof(CanTrafficRow.RxCount), ListSortDirection.Descending));
        RefreshLogView();
        TrafficFilterBox.Text = "0x555";
        Check(view.Cast<CanTrafficRow>().All(row => row.Id == 0x555) && view.Cast<object>().Count() == 2,
            "CAN ID filtering retains separate RTR row");
        TrafficFilterBox.Text = "";
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        PreviewRenderer.Capture(this, Path.Combine(output, "log-statistics-recording.png"));
        var size = (Width, Height);
        Width = 1100; Height = 740;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        PreviewRenderer.Capture(this, Path.Combine(output, "log-statistics-minimum.png"));
        Width = size.Width; Height = size.Height;
        LogModeBox.SelectedIndex = 0;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        FlushLogs();
        PreviewRenderer.Capture(this, Path.Combine(output, "log-raw-recording.png"));
        var before = _fileRecorder.Snapshot.ObservedFrames;
        ClearLog_Click(this, new RoutedEventArgs());
        ResetStatistics_Click(this, new RoutedEventArgs());
        Check(_logs.Count == 0 && !_trafficStatistics.Snapshot().Any(row => row.Id == 0x555), "display and statistics clear independently");
        Check(_fileRecorder.Snapshot.ObservedFrames >= before && before > 2000 && _fileRecorder.Snapshot.State == CanRecordingState.Recording,
            "clearing display and statistics never truncates recording");
        checks.Add("逐条/统计切换、CAN ID筛选与远程帧分行、排序、独立清空及最小窗口状态栏");
    }
}
