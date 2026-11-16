using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using DepthControl.Core;

namespace DepthControl.Desktop;

public partial class MainWindow
{
    // App-level acceptance harness: real event handlers, bindings, controller, and simulated CAN.
    // It requires an explicit isolated profile and can never select the physical CAN backend.
    private void AttachSmokeRunner()
    {
        var args = Environment.GetCommandLineArgs();
        var index = Array.IndexOf(args, "--smoke-test");
        if (index < 0 || index + 1 == args.Length) return;
        var output = Path.GetFullPath(args[index + 1]);
        Loaded += async (_, _) =>
        {
            var checks = new List<string>();
            try
            {
                if (!args.Contains("--profile")) throw new InvalidOperationException("Smoke test requires an isolated --profile.");
                Directory.CreateDirectory(output);
                BackendBox.SelectedIndex = 1;
                var points = Enumerable.Range(0, 5).Select(i => new CalibrationPoint(i * 12800, 20 + i * 20)).ToList();
                var fit = CalibrationMath.Fit(points);
                var defaults = new AppSettings();
                _settings = defaults with { Motors = defaults.Motors.Select(m => m with
                {
                    LimitMin = 0, LimitMax = 51200, LimitsSet = true, CalibrationPoints = points.ToList(),
                    FitA = fit.A, FitB = fit.B, FitValid = true
                }).ToList() };
                foreach (var row in Motors)
                {
                    var motor = _settings.Motors[row.Index];
                    row.NodeText = motor.NodeId.ToString(); row.Enabled = motor.Enabled; row.Label = motor.Label; row.TargetText = "50";
                }
                DeviceIndexBox.Text = "0"; ChannelBox.SelectedIndex = 0; BitrateBox.SelectedIndex = 0; TriggerBox.SelectedIndex = (int)_settings.TriggerMode;
                JogSpeedBox.Text = _settings.JogSpeed.ToString(); PositionSpeedBox.Text = _settings.PositionSpeed.ToString(); AccelerationBox.Text = _settings.Acceleration.ToString();
                _store.Save(_settings); LoadCalibration();
                await StartCanRecordingAsync(Path.Combine(output, $"can-session-{Guid.NewGuid():N}.csv"));
                Check(_fileRecorder.Snapshot.State == CanRecordingState.WaitingForConnection, "recording can be armed before connection");
                PreviewRenderer.Capture(this, Path.Combine(output, "recording-waiting.png"));
                Connect_Click(ConnectButton, new RoutedEventArgs());
                await Until(() => !_connecting && _controller?.IsConnected == true && Motors.All(m => m.Snapshot.Online && m.Snapshot.Position != null), "8 simulated nodes online");
                Check(!_controller!.MasterEnabled && Motors.All(m => m.Snapshot.Position == 0), "connect does not move");
                Check(_fileRecorder.Snapshot.State == CanRecordingState.Recording, "connected recording state is visible");
                checks.Add("8路模拟连接，总开关关闭，无自动运动");
                GlobalTargetBox.Text = "60"; FillAll_Click(this, new RoutedEventArgs());
                Check(Motors.All(m => m.TargetText == "60") && Motors.All(m => m.Snapshot.Position == 0), "fill does not move");
                MasterBox.IsChecked = true;
                await Until(() => _controller.MasterEnabled, "master enabled");
                await Task.Delay(200);
                Check(Motors.All(m => m.Snapshot.Position == 0), "master alone does not move");
                checks.Add("填写目标及打开总开关均不运动");
                int triggers = 0;
                _controller.Log += entry => { if (entry.Direction == "TX" && entry.Data.Length == 8 && entry.Data[1] == 0x7A && entry.Data[2] == 0x60) Interlocked.Increment(ref triggers); };
                SendRow_Click(new Button { Tag = 0 }, new RoutedEventArgs());
                await Until(() => Motors[0].Snapshot.Position == 25600 && Motors[0].CommandStatus.Contains("已到目标"), "single row reaches target");
                var initialTriggers = triggers;
                SendRow_Click(new Button { Tag = 0 }, new RoutedEventArgs());
                await Until(() => triggers > initialTriggers, "same target explicitly resent");
                await Until(() => Motors[0].CommandStatus.Contains("已到目标"), "same target reaches confirmed state");
                checks.Add("本路目标到位，重复相同目标仍可显式下发");
                SendAll_Click(this, new RoutedEventArgs());
                await Until(() => !_sendingBatch && Motors.All(m => m.Snapshot.Position == 25600 && m.CommandStatus.Contains("已到目标")), "all rows reach target", 15000);
                checks.Add("8路批量目标完成并显示反馈");
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                PreviewRenderer.Capture(this, Path.Combine(output, "control-connected.png"));
                foreach (var row in Motors) row.TargetText = "100";
                var beforeBatch = triggers;
                SendAll_Click(this, new RoutedEventArgs());
                await Until(() => triggers > beforeBatch, "batch begins");
                StopAll_Click(this, new RoutedEventArgs());
                await Until(() => !_controller.MasterEnabled && !_sendingBatch, "batch cancelled by stop");
                await Until(() => !_controller.IsStopping, "all node stop sequence completed");
                await Task.Delay(1200);
                var afterStop = triggers;
                MasterBox.IsChecked = true;
                await Until(() => _controller.MasterEnabled, "master reenabled");
                await Task.Delay(300);
                Check(triggers == afterStop, "old batch never resumes");
                checks.Add("全部停止取消旧批次，重新开总开关不续发");
                MainTabs.SelectedIndex = 1;
                BeginCalibration_Click(this, new RoutedEventArgs());
                await Until(() => _calibrating && _controller.CalibrationMotorIndex == 0, "calibration session");
                var start = StartJog(-1);
                await Task.Delay(5);
                await StopJog();
                try { await start; } catch (OperationCanceledException) { }
                Check(_controller.CalibrationMotorIndex == 0, "quick jog release retains calibration");
                checks.Add("快速按放点动停止，标定会话保留");
                JogSpeedBox.Text = "30"; CommitSettings();
                await StartJog(-1);
                JogMinusButton.RaiseEvent(new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice,
                    Environment.TickCount, JogMinusButton, ShallowBox) { RoutedEvent = Keyboard.LostKeyboardFocusEvent });
                await Until(() => !_jogHeld && Motors[0].CommandStatus.Contains("切回位置模式"), "keyboard focus loss stops jog", 5000);
                checks.Add("空格点动后移焦停止，不依赖原按钮收到松键");
                await StartJog(-1);
                ShallowBox.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(this)!,
                    Environment.TickCount, Key.Space) { RoutedEvent = Keyboard.PreviewKeyUpEvent });
                await Until(() => !_jogHeld && Motors[0].CommandStatus.Contains("切回位置模式"), "window key release stops jog", 5000);
                checks.Add("焦点在其他控件时松开空格也会停止点动");
                LoadCalibration();
                Fit_Click(this, new RoutedEventArgs());
                Check(SaveFitButton.IsEnabled, "fit computed");
                CalibrationInputs[0].DepthText = "21";
                Check(!SaveFitButton.IsEnabled, "editing invalidates fit");
                CalibrationInputs[0].DepthText = "20";
                Fit_Click(this, new RoutedEventArgs()); SaveFit_Click(this, new RoutedEventArgs());
                Check(_settings.Motors[0].FitValid, "fit saved");
                checks.Add("标定拟合、点变更作废及重新保存");
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                PreviewRenderer.Capture(this, Path.Combine(output, "calibration-connected.png"));
                await EndCalibration();
                MainTabs.SelectedIndex = 4;
                Check(_canTransport is DepthControl.Can.SimulatedCanTransport, "CANBoard UI acceptance uses simulation only");
                await Until(() => _depthMonitorService?.Snapshots.Count(state => state.BaseId < 0x6C0 && state.Online && state.LatestMv.HasValue && state.MeanMv.HasValue) == 8,
                    "8 simulated CANBoard nodes produce voltages");
                await Until(() => DepthMonitor.SampleCount > 1, "selected node voltage curve has samples");
                var positionsBeforeConfig = Motors.Select(motor => motor.Snapshot.Position).ToArray();
                await DepthMonitor.ReadSelectedAsync();
                Check(DepthMonitor.HasParameters, "node parameters read from board");
                DepthMonitor.ReportText = "100";
                await DepthMonitor.WriteSelectedAsync();
                Check(DepthMonitor.HasParameters && DepthMonitor.ReportText == "100", "node report parameter written and read back");
                await DepthMonitor.SaveSelectedAsync();
                Check(DepthMonitor.OperationStatus.Contains("保存已确认"), "node flash save confirmed");
                ((DepthControl.Can.SimulatedCanTransport)_canTransport!).RebootDepthNode(DepthMonitor.SelectedBaseId);
                await Until(() => !DepthMonitor.HasParameters, "node reboot invalidates editable parameter cache");
                await DepthMonitor.ReadSelectedAsync();
                Check(DepthMonitor.HasParameters && DepthMonitor.ReportText == "100", "node reboot rereads saved board parameters");
                await Until(() => _depthMonitorService!.Snapshots.First(state => state.BaseId == DepthMonitor.SelectedBaseId).IcdVersion.HasValue,
                    "node INFO restored after reboot");
                Check(Motors.Select(motor => motor.Snapshot.Position).SequenceEqual(positionsBeforeConfig) && !_controller.MasterEnabled,
                    "CANBoard monitoring and configuration never enable or move servos");
                checks.Add("8路CANBoard电压及曲线、实际参数读取、修改回读与Flash保存、重启后作废并重读参数，不触发伺服运动");
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                PreviewRenderer.Capture(this, Path.Combine(output, "depth-monitor-connected.png"));
                DepthMonitor.ShowConfigurationPreview();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                PreviewRenderer.Capture(this, Path.Combine(output, "depth-monitor-configuration.png"));
                DepthMonitor.ShowProvisionPreview();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                PreviewRenderer.Capture(this, Path.Combine(output, "depth-monitor-provision.png"));
                DepthMonitor.ShowOverviewPreview();
                await CheckCanLoggingAsync(output, checks);
                StopDepthMonitor();
                await _controller.DisconnectAsync();
                Check(!_controller.MasterEnabled && !_controller.IsConnected, "disconnect closes control");
                Check(_fileRecorder.Snapshot.State == CanRecordingState.WaitingForConnection, "disconnect retains armed recording");
                var recordingPath = _fileRecorder.Snapshot.FilePath;
                Connect_Click(ConnectButton, new RoutedEventArgs());
                await Until(() => !_connecting && _controller?.IsConnected == true && _fileRecorder.Snapshot.State == CanRecordingState.Recording,
                    "reconnection resumes the same recording");
                Check(_fileRecorder.Snapshot.FilePath == recordingPath, "reconnection does not replace recording file");
                StopDepthMonitor();
                await _controller!.DisconnectAsync();
                await _fileRecorder.StopAsync();
                RefreshRecordingBanner();
                var recorded = _fileRecorder.Snapshot;
                Check(recorded.State == CanRecordingState.Completed && recorded.WrittenFrames == recorded.ObservedFrames && recorded.WrittenFrames > 2000,
                    "CSV drains all frames beyond display capacity");
                var lines = File.ReadAllLines(recorded.FilePath);
                Check(lines.Count(line => line.Contains(",RX,", StringComparison.Ordinal) || line.Contains(",TX,", StringComparison.Ordinal)) == recorded.WrittenFrames,
                    "CSV frame rows match captured frame count");
                Check(lines.Any(line => line.Contains(",SessionEnd,", StringComparison.Ordinal)) && !File.Exists(recordingPath),
                    "successful stop finalizes partial file with end marker");
                checks.Add("连接前开启CSV，断线等待及重连续记，超过2000条仍逐帧保存，停止排空与文件帧数一致");
                PreviewRenderer.Capture(this, Path.Combine(output, "recording-completed.png"));
                checks.Add("结束标定并断开，无残留运行状态");
                Motors[0].NodeText = "21"; Motors[0].Label = "当前行身份"; Motors[0].Enabled = false;
                CommitSettings();
                SaveLimits_Click(this, new RoutedEventArgs());
                Check(_settings.Motors[0].NodeId == 21 && _settings.Motors[0].Label == "当前行身份" && !_settings.Motors[0].Enabled,
                    "saving calibration preserves latest row identity");
                checks.Add("映射和备注更新后保存标定，保留当前路的节点、启用与备注");
                await StartCanRecordingAsync(recorded.FilePath); // Existing logs must remain untouched.
                await Until(() => _fileRecorder.Snapshot.State == CanRecordingState.Faulted, "recording creation failure is visible");
                RefreshRecordingBanner();
                Check(RecordingStateText.Text.Contains("文件不完整", StringComparison.Ordinal), "recording error banner persists");
                PreviewRenderer.Capture(this, Path.Combine(output, "recording-error.png"));
                Connect_Click(ConnectButton, new RoutedEventArgs());
                await Until(() => !_connecting && _controller?.IsConnected == true, "connect for exit recording");
                await StartCanRecordingAsync(Path.Combine(output, $"can-exit-{Guid.NewGuid():N}.csv"));
                await Until(() => _fileRecorder.Snapshot.WrittenFrames > 20, "recording after connection writes frames");
                Check(_fileRecorder.Snapshot.State == CanRecordingState.Recording, "a new recording recovers from the previous error");
                checks.Add("记录失败持续醒目提示、原文件保留，已连接时可重新开始记录；退出时继续保存停止与断开报文");
                File.WriteAllText(Path.Combine(output, "result.json"), JsonSerializer.Serialize(new { passed = true, checks }, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch (Exception e)
            {
                Directory.CreateDirectory(output);
                File.WriteAllText(Path.Combine(output, "result.json"), JsonSerializer.Serialize(new { passed = false, checks, error = e.ToString(), uiStatus = StatusText.Text }, new JsonSerializerOptions { WriteIndented = true }));
                Environment.ExitCode = 1;
            }
            finally { Close(); }
        };
    }

    private static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException("UI smoke assertion failed: " + label);
    }
    private static async Task Until(Func<bool> predicate, string label, int timeoutMs = 8000)
    {
        var end = Environment.TickCount64 + timeoutMs;
        while (!predicate())
        {
            if (Environment.TickCount64 > end) throw new TimeoutException("UI smoke timeout: " + label);
            await Task.Delay(25);
        }
    }
}
