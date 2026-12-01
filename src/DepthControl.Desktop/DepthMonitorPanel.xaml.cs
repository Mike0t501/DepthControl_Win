using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using DepthControl.Core;

namespace DepthControl.Desktop;

public partial class DepthMonitorPanel : UserControl
{
    internal const int FirstUnitBaseId = 0x680;
    private static readonly byte[] EditableSubs = [9, 12, 13, 14, 15, 16, 17];
    private static readonly string[] FlagNames = ["电压故障", "ADC 饱和", "低止点", "高止点", "稳定中", "研究流", "未存 Flash", "采样缺口"];
    private sealed record MaintenanceNode(int BaseId, string Label);
    private DepthNodeService? _service;
    private DepthNodeParameterSet? _loaded;
    private bool _researchReady;
    private bool _busy;
    private int _bitrate = 500_000;

    public DepthMonitorPanel()
    {
        InitializeComponent();
        var nodes = Enumerable.Range(0, 8).Select(row => new MaintenanceNode(FirstUnitBaseId + 8 * row, $"{row + 1} 号 · 0x{FirstUnitBaseId + 8 * row:X3}")).ToList();
        TargetRowBox.ItemsSource = nodes.Select(node => node.Label).ToList();
        TargetRowBox.SelectedIndex = 0;
        MaintenanceNodeBox.SelectedValuePath = nameof(MaintenanceNode.BaseId);
        MaintenanceNodeBox.ItemsSource = nodes.Append(new MaintenanceNode(0x6C0, "出厂未配号 · 0x6C0")).ToList();
        SelectNode(FirstUnitBaseId);
        UpdateControls();
    }

    internal int SelectedBaseId => (MaintenanceNodeBox.SelectedItem as MaintenanceNode)?.BaseId ?? FirstUnitBaseId;
    internal bool HasParameters => _loaded is not null;
    internal bool IsBusy => _busy;
    internal string OperationStatus => OperationText.Text;
    internal int SampleCount => Chart.SampleCount;
    internal string LiveVoltageText => LatestVoltageText.Text;
    internal string LiveStatus => BoardStatusText.Text;
    internal string ReportText { get => ReportBox.Text; set => ReportBox.Text = value; }
    internal byte ResearchRate { get => (byte)(ResearchRateBox.SelectedIndex + 1); set => ResearchRateBox.SelectedIndex = value - 1; }
    internal string ResearchTimeoutText { get => ResearchTimeoutBox.Text; set => ResearchTimeoutBox.Text = value; }
    internal string ResearchOperationStatus => ResearchOperationText.Text;
    internal string ResearchStatus => ResearchStateText.Text;
    internal bool CanStopResearch => StopResearchButton.IsEnabled;
    internal bool CanStartResearch => StartResearchButton.IsEnabled;
    internal void SelectNode(int baseId) => MaintenanceNodeBox.SelectedValue = baseId;
    internal void ShowConfigurationPreview() => ShowMaintenancePreview(ConfigurationCard);
    internal void ShowProvisionPreview() => ShowMaintenancePreview(ProvisionCard);
    internal void ShowResearchPreview() => ShowMaintenancePreview(ResearchCard);
    internal void ShowOverviewPreview()
    {
        MaintenanceExpander.IsExpanded = false;
        FindDashboardScroll()?.ScrollToTop();
    }

    private void ShowMaintenancePreview(FrameworkElement card)
    {
        MaintenanceExpander.IsExpanded = true;
        if (FindDashboardScroll() is not { } scroll) return;
        scroll.UpdateLayout();
        scroll.ScrollToVerticalOffset(scroll.VerticalOffset + card.TranslatePoint(new Point(), scroll).Y);
    }

    private ScrollViewer? FindDashboardScroll()
    {
        for (var parent = VisualTreeHelper.GetParent(this); parent is not null; parent = VisualTreeHelper.GetParent(parent))
            if (parent is ScrollViewer scroll) return scroll;
        return null;
    }

