using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using DepthControl.Can;
using DepthControl.Core;
using Microsoft.Win32;

namespace DepthControl.Desktop;

public partial class MainWindow : Window
{
    private const int DepthNodeId = 11;
    private static readonly string AppVersion = typeof(MainWindow).Assembly.GetName().Version!.ToString(3);
    private readonly SettingsStore _store = new(ProfileDirectory());
    private AppSettings _settings;
    private ServoController? _controller;
    private DepthNodeService? _depthMonitorService;
    private ICanTransport? _canTransport;
    private readonly ConcurrentQueue<string> _pendingLogs = new();
    private readonly Queue<string> _logs = new();
    private readonly DispatcherTimer _logTimer;
    private bool _loading = true, _connecting, _calibrating, _jogHeld, _closing, _allowClose, _syncMaster;
    private CancellationTokenSource? _jogStartCancellation;
    private bool _sendingDepthTarget;
    private ServoCalibration? _draft;
    private (double A, double B, double R2, double Residual)? _fit;
    public ObservableCollection<MotorRow> Motors { get; } = [];
    public ObservableCollection<CalibrationInput> CalibrationInputs { get; } = [];
    public MotorRow? DepthMotor { get; private set; }
    private int CalibrationIndex => DepthMotor?.Index ?? throw new InvalidOperationException("请先在参数设置中配置节点 11。");
    private static string? ProfileDirectory()
    {
        var args = Environment.GetCommandLineArgs();
        var index = Array.IndexOf(args, "--profile");
        return index >= 0 && index + 1 < args.Length ? Path.GetFullPath(args[index + 1]) : null;
    }

