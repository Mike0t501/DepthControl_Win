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
    private CancellationTokenSource? _batchCancellation;
    private bool _sendingBatch;
    private ServoCalibration? _draft;
    private (double A, double B, double R2, double Residual)? _fit;
    public ObservableCollection<MotorRow> Motors { get; } = [];
    public ObservableCollection<CalibrationInput> CalibrationInputs { get; } = [];
    private int CalibrationIndex => Math.Max(0, CalibrationMotorBox.SelectedIndex);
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
        InitializeComponent();
        DataContext = this;
        InitializeCanLogging();
        foreach (var cal in _settings.Motors) Motors.Add(new(cal));
        CalibrationMotorBox.ItemsSource = Enumerable.Range(1, 8).Select(i => $"{i} 号伺服").ToList();
        CalibrationMotorBox.SelectedIndex = 0;
        DeviceIndexBox.Text = _settings.DeviceIndex.ToString();
        ChannelBox.SelectedIndex = (int)_settings.Channel;
        foreach (ComboBoxItem item in BitrateBox.Items) if (item.Tag?.ToString() == _settings.Bitrate.ToString()) BitrateBox.SelectedItem = item;
        JogSpeedBox.Text = _settings.JogSpeed.ToString(); PositionSpeedBox.Text = _settings.PositionSpeed.ToString(); AccelerationBox.Text = _settings.Acceleration.ToString();
        TriggerBox.SelectedIndex = (int)_settings.TriggerMode;
        StoragePathText.Text = $"配置目录：{_store.DirectoryPath}";
        if (Environment.GetCommandLineArgs().Contains("--simulate")) BackendBox.SelectedIndex = 1;
        _loading = false;
        LoadCalibration();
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
        MotorGrid.CommitEdit(); MotorGrid.CommitEdit(DataGridEditingUnit.Row, true);
        var motors = Motors.Select(r => _settings.Motors[r.Index] with { NodeId = r.NodeId, Enabled = r.Enabled, Label = r.Label.Trim() }).ToList();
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
        _controller?.UpdateSettings(next);
        try { _store.Save(next); }
        catch { _controller?.UpdateSettings(_settings); throw; }
        _settings = next;
    }
    private void SyncMaster(bool enabled)
    {
        _syncMaster = true;
        try { MasterBox.IsChecked = enabled; }
        finally { _syncMaster = false; }
    }
    private void CancelPendingMotion()
    {
        _batchCancellation?.Cancel();
        _jogStartCancellation?.Cancel();
    }

    private async void Connect_Click(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        if (_connecting || _controller?.IsConnected == true) return;
        CommitSettings(); _connecting = true; UpdateControls();
        try
        {
            StopDepthMonitor();
            if (_controller != null) { await _controller.DisposeAsync(); _controller = null; }
            ICanTransport transport = BackendBox.SelectedIndex == 1 ? new SimulatedCanTransport() : new GcanTransport();
            AttachTrafficSource(transport);
            _canTransport = transport;
            var controller = new ServoController(transport, _settings);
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
        StopDepthMonitor();
        try { if (_controller != null) await _controller.DisconnectAsync(); }
        finally { _calibrating = false; _jogHeld = false; SyncMaster(false); }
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
        await Run(async () => { await Controller.SetMasterEnabledAsync(MasterBox.IsChecked == true); }, MasterBox.IsChecked == true ? "总开关已开启，等待点击下发。" : "总开关已关闭。");
        if (ReferenceEquals(_controller, controller)) SyncMaster(controller.MasterEnabled);
    }
    private async void StopAll_Click(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        CancelPendingMotion();
        var couldSend = _controller?.IsConnected == true;
        try { if (_controller != null) await _controller.StopAllAsync(); }
        finally { _jogStartCancellation?.Cancel(); _jogHeld = false; _calibrating = false; SyncMaster(false); }
        Status(couldSend ? "已发送停止帧，总开关关闭；请观察设备确认停止。" : "当前未连接，无法发送停止帧；请在设备侧确认机构已停止。");
    });
    private void FillAll_Click(object sender, RoutedEventArgs e) => _ = Run(() =>
    {
        var value = ReadDepth(GlobalTargetBox.Text).ToString("0.###", CultureInfo.CurrentCulture);
        foreach (var row in Motors.Where(r => r.Enabled)) row.TargetText = value;
        return Task.CompletedTask;
    }, "已填入启用行的待下发目标，尚未发送。");
    private async void SendRow_Click(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        if (_sendingBatch) throw new InvalidOperationException("正在批量下发，请等待完成或全部停止。");
        CommitSettings(); var index = (int)((Button)sender).Tag; await Controller.MoveDepthAsync(index, ReadDepth(Motors[index].TargetText));
    });
    private async void SendAll_Click(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        if (_sendingBatch) throw new InvalidOperationException("已有一批目标正在下发。");
        CommitSettings(); var controller = Controller;
        if (!controller.MasterEnabled) throw new InvalidOperationException("请先开启控制总开关。");
        var targets = Motors.Where(r => r.Enabled).Select(r => (r.Index, Depth: ReadDepth(r.TargetText))).ToList();
        if (targets.Count == 0) throw new InvalidOperationException("没有启用的电机。");
        var failures = new List<string>();
        using var batch = new CancellationTokenSource();
        _batchCancellation = batch; _sendingBatch = true; UpdateControls();
        try
        {
            foreach (var target in targets)
            {
                batch.Token.ThrowIfCancellationRequested();
                if (!controller.MasterEnabled) break;
                try { await controller.MoveDepthAsync(target.Index, target.Depth, batch.Token); }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    failures.Add($"{target.Index + 1}号：{ex.Message}");
                    if (!controller.MasterEnabled) break;
                }
            }
            Status(failures.Count == 0 ? "全部目标已提交，请查看各路到位反馈。" : "部分电机未下发：" + string.Join("；", failures));
        }
        finally { if (ReferenceEquals(_batchCancellation, batch)) _batchCancellation = null; _sendingBatch = false; }
    });
    private void UpdateControls()
    {
        if (ConnectButton == null) return;
        var connected = _controller?.IsConnected == true;
        var stopping = _controller?.IsStopping == true;
        if (connected && _controller != null) { _calibrating = _controller.CalibrationMotorIndex == CalibrationIndex; SyncMaster(_controller.MasterEnabled); }
        else _calibrating = false;
        ConnectButton.IsEnabled = !connected && !_connecting; DisconnectButton.IsEnabled = connected && !_connecting;
        BackendBox.IsEnabled = DeviceIndexBox.IsEnabled = ChannelBox.IsEnabled = BitrateBox.IsEnabled = !connected && !_connecting;
        MasterBox.IsEnabled = connected && !_calibrating && !stopping;
        BeginCalibrationButton.IsEnabled = connected && !_calibrating && !stopping;
        EndCalibrationButton.IsEnabled = _calibrating;
        JogPlusButton.IsEnabled = JogMinusButton.IsEnabled = connected && _calibrating && !stopping;
        CalibrationMotorBox.IsEnabled = !_calibrating;
        SendAllButton.IsEnabled = connected && !_sendingBatch && !_calibrating && !stopping;
        EnabledColumn.IsReadOnly = connected;
        NodeMappingList.IsEnabled = TriggerBox.IsEnabled = !connected;
        ConnectionBadge.Text = _connecting ? "● 正在连接" : connected ? BackendBox.SelectedIndex == 1 ? "● 模拟设备已连接" : "● CAN 已连接" : "● 未连接";
        ConnectionBadge.Foreground = new System.Windows.Media.SolidColorBrush(connected ? System.Windows.Media.Color.FromRgb(17,107,87) : System.Windows.Media.Color.FromRgb(99,118,110));
    }

    private void CalibrateRow_Click(object sender, RoutedEventArgs e)
    {
        CalibrationMotorBox.SelectedIndex = (int)((Button)sender).Tag; MainTabs.SelectedIndex = 1;
    }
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
    private void CalibrationMotor_Changed(object sender, SelectionChangedEventArgs e) { if (!_loading) LoadCalibration(); }
    private void Mode_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_loading && _draft != null) { _draft = _draft with { Mode = ModeBox.SelectedIndex == 0 ? CalibrationMode.Direct : CalibrationMode.Indirect }; BuildCalibrationInputs(); }
    }
    private void LoadCalibration()
    {
        _draft = _settings.Motors[CalibrationIndex];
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
        var snapshot = Motors.ElementAtOrDefault(CalibrationIndex)?.Snapshot;
        CalibrationLiveText.Text = snapshot?.Position is int pos ? $"当前位置：{pos}   {(snapshot.Online ? "在线" : "离线")}" : "当前位置：—";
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
        _controller?.UpdateSettings(next);
        try { _store.Save(next); }
        catch { _controller?.UpdateSettings(_settings); throw; }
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
        var dialog = new OpenFileDialog { Filter = "伺服标定 JSON|*.json", Title = "导入安卓或电脑端伺服标定" }; if (dialog.ShowDialog(this) != true) return Task.CompletedTask;
        var source = CalibrationFile.Import(File.ReadAllText(dialog.FileName, Encoding.UTF8));
        var selected = SelectImport(source); if (selected == null) return Task.CompletedTask;
        var imported = CalibrationFile.Apply(selected, _settings.Motors[CalibrationIndex]);
        PersistCalibration(imported); LoadCalibration(); Status($"已将标定导入{CalibrationIndex + 1}号，节点地址保持{imported.NodeId}。"); return Task.CompletedTask;
    });
    private ServoCalibration? SelectImport(IReadOnlyList<ServoCalibration> source)
    {
        var window = new Window { Owner = this, Title = "选择要导入的标定", Width = 540, Height = 400, WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize };
        var panel = new DockPanel { Margin = new Thickness(20) };
        var target = new ComboBox { ItemsSource = Enumerable.Range(1, 8).Select(i => $"导入到 {i} 号伺服").ToList(), SelectedIndex = CalibrationIndex };
        DockPanel.SetDock(target, Dock.Top); panel.Children.Add(target);
        var list = new ListBox { ItemsSource = source.Select(s => $"来源 {s.MotorIndex + 1} 号 · 节点{s.NodeId} · {s.Label} · {(s.FitValid ? "已拟合" : "仅限位")}").ToList(), SelectedIndex = 0, Margin = new Thickness(4, 10, 4, 10) };
        var confirm = new Button { Content = "导入所选标定", HorizontalAlignment = HorizontalAlignment.Right }; DockPanel.SetDock(confirm, Dock.Bottom); panel.Children.Add(confirm); panel.Children.Add(list);
        confirm.Click += (_, _) => { if (list.SelectedIndex >= 0) window.DialogResult = true; };
        window.Content = panel;
        if (window.ShowDialog() != true) return null;
        CalibrationMotorBox.SelectedIndex = target.SelectedIndex;
        return source[list.SelectedIndex];
    }
    private void Export_Click(object sender, RoutedEventArgs e) => _ = Run(() =>
    {
        var calibrated = _settings.Motors.Where(m => m.LimitsSet || m.FitValid).ToList();
        if (calibrated.Count == 0) throw new InvalidOperationException("尚无已保存的标定数据。");
        var dialog = new SaveFileDialog { Filter = "伺服标定 JSON|*.json", FileName = $"servoCalibration_{DateTime.Now:yyyyMMdd_HHmmss}.json" }; if (dialog.ShowDialog(this) != true) return Task.CompletedTask;
        File.WriteAllText(dialog.FileName, CalibrationFile.Export(calibrated, typeof(MainWindow).Assembly.GetName().Version?.ToString(3) ?? "1.0.1"), new UTF8Encoding(false)); Status("标定已导出，可导入安卓端。"); return Task.CompletedTask;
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
        try { StopDepthMonitor(); if (_controller != null) await _controller.DisposeAsync(); }
        catch (Exception ex) { MessageBox.Show(this, "停机未能确认：" + ex.Message + "\n请在设备侧确认机构已停止。", "连接异常", MessageBoxButton.OK, MessageBoxImage.Warning); }
        finally
        {
            DetachTrafficSource();
            await _fileRecorder.StopAsync();
            if (_fileRecorder.Snapshot.State == CanRecordingState.Faulted)
                MessageBox.Show(this, "CAN 记录文件不完整：" + _fileRecorder.Snapshot.Error + "\n" + _fileRecorder.Snapshot.FilePath,
                    "文件记录异常", MessageBoxButton.OK, MessageBoxImage.Warning);
            _logTimer.Stop(); _allowClose = true; _ = Dispatcher.BeginInvoke(Close);
        }
    }
}