    internal void Attach(DepthNodeService? service, int bitrate = 500_000)
    {
        _service = service;
        _bitrate = bitrate;
        _busy = false;
        ClearParameters();
        UniqueBoardBox.IsChecked = false;
        OperationText.Text = "尚未执行配置操作。";
        ResearchOperationText.Text = "尚未执行研究模式操作。";
        Refresh();
    }

    internal void Refresh()
    {
        var states = _service?.Snapshots;
        var now = Environment.TickCount64;
        ShowLiveVoltage(states?.FirstOrDefault(state => state.BaseId == FirstUnitBaseId), now);
        Chart.SetSamples(_service?.GetRecentSamples(FirstUnitBaseId) ?? [], now);
        var selected = states?.FirstOrDefault(state => state.BaseId == SelectedBaseId);
        NodeDetails.Text = selected is null ? "等待 INFO 与 STATUS…" : Details(selected, now);
        ShowResearchState(selected, now);
        NodeDetails.Foreground = selected is not null && (!selected.VersionCompatible || (selected.Flags & 3) != 0)
            ? new SolidColorBrush(Color.FromRgb(181, 50, 50)) : new SolidColorBrush(Color.FromRgb(88, 114, 105));
        if (_service is { IsActive: false } && _loaded is not null)
        {
            _loaded = null;
            ParametersText.Text = "连接已结束，重新连接并读取后才能修改参数。";
        }
        // A completed parameter read after boot is already current even if the first STATUS
        // has not arrived yet. Only an existing STATUS becoming stale invalidates that read.
        else if (_loaded is not null && (selected is null || !selected.Online && selected.LastStatusMs > 0
            || !selected.VersionCompatible || selected.ReportPeriodMs is null))
        {
            ClearParameters();
            ParametersText.Text = "节点已重启、离线或协议不兼容，原参数快照已作废。请重新读取节点实际参数。";
            OperationText.Text = "原参数快照已作废，修改和 Flash 保存已禁用。";
        }
        UpdateControls();
    }

    private void ShowLiveVoltage(DepthNodeSnapshot? state, long now)
    {
        var active = _service?.IsActive == true && _bitrate == 500_000;
        var fresh = active && state is { Online: true, VersionCompatible: true, LastStatusMs: > 0 };
        LatestVoltageText.Text = FormatVoltage(fresh ? state!.LatestMv : null);
        MeanVoltageText.Text = FormatVoltage(fresh ? state!.MeanMv : null);
        VoltageAgeText.Text = active && state?.LastStatusMs is > 0 ? $"{AgeSeconds(state.LastStatusMs, now):0.0}" : "—";

        var status = _service is null ? "未连接"
            : _bitrate != 500_000 ? "速率不符"
            : !active ? "连接中断"
            : state is { VersionCompatible: false } ? "协议不符"
            : state is null or { LastStatusMs: 0 } ? "等待信号"
            : !fresh ? "离线"
            : (state.Flags & (byte)(DepthNodeFlags.Fault | DepthNodeFlags.Saturated | DepthNodeFlags.Overrun)) != 0 ? "报警"
            : state.LatestMv is null || state.MeanMv is null ? "电压无效" : "在线";
        BoardStatusText.Text = status;
        LiveDetailsText.Text = status switch
        {
            "未连接" => "连接 CAN 后读取传感器端电压。",
            "速率不符" => "CANBoard 使用 500 kbit/s，请检查连接速率。",
            "连接中断" => "CAN 通信已中断，电压停止更新。",
            "协议不符" => "检测节点协议版本不兼容。",
            "等待信号" => "等待 1 号检测节点回传电压。",
            "离线" => "检测节点已停止回传，曲线为历史记录。",
            _ => $"传感器端电压 · {FlagsText(state!)}"
        };
    }

