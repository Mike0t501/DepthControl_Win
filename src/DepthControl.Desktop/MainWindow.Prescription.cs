using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using DepthControl.Core;
using DepthControl.Prescription;

namespace DepthControl.Desktop;

public partial class MainWindow
{
    private PrescriptionRunner? _rxRunner;
    private PrescriptionObservation? _rxShown;
    private ServoController.PrescriptionSession? _rxSession;
    private CancellationTokenSource? _rxLifetime;
    private Task? _rxTask;
    private long _rxRunId, _rxHoldSince;
    private string? _rxFault;
    private bool _rxAutomatic => _rxSession is not null;
    private PrescriptionRunRecorder? _rxRecorder;
    private string? _rxRecordingError;
    private readonly DispatcherTimer _rxTimer = new() { Interval = TimeSpan.FromMilliseconds(125) };

    private void InitializePrescription()
    {
        Prescription.Configure(_store.DirectoryPath);
        Prescription.Changed += UpdatePrescriptionControls;
        Prescription.Master.Checked += MirrorMaster;
        Prescription.Master.Unchecked += MirrorMaster;
        Prescription.PreviewButton.Click += async (_, _) => await TogglePrescriptionAsync(false);
        Prescription.StartButton.Click += async (_, _) => await TogglePrescriptionAsync(true);
        _rxTimer.Tick += (_, _) => RefreshPrescription();

        void MirrorMaster(object sender, RoutedEventArgs e)
        {
            if (!_syncMaster) MasterBox.IsChecked = Prescription.Master.IsChecked;
        }
    }

    private void UpdatePrescriptionControls()
    {
        var panel = Prescription;
        var running = _rxRunner != null;
        bool simulated = _canTransport?.IsSimulation == true;
        bool safeSource = simulated || (panel.SourceKind == GnssSourceKind.Serial && !panel.IsDemo);
        bool needsCheck = !simulated && panel.NeedsFieldCheck;
        bool stopping = _rxLifetime?.IsCancellationRequested == true;
        panel.Master.IsEnabled = MasterBox.IsEnabled;
        panel.NodeStatus.Text = $"ID 11 · {DepthMotor?.OnlineText ?? "未配置"}  {DepthRangeText.Text}";
        panel.Actual.Text = _controller?.IsConnected == true ? DepthMotor?.DepthText ?? "—" : "—";
        panel.Execution.Text = _rxAutomatic ? DepthMotor?.CommandStatus ?? "" : "";
        panel.Execution.Visibility = panel.Execution.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        panel.PreviewButton.Content = running && !_rxAutomatic ? "停止预览" : "定位预览";
        panel.PreviewButton.IsEnabled = panel.Layer != null && !_rxAutomatic && !stopping;
        panel.StartButton.Content = _rxAutomatic ? "停止作业" : "开始作业";
        panel.StartButton.Background = _rxAutomatic ? Brushes.Firebrick : (Brush)FindResource("Accent");
        panel.StartButton.IsEnabled = !stopping && (_rxAutomatic || (!running && panel.Layer != null && safeSource && !needsCheck
            && SendDepthButton.IsEnabled && !_closing));
        panel.Guidance.Text = running
            ? _rxAutomatic ? "停止作业将关闭总开关。切换页面不会停止作业。" : "仅预览，不下发。开始作业前请先停止预览。"
            : panel.Layer == null ? "可先加载演示图，无需连接 CAN。"
            : !safeSource ? "演示图、模拟轨迹和文件回放仅可预览或连接模拟设备。"
            : needsCheck ? "定位为 WGS84，请在图层页核对现场控制点后再开始实机作业。"
            : !SendDepthButton.IsEnabled ? DepthCommandHint.Text : "核对图层、单位和定位参数后，点击开始作业。";
    }