    public MainWindow()
    {
        string? warning = null;
        try { _settings = _store.Load(); }
        catch (Exception ex) { _settings = new(); warning = ex.Message; }
        _settings = _settings with
        {
            Motors = _settings.Motors.Select(motor => motor.NodeId == DepthNodeId ? motor : motor with { Enabled = false }).ToList()
        };
        InitializeComponent();
        Title = $"{Title} v{AppVersion}";
        DataContext = this;
        InitializeCanLogging();
        foreach (var cal in _settings.Motors) Motors.Add(new(cal));
        BindDepthMotor();
        DeviceIndexBox.Text = _settings.DeviceIndex.ToString();
        ChannelBox.SelectedIndex = (int)_settings.Channel;
        foreach (ComboBoxItem item in BitrateBox.Items) if (item.Tag?.ToString() == _settings.Bitrate.ToString()) BitrateBox.SelectedItem = item;
        JogSpeedBox.Text = _settings.JogSpeed.ToString(); PositionSpeedBox.Text = _settings.PositionSpeed.ToString(); AccelerationBox.Text = _settings.Acceleration.ToString();
        TriggerBox.SelectedIndex = (int)_settings.TriggerMode;
        StoragePathText.Text = $"配置目录：{_store.DirectoryPath}";
        if (Environment.GetCommandLineArgs().Contains("--simulate")) BackendBox.SelectedIndex = 1;
        _loading = false;
        LoadCalibration();
        InitializeDepthTrial();
        InitializePrescription();
        UpdateControls();
        _logTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background, (_, _) => FlushLogs(), Dispatcher);
        _logTimer.Start();
        PreviewRenderer.Attach(this, MainTabs);
        AttachSmokeRunner();
        if (warning != null) Loaded += (_, _) =>
        {
            Status(warning);
            MessageBox.Show(this, warning + "\n原配置已保留。界面暂载入默认值，保存参数后才会写入新配置。", "配置需要检查", MessageBoxButton.OK, MessageBoxImage.Warning);
        };
    }

    private void Status(string text) => StatusText.Text = text;
    private async Task Run(Func<Task> action, string? success = null)
    {
        try { await action(); if (success != null) Status(success); }
        catch (OperationCanceledException) { Status("操作已取消。"); }
        catch (Exception ex) { Status("操作未完成：" + ex.Message); EnqueueDisplayLog($"{DateTimeOffset.Now:HH:mm:ss.fff} ERROR {ex.Message}"); }
        finally { UpdateControls(); }
    }
    private ServoController Controller => _controller is { IsConnected: true } ? _controller : throw new InvalidOperationException("请先连接 CAN 设备。");
    private static int ReadInt(TextBox box, string name, int min, int max)
    {
        if (!int.TryParse(box.Text, out var n) || n < min || n > max) throw new ArgumentException($"{name}请输入 {min}–{max} 之间的整数。");
        return n;
    }
    private static double ReadDepth(string text)
    {
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out var n) || !double.IsFinite(n) || n <= 0 || n > 1000) throw new ArgumentException("深度请输入 0–1000 mm 范围内的有效正数。");
        return n;
    }
    private void CommitSettings()
    {
        var motors = Motors.Select(row =>
        {
            var saved = _settings.Motors[row.Index];
            return saved with
            {
                NodeId = row.NodeId,
                Enabled = row.NodeId == DepthNodeId && (saved.NodeId != DepthNodeId || row.Enabled),
                Label = row.Label.Trim()
            };
        }).ToList();
        if (motors.Any(m => m.NodeId is < 1 or > 127)) throw new ArgumentException("节点地址必须在1–127之间。");
        if (motors.Select(m => m.NodeId).Distinct().Count() != 8) throw new ArgumentException("各路节点地址不能重复。");
        var trigger = (PositionTriggerMode)TriggerBox.SelectedIndex;
        if (_controller?.IsConnected == true && (motors.Where((m, i) => m.NodeId != _settings.Motors[i].NodeId).Any() || trigger != _settings.TriggerMode)) throw new InvalidOperationException("修改节点地址或定位触发模式前，请先断开连接。");
        var next = _settings with
        {
            DeviceIndex = (uint)ReadInt(DeviceIndexBox, "设备索引", 0, 31), Channel = (uint)ChannelBox.SelectedIndex,
            Bitrate = int.Parse(((ComboBoxItem)BitrateBox.SelectedItem).Tag.ToString()!, CultureInfo.InvariantCulture),
            JogSpeed = ReadInt(JogSpeedBox, "点动速度", 1, 3000), PositionSpeed = ReadInt(PositionSpeedBox, "定位速度", 1, 3000),
            Acceleration = ReadInt(AccelerationBox, "加速度", 1000, 60000), TriggerMode = trigger, Motors = motors
        };
        if (next with { Motors = _settings.Motors } == _settings && next.Motors.SequenceEqual(_settings.Motors)) return;
        _controller?.UpdateSettings(ControllerSettings(next));
        try { _store.Save(next); }
        catch { _controller?.UpdateSettings(ControllerSettings(_settings)); throw; }
        _settings = next;
        var previousMotor = DepthMotor;
        BindDepthMotor();
        if (previousMotor != DepthMotor) LoadCalibration();
    }
    private static AppSettings ControllerSettings(AppSettings settings) => settings with
    {
        Motors = settings.Motors.Where(motor => motor.NodeId == DepthNodeId).ToList()
    };

    private void BindDepthMotor()
    {
        var calibration = _settings.Motors.FirstOrDefault(motor => motor.NodeId == DepthNodeId);
        foreach (var row in Motors) row.Enabled = _settings.Motors[row.Index].Enabled;
        DepthMotor = calibration is null ? null : Motors[calibration.MotorIndex];
        if (DepthMotor is { Snapshot.NodeId: not DepthNodeId })
            DepthMotor.Update(new ServoSnapshot(DepthMotor.Index, DepthNodeId));
        DepthUnitPanel.DataContext = DepthNodeEnabledBox.DataContext = DepthMotor;
    }
    private void SyncMaster(bool enabled)
    {
        _syncMaster = true;
        try { MasterBox.IsChecked = Prescription.Master.IsChecked = enabled; }
        finally { _syncMaster = false; }
    }
    private void CancelPendingMotion()
    {
        _jogStartCancellation?.Cancel();
    }

    private async void Connect_Click(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        if (_connecting || IsDepthTrialRunning || _controller?.IsConnected == true) return;
        CommitSettings(); _connecting = true; UpdateControls();
        try
        {
            StopDepthMonitor();
            if (_controller != null) { await _controller.DisposeAsync(); _controller = null; }
            ICanTransport transport = BackendBox.SelectedIndex == 1 ? new SimulatedCanTransport() : new GcanTransport();
            AttachTrafficSource(transport);
            _canTransport = transport;
            var controller = new ServoController(transport, ControllerSettings(_settings));
            _controller = controller;
            var depthMonitor = new DepthNodeService(transport);
            _depthMonitorService = depthMonitor;
            depthMonitor.Log += QueueBusinessLog;
            depthMonitor.StartSession(_settings.Bitrate);
            DepthMonitor.Attach(depthMonitor, _settings.Bitrate);
            controller.StateChanged += snapshot => Dispatcher.BeginInvoke(() =>
            {
                if (_controller != controller) return;
                Motors[snapshot.MotorIndex].Update(snapshot);
                if (snapshot.MotorIndex == CalibrationIndex) UpdateCalibrationLive();
                UpdateControls();
            });
            controller.Log += QueueBusinessLog;
            controller.Error += text => Dispatcher.BeginInvoke(() =>
            {
                if (_controller != controller) return;
                Status(text); EnqueueDisplayLog($"{DateTimeOffset.Now:HH:mm:ss.fff} ERROR {text}");
                if (_rxAutomatic && !controller.MasterEnabled) _rxFault = text;
                if (!controller.MasterEnabled) { CancelPendingMotion(); SyncMaster(false); }
                if (!controller.IsConnected) { _calibrating = false; _jogHeld = false; }
                UpdateControls();
            });
            await controller.StartAsync(new(_settings.DeviceIndex, _settings.Channel, _settings.Bitrate));
            Status(transport is GcanTransport gcan ? "已连接 · " + gcan.BoardDescription : "模拟设备已连接 · 不会向真实 CAN 总线发送报文。");
        }
        catch { StopDepthMonitor(); if (_controller != null) { await _controller.DisposeAsync(); _controller = null; } DetachTrafficSource(); throw; }
        finally { _connecting = false; }
    });
    private async void Disconnect_Click(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        CancelPendingMotion();
        try { await StopPrescriptionRunAsync(); await StopDepthTrialAsync(); }
        finally
        {
            StopDepthMonitor();
            try { if (_controller != null) await _controller.DisconnectAsync(); }
            finally { _calibrating = false; _jogHeld = false; SyncMaster(false); }
        }
    }, "设备已断开；重新连接后需要手动开启控制并下发。");
    private void StopDepthMonitor()
    {
        _depthMonitorService?.Dispose();
        _depthMonitorService = null;
        _canTransport = null;
        DepthMonitor.Attach(null);
    }
    private async void Master_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading || _syncMaster || _controller == null) return;
        var controller = _controller;
        if (MasterBox.IsChecked != true) CancelPendingMotion();
        await Run(async () => { await Controller.SetMasterEnabledAsync(MasterBox.IsChecked == true); }, MasterBox.IsChecked == true ? "总开关已开启，等待手动下发或开始作业。" : "总开关已关闭。");
        if (ReferenceEquals(_controller, controller)) SyncMaster(controller.MasterEnabled);
    }
    private async void StopAll_Click(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        CancelPendingMotion();
        CancelDepthTrial();
        _rxLifetime?.Cancel();
        var couldSend = _controller?.IsConnected == true;
        try { if (_controller != null) await _controller.StopAllAsync(); }
        finally { _jogStartCancellation?.Cancel(); _jogHeld = false; _calibrating = false; SyncMaster(false); }
        Status(couldSend ? "已发送停止帧，总开关关闭；请观察设备确认停止。" : "当前未连接，无法发送停止帧；请在设备侧确认机构已停止。");
    });
    private async void SendRow_Click(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        if (_sendingDepthTarget) return;
        if (IsDepthTrialRunning) throw new InvalidOperationException("请先结束播深性能测试。");
        CommitSettings();
        var motor = DepthMotor ?? throw new InvalidOperationException("请先在参数设置中配置节点 11。");
        var controller = Controller;
        _sendingDepthTarget = true;
        UpdateControls();
        try
        {
            var depth = ReadDepth(motor.TargetText);
            await controller.MoveDepthAsync(motor.Index, depth);
        }
        finally { _sendingDepthTarget = false; }
    });
    private void UpdateControls()
    {
        if (ConnectButton == null) return;
        var connected = _controller?.IsConnected == true;
        var stopping = _controller?.IsStopping == true;
        var available = connected && !stopping && !IsDepthTrialRunning && DepthMotor?.Enabled == true;
        _calibrating = connected && DepthMotor is { } motor && _controller?.CalibrationMotorIndex == motor.Index;
        var masterEnabled = connected && _controller?.MasterEnabled == true;
        SyncMaster(masterEnabled);
        ConnectButton.IsEnabled = !connected && !_connecting && !IsDepthTrialRunning; DisconnectButton.IsEnabled = connected && !_connecting;
        BackendBox.IsEnabled = DeviceIndexBox.IsEnabled = ChannelBox.IsEnabled = BitrateBox.IsEnabled = !connected && !_connecting;
        MasterBox.IsEnabled = available && !_calibrating;
        BeginCalibrationButton.IsEnabled = available && !_calibrating && !_rxAutomatic;
        EndCalibrationButton.IsEnabled = _calibrating;
        JogPlusButton.IsEnabled = JogMinusButton.IsEnabled = available && _calibrating;
        CalibrationPanel.IsEnabled = DepthCalibrationButton.IsEnabled = DepthMotor is not null && !IsDepthTrialRunning && !_rxAutomatic;
        DepthTargetBox.IsEnabled = DepthMotor is not null && !IsDepthTrialRunning && !_rxAutomatic;
        DepthNodeEnabledBox.IsEnabled = DepthMotor is not null && !connected && !_connecting;
        NodeMappingList.IsEnabled = TriggerBox.IsEnabled = !connected && !_connecting;
        UpdateDepthReadout(available && !_calibrating && masterEnabled && !_rxAutomatic);
        UpdatePrescriptionControls();
        ConnectionBadge.Text = _connecting ? "● 正在连接" : connected ? BackendBox.SelectedIndex == 1 ? "● 模拟设备已连接" : "● CAN 已连接" : "● 未连接";
        ConnectionBadge.Foreground = new System.Windows.Media.SolidColorBrush(connected ? System.Windows.Media.Color.FromRgb(17,107,87) : System.Windows.Media.Color.FromRgb(99,118,110));
        UpdateDepthTrialControls();
    }

    private void UpdateDepthReadout(bool readyForTarget)
    {
        var calibration = DepthMotor is { } motor ? _settings.Motors[motor.Index] : null;
        var calibrated = calibration is { LimitsSet: true, FitValid: true };
        DepthCalibrationText.Text = calibrated ? "已标定" : calibration?.LimitsSet == true ? "待深度拟合" : "待限位标定";
        DepthRangeText.Text = calibrated && DepthRange(calibration!) is { } range
            ? $"行程 {range.Min:0.#}–{range.Max:0.#} mm" : "";
        SendDepthButton.IsEnabled = readyForTarget && calibrated && !_sendingDepthTarget
            && DepthMotor is { HasFreshFeedback: true, OnlineText: "在线" };
        DepthCommandHint.Text = DepthMotor switch
        {
            null => "未配置节点 11，请在参数设置中检查节点映射。",
            { Enabled: false } => "节点 11 已停用，可断开连接后在参数设置中启用。",
            _ when IsDepthTrialRunning => "播深性能测试正在控制单体。",
            _ when _rxAutomatic => "处方播深正在控制单体。手动接管前请先停止作业。",
            _ when !calibrated => "完成限位标定和深度拟合后，可以下发目标。",
            _ when _controller?.IsConnected != true => "请连接 CAN 设备。",
            { OnlineText: "报警" } => "节点 11 伺服报警，请检查驱动器。",
            { HasFreshFeedback: false } => "等待节点 11 的有效位置反馈。",
            _ when _controller?.MasterEnabled != true => "开启控制总开关后可下发目标。",
            _ => ""
        };
        DepthCommandHint.Visibility = DepthCommandHint.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static (double Min, double Max)? DepthRange(ServoCalibration calibration)
    {
        var shallow = calibration.FitA * calibration.LimitMin + calibration.FitB;
        var deep = calibration.FitA * calibration.LimitMax + calibration.FitB;
        return double.IsFinite(shallow) && double.IsFinite(deep) ? (Math.Min(shallow, deep), Math.Max(shallow, deep)) : null;
    }

    private void CalibrateRow_Click(object sender, RoutedEventArgs e) => MainTabs.SelectedIndex = 1;
    private async void BeginCalibration_Click(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        CancelPendingMotion(); CommitSettings(); await Controller.BeginCalibrationAsync(CalibrationIndex); _calibrating = true; SyncMaster(false);
    }, "已进入标定。点动需要按住按钮，松开即停止。");
    private async void EndCalibration_Click(object sender, RoutedEventArgs e) => await Run(EndCalibration, "标定操作已结束。");
    private async Task EndCalibration()
    {
        _jogHeld = false; if (_calibrating && _controller != null) await _controller.EndCalibrationAsync();
        _calibrating = false;
    }
    private void Mode_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_loading && _draft != null) { _draft = _draft with { Mode = ModeBox.SelectedIndex == 0 ? CalibrationMode.Direct : CalibrationMode.Indirect }; BuildCalibrationInputs(); }
    }
    private void LoadCalibration()
    {
        _draft = DepthMotor is { } motor ? _settings.Motors[motor.Index] : null;
        if (_draft is null)
        {
            ShallowBox.Clear();
            DeepBox.Clear();
            CalibrationInputs.Clear();
            InvalidateFit();
            UpdateCalibrationLive();
            return;
        }
        _loading = true; ModeBox.SelectedIndex = (int)_draft.Mode; _loading = false;
        ShallowBox.Text = _draft.LimitsSet ? _draft.LimitMin.ToString() : ""; DeepBox.Text = _draft.LimitsSet ? _draft.LimitMax.ToString() : "";
        BuildCalibrationInputs(); UpdateCalibrationLive();
    }
    private void BuildCalibrationInputs()
    {
        if (_draft == null) return;
        CalibrationInputs.Clear();
        int[] positions = _draft.LimitsSet ? CalibrationMath.DirectPositions(_draft) : [];
        for (var i = 0; i < 5; i++)
        {
            int? pos; string depth;
            if (_draft.Mode == CalibrationMode.Direct)
            {
                pos = positions.Length > i ? positions[i] : null;
                var saved = _draft.CalibrationPoints.FirstOrDefault(p => p.EncoderPos == pos);
                depth = saved?.DepthMm.ToString("0.###", CultureInfo.CurrentCulture) ?? "";
            }
            else
            {
                var point = _draft.IndirectPoints.ElementAtOrDefault(i) ?? new IndirectPoint((i + 1) * 20);
                pos = point.EncoderPos; depth = point.DepthMm.ToString("0.###", CultureInfo.CurrentCulture);
            }
            var input = new CalibrationInput(i, pos, depth); input.PropertyChanged += (_, _) => InvalidateFit(); CalibrationInputs.Add(input);
        }
        CalibrationHelp.Text = _draft.Mode == CalibrationMode.Direct ? "移动到每个位置，填入实际测量深度；至少记录2点。" : "放入挡块，点动至刚接触后记录位置；至少记录2点。";
        InvalidateFit();
    }
    private void InvalidateFit() { _fit = null; if (SaveFitButton != null) SaveFitButton.IsEnabled = false; if (FitText != null) FitText.Text = "标定点有变化，请重新计算拟合"; }
    private void UpdateCalibrationLive()
    {
        CalibrationLiveText.Text = DepthMotor is { } motor ? $"当前位置 {motor.PositionText}    {motor.OnlineText}" : "未配置节点 11";
    }
    private int FreshPosition()
    {
        _ = Controller;
        if (!_calibrating) throw new InvalidOperationException("请先进入标定。");
        var s = Motors[CalibrationIndex].Snapshot;
        if (!s.Online || s.Position == null || Environment.TickCount64 - s.PositionAtMs > 1000) throw new InvalidOperationException("当前位置反馈已过期，请检查连接并等待新的位置反馈。");
        return s.Position.Value;
    }
    private void CaptureShallow_Click(object sender, RoutedEventArgs e) => _ = Run(() => { ShallowBox.Text = FreshPosition().ToString(); InvalidateFit(); return Task.CompletedTask; });
    private void CaptureDeep_Click(object sender, RoutedEventArgs e) => _ = Run(() => { DeepBox.Text = FreshPosition().ToString(); InvalidateFit(); return Task.CompletedTask; });
    private void SaveLimits_Click(object sender, RoutedEventArgs e) => _ = Run(() =>
    {
        if (!int.TryParse(ShallowBox.Text, out var min) || !int.TryParse(DeepBox.Text, out var max) || min == max) throw new ArgumentException("请记录两个不同的最浅、最深位置。");
        _draft = (_draft ?? _settings.Motors[CalibrationIndex]) with { LimitMin = min, LimitMax = max, LimitsSet = true, FitValid = false, CalibrationPoints = [], IndirectPoints = [new(20),new(40),new(60),new(80),new(100)] };
        PersistCalibration(_draft); BuildCalibrationInputs(); return Task.CompletedTask;
    }, "软件限位已保存；请完成深度拟合后再下发深度。");
    private async Task StartJog(int direction)
    {
        if (_jogHeld) return;
        if (!_calibrating) throw new InvalidOperationException("请先进入标定。");
        CommitSettings(); _jogHeld = true;
        _jogStartCancellation?.Dispose();
        _jogStartCancellation = new CancellationTokenSource();
        try { await Controller.JogAsync(CalibrationIndex, direction, _jogStartCancellation.Token); }
        catch { _jogHeld = false; throw; }
    }
    private async Task StopJog()
    {
        _jogHeld = false; _jogStartCancellation?.Cancel();
        if (_controller?.IsConnected == true && _calibrating) await _controller.StopJogAsync(CalibrationIndex);
    }
    private async void Jog_MouseDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true; var button = (Button)sender; button.Focus(); button.CaptureMouse();
        await Run(() => StartJog(int.Parse((string)button.Tag, CultureInfo.InvariantCulture)));
    }
    private async void Jog_MouseUp(object sender, MouseButtonEventArgs e) { e.Handled = true; ((Button)sender).ReleaseMouseCapture(); await Run(StopJog); }
    private async void Jog_LostCapture(object sender, MouseEventArgs e) { if (_jogHeld) await Run(StopJog); }
    private async void Jog_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) { if (_jogHeld) await Run(StopJog); }
    private async void Window_PreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Space || !_jogHeld) return;
        e.Handled = true;
        await Run(StopJog);
    }
    private async void Jog_KeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Space) { e.Handled = true; if (!e.IsRepeat) await Run(() => StartJog(int.Parse((string)((Button)sender).Tag, CultureInfo.InvariantCulture))); } }
    private async void Jog_KeyUp(object sender, KeyEventArgs e) { if (e.Key == Key.Space) { e.Handled = true; await Run(StopJog); } }
    private async void StopJog_Click(object sender, RoutedEventArgs e) => await Run(StopJog);
    private async void MovePoint_Click(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        if (!_calibrating || _draft?.LimitsSet != true) throw new InvalidOperationException("请先进入标定并保存限位。");
        var input = CalibrationInputs[(int)((Button)sender).Tag];
        if (input.Position == null) throw new InvalidOperationException("该点还没有编码器位置。");
        await Controller.MovePositionAsync(CalibrationIndex, input.Position.Value);
    });
    private void CapturePoint_Click(object sender, RoutedEventArgs e) => _ = Run(() =>
    {
        if (_draft?.Mode != CalibrationMode.Indirect) throw new InvalidOperationException("直接测量模式请移动到预定位置后填写深度。");
        CalibrationInputs[(int)((Button)sender).Tag].Position = FreshPosition(); return Task.CompletedTask;
    }, "已记录当前位置，尚未保存拟合。");
    private void ClearPoint_Click(object sender, RoutedEventArgs e)
    {
        var input = CalibrationInputs[(int)((Button)sender).Tag]; if (_draft?.Mode == CalibrationMode.Indirect) input.Position = null; else input.DepthText = "";
    }
    private List<CalibrationPoint> FitPoints() => CalibrationInputs.Where(p => p.Position != null && !string.IsNullOrWhiteSpace(p.DepthText))
        .Select(p => new CalibrationPoint(p.Position!.Value, ReadDepth(p.DepthText))).ToList();
    private void Fit_Click(object sender, RoutedEventArgs e) => _ = Run(() =>
    {
        CalibrationGrid.CommitEdit(); CalibrationGrid.CommitEdit(DataGridEditingUnit.Row, true);
        if (_draft?.LimitsSet != true) throw new InvalidOperationException("请先保存限位。");
        var fit = CalibrationMath.Fit(FitPoints()); _fit = (fit.A, fit.B, fit.RSquared, fit.MaxResidualMm);
        FitText.Text = $"深度 = {fit.A:G7} × 位置 + {fit.B:F3}    R²={fit.RSquared:F4}    最大残差 {fit.MaxResidualMm:F2} mm"; SaveFitButton.IsEnabled = true; return Task.CompletedTask;
    });
    private void SaveFit_Click(object sender, RoutedEventArgs e) => _ = Run(() =>
    {
        if (_fit == null || _draft == null) throw new InvalidOperationException("请先重新计算拟合。");
        _draft = _draft with { CalibrationPoints = FitPoints(), FitA = _fit.Value.A, FitB = _fit.Value.B, FitValid = true,
            IndirectPoints = _draft.Mode == CalibrationMode.Indirect ? CalibrationInputs.Select(p => new IndirectPoint(ReadDepth(p.DepthText), p.Position)).ToList() : _draft.IndirectPoints };
        CalibrationMath.ValidateCalibration(_draft); PersistCalibration(_draft); return Task.CompletedTask;
    }, "限位与深度标定已保存。");
    private void PersistCalibration(ServoCalibration cal)
    {
        // The draft can predate a node/label/enabled edit in the settings screen.
        // Calibration owns mechanism data; the current row owns its CAN address and identity.
        var merged = CalibrationFile.Apply(cal, _settings.Motors[cal.MotorIndex]);
        var motors = _settings.Motors.ToList(); motors[cal.MotorIndex] = merged;
        var next = _settings with { Motors = motors };
        _controller?.UpdateSettings(ControllerSettings(next));
        try { _store.Save(next); }
        catch { _controller?.UpdateSettings(ControllerSettings(_settings)); throw; }
        _settings = next;
        if (_draft?.MotorIndex == merged.MotorIndex) _draft = merged;
    }
    private async void MainTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || e.Source != MainTabs) return;
        if (MainTabs.SelectedIndex == 3) FlushLogs();
        if (MainTabs.SelectedIndex == 1 || !_calibrating) return;
        await Run(EndCalibration);
    }
    private void SaveSettings_Click(object sender, RoutedEventArgs e) => _ = Run(() => { CommitSettings(); return Task.CompletedTask; }, "参数已保存。");

    private void Import_Click(object sender, RoutedEventArgs e) => _ = Run(() =>
    {
        if (_controller?.IsConnected == true) throw new InvalidOperationException("导入标定前请先断开连接。");
        var targetIndex = CalibrationIndex;
        var dialog = new OpenFileDialog { Filter = "伺服标定 JSON|*.json", Title = "导入安卓或电脑端伺服标定" }; if (dialog.ShowDialog(this) != true) return Task.CompletedTask;
        var source = CalibrationFile.Import(File.ReadAllText(dialog.FileName, Encoding.UTF8));
        var selected = SelectImport(source); if (selected == null) return Task.CompletedTask;
        var imported = CalibrationFile.Apply(selected, _settings.Motors[targetIndex]);
        PersistCalibration(imported); LoadCalibration(); Status("已导入节点 11 的标定。"); return Task.CompletedTask;
    });
    private ServoCalibration? SelectImport(IReadOnlyList<ServoCalibration> source)
    {
        var window = new Window { Owner = this, Title = "选择要导入的标定", Width = 540, Height = 400, WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize };
        var panel = new DockPanel { Margin = new Thickness(20) };
        var target = new TextBlock { Text = "将所选标定导入播深单体 · CANopen ID 11" };
        DockPanel.SetDock(target, Dock.Top); panel.Children.Add(target);
        var list = new ListBox { ItemsSource = source.Select(s => $"来源 {s.MotorIndex + 1} 号 · 节点{s.NodeId} · {s.Label} · {(s.FitValid ? "已拟合" : "仅限位")}").ToList(), SelectedIndex = 0, Margin = new Thickness(4, 10, 4, 10) };
        var confirm = new Button { Content = "导入所选标定", HorizontalAlignment = HorizontalAlignment.Right }; DockPanel.SetDock(confirm, Dock.Bottom); panel.Children.Add(confirm); panel.Children.Add(list);
        confirm.Click += (_, _) => { if (list.SelectedIndex >= 0) window.DialogResult = true; };
        window.Content = panel;
        if (window.ShowDialog() != true) return null;
        return source[list.SelectedIndex];
    }
    private void Export_Click(object sender, RoutedEventArgs e) => _ = Run(() =>
    {
        var calibrated = _settings.Motors.Where(m => m.LimitsSet || m.FitValid).ToList();
        if (calibrated.Count == 0) throw new InvalidOperationException("尚无已保存的标定数据。");
        var dialog = new SaveFileDialog { Filter = "伺服标定 JSON|*.json", FileName = $"servoCalibration_{DateTime.Now:yyyyMMdd_HHmmss}.json" }; if (dialog.ShowDialog(this) != true) return Task.CompletedTask;
        File.WriteAllText(dialog.FileName, CalibrationFile.Export(calibrated, AppVersion), new UTF8Encoding(false)); Status("标定已导出，可导入安卓端。"); return Task.CompletedTask;
    });
    private void FlushLogs()
    {
        DepthMonitor.Refresh();
        while (_pendingLogs.TryDequeue(out var line)) _logs.Enqueue(line);
        while (_logs.Count > 2000) _logs.Dequeue();
        RefreshRecordingBanner();
        RefreshLogView();
    }
    private void SaveLog_Click(object sender, RoutedEventArgs e) => _ = Run(() =>
    {
        FlushLogs(); var dialog = new SaveFileDialog { Filter = "CAN日志|*.log", FileName = $"depth_can_{DateTime.Now:yyyyMMdd_HHmmss}.log" };
        if (dialog.ShowDialog(this) == true) File.WriteAllLines(dialog.FileName, _logs, new UTF8Encoding(false)); return Task.CompletedTask;
    });
    private void ClearLog_Click(object sender, RoutedEventArgs e) { _logs.Clear(); while (_pendingLogs.TryDequeue(out _)) { } LogBox.Clear(); }
    private async void Window_Deactivated(object? sender, EventArgs e) { if (_jogHeld) await Run(StopJog); }
    private async void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_allowClose) return;
        e.Cancel = true; if (_closing) return; _closing = true; CancelPendingMotion(); IsEnabled = false;
        try
        {
            try { await StopPrescriptionRunAsync(); await StopDepthTrialAsync(); }
            finally { StopDepthMonitor(); if (_controller != null) await _controller.DisposeAsync(); }
        }
        catch (Exception ex) { MessageBox.Show(this, "停机未能确认：" + ex.Message + "\n请在设备侧确认机构已停止。", "连接异常", MessageBoxButton.OK, MessageBoxImage.Warning); }
        finally
        {
            DetachTrafficSource();
            Prescription.ClosePanel();
            await StopRecordingAsync();
            if (_fileRecorder.Snapshot.State == CanRecordingState.Faulted)
                MessageBox.Show(this, "CAN 记录文件不完整：" + _fileRecorder.Snapshot.Error + "\n" + _fileRecorder.Snapshot.FilePath,
                    "文件记录异常", MessageBoxButton.OK, MessageBoxImage.Warning);
            _logTimer.Stop(); _allowClose = true; _ = Dispatcher.BeginInvoke(Close);
        }
    }
}