    private static double AgeSeconds(long timestamp, long now) => Math.Max(0, now - timestamp) / 1000d;
    private static string FormatVoltage(double? value) => value?.ToString("F1", CultureInfo.CurrentCulture) ?? "—";

    private static string Details(DepthNodeSnapshot state, long now) =>
        (state.IcdVersion is not null && !state.VersionCompatible ? "协议不兼容：STATUS 解析与配置写入已禁用。\n" : "") +
        $"ICD {(state.IcdVersion is { } icd ? $"0x{icd:X2}" : "—")} · 固件 {state.FirmwareRevision?.ToString() ?? "—"} · " +
        $"运行 {state.UptimeSeconds?.ToString() ?? "—"} s · VDDA {(state.VddaMv is > 0 ? state.VddaMv.ToString() : "—")} mV · 温度 {(state.TemperatureC is { } temperature && temperature != -128 ? temperature.ToString() : "—")} ℃\n" +
        $"滤波 CRC {(state.CfgCrc is { } crc ? $"0x{crc:X2}" : "—")} · 序号 {state.Sequence} · 丢帧累计 {state.LostFrames} · 发送队列丢弃 {state.TxDrop?.ToString() ?? "—"}" +
        $"\n波动 {FormatVoltage(state.SpanMv)} mV · 数据年龄 {(state.LastStatusMs > 0 ? $"{AgeSeconds(state.LastStatusMs, now):0.0} s" : "—")} · {FlagsText(state)}" +
        (state.ConfigError is { Length: > 0 } error ? $"\n配置提示：{error}" : "");

    private void UpdateControls()
    {
        if (ReadButton is null) return;
        var active = _service?.IsActive == true && _bitrate == 500_000;
        var compatible = _service?.Snapshots.FirstOrDefault(state => state.BaseId == SelectedBaseId)?.VersionCompatible != false;
        MaintenanceNodeBox.IsEnabled = TargetRowBox.IsEnabled = UniqueBoardBox.IsEnabled = !_busy;
        ReadButton.IsEnabled = active && !_busy;
        Editors.IsEnabled = active && compatible && !_busy && _loaded is not null;
        WriteButton.IsEnabled = BurnButton.IsEnabled = active && compatible && !_busy && _loaded is not null;
        ResearchRateBox.IsEnabled = ResearchTimeoutBox.IsEnabled = active && compatible && !_busy;
        var online = _service?.Snapshots.FirstOrDefault(state => state.BaseId == SelectedBaseId)?.Online == true;
        ResearchTimeoutButton.IsEnabled = StartResearchButton.IsEnabled = active && compatible && !_busy && online && _researchReady;
        var readHint = _researchReady ? null : "请先读取所选节点的实际研究采样率与自动关闭时间。";
        ResearchTimeoutButton.ToolTip = StartResearchButton.ToolTip = readHint;
        // Stopping remains available even if the ordinary parameter read failed or STATUS went stale.
        StopResearchButton.IsEnabled = active && compatible && !_busy;
        var targetBase = FirstUnitBaseId + 8 * Math.Max(0, TargetRowBox.SelectedIndex);
        var targetOccupied = _service?.Snapshots.Any(state => state.BaseId == targetBase && state.Online) == true;
        ProvisionButton.IsEnabled = active && !_busy && UniqueBoardBox.IsChecked == true && !targetOccupied;
        ProvisionButton.ToolTip = targetOccupied ? "目标行已有在线节点，请先移除该节点或选择空闲行。" : "将出厂地址 0x6C0 的单块板分配到目标行。";
    }

    private void ClearParameters()
    {
        _loaded = null;
        _researchReady = false;
        foreach (var box in new[] { ReportBox, StopLowBox, StopHighBox, FaultLowBox, FaultHighBox, GainBox, OffsetBox }) box.Clear();
        ParametersText.Text = "先读取节点实际参数，再修改。写入只改变节点 RAM；Flash 保存需单独点击。";
        FilterText.Text = "滤波参数：未读取。当前固件为固定直出，滤波参数只读。";
        ResearchRateBox.SelectedIndex = 1;
        ResearchTimeoutBox.Text = "600";
    }