    private async Task TogglePrescriptionAsync(bool automatic)
    {
        if (_rxRunner != null)
        {
            if (_rxAutomatic == automatic) await Run(async () =>
            {
                await StopPrescriptionRunAsync();
                Status(Prescription.Message.Text);
            });
            return;
        }
        if (_closing || Prescription.Layer is not { } map) return;
        try
        {
            var settings = Prescription.Save();
            var aligned = Prescription.CreateAlignment();
            var source = Prescription.CreateSource(settings, aligned);
            var options = settings.Options;
            var controller = automatic ? Controller : null;
            if (controller != null)
            {
                if (Prescription.IsDemo && _canTransport?.IsSimulation != true)
                    throw new InvalidOperationException("演示图仅允许连接模拟设备。");
                if (_sendingDepthTarget || IsDepthTrialRunning || _calibrating)
                    throw new InvalidOperationException("请先结束手动下发、标定或性能测试。");
                CommitSettings();
            }

            Prescription.Pages.SelectedIndex = 0;
            Prescription.ResetReadings();
            var mode = source.Kind switch
            {
                GnssSourceKind.Serial => $"{settings.SerialPort} · {settings.Baud}",
                GnssSourceKind.Simulation => "模拟轨迹",
                _ => "文件回放"
            };
            Prescription.Overview.Text = $"{mode}  ·  前偏 {options.Row.ForwardM:G} m  右偏 {options.Row.RightM:G} m\n" +
                $"滞后 {options.LagSeconds:G} s  ·  最低 {options.MinSpeedKmh:G} km/h  ·  确认 {options.StableFixes} 帧";
            _rxFault = null;
            if (map.RequiresAlignment)
                Prescription.Overview.Text += $"\nCGCS2000 · 东 {aligned.Correction.East:G} m  北 {aligned.Correction.North:G} m · " +
                    (aligned.NeedsFieldCheck ? "未核对" : "已核对");
            var session = controller?.BeginPrescription(source.Kind, map.IsDemo, aligned.NeedsFieldCheck);
            _rxSession = session;
            var lifetime = _rxLifetime = session == null ? new() : CancellationTokenSource.CreateLinkedTokenSource(session.Token);
            var runner = _rxRunner = session == null ? new PrescriptionRunner(source, aligned, options) :
                new PrescriptionRunner(source, aligned, options, session.Calibration,
                    (depth, valid) => controller!.MovePrescriptionAsync(session, depth, valid));
            _rxShown = null;
            _rxHoldSince = 0;
            var id = ++_rxRunId;
            string name = Prescription.MapName;
            string version = Prescription.LayerVersion;
            runner.Observed += sample => Volatile.Read(ref _rxRecorder)?.Observe(id, source.Kind, name, sample,
                version, options, map.SourceName, aligned.Correction, aligned.NeedsFieldCheck);
            runner.Dispatched += command => Volatile.Read(ref _rxRecorder)?.Sent(id, command);
            Prescription.LockInputs(true);
            Prescription.Notice("等待新定位…");
            PrescriptionBadge.Text = automatic ? "处方作业 · 等待定位" : "定位预览";
            Status(automatic ? $"已开始处方作业 · {name} · {mode} · ID 11" : "定位预览中，仅查图，不下发目标。");
            _rxTimer.Start();
            _rxTask = RunPrescriptionAsync(id, runner, lifetime, controller, session);
            UpdateControls();
        }
        catch (Exception ex)
        {
            await StopPrescriptionRunAsync();
            Prescription.Notice(ex.Message, true);
            Status(ex.Message);
            UpdateControls();
        }
    }

    private async Task RunPrescriptionAsync(long id, PrescriptionRunner runner, CancellationTokenSource lifetime,
        ServoController? controller, ServoController.PrescriptionSession? session)
    {
        void Feedback(ServoSnapshot state)
        {
            if (state.MotorIndex == session?.MotorIndex) Volatile.Read(ref _rxRecorder)?.Feedback(id, state);
        }
        string? error = null;
        if (controller != null) controller.StateChanged += Feedback;
        try
        {
            await runner.RunAsync(lifetime.Token);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) { error = ex.Message; }
        finally
        {
            if (controller != null)
            {
                controller.StateChanged -= Feedback;
                try { await controller.StopPrescriptionAsync(session!); }
                catch (Exception ex) { error = "停机未确认，请检查设备。" + ex.Message; }
            }
            _rxTimer.Stop();
            lifetime.Dispose();
            _rxRunner = null;
            _rxLifetime = null;
            _rxTask = null;
            _rxSession = null;
            Prescription.LockInputs(false);
            PrescriptionBadge.Text = "";
            error ??= _rxFault;
            if (error != null)
            {
                Status(error);
                EnqueueDisplayLog($"{DateTimeOffset.Now:HH:mm:ss.fff} ERROR {error}");
            }
            Prescription.Notice(error ?? (session == null ? "预览已结束。" : "作业已结束，需重新开启总开关并开始作业。"), error != null);
            if (error == null && !lifetime.IsCancellationRequested) Status(Prescription.Message.Text);
            UpdateControls();
        }
    }

