using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using DepthControl.Core;

namespace DepthControl.Desktop;

public partial class MainWindow
{
    private CancellationTokenSource? _depthTrialCancellation;
    private Task<DepthTestStatus>? _depthTrialTask;
    private bool IsDepthTrialRunning => _depthTrialCancellation is not null;

    private void InitializeDepthTrial()
    {
        TrialSpeedBox.Text = _settings.PositionSpeed.ToString(CultureInfo.CurrentCulture);
        TrialAccelerationBox.Text = _settings.Acceleration.ToString(CultureInfo.CurrentCulture);
        UpdateDepthTrialSequence();
    }

    private void DepthTrialSequence_Changed(object sender, TextChangedEventArgs e)
    {
        if (!_loading) UpdateDepthTrialSequence();
    }

    private void UpdateDepthTrialSequence()
    {
        try
        {
            var stages = ReadDepthTrialSequence().GetStages();
            var preview = stages.Count <= 13
                ? string.Join(" → ", stages.Select(FormatDepth))
                : string.Join(" → ", stages.Take(6).Select(FormatDepth)) + " → … → " +
                  string.Join(" → ", stages.TakeLast(6).Select(FormatDepth));
            DepthTrialSequenceText.Text = $"{stages.Count} 级 · {preview} mm";
        }
        catch (ArgumentException ex) { DepthTrialSequenceText.Text = ex.Message; }
    }

    private static string FormatDepth(double value) => value.ToString("0.###", CultureInfo.CurrentCulture);

    private static double ReadTrialNumber(TextBox box, string label)
    {
        if ((double.TryParse(box.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out var value) ||
             double.TryParse(box.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out value)) && double.IsFinite(value))
            return value;
        throw new ArgumentException($"{label}请输入有效数值。");
    }

    private static int ReadTrialMilliseconds(TextBox box, string label, double min, double max)
    {
        var seconds = ReadTrialNumber(box, label);
        if (seconds < min || seconds > max)
            throw new ArgumentException($"{label}请输入 {min}–{max} 秒之间的数值。");
        return (int)Math.Round(seconds * 1000);
    }

    private DepthTestConfig ReadDepthTrialSequence() => new()
    {
        StartDepthMm = ReadTrialNumber(TrialStartBox, "起始深度"),
        EndDepthMm = ReadTrialNumber(TrialEndBox, "终点深度"),
        StepMm = ReadTrialNumber(TrialStepBox, "步长")
    };

    private DepthTestConfig ReadDepthTrialConfig() => ReadDepthTrialSequence() with
    {
        DwellMs = ReadTrialMilliseconds(TrialDwellBox, "每级停留时间", 0, 600),
        ToleranceMm = ReadTrialNumber(TrialToleranceBox, "到位容差"),
        StableSamples = ReadInt(TrialStableBox, "连续到位次数", 1, 1000),
        TimeoutMs = ReadTrialMilliseconds(TrialTimeoutBox, "单级超时", 0.001, 3600),
        PositionSpeed = ReadInt(TrialSpeedBox, "定位速度", 1, 3000),
        Acceleration = ReadInt(TrialAccelerationBox, "加减速度", 1000, 60000)
    };

    private string? DepthTrialBlocker()
    {
        if (_closing || _connecting || _controller is not { IsConnected: true } controller)
            return "请先连接 CAN 设备。";
        if (controller.IsStopping) return "正在停止伺服，请稍候。";
        if (_rxAutomatic) return "请先停止处方播深作业。";
        if (controller.CalibrationMotorIndex.HasValue) return "请先结束伺服标定。";
        if (controller.MasterEnabled) return "请先关闭深度控制总开关。";
        if (DepthMotor is not { Enabled: true } motor) return "请先启用 ID 11 伺服。";
        if (_settings.Motors[motor.Index] is not { LimitsSet: true, FitValid: true })
            return "请先保存 ID 11 的限位和深度标定。";
        if (!motor.Snapshot.Online || motor.Snapshot.Position is null ||
            Environment.TickCount64 - motor.Snapshot.PositionAtMs > 1500)
            return "等待 ID 11 的心跳和位置反馈。";
        if ((motor.Snapshot.StatusWord & 0x0808) != 0) return "ID 11 伺服报警，请先排除故障。";
        return null;
    }