    private void ShowParameters(DepthNodeParameterSet parameters)
    {
        _loaded = parameters.Errors.Count == 0 && EditableSubs.All(parameters.Channel.ContainsKey) ? parameters : null;
        string Value(byte sub, bool floating = false) => parameters.Channel.TryGetValue(sub, out var raw)
            ? floating ? BitConverter.UInt32BitsToSingle(raw).ToString("R", CultureInfo.CurrentCulture) : raw.ToString(CultureInfo.CurrentCulture) : "";
        ReportBox.Text = Value(9); StopLowBox.Text = Value(12); StopHighBox.Text = Value(13);
        FaultLowBox.Text = Value(14); FaultHighBox.Text = Value(15); GainBox.Text = Value(16, true); OffsetBox.Text = Value(17, true);
        var address = parameters.Device.TryGetValue(0, out var actualBase) ? $"0x{actualBase:X3}" : "未读取";
        var speed = parameters.Device.TryGetValue(1, out var actualSpeed) ? actualSpeed == 1 ? "1（500 kbit/s）" : actualSpeed.ToString() : "未读取";
        var filter = parameters.Device.TryGetValue(3, out var actualFilter) ? actualFilter.ToString() : "未读取";
        ParametersText.Text = $"实际基址 {address} · can_speed={speed} · can_filter_en={filter} · Version {parameters.Version}\n" +
            (_loaded is not null ? "参数已完整读取。修改后仅写入有变化的字段，上报周期以节点实际回读值为准。"
                : "参数读取不完整，修改和 Flash 保存已禁用，请重新读取。") +
            (parameters.Errors.Count > 0 ? "\n" + string.Join("；", parameters.Errors) : "");
        if (parameters.Channel.TryGetValue(9, out var report))
            ParametersText.Text += $"\n设置周期 {report} ms / 实际周期 {DepthNodeProtocol.ActualReportPeriod(report)} ms（按 10 ms 节拍取整）";
        var labels = new[] { "rank_n", "rank_pct", "smoother", "ma_n", "ema_tau_s", "lpf_fc_hz", "kf_q", "kf_r", "kf_gate" };
        FilterText.Text = "固定滤波参数（只读）：" + string.Join(" · ", Enumerable.Range(0, 9).Select(sub =>
        {
            var text = Value((byte)sub, sub >= 4);
            return $"{labels[sub]}={(text.Length > 0 ? text : "—")}";
        }));
        ShowResearchParameters(parameters);
    }

    private async Task ExecuteAsync(Func<DepthNodeService, Task<string>> action, bool research = false)
    {
        var service = _service;
        if (_busy || service?.IsActive != true) return;
        var researchReadyAtStart = _researchReady;
        _busy = true;
        var status = research ? ResearchOperationText : OperationText;
        status.Text = "正在与所选节点通信…";
        UpdateControls();
        try
        {
            var message = await action(service);
            if (ReferenceEquals(service, _service))
            {
                status.Text = message;
                if (research)
                {
                    var actual = service.Snapshots.FirstOrDefault(state => state.BaseId == SelectedBaseId);
                    // A completed write/read can restore readiness, but Stop alone must never
                    // satisfy the requirement to read this selection's actual settings first.
                    _researchReady = researchReadyAtStart && actual is { Online: true, VersionCompatible: true,
                        ResearchRate: <= 4, ResearchTimeoutSeconds: <= 3600 };
                }
            }
        }
        catch (OperationCanceledException)
        {
            if (ReferenceEquals(service, _service)) { _loaded = null; if (research) _researchReady = false; status.Text = "操作已取消，请重新读取节点实际参数。"; }
        }
        catch (DepthNodeProvisionException error)
        {
            if (ReferenceEquals(service, _service))
            {
                SelectNode(error.ActualBaseId);
                ClearParameters();
                UniqueBoardBox.IsChecked = false;
                OperationText.Text = $"节点已改号或可能已改号至 0x{error.ActualBaseId:X3}，Flash 保存未确认。{error.Message} 请在当前地址重新读取，确认后再保存 Flash。";
            }
        }
        catch (Exception error)
        {
            if (ReferenceEquals(service, _service))
            {
                _loaded = null;
                if (research) _researchReady = false;
                var details = research ? service.Snapshots.FirstOrDefault(state => state.BaseId == SelectedBaseId)?.ConfigError : null;
                status.Text = "操作未完成：" + (string.IsNullOrWhiteSpace(details) ? error.Message : details) + " 请重新读取节点实际参数。";
            }
        }
        finally
        {
            if (ReferenceEquals(service, _service)) { _busy = false; Refresh(); }
        }
    }