    private async Task StopPrescriptionRunAsync()
    {
        var task = _rxTask;
        var session = _rxSession;
        _rxLifetime?.Cancel();
        try
        {
            if (_controller != null && session != null) await _controller.StopPrescriptionAsync(session);
        }
        finally { if (task != null) await task; }
    }

    private void RefreshPrescription()
    {
        if (_rxRunner is not { Latest: { } sample } runner) return;
        var panel = Prescription;
        var d = sample.Decision;
        var fix = sample.Fix;
        var sent = runner.LastSent?.Sample.Decision.Zone?.DepthMm;
        if (!ReferenceEquals(sample, _rxShown))
        {
            if (_rxShown?.Decision.State != d.State) _rxHoldSince = sample.ReceivedTicks;
            _rxShown = sample;
            panel.MapView.Show(d, fix.CourseDeg, fix.SpeedKmh);
            panel.Motion.Text = fix.Valid
                ? $"速度 {fix.SpeedKmh:0.00} km/h    航向 {fix.CourseDeg?.ToString("0.#°") ?? "—"}"
                : "速度 — km/h    航向 —";
            panel.Location.Text = fix.Valid
                ? $"WGS84  {fix.Position.Longitude:F7}°  {fix.Position.Latitude:F7}°" : "无有效定位";
            if (panel.Layer is { RequiresAlignment: true } && d.Antenna is { } antenna)
            {
                panel.LocalPoint.Text = $"天线（校正后）  东 {antenna.East:F3}  北 {antenna.North:F3} m";
                panel.LocalPoint.Visibility = Visibility.Visible;
            }
            else panel.LocalPoint.Visibility = Visibility.Collapsed;
            panel.Zone.Text = $"分区 {d.Zone?.ZoneId ?? "—"}";
            panel.Ahead.Text = "预瞄距离 " +
                (d.Points is { } p ? $"{Math.Sqrt(Math.Pow(p.Ahead.East - p.Current.East, 2) + Math.Pow(p.Ahead.North - p.Current.North, 2)):0.##} m" : "—");
            panel.Target.Text = d.Zone?.DepthMm?.ToString("0.##") ?? "—";
        }
        panel.Sent.Text = sent?.ToString("0.##") ?? "—";
        var hold = sent.HasValue ? $"保持 {sent:0.##} mm" : "等待首目标";
        var duration = Stopwatch.GetElapsedTime(_rxHoldSince).TotalSeconds;
        var state = !_rxAutomatic ? "定位预览" : !d.Ready ? hold : d.Pulse == runner.LastSent?.Sample.Decision.Pulse ? "处方作业" : "等待下发";
        var description = $"{state} · {d.Message}";
        if (!d.Ready && duration >= 1) description += $" {duration:0} s";
        if (panel.Message.Text != description) panel.Notice(description, !d.Ready);
        PrescriptionBadge.Text = description;
        PrescriptionBadge.Foreground = d.Ready ? (Brush)FindResource("Accent") : Brushes.SaddleBrown;
    }

    private async Task StopRecordingAsync()
    {
        var recorder = Interlocked.Exchange(ref _rxRecorder, null);
        var stop = _fileRecorder.StopAsync();
        if (recorder != null)
        {
            await recorder.DisposeAsync();
            _rxRecordingError = recorder.Error;
        }
        await stop;
    }
}
