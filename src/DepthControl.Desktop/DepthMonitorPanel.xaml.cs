using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using DepthControl.Core;

namespace DepthControl.Desktop;

public partial class DepthMonitorPanel : UserControl
{
    private static readonly byte[] EditableSubs = [9, 12, 13, 14, 15, 16, 17];
    private readonly ObservableCollection<DepthNodeRow> _rows = [];
    private DepthNodeService? _service;
    private DepthNodeParameterSet? _loaded;
    private bool _busy;
    private int _bitrate = 500_000;

    public DepthMonitorPanel()
    {
        InitializeComponent();
        for (var row = 0; row < 8; row++) _rows.Add(new(0x680 + 8 * row, $"{row + 1} 号检测节点"));
        _rows.Add(new(0x6C0, "出厂未配号"));
        NodeGrid.ItemsSource = _rows;
        TargetRowBox.ItemsSource = Enumerable.Range(0, 8).Select(row => $"{row + 1} 号 · 0x{0x680 + row * 8:X3}").ToList();
        TargetRowBox.SelectedIndex = 0;
        NodeGrid.SelectedIndex = 0;
        UpdateControls();
    }

    internal int SelectedBaseId => (NodeGrid.SelectedItem as DepthNodeRow)?.BaseId ?? 0x680;
    internal bool HasParameters => _loaded is not null;
    internal bool IsBusy => _busy;
    internal string OperationStatus => OperationText.Text;
    internal int SampleCount => Chart.SampleCount;
    internal string ReportText { get => ReportBox.Text; set => ReportBox.Text = value; }
    internal void ShowConfigurationPreview()
    {
        var scroll = (ScrollViewer)Content;
        scroll.ScrollToVerticalOffset(ConfigurationCard.TranslatePoint(new Point(), (UIElement)scroll.Content).Y);
    }
    internal void ShowProvisionPreview() => ((ScrollViewer)Content).ScrollToEnd();
    internal void ShowOverviewPreview() => ((ScrollViewer)Content).ScrollToTop();

    internal void Attach(DepthNodeService? service, int bitrate = 500_000)
    {
        _service = service;
        _bitrate = bitrate;
        _busy = false;
        ClearParameters();
        UniqueBoardBox.IsChecked = false;
        OperationText.Text = "尚未执行配置操作。";
        Refresh();
    }