    internal Task ReadSelectedAsync() => ExecuteAsync(async service =>
    {
        var address = SelectedBaseId;
        ClearParameters();
        var parameters = await service.ReadParametersAsync(address);
        if (!ReferenceEquals(service, _service)) return "";
        ShowParameters(parameters);
        return _loaded is not null ? $"0x{address:X3} 参数已读取。" : "参数读取未完整完成，详情见上方。";
    });

    private IReadOnlyDictionary<byte, uint> ReadChanges()
    {
        if (_loaded is null) throw new InvalidOperationException("请先完整读取节点参数。");
        static uint Integer(TextBox box, string name, uint low, uint high)
        {
            if (!uint.TryParse(box.Text, out var value) || value < low || value > high)
                throw new ArgumentException($"{name}请输入 {low}–{high} 范围内整数。");
            return value;
        }
        static uint Float(TextBox box, string name, float low, float high)
        {
            if (!float.TryParse(box.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out var value) || !float.IsFinite(value) || value < low || value > high)
                throw new ArgumentException($"{name}请输入 {low}–{high} 范围内有效数值。");
            return BitConverter.SingleToUInt32Bits(value);
        }
        Dictionary<byte, uint> values = new()
        {
            [9] = Integer(ReportBox, "上报周期", 10, 1000), [12] = Integer(StopLowBox, "低电压止点", 0, 5000),
            [13] = Integer(StopHighBox, "高电压止点", 0, 5000), [14] = Integer(FaultLowBox, "故障低阈值", 0, 5000),
            [15] = Integer(FaultHighBox, "故障高阈值", 0, 5000), [16] = Float(GainBox, "增益微调", .9f, 1.1f),
            [17] = Float(OffsetBox, "偏移微调", -100, 100)
        };
        return values.Where(pair => _loaded.Channel[pair.Key] != pair.Value).ToDictionary(pair => pair.Key, pair => pair.Value);
    }

    internal Task WriteSelectedAsync() => ExecuteAsync(async service =>
    {
        var address = SelectedBaseId;
        var changes = ReadChanges();
        if (changes.Count == 0) return "参数没有变化，未发送写入。";
        await service.WriteParametersAsync(address, changes);
        var parameters = await service.ReadParametersAsync(address);
        if (!ReferenceEquals(service, _service)) return "";
        ShowParameters(parameters);
        return _loaded is not null ? $"已写入 {changes.Count} 项并回读。尚未保存 Flash。" : "写入后回读不完整，请重新读取。";
    });

    internal Task SaveSelectedAsync() => ExecuteAsync(async service =>
    {
        await service.SaveFlashAsync(SelectedBaseId);
        return "节点 Flash 保存已确认。断电保持仍需在实际板上重启验收。";
    });

    private static int ResearchHz(byte rate) => rate switch { 1 => 1000, 2 => 500, 3 => 250, 4 => 100, _ => 0 };

