using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using DepthControl.Core;
using DepthControl.Prescription;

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
                Check(MainTabs.Items.Count == 6 && MainTabs.SelectedIndex == 0 &&
                    ReferenceEquals(MainTabs.SelectedItem, DepthDashboardTab) && Equals(DepthDashboardTab.Header, "播深控制与监测"),
                    "the combined depth dashboard opens as the first tab");
                BackendBox.SelectedIndex = 1;
                var points = Enumerable.Range(0, 5).Select(i => new CalibrationPoint(i * 12800, 20 + i * 20)).ToList();
                var fit = CalibrationMath.Fit(points);
                var defaults = new AppSettings();
                _settings = defaults with { Motors = defaults.Motors.Select(m => m with
                {
                    Enabled = true, LimitMin = 0, LimitMax = 51200, LimitsSet = true, CalibrationPoints = points.ToList(),
                    FitA = fit.A, FitB = fit.B, FitValid = true
                }).ToList() };
                foreach (var row in Motors)
                {
                    var motor = _settings.Motors[row.Index];
                    row.NodeText = motor.NodeId.ToString(); row.Enabled = motor.Enabled; row.Label = motor.Label; row.TargetText = "50";
                }
                DeviceIndexBox.Text = "0"; ChannelBox.SelectedIndex = 0; BitrateBox.SelectedIndex = 0; TriggerBox.SelectedIndex = (int)_settings.TriggerMode;
                JogSpeedBox.Text = _settings.JogSpeed.ToString(); PositionSpeedBox.Text = _settings.PositionSpeed.ToString(); AccelerationBox.Text = _settings.Acceleration.ToString();
                _store.Save(_settings); BindDepthMotor(); LoadCalibration();
                await StartCanRecordingAsync(Path.Combine(output, $"can-session-{Guid.NewGuid():N}.csv"));
                Check(_fileRecorder.Snapshot.State == CanRecordingState.WaitingForConnection, "recording can be armed before connection");
                PreviewRenderer.Capture(this, Path.Combine(output, "recording-waiting.png"));
                Connect_Click(ConnectButton, new RoutedEventArgs());
                await Until(() => !_connecting && _controller?.IsConnected == true && DepthMotor is { HasFreshFeedback: true }, "servo node 11 reports position");
                Check(DepthMotor == Motors[0] && _controller!.Snapshots.Single().NodeId == 11 && Motors.Skip(1).All(m => !m.Enabled && m.Snapshot.Position is null),
                    "legacy enabled rows are hidden and disabled");
                var servoTransport = (DepthControl.Can.SimulatedCanTransport)_canTransport!;
                var nmtFrames = servoTransport.SentFrames.Where(frame => frame.Id == 0).ToArray();
                Check(nmtFrames.Length > 0 && nmtFrames.All(frame => frame.Data.SequenceEqual(new byte[] { 1, 11 })),
                    "NMT only starts servo node 11");
                Check(!_controller!.MasterEnabled && DepthMotor!.Snapshot.Position == 0, "connect does not move");
                Check(_fileRecorder.Snapshot.State == CanRecordingState.Recording, "connected recording state is visible");
                checks.Add("旧配置中的其他伺服停用，深度控制仅使用节点 11，连接无自动运动");
                var mapIndex = Array.IndexOf(args, "--depth-map");
                if (mapIndex >= 0)
                {
                    await CheckArcGisDepthMapAsync(Path.GetFullPath(args[mapIndex + 1]), output, checks);
                    File.WriteAllText(Path.Combine(output, "result.json"), JsonSerializer.Serialize(
                        new { passed = true, checks }, new JsonSerializerOptions { WriteIndented = true }));
                    return;
                }
                DepthTargetBox.Text = "60";
                Check(DepthMotor!.TargetText == "60" && DepthMotor.Snapshot.Position == 0, "editing target does not move");
                MasterBox.IsChecked = true;
                await Until(() => _controller.MasterEnabled, "master enabled");
                await Task.Delay(200);
                Check(DepthMotor.Snapshot.Position == 0, "master alone does not move");
                checks.Add("填写目标及打开总开关均不运动");
                int triggers = 0;
                _controller.Log += entry => { if (entry.Direction == "TX" && entry.Data.Length == 8 && entry.Data[1] == 0x7A && entry.Data[2] == 0x60) Interlocked.Increment(ref triggers); };
                SendRow_Click(SendDepthButton, new RoutedEventArgs());
                await Until(() => Motors[0].Snapshot.Position == 25600 && Motors[0].CommandStatus.Contains("已到目标"), "single row reaches target");
                var initialTriggers = triggers;
                SendRow_Click(SendDepthButton, new RoutedEventArgs());
                await Until(() => triggers > initialTriggers, "same target explicitly resent");
                await Until(() => Motors[0].CommandStatus.Contains("已到目标"), "same target reaches confirmed state");
                checks.Add("本路目标到位，重复相同目标仍可显式下发");
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                PreviewRenderer.Capture(this, Path.Combine(output, "control-connected.png"));
                DepthMotor.TargetText = "100";
                var beforeMove = triggers;
                SendRow_Click(SendDepthButton, new RoutedEventArgs());
                await Until(() => triggers > beforeMove, "movement begins");
                StopAll_Click(this, new RoutedEventArgs());
                await Until(() => !_controller.MasterEnabled && !_sendingDepthTarget, "movement cancelled by stop");
                await Until(() => !_controller.IsStopping, "servo stop sequence completed");
                await Task.Delay(1200);
                var afterStop = triggers;
                MasterBox.IsChecked = true;
                await Until(() => _controller.MasterEnabled, "master reenabled");
                await Task.Delay(300);
                Check(triggers == afterStop, "old target never resumes");
                checks.Add("全部停止取消目标，重新开总开关不续发");
                MainTabs.SelectedItem = PrescriptionTab;
                var layerPath = Path.Combine(AppContext.BaseDirectory, "samples", "prescription", "DepthDemo.shp");
                Check(ShapefileLoader.ReadFields(layerPath).Contains("播深"), "UTF8 depth field");
                Prescription.SetMap(ShapefileLoader.Load(layerPath, "播深", false), "DepthDemo.shp · 播深 (mm)");
                Check(Prescription.IsDemo && Prescription.SourceKind == GnssSourceKind.Simulation, "packaged map selects simulation");
                Prescription.Speed.Text = "24";
                Prescription.Lag.Text = "0"; Prescription.Forward.Text = "0"; Prescription.RightOffset.Text = "0";
                Prescription.Stable.Text = "2"; Prescription.Minimum.Text = "1"; Prescription.FixTimeout.Text = "2500";
                await TogglePrescriptionAsync(false);
                await Until(() => _rxRunner?.Latest?.Decision.Ready == true, "preview queries the map");
                Check(triggers == afterStop && _rxRunner!.LastSent == null && !Prescription.StartButton.IsEnabled, "preview never drives the motor");
                await TogglePrescriptionAsync(false);
                Check(Prescription.StartButton.IsEnabled && Prescription.Master.IsChecked == true, "separate start after preview");
                Prescription.StartButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                await Until(() => _rxRunner?.LastSent?.Sample.Decision.Zone?.DepthMm == 30, "zone 1 dispatch");
                Check(!SendDepthButton.IsEnabled && !BeginCalibrationButton.IsEnabled && !StartDepthTrialButton.IsEnabled,
                    "automatic mode locks other motion controls");
                MainTabs.SelectedItem = DepthDashboardTab;
                await Until(() => _rxRunner?.LastSent?.Sample.Decision.Zone?.DepthMm == 50 && DepthMotor.Snapshot.Position == 19200,
                    "zone 2 dispatch and feedback while tab hidden");
                MainTabs.SelectedItem = PrescriptionTab;
                await Task.Delay(175);
                Check(triggers == afterStop + 2, "only one target per depth");
                Check(Prescription.MapView.AutoFollow && Prescription.MapView.EffectiveFollowing, "prescription map auto-follows live vehicle");
                Prescription.MapView.ZoomIn();
                Check(Prescription.MapView.AutoFollow && Prescription.MapView.ZoomLevel > 1.2, "zooming keeps auto-follow active");
                Prescription.MapView.HeadingUp = true;
                Check(Prescription.MapView.HeadingUp && Prescription.MapView.AutoFollow, "heading-up follow mode activates");
                Prescription.MapView.HeadingUp = false;
                Prescription.MapView.Fit();
                Check(!Prescription.MapView.AutoFollow && Prescription.MapView.ZoomLevel == 1.0, "fit disengages auto-follow");
                Prescription.MapView.AutoFollow = true;
                Check(Prescription.MapView.AutoFollow && Prescription.MapView.EffectiveFollowing, "auto-follow resumes cleanly");
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                PreviewRenderer.Capture(this, Path.Combine(output, "prescription-connected.png"));
                await Until(() => _rxRunner?.LastSent?.Sample.Decision.Zone?.DepthMm == 30 && DepthMotor.Snapshot.Position == 6400,
                    "return leg reaches zone 1 target");
                Check(triggers == afterStop + 3, "one command returning from zone 2");
                StopAll_Click(this, new RoutedEventArgs());
                await Until(() => _rxRunner == null && !_controller.IsStopping && !_controller.MasterEnabled, "all stop retires prescription");
                Prescription.Master.IsChecked = true;
                await Until(() => _controller.MasterEnabled, "prescription master synchronized");
                await Task.Delay(250);
                Check(triggers == afterStop + 3 && !_controller.IsPrescriptionRunning, "no prescription resume without new start");
                checks.Add("处方图中文字段、预览零下发、双区 30→50→30 mm 到位、视角自动跟随与车头/全图切换、跨页作业互斥、全停后不续发");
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
                await CheckDepthTrialAsync(output, checks);
                MainTabs.SelectedItem = DepthDashboardTab;
                Check(_canTransport is DepthControl.Can.SimulatedCanTransport, "CANBoard UI acceptance uses simulation only");
                await Until(() => _depthMonitorService?.Snapshots.Count(state => state.BaseId < 0x6C0 && state.Online && state.LatestMv.HasValue && state.MeanMv.HasValue) == 8,
                    "8 simulated CANBoard nodes produce voltages");
                await CheckCombinedDepthDashboardAsync(servoTransport, output, checks);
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
                await CheckDepthResearchAsync(output, checks);
                DepthMonitor.ShowResearchPreview();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                PreviewRenderer.Capture(this, Path.Combine(output, "depth-monitor-research.png"));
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
                await StopRecordingAsync();
                RefreshRecordingBanner();
                var recorded = _fileRecorder.Snapshot;
                Check(File.ReadLines(Path.ChangeExtension(recorded.FilePath, "prescription.csv")).Count(row => row.StartsWith("sent,")) == 3 &&
                    File.ReadLines(Path.ChangeExtension(recorded.FilePath, "nmea")).Any(row => row.Contains("RMC")),
                    "prescription and GNSS recordings are finalized");
                checks.Add("处方 CSV 与 NMEA 回放记录随 CAN 记录一起保存");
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
                Motors[0].Label = "当前行身份"; Motors[0].Enabled = false;
                CommitSettings();
                SaveLimits_Click(this, new RoutedEventArgs());
                Check(_settings.Motors[0].NodeId == 11 && _settings.Motors[0].Label == "当前行身份" && !_settings.Motors[0].Enabled,
                    "saving calibration preserves latest row identity");
                Motors[0].NodeText = "21";
                CommitSettings();
                UpdateControls();
                Check(DepthMotor is null && !SendDepthButton.IsEnabled, "missing ID 11 disables depth commands");
                Motors[1].NodeText = "11";
                CommitSettings();
                Check(DepthMotor == Motors[1] && DepthMotor.Enabled && _draft?.MotorIndex == 1,
                    "ID 11 uses the correctly mapped calibration slot");
                checks.Add("保存标定保留节点、启用与备注，节点 11 缺失时停用控制，恢复映射后使用对应标定槽");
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

    // Optional acceptance run for the external ArcGIS fixture. Never bundle field data.
    private async Task CheckArcGisDepthMapAsync(string file, string output, List<string> checks)
    {
        Check(_canTransport?.IsSimulation == true, "map test requires simulated CAN");
        MainTabs.SelectedItem = PrescriptionTab;
        await Prescription.SelectFileAsync(file);
        Check(Equals(Prescription.Field.SelectedItem, "Depth") && Prescription.Unit.SelectedIndex == 1,
            "Depth selected in centimetres");
        await Prescription.LoadLayerAsync();
        Check(Prescription.Layer is { RequiresAlignment: true, Polygons.Count: 1620 } map &&
            map.Polygons.Count(p => p.NoPrescription) == 486 && map.Polygons.Count(p => p.DepthMm > 0) == 1134,
            Prescription.Message.Text);
        checks.Add("直接加载 CGCS2000 原图，识别 Depth 厘米，1134 个有效图斑、486 个无处方图斑");
        Check(Prescription.SourceKind == GnssSourceKind.Simulation && !Prescription.FieldChecked.IsEnabled,
            "unconfigured GNSS defaults to simulation without field confirmation");
        Prescription.SourceBox.SelectedIndex = (int)GnssSourceKind.Serial;
        Prescription.FieldChecked.IsChecked = true;
        Prescription.CorrectionEast.Text = "1";
        Check(Prescription.NeedsFieldCheck, "correction changes invalidate field confirmation");
        Prescription.CorrectionEast.Text = "0";
        Prescription.SourceBox.SelectedIndex = (int)GnssSourceKind.Simulation;
        checks.Add("模拟定位不接受现场确认，编辑校正量后需重新核对");
        Prescription.Speed.Text = "36";
        Prescription.Interval.Text = "100";
        Prescription.Forward.Text = Prescription.RightOffset.Text = Prescription.Lag.Text = "0";
        Prescription.Stable.Text = "2";
        await TogglePrescriptionAsync(false);
        await Until(() => _rxRunner?.Latest?.Decision.State == DecisionState.NoPrescription, "preview initial zero");
        Check(_rxRunner!.LastSent == null && !_controller!.MasterEnabled, "preview does not dispatch");
        await TogglePrescriptionAsync(false);
        Prescription.Master.IsChecked = true;
        await Until(() => _controller!.MasterEnabled && Prescription.StartButton.IsEnabled, "ready to start");
        await TogglePrescriptionAsync(true);
        var runner = _rxRunner ?? throw new InvalidOperationException(Prescription.Message.Text);
        await Until(() => runner.Latest?.Decision.State == DecisionState.NoPrescription && runner.LastSent == null,
            "wait for first target");
        checks.Add("定位预览无下发，开启总开关并开始作业后在零值区等待首个有效目标");
        foreach (var depth in new[] { 25, 50, 75, 100, 50 })
        {
            await Until(() => runner.LastSent?.Sample.Decision.Zone?.DepthMm == depth &&
                DepthMotor!.Snapshot.Position == (depth - 20) * 640, $"simulated feedback for {depth} mm", 45000);
            if (depth == 75)
            {
                await Task.Delay(250);
                Check(Prescription.MapView.AutoFollow && Prescription.MapView.EffectiveFollowing && Prescription.MapView.ZoomLevel > 3.0,
                    "large ArcGIS field zooms in while auto-following");
                PreviewRenderer.Capture(this, Path.Combine(output, "depth-map-running.png"));
                Prescription.MapView.HeadingUp = true;
                Check(Math.Abs(Prescription.MapView.ActiveRotationDeg) > 5.0, "heading-up rotates the map along field course");
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                PreviewRenderer.Capture(this, Path.Combine(output, "depth-map-heading-up.png"));
                Prescription.MapView.HeadingUp = false;
            }
        }
        checks.Add("模拟驱动器依次反馈 25、50、75、100、50 mm 对应的位置");
        await Until(() => runner.Latest?.Decision.State == DecisionState.NoPrescription, "hold after last zone", 45000);
        await Task.Delay(1200);
        Check(runner.Latest?.Decision.State == DecisionState.NoPrescription &&
            runner.LastSent?.Sample.Decision.Zone?.DepthMm == 50 && DepthMotor!.Snapshot.Position == 19200,
            "hold 50 mm in unprescribed cells");
        PreviewRenderer.Capture(this, Path.Combine(output, "depth-map-hold.png"));
        StopAll_Click(this, new RoutedEventArgs());
        await Until(() => _rxRunner == null && !_controller!.MasterEnabled && !_controller.IsStopping, "map stopped");
        await StopRecordingAsync();
        var recorded = _fileRecorder.Snapshot;
        Check(recorded.State == CanRecordingState.Completed && recorded.WrittenFrames == recorded.ObservedFrames &&
            File.ReadLines(Path.ChangeExtension(recorded.FilePath, "prescription.csv")).Count(row => row.StartsWith("sent,")) == 5,
            "exactly five commands recorded");
        checks.Add("再次进入无处方区保持 50 mm，全部停止后核对日志共 5 次下发");
    }

    private async Task CheckCombinedDepthDashboardAsync(DepthControl.Can.SimulatedCanTransport transport,
        string output, List<string> checks)
    {
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        DepthMonitor.ShowOverviewPreview();
        await Until(() => SendDepthButton.IsVisible && DepthMonitor.IsVisible && DepthMonitor.SampleCount > 1,
            "the first tab shows depth controls and a live voltage curve");

        const int otherBoard = 0x688;
        const double firstVoltage = 1800;
        transport.SetDepthNodeInput(DepthMonitorPanel.FirstUnitBaseId, firstVoltage);
        transport.SetDepthNodeInput(otherBoard, 2700);
        try
        {
            DepthMonitor.SelectNode(otherBoard);
            await Until(() => DepthMonitor.SelectedBaseId == otherBoard && DepthMonitor.LiveStatus == "在线" &&
                double.TryParse(DepthMonitor.LiveVoltageText, out var voltage) && Math.Abs(voltage - firstVoltage) < 0.1,
                "maintenance node selection keeps the dashboard voltage on 0x680");
            DepthMonitor.SelectNode(DepthMonitorPanel.FirstUnitBaseId);
            PreviewRenderer.Capture(this, Path.Combine(output, "control-monitor-connected.png"));
            var (originalWidth, originalHeight) = (Width, Height);
            try
            {
                Width = MinWidth;
                Height = MinHeight;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                PreviewRenderer.Capture(this, Path.Combine(output, "control-monitor-connected-min.png"));
            }
            finally { (Width, Height) = (originalWidth, originalHeight); }
        }
        finally
        {
            DepthMonitor.SelectNode(DepthMonitorPanel.FirstUnitBaseId);
            transport.ResetDepthNodeInput(DepthMonitorPanel.FirstUnitBaseId);
            transport.ResetDepthNodeInput(otherBoard);
        }
        checks.Add("首页同时提供单体播深控制与 0x680 实时电压曲线，维护选节点不切换实时监测源");
    }

    private async Task CheckDepthTrialAsync(string output, List<string> checks)
    {
        MainTabs.SelectedItem = DepthTrialTab;
        var recording = _fileRecorder.Snapshot;
        TrialStartBox.Text = "20";
        TrialEndBox.Text = "40";
        TrialStepBox.Text = "20";
        TrialDwellBox.Text = "0.3";
        Check(DepthTrialSequenceText.Text.Contains("20 → 40 → 20"), "depth trial previews the round trip");
        await Until(() => StartDepthTrialButton.IsEnabled, "depth trial is ready after calibration");
        var completed = await RunDepthTrialAsync(ReadDepthTrialConfig());
        Check(completed.Phase == DepthTestPhase.Completed && completed.StageIndex == 3 &&
            completed.TimedOutStages.Count == 0 && !_controller!.MasterEnabled && DepthTrialPhaseText.Text.Contains("试验完成"),
            "depth trial finishes three stages and leaves manual control off");
        Check(completed.SensorVoltageMv.HasValue, "depth trial displays first-board voltage");
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        PreviewRenderer.Capture(this, Path.Combine(output, "depth-test-completed.png"));

        TrialStartBox.Text = "40";
        TrialEndBox.Text = "80";
        var abortedTask = RunDepthTrialAsync(ReadDepthTrialConfig());
        await Until(() => StopDepthTrialButton.IsEnabled && DepthTrialPhaseText.Text.Contains("运行到目标"), "depth trial is moving");
        Check(!MasterBox.IsEnabled && !BeginCalibrationButton.IsEnabled, "manual control is unavailable during a depth trial");
        StopDepthTrial_Click(StopDepthTrialButton, new RoutedEventArgs());
        var aborted = await abortedTask;
        Check(aborted.Phase == DepthTestPhase.Aborted && !_controller!.MasterEnabled, "depth trial stops on operator request");
        var after = _fileRecorder.Snapshot;
        Check(after.State == CanRecordingState.Recording && after.FilePath == recording.FilePath &&
            after.ObservedFrames > recording.ObservedFrames, "both trials use the same ongoing CAN recording");
        checks.Add("播深性能试验往返完成、实时电压、手动中止和现有CAN记录连续采样");
    }

    private static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException("UI smoke assertion failed: " + label);
    }

    private async Task CheckDepthResearchAsync(string output, List<string> checks)
    {
        var service = _depthMonitorService!;
        var simulated = (DepthControl.Can.SimulatedCanTransport)_canTransport!;
        var writes = new System.Collections.Concurrent.ConcurrentQueue<CanLogEntry>();
        void Observe(CanLogEntry entry)
        {
            if (entry.Direction == "TX" && entry.Data.Length == 8 && entry.Data[0] == 2 && entry.Data[1] == 0 && entry.Data[2] == 0x23)
                writes.Enqueue(entry);
        }
        int ResearchWrites(int? baseId = null, bool nonzero = false) => writes.Count(entry => entry.Data[3] == 10
            && (baseId is null || entry.Id == baseId + 1) && (!nonzero || entry.Data[4] != 0));
        DepthNodeSnapshot State(int address = 0x680) => service.Snapshots.First(state => state.BaseId == address);
        service.Log += Observe;
        try
        {
            Check(DepthMonitor.ResearchRate == 2 && DepthMonitor.ResearchTimeoutText == "600", "research editor defaults to 500 Hz and 600 seconds");
            DepthMonitor.ResearchRate = 4; DepthMonitor.ResearchTimeoutText = "3";
            DepthMonitor.SelectNode(0x688); DepthMonitor.SelectNode(0x680);
            await Task.Delay(150);
            Check(writes.IsEmpty && !DepthMonitor.HasParameters, "editing and selecting a node sends no parameter writes");
            Check(DepthMonitor.CanStopResearch, "research stop is available without a complete parameter read");
            await DepthMonitor.StopSelectedResearchAsync();
            Check(DepthMonitor.ResearchOperationStatus.Contains("回读确认"), "research stop works without a complete parameter read");
            await DepthMonitor.ReadSelectedAsync();
            DepthMonitor.ResearchRate = 4; DepthMonitor.ResearchTimeoutText = "5";
            await DepthMonitor.StartSelectedResearchAsync();
            await Until(() => (State().Flags & 32) != 0 && State().ResearchFps > 0 && DepthMonitor.ResearchStatus.Contains("已开启"),
                "100 Hz research STATUS and frame counter are live");
            Check(State().ResearchRate == 4 && State().ResearchTimeoutSeconds == 5 && service.Snapshots.Count(state => state.Online) == 8,
                "one research stream is allowed with eight ordinary nodes online");
            await Task.Delay(1100); // Fill the trailing one-second frame-rate window before layout capture.
            DepthMonitor.ShowResearchPreview();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            PreviewRenderer.Capture(this, Path.Combine(output, "depth-monitor-research-running.png"));
            var savedWidth = Width; var savedHeight = Height;
            Width = 1100; Height = 740;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            DepthMonitor.ShowResearchPreview();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            PreviewRenderer.Capture(this, Path.Combine(output, "depth-monitor-research-running-min.png"));
            Width = savedWidth; Height = savedHeight;
            var beforeRestart = ResearchWrites(0x680, true);
            await DepthMonitor.StartSelectedResearchAsync();
            Check(ResearchWrites(0x680, true) == beforeRestart + 1 && DepthMonitor.ResearchOperationStatus.Contains("重新计时"),
                "restarting the same research rate still transmits a write");
            var beforeTimeout = ResearchWrites();
            DepthMonitor.ResearchTimeoutText = "1";
            await DepthMonitor.ApplyResearchTimeoutAsync();
            Check(ResearchWrites() == beforeTimeout && State().ResearchTimeoutSeconds == 1,
                "independent timeout application does not write research_rate");
            await Until(() => (State().Flags & 32) == 0 && DepthMonitor.ResearchStatus.Contains("已关闭"), "board automatically stops research", 5000);
            DepthMonitor.SelectNode(0x688); await DepthMonitor.ReadSelectedAsync();
            DepthMonitor.ResearchRate = 4; DepthMonitor.ResearchTimeoutText = "5";
            await DepthMonitor.StartSelectedResearchAsync();
            await Until(() => (State(0x688).Flags & 32) != 0, "second node research starts after the first stopped");
            DepthMonitor.SelectNode(0x680); await DepthMonitor.ReadSelectedAsync();
            DepthMonitor.ResearchRate = 4; DepthMonitor.ResearchTimeoutText = "3";
            var beforeBlocked = ResearchWrites(0x680, true);
            await DepthMonitor.StartSelectedResearchAsync();
            Check(ResearchWrites(0x680, true) == beforeBlocked && (State(0x688).Flags & 32) != 0
                && DepthMonitor.ResearchOperationStatus.Contains("未完成"), "another active node blocks research without disabling its stream");
            DepthMonitor.SelectNode(0x688); await DepthMonitor.StopSelectedResearchAsync();
            DepthMonitor.SelectNode(0x680); await DepthMonitor.ReadSelectedAsync();
            DepthMonitor.ResearchRate = 3; DepthMonitor.ResearchTimeoutText = "4";
            await DepthMonitor.StartSelectedResearchAsync();
            DepthMonitor.ResearchRate = 2; DepthMonitor.ResearchTimeoutText = "600";
            await DepthMonitor.ReadSelectedAsync();
            Check(DepthMonitor.ResearchRate == 3 && DepthMonitor.ResearchTimeoutText == "4", "reading adopts the board's nonzero rate and actual timeout");
            await DepthMonitor.StopSelectedResearchAsync();
            var beforeOrdinary = ResearchWrites();
            DepthMonitor.ReportText = "90";
            await DepthMonitor.WriteSelectedAsync();
            Check(DepthMonitor.HasParameters && DepthMonitor.ReportText == "90" && ResearchWrites() == beforeOrdinary,
                "ordinary parameter writes never include research_rate");
            simulated.SetDepthNodeOnline(0x680, false);
            await Until(() => !State().Online && DepthMonitor.ResearchStatus.Contains("未知"), "stale STATUS makes research state unknown");
            Check(DepthMonitor.CanStopResearch, "research stop remains available with stale STATUS");
            simulated.SetDepthNodeOnline(0x680, true);
            await Until(() => State().Online, "node reconnect restores fresh STATUS");
            simulated.RebootDepthNode(0x680);
            await Until(() => State().Online && (State().Flags & 32) == 0 && !DepthMonitor.HasParameters, "reboot closes research and invalidates parameter cache");
            await DepthMonitor.ReadSelectedAsync();
            Check(DepthMonitor.ResearchTimeoutText == "600" && State().ResearchRate == 0, "reboot reads saved timeout with research disabled");
            await CheckDepthResearchRefreshRaceAsync(simulated, service);
            checks.Add("研究模式默认500Hz/600秒；编辑和切节点不下发；8节点在线单研究流、同速率重开、独立超时应用、自动关闭、互斥、回读采用板值、离线未知和重启关闭均通过");
            checks.Add("研究写入与回读之间刷新界面，不丢失已读权限；成功应用时间或开启后仍可操作，未读参数时单独关闭不会解锁开启");
        }
        finally { service.Log -= Observe; }
    }

    private async Task CheckDepthResearchRefreshRaceAsync(DepthControl.Can.SimulatedCanTransport simulated, DepthNodeService original)
    {
        // Add realistic request latency without creating another device connection or changing
        // the normal simulator. Explicit refreshes cover the same invalidation window as the timer.
        await using var delayed = new ResearchDelayTransport(simulated);
        using var service = new DepthNodeService(delayed);
        service.StartSession();
        DepthMonitor.Attach(service);
        try
        {
            await Until(() => service.Snapshots.First(state => state.BaseId == 0x680).Online, "delayed research session is online");
            await DepthMonitor.ReadSelectedAsync();
            Check(DepthMonitor.CanStartResearch, "actual research settings unlock the current selection");
            DepthMonitor.ResearchTimeoutText = "6";
            var apply = DepthMonitor.ApplyResearchTimeoutAsync();
            await Until(() => service.Snapshots.First(state => state.BaseId == 0x680).ResearchTimeoutSeconds is null,
                "timeout is invalid while delayed write/read is pending");
            DepthMonitor.Refresh();
            await apply;
            Check(DepthMonitor.CanStartResearch && DepthMonitor.ResearchOperationStatus.Contains("已应用并回读"),
                "successful timeout application preserves readiness across UI refresh");
            DepthMonitor.ResearchRate = 4;
            var start = DepthMonitor.StartSelectedResearchAsync();
            // STATUS can legitimately restore mode=0 every 50 ms before the start write.
            // The timeout invalidation spans the same start transaction and is only ended
            // by its delayed readback, so it provides a deterministic refresh window.
            await Until(() => service.Snapshots.First(state => state.BaseId == 0x680).ResearchTimeoutSeconds is null,
                "start timeout is invalid while delayed write/read is pending");
            DepthMonitor.Refresh();
            await start;
            Check(DepthMonitor.CanStartResearch && DepthMonitor.ResearchOperationStatus.Contains("已重新计时"),
                "successful research start restores readiness across UI refresh");
            await DepthMonitor.StopSelectedResearchAsync();
            DepthMonitor.Attach(service); // A new selection/session view has never read its parameters.
            Check(!DepthMonitor.CanStartResearch && DepthMonitor.CanStopResearch, "an unread selection only permits stopping research");
            await DepthMonitor.StopSelectedResearchAsync();
            Check(!DepthMonitor.CanStartResearch, "stopping alone never unlocks research start on an unread selection");
        }
        finally { DepthMonitor.Attach(original); }
    }

    private sealed class ResearchDelayTransport(ICanTransport inner) : ICanTransport
    {
        public bool IsConnected => inner.IsConnected;
        public event Action<CanFrame>? FrameReceived { add => inner.FrameReceived += value; remove => inner.FrameReceived -= value; }
        public event Action<string>? Faulted { add => inner.Faulted += value; remove => inner.Faulted -= value; }
        public Task ConnectAsync(CanConnectionOptions options, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DisconnectAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public async Task SendAsync(CanFrame frame, CancellationToken cancellationToken = default)
        {
            if (frame.Data is [1 or 2, 0, 0x23, 10 or 11, ..])
                await Task.Delay(100, cancellationToken);
            await inner.SendAsync(frame, cancellationToken);
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask; // The existing simulated session owns the connection.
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