    internal void Refresh()
    {
        var states = _service?.Snapshots;
        var now = Environment.TickCount64;
        foreach (var row in _rows)
            row.Update(states?.FirstOrDefault(state => state.BaseId == row.BaseId), now);
        var selected = states?.FirstOrDefault(state => state.BaseId == SelectedBaseId);
        SelectedTitle.Text = $"{(NodeGrid.SelectedItem as DepthNodeRow)?.Label} · 0x{SelectedBaseId:X3} · 最近 60 秒";
        Chart.SetSamples(_service?.GetRecentSamples(SelectedBaseId) ?? [], now);
        SessionText.Text = _service is null ? "连接 CAN 后自动接收，CANBoard 使用 500 kbit/s。"
            : _bitrate != 500_000 ? "CANBoard 固定使用 500 kbit/s；当前连接速率不同，节点监测与配置未启用。"
            : _service.IsActive ? "正在接收 8 路及出厂地址的回传电压。选中一行查看曲线与参数；配置不会下发伺服目标。"
            : "CAN 通信已中断，节点数据已停止更新。重新连接后需重新读取参数。";
        NodeDetails.Text = selected is null ? "等待 INFO 与 STATUS…" : Details(selected);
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

    private static string Details(DepthNodeSnapshot state) =>
        (state.IcdVersion is not null && !state.VersionCompatible ? "协议不兼容：STATUS 解析与配置写入已禁用。\n" : "") +
        $"ICD {(state.IcdVersion is { } icd ? $"0x{icd:X2}" : "—")} · 固件 {state.FirmwareRevision?.ToString() ?? "—"} · " +
        $"运行 {state.UptimeSeconds?.ToString() ?? "—"} s · VDDA {(state.VddaMv is > 0 ? state.VddaMv.ToString() : "—")} mV · 温度 {(state.TemperatureC is { } temperature && temperature != -128 ? temperature.ToString() : "—")} ℃\n" +
        $"滤波 CRC {(state.CfgCrc is { } crc ? $"0x{crc:X2}" : "—")} · 序号 {state.Sequence} · 丢帧累计 {state.LostFrames} · 发送队列丢弃 {state.TxDrop?.ToString() ?? "—"}" +
        $"\n波动 {state.SpanMv?.ToString("F1") ?? "—"} mV · 数据年龄 {(state.LastStatusMs > 0 ? $"{Math.Max(0, Environment.TickCount64 - state.LastStatusMs) / 1000d:0.0} s" : "—")} · {DepthNodeRow.FlagsText(state)}" +
        (state.ConfigError is { Length: > 0 } error ? $"\n配置提示：{error}" : "");

    private void UpdateControls()
    {
        if (ReadButton is null) return;
        var active = _service?.IsActive == true && _bitrate == 500_000;
        var compatible = _service?.Snapshots.FirstOrDefault(state => state.BaseId == SelectedBaseId)?.VersionCompatible != false;
        NodeGrid.IsEnabled = TargetRowBox.IsEnabled = UniqueBoardBox.IsEnabled = !_busy;
        ReadButton.IsEnabled = active && !_busy;
        Editors.IsEnabled = active && compatible && !_busy && _loaded is not null;
        WriteButton.IsEnabled = BurnButton.IsEnabled = active && compatible && !_busy && _loaded is not null;
        var targetBase = 0x680 + 8 * Math.Max(0, TargetRowBox.SelectedIndex);
        var targetOccupied = _service?.Snapshots.Any(state => state.BaseId == targetBase && state.Online) == true;
        ProvisionButton.IsEnabled = active && !_busy && UniqueBoardBox.IsChecked == true && !targetOccupied;
        ProvisionButton.ToolTip = targetOccupied ? "目标行已有在线节点，请先移除该节点或选择空闲行。" : "将出厂地址 0x6C0 的单块板分配到目标行。";
    }

    private void ClearParameters()
    {
        _loaded = null;
        foreach (var box in new[] { ReportBox, StopLowBox, StopHighBox, FaultLowBox, FaultHighBox, GainBox, OffsetBox }) box.Clear();
        ParametersText.Text = "先读取节点实际参数，再修改。写入只改变节点 RAM；Flash 保存需单独点击。";
        FilterText.Text = "滤波参数：未读取。当前固件为固定直出，滤波参数只读。";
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
        if (parameters.Channel.TryGetValue(10, out var research))
            FilterText.Text += $"\n研究流状态：{research}（本页不提供研究流开关）";
        if (parameters.Channel.TryGetValue(11, out var timeout))
            FilterText.Text += $" · 研究流自动关闭：{timeout} s";
    }

    private async Task ExecuteAsync(Func<DepthNodeService, Task<string>> action)
    {
        var service = _service;
        if (_busy || service?.IsActive != true) return;
        _busy = true;
        OperationText.Text = "正在与所选节点通信…";
        UpdateControls();
        try
        {
            var message = await action(service);
            if (ReferenceEquals(service, _service)) OperationText.Text = message;
        }
        catch (OperationCanceledException)
        {
            if (ReferenceEquals(service, _service)) { _loaded = null; OperationText.Text = "配置操作已取消，请重新读取节点实际参数。"; }
        }
        catch (DepthNodeProvisionException error)
        {
            if (ReferenceEquals(service, _service))
            {
                NodeGrid.SelectedIndex = error.ActualBaseId == 0x6C0 ? 8 : Math.Clamp((error.ActualBaseId - 0x680) / 8, 0, 7);
                ClearParameters();
                UniqueBoardBox.IsChecked = false;
                OperationText.Text = $"节点已改号或可能已改号至 0x{error.ActualBaseId:X3}，Flash 保存未确认。{error.Message} 请在当前地址重新读取，确认后再保存 Flash。";
            }
        }
        catch (Exception error)
        {
            if (ReferenceEquals(service, _service)) { _loaded = null; OperationText.Text = "操作未完成：" + error.Message + " 请重新读取节点实际参数。"; }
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

    private async void Read_Click(object sender, RoutedEventArgs e) => await ReadSelectedAsync();
    private async void Write_Click(object sender, RoutedEventArgs e) => await WriteSelectedAsync();
    private async void Burn_Click(object sender, RoutedEventArgs e) => await SaveSelectedAsync();
    private void ProvisionChanged(object sender, RoutedEventArgs e) => UpdateControls();
    private void Node_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (ReportBox is null) return;
        ClearParameters();
        OperationText.Text = "切换节点后请重新读取参数。";
        Refresh();
    }

    private async void Provision_Click(object sender, RoutedEventArgs e)
    {
        if (UniqueBoardBox.IsChecked != true || TargetRowBox.SelectedIndex < 0) return;
        var row = TargetRowBox.SelectedIndex;
        if (MessageBox.Show(Window.GetWindow(this), $"确认仅接入一块出厂地址板，将其配为 {row + 1} 号（0x{0x680 + row * 8:X3}）并保存到 Flash？",
            "确认 CANBoard 配号", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        await ExecuteAsync(async service =>
        {
            await service.ProvisionAsync(row);
            if (ReferenceEquals(service, _service)) { NodeGrid.SelectedIndex = row; UniqueBoardBox.IsChecked = false; ClearParameters(); }
            return $"已配为 {row + 1} 号，Flash 与 INFO 已确认。请读取参数。";
        });
    }
}

internal sealed class DepthNodeRow(int baseId, string label) : NotifyModel
{
    private DepthNodeSnapshot? _snapshot;
    private long _now;
    public int BaseId => baseId;
    public string Label => label;
    public string ShortLabel => BaseId == 0x6C0 ? "出厂未配号" : $"{(BaseId - 0x680) / 8 + 1} 号节点";
    public string Address => $"0x{BaseId:X3}";
    public string OnlineText => _snapshot is { IcdVersion: not null, VersionCompatible: false } ? "协议不符"
        : _snapshot?.Online == true ? (_snapshot.Flags & 0x83) != 0 ? "报警"
            : _snapshot.LastStatusMs > 0 && (_snapshot.LatestMv is null || _snapshot.MeanMv is null) ? "电压无效" : "在线" : "离线";
    private static string Voltage(double? value) => value?.ToString("F1", CultureInfo.CurrentCulture) ?? "—";
    public string LatestText => Voltage(_snapshot?.LatestMv);
    public string MeanText => Voltage(_snapshot?.MeanMv);
    public string SpanText => Voltage(_snapshot?.SpanMv);
    public string AgeText => _snapshot is { LastStatusMs: > 0 } state ? $"{Math.Max(0, _now - state.LastStatusMs) / 1000d:0.0} s" : "—";
    public string HoverText => $"{Label} · {Address}\n数据年龄 {AgeText} · 波动 {SpanText} mV\n{Diagnostics}";
    public string Diagnostics
    {
        get
        {
            if (_snapshot is { IcdVersion: not null, VersionCompatible: false }) return "协议不兼容";
            if (_snapshot is null || _snapshot.LastStatusMs == 0) return "等待 STATUS";
            return FlagsText(_snapshot);
        }
    }
    internal static string FlagsText(DepthNodeSnapshot state)
    {
        if (state.IcdVersion is not null && !state.VersionCompatible) return "协议不兼容";
        if (!state.Online) return "离线，非实时数据";
        if (state.LastStatusMs == 0) return "等待 STATUS";
        var names = new[] { "电压故障", "ADC饱和", "低止点", "高止点", "稳定中", "研究流", "未存Flash", "采样缺口" };
        var labels = Enumerable.Range(0, 8).Where(bit => (state.Flags & 1 << bit) != 0).Select(bit => names[bit]).ToList();
        if (state.LatestMv is null || state.MeanMv is null) labels.Insert(0, "电压无效");
        return labels.Count == 0 ? "正常" : string.Join(" / ", labels);
    }
    public void Update(DepthNodeSnapshot? snapshot, long now)
    {
        _snapshot = snapshot;
        _now = now;
        foreach (var name in new[] { nameof(OnlineText), nameof(LatestText), nameof(MeanText), nameof(SpanText), nameof(AgeText), nameof(Diagnostics), nameof(HoverText) }) Notify(name);
    }
}