    private void ResearchRate_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (ResearchEstimateText is null) return;
        var hz = ResearchHz(ResearchRate);
        ResearchEstimateText.Text = $"{hz} Hz → 约 {hz / 3d:0.0} 帧/s；每帧 3 个样本。";
    }

    private void ShowResearchState(DepthNodeSnapshot? state, long now)
    {
        var fresh = _service?.IsActive == true && state is { Online: true, LastStatusMs: > 0, VersionCompatible: true };
        var running = fresh && (state!.Flags & 32) != 0;
        ResearchStateText.Text = !fresh ? "实际状态未知 · 等待新鲜 STATUS"
            : running ? "实际状态：研究模式已开启（STATUS）" : "实际状态：研究模式已关闭（STATUS）";
        ResearchStateText.Foreground = new SolidColorBrush(!fresh ? Color.FromRgb(88, 114, 105)
            : running ? Color.FromRgb(158, 91, 8) : Color.FromRgb(17, 107, 87));
        var rate = state?.ResearchRate is { } actualRate && actualRate <= 4
            ? actualRate == 0 ? "0（关闭）" : $"{ResearchHz(actualRate)} Hz（样本间隔 {1000d / ResearchHz(actualRate):0.##} ms）" : "未读取";
        var timeout = state?.ResearchTimeoutSeconds is { } seconds ? seconds == 0 ? "0 s（不自动关闭）" : $"{seconds} s" : "未读取";
        var recentResearch = fresh && state!.LastResearchMs > 0 && now - state.LastResearchMs <= 1500;
        ResearchActualText.Text = $"设备回读采样率：{rate} · 自动关闭：{timeout}\n" +
            $"研究帧累计 {state?.ResearchFrameCount ?? 0} · 实收 {(fresh && !running ? "0.0" : recentResearch ? state!.ResearchFps.ToString("0.0", CultureInfo.CurrentCulture) : "—")} 帧/s · 最近研究帧 " +
            (state?.LastResearchMs is > 0 ? $"{Math.Max(0, now - state.LastResearchMs) / 1000d:0.0} s 前" : "尚未收到");
        ResearchConfigurationText.Text = (!fresh ? "Flash 状态未知。" : (state!.Flags & 64) != 0
            ? "节点配置有未保存修改（CFG_DIRTY）；需要持久化时，请单独点击“保存到节点 Flash”。"
            : "节点未报告未保存配置（CFG_DIRTY=0）。") +
            (_researchReady ? "" : " 请先读取所选节点实际参数，再开启或修改自动关闭时间。");
        // Core temporarily invalidates fields between a write and its readback. The periodic
        // UI refresh must not discard the selection's read lease during that transaction.
        if (!fresh || !_busy && (state?.ResearchRate is null || state.ResearchTimeoutSeconds is null)) _researchReady = false;
    }

    private void ShowResearchParameters(DepthNodeParameterSet parameters)
    {
        _researchReady = parameters.Channel.TryGetValue(10, out var actualRate) && actualRate <= 4
            && parameters.Channel.TryGetValue(11, out var actualTimeout) && actualTimeout <= 3600;
        if (parameters.Channel.TryGetValue(10, out var rate) && rate is >= 1 and <= 4) ResearchRate = (byte)rate;
        if (parameters.Channel.TryGetValue(11, out var timeout) && timeout <= 3600)
            ResearchTimeoutBox.Text = timeout.ToString(CultureInfo.CurrentCulture);
    }

    private uint ReadResearchTimeout()
    {
        if (!uint.TryParse(ResearchTimeoutBox.Text, out var value) || value > 3600)
            throw new ArgumentException("自动关闭时间请输入 0–3600 范围内整数秒，0 表示不自动关闭。");
        return value;
    }

    internal Task ApplyResearchTimeoutAsync() => ExecuteAsync(async service =>
    {
        if (!_researchReady) throw new InvalidOperationException("请先读取所选节点的实际研究参数。");
        var timeout = ReadResearchTimeout();
        await service.WriteParametersAsync(SelectedBaseId, new Dictionary<byte, uint> { [11] = timeout });
        return $"自动关闭时间已应用并回读：{timeout} s；未重启研究计时，尚未保存 Flash。";
    }, research: true);

    internal Task StartSelectedResearchAsync() => ExecuteAsync(async service =>
    {
        if (!_researchReady) throw new InvalidOperationException("请先读取所选节点的实际研究参数。");
        var result = await service.StartResearchAsync(SelectedBaseId, ResearchRate, ReadResearchTimeout());
        return result.WriteAcknowledged
            ? $"研究开启命令与回读已确认：{ResearchHz(result.Rate)} Hz，自动关闭 {result.TimeoutSeconds} s；本次已重新计时。尚未保存 Flash。"
            : $"研究采样率与超时参数已回读一致，但开启写入应答丢失，本次重启计时未确认；请查看 STATUS 与实收帧，或重新点击开启。";
    }, research: true);

    internal Task StopSelectedResearchAsync() => ExecuteAsync(async service =>
    {
        await service.StopResearchAsync(SelectedBaseId);
        return "研究关闭命令已回读确认；实际状态以新鲜 STATUS 为准。尚未保存 Flash。";
    }, research: true);

    private async void ResearchTimeout_Click(object sender, RoutedEventArgs e) => await ApplyResearchTimeoutAsync();
    private async void StartResearch_Click(object sender, RoutedEventArgs e) => await StartSelectedResearchAsync();
    private async void StopResearch_Click(object sender, RoutedEventArgs e) => await StopSelectedResearchAsync();

    private async void Read_Click(object sender, RoutedEventArgs e) => await ReadSelectedAsync();
    private async void Write_Click(object sender, RoutedEventArgs e) => await WriteSelectedAsync();
    private async void Burn_Click(object sender, RoutedEventArgs e) => await SaveSelectedAsync();
    private void ProvisionChanged(object sender, RoutedEventArgs e) => UpdateControls();
    private void Node_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (ReportBox is null) return;
        ClearParameters();
        OperationText.Text = "切换节点后请重新读取参数。";
        ResearchOperationText.Text = "切换节点未下发命令；请读取参数或明确点击研究控制按钮。";
        Refresh();
    }

    private async void Provision_Click(object sender, RoutedEventArgs e)
    {
        if (UniqueBoardBox.IsChecked != true || TargetRowBox.SelectedIndex < 0) return;
        var row = TargetRowBox.SelectedIndex;
        if (MessageBox.Show(Window.GetWindow(this), $"确认仅接入一块出厂地址板，将其配为 {row + 1} 号（0x{FirstUnitBaseId + row * 8:X3}）并保存到 Flash？",
            "确认 CANBoard 配号", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        await ExecuteAsync(async service =>
        {
            await service.ProvisionAsync(row);
            if (ReferenceEquals(service, _service)) { SelectNode(FirstUnitBaseId + row * 8); UniqueBoardBox.IsChecked = false; ClearParameters(); }
            return $"已配为 {row + 1} 号，Flash 与 INFO 已确认。请读取参数。";
        });
    }
    private static string FlagsText(DepthNodeSnapshot state)
    {
        if (state.IcdVersion is not null && !state.VersionCompatible) return "协议不兼容";
        if (!state.Online) return "离线，非实时数据";
        if (state.LastStatusMs == 0) return "等待 STATUS";
        var labels = Enumerable.Range(0, FlagNames.Length).Where(bit => (state.Flags & 1 << bit) != 0).Select(bit => FlagNames[bit]).ToList();
        if (state.LatestMv is null || state.MeanMv is null) labels.Insert(0, "电压无效");
        return labels.Count == 0 ? "正常" : string.Join(" / ", labels);
    }
}
