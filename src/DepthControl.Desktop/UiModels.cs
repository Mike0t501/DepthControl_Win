using System.ComponentModel;
using System.Runtime.CompilerServices;
using DepthControl.Core;

namespace DepthControl.Desktop;

public abstract class NotifyModel : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Notify([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value; Notify(name); return true;
    }
}

public sealed class MotorRow(ServoCalibration calibration) : NotifyModel
{
    private bool _enabled = calibration.Enabled;
    private string _nodeText = calibration.NodeId.ToString();
    private string _label = calibration.Label;
    private string _target = "50";
    private ServoSnapshot _snapshot = new(calibration.MotorIndex, calibration.NodeId);
    public int Index => calibration.MotorIndex;
    public string RowLabel => $"{Index + 1} 号";
    public bool Enabled
    {
        get => _enabled;
        set { if (Set(ref _enabled, value)) RefreshFeedback(); }
    }
    public string NodeText { get => _nodeText; set { if (Set(ref _nodeText, value)) Notify(nameof(NodeId)); } }
    public int NodeId => int.TryParse(NodeText, out var n) ? n : 0;
    public string Label { get => _label; set => Set(ref _label, value); }
    public string TargetText { get => _target; set => Set(ref _target, value); }
    public string OnlineText => !Enabled ? "已停用" : !_snapshot.Online ? "离线" : (_snapshot.StatusWord & 0x0808) != 0 ? "报警" : "在线";
    public bool HasFreshFeedback => Enabled && _snapshot.Online && _snapshot.Position.HasValue
        && Environment.TickCount64 - _snapshot.PositionAtMs <= 1000;
    public string PositionText => HasFreshFeedback ? _snapshot.Position!.Value.ToString() : "—";
    public string DepthText => HasFreshFeedback ? _snapshot.DepthMm?.ToString("F1") ?? "—" : "—";
    public string CommandStatus => _snapshot.CommandStatus;
    public ServoSnapshot Snapshot => _snapshot;
    public void Update(ServoSnapshot snapshot)
    {
        _snapshot = snapshot;
        RefreshFeedback();
        Notify(nameof(CommandStatus));
    }

    private void RefreshFeedback()
    {
        Notify(nameof(OnlineText));
        Notify(nameof(PositionText));
        Notify(nameof(DepthText));
    }
}

public sealed class CalibrationInput(int index, int? position, string depthText) : NotifyModel
{
    private int? _position = position;
    private string _depth = depthText;
    public int Index => index;
    public string Name => $"第 {index + 1} 点";
    public int? Position { get => _position; set { if (Set(ref _position, value)) Notify(nameof(PositionText)); } }
    public string PositionText => Position?.ToString() ?? "未记录";
    public string DepthText { get => _depth; set => Set(ref _depth, value); }
}