    private void UpdateDepthTrialControls()
    {
        if (StartDepthTrialButton is null) return;
        var blocker = IsDepthTrialRunning ? null : DepthTrialBlocker();
        var canceling = _depthTrialCancellation?.IsCancellationRequested == true;
        StartDepthTrialButton.IsEnabled = !IsDepthTrialRunning && blocker is null;
        StopDepthTrialButton.IsEnabled = IsDepthTrialRunning && !canceling;
        DepthTrialInputs.IsEnabled = !IsDepthTrialRunning;
        DepthTrialReadyText.Text = IsDepthTrialRunning
            ? canceling ? "正在停止伺服。" : "试验运行中。"
            : blocker ?? "已就绪。需要 CSV 时，请在顶部开启文件记录。";
    }

    private async void StartDepthTrial_Click(object sender, RoutedEventArgs e)
    {
        await Run(async () =>
        {
            if (IsDepthTrialRunning) return;
            if (DepthTrialBlocker() is { } blocker) throw new InvalidOperationException(blocker);
            var config = ReadDepthTrialConfig();
            config.Validate(_settings.Motors[DepthMotor!.Index]);
            var result = await RunDepthTrialAsync(config);
            Status(result.Message);
        });
    }

    private async void StopDepthTrial_Click(object sender, RoutedEventArgs e) => await Run(StopDepthTrialAsync);

    private async Task<DepthTestStatus> RunDepthTrialAsync(DepthTestConfig config)
    {
        if (IsDepthTrialRunning) throw new InvalidOperationException("已有试验在运行。");
        if (DepthTrialBlocker() is { } blocker) throw new InvalidOperationException(blocker);
        var controller = Controller;
        var depthMonitor = _depthMonitorService;
        using var cancellation = new CancellationTokenSource();
        _depthTrialCancellation = cancellation;
        UpdateControls();
        var progress = new Progress<DepthTestStatus>(status =>
        {
            if (ReferenceEquals(_depthTrialCancellation, cancellation)) ShowDepthTrial(status);
        });
        try
        {
            var runner = new DepthTestRunner(controller,
                () => depthMonitor?.Snapshots.FirstOrDefault(s => s.BaseId == DepthMonitorPanel.FirstUnitBaseId));
            _depthTrialTask = runner.RunAsync(config, progress, cancellation.Token);
            var result = await _depthTrialTask;
            ShowDepthTrial(result);
            return result;
        }
        finally
        {
            _depthTrialTask = null;
            _depthTrialCancellation = null;
            UpdateControls();
        }
    }

    private void CancelDepthTrial()
    {
        _depthTrialCancellation?.Cancel();
        UpdateDepthTrialControls();
    }

    private async Task StopDepthTrialAsync()
    {
        var task = _depthTrialTask;
        CancelDepthTrial();
        if (task is not null) await task;
    }

    private void ShowDepthTrial(DepthTestStatus status)
    {
        var phase = status.Phase switch
        {
            DepthTestPhase.Preparing => "准备试验",
            DepthTestPhase.Moving => "运行到目标",
            DepthTestPhase.Dwelling => "到位停留",
            DepthTestPhase.Timeout => "到位超时",
            DepthTestPhase.Stopping => "正在停止伺服",
            DepthTestPhase.Completed => "试验完成",
            DepthTestPhase.Aborted => "试验已中止",
            DepthTestPhase.Failed => "试验失败",
            _ => "等待开始"
        };
        DepthTrialPhaseText.Text = status.StageCount == 0 ? phase : $"{phase} · {status.StageIndex}/{status.StageCount} 级";
        DepthTrialProgressBar.Maximum = Math.Max(1, status.StageCount);
        DepthTrialProgressBar.Value = status.StageIndex;
        DepthTrialTargetText.Text = status.TargetDepthMm is double target ? $"{target:0.00} mm" : "—";
        DepthTrialActualText.Text = status.ActualDepthMm is double actual ? $"{actual:0.00} mm" : "—";
        DepthTrialVoltageText.Text = status.SensorVoltageMv is double voltage ? $"{voltage:0.0} mV" : "—";
        DepthTrialMessageText.Text = status.Message;
        DepthTrialTimeoutsText.Text = string.Join(Environment.NewLine,
            status.TimedOutStages.Select(stage => $"第 {stage} 级到位超时"));
        DepthTrialTimeoutScroll.Visibility = status.TimedOutStages.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }
}
