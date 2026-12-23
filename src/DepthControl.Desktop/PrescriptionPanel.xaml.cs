using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using DepthControl.Core;
using DepthControl.Prescription;
using Microsoft.Win32;

namespace DepthControl.Desktop;

public partial class PrescriptionPanel : UserControl
{
    private static readonly Brush SecondaryButtonBackground = FrozenBrush(Color.FromRgb(223, 233, 228));
    private static readonly Brush HudBorderBrush = FrozenBrush(Color.FromRgb(195, 210, 201));
    private static readonly Brush FollowBadgeBackground = FrozenBrush(Color.FromArgb(230, 231, 243, 237));
    private static readonly Brush FollowBadgeBorder = FrozenBrush(Color.FromRgb(156, 196, 181));
    private static readonly Brush PickingBadgeBackground = FrozenBrush(Color.FromArgb(235, 255, 248, 220));
    private static readonly Brush PickingBadgeBorder = FrozenBrush(Color.FromRgb(217, 178, 95));

    private static SolidColorBrush FrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private PrescriptionSettingsStore? store;
    private PrescriptionSettings saved = new();
    private MapPoint start, end;
    private bool pickingStart, pickingReference, loading, locked, closed;
    private string path = "";
    internal bool IsDemo => Layer?.IsDemo == true;
    internal bool NeedsFieldCheck => Layer?.RequiresAlignment == true && FieldChecked.IsChecked != true;
    internal PrescriptionMap? Layer { get; private set; }
    internal string MapName => LayerTitle.Text;
    internal string LayerVersion { get; private set; } = "";
    internal GnssSourceKind SourceKind => (GnssSourceKind)SourceBox.SelectedIndex;
    internal event Action? Changed;

    public PrescriptionPanel()
    {
        InitializeComponent();
        Field.SelectionChanged += (_, _) => InvalidateLayer();
        Unit.SelectionChanged += (_, _) => InvalidateLayer();
        Assume.Checked += (_, _) => InvalidateLayer();
        Assume.Unchecked += (_, _) => InvalidateLayer();
        CorrectionEast.TextChanged += (_, _) => FieldChecked.IsChecked = false;
        CorrectionNorth.TextChanged += (_, _) => FieldChecked.IsChecked = false;
        Baud.TextChanged += (_, _) => FieldChecked.IsChecked = false;
        Port.AddHandler(System.Windows.Controls.Primitives.TextBoxBase.TextChangedEvent,
            new TextChangedEventHandler((_, _) => FieldChecked.IsChecked = false));
        FieldChecked.Checked += (_, _) => Changed?.Invoke();
        FieldChecked.Unchecked += (_, _) => Changed?.Invoke();
        SourceBox.SelectionChanged += (_, _) =>
        {
            MapView.Picking = false;
            FieldChecked.IsChecked = false;
            FieldChecked.IsEnabled = SourceKind == GnssSourceKind.Serial;
            SerialOptions.Visibility = VisibleIf(SourceKind == GnssSourceKind.Serial);
            SimulationOptions.Visibility = VisibleIf(SourceKind == GnssSourceKind.Simulation);
            ReplayOptions.Visibility = VisibleIf(SourceKind == GnssSourceKind.Replay);
            Changed?.Invoke();
        };
        MapView.ViewStateChanged += UpdateMapControls;
        MapView.Picked += point =>
        {
            if (pickingReference)
            {
                pickingReference = MapView.Picking = false;
                FieldChecked.IsChecked = false;
                Reference.Text = $"图上参照点  东 {point.East:F3}  北 {point.North:F3} m";
                Notice("已读取参照点，请核对现场天线坐标。");
                return;
            }
            if (pickingStart) start = point; else end = point;
            MapView.Picking = false;
            DescribeRoute();
            Notice("模拟轨迹已更新。");
        };
        UpdateMapControls();
    }

    private static Visibility VisibleIf(bool value) => value ? Visibility.Visible : Visibility.Collapsed;

    internal void Configure(string directory)
    {
        store = new(directory);
        try { saved = store.Load(); }
        catch (Exception ex) { Notice("处方配置读取失败，请重新选择。" + ex.Message, true); }
        path = saved.MapPath;
        if (path.Length != 0) MapPath.Text = path;
        Unit.SelectedIndex = saved.Centimeters ? 1 : 0;
        Port.Text = saved.SerialPort;
        Baud.Text = saved.Baud.ToString();
        var p = saved.Options;
        Forward.Text = p.Row.ForwardM.ToString();
        RightOffset.Text = p.Row.RightM.ToString();
        Lag.Text = p.LagSeconds.ToString();
        Minimum.Text = p.MinSpeedKmh.ToString();
        FixTimeout.Text = p.FixTimeoutMs.ToString();
        Stable.Text = p.StableFixes.ToString();
        Speed.Text = 7.2.ToString(CultureInfo.CurrentCulture);
        if (path.Length > 0) Notice("在图层页读取字段，核对单位后重新加载。");
    }

    internal void Notice(string message, bool warning = false)
    {
        Message.Text = message;
        Message.ToolTip = message;
        Message.Foreground = warning ? Brushes.SaddleBrown : Brushes.DarkSlateGray;
        MessageBoxArea.Background = warning ? Brushes.Cornsilk : new SolidColorBrush(Color.FromRgb(231,243,237));
    }

    internal void LockInputs(bool value)
    {
        locked = value;
        if (value) MapView.Picking = false;
        LayerPage.IsEnabled = InputPage.IsEnabled = DemoButton.IsEnabled = BrowseButton.IsEnabled = !locked && !loading;
    }

    internal void ClosePanel()
    {
        closed = true;
        Layer?.Dispose();
        Layer = null;
    }

    private void InvalidateLayer()
    {
        if (Layer == null) return;
        Layer.Dispose();
        Layer = null;
        MapView.SetLayer(null);
        MapView.Picking = false;
        LayerTitle.Text = "播深分区";
        LegendItems.Children.Clear();
        AlignmentPanel.Visibility = Visibility.Collapsed;
        FieldChecked.IsChecked = false;
        CorrectionEast.Text = CorrectionNorth.Text = "0";
        Reference.Text = "";
        LayerInfo.Text = Route.Text = Overview.Text = "";
        ResetReadings();
        Notice("请核对播深字段和单位，加载图层。");
        Changed?.Invoke();
    }

    internal void ResetReadings()
    {
        MapView.ClearTrack();
        Target.Text = Sent.Text = "—";
        Motion.Text = "速度 — km/h    航向 —";
        Zone.Text = "分区 —";
        Ahead.Text = "";
        Location.Text = "等待定位";
        LocalPoint.Visibility = Visibility.Collapsed;
    }

    private async Task ImportAsync(Func<Task> operation)
    {
        if (locked || loading || closed) return;
        InvalidateLayer();
        loading = true;
        LockInputs(false);
        Notice("正在读取处方图…");
        try { await operation(); }
        catch (Exception ex)
        {
            InvalidateLayer();
            MapView.SetLayer(null);
            Notice(ex.Message, true);
            Message.ToolTip = ex.ToString();
        }
        finally
        {
            loading = false;
            LockInputs(false);
            Changed?.Invoke();
        }
    }

    private async void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "处方图 Shapefile|*.shp" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        await SelectFileAsync(dialog.FileName);
    }

    internal Task SelectFileAsync(string filename)
    {
        if (locked || loading || closed) return Task.CompletedTask;
        path = MapPath.Text = filename;
        return ReadFieldsAsync();
    }

    private async void Fields_Click(object sender, RoutedEventArgs e) => await ReadFieldsAsync();

    private Task ReadFieldsAsync() => ImportAsync(async () =>
    {
        Pages.SelectedItem = LayerPage;
        Field.ItemsSource = null;
        Assume.IsChecked = false;
        if (path.Length == 0) throw new ArgumentException("请先选择 .shp 文件。");
        var fields = await Task.Run(() => ShapefileLoader.ReadFields(path));
        Assume.Visibility = VisibleIf(!File.Exists(Path.ChangeExtension(path, ".prj")));
        if (fields.Count == 0) throw new InvalidDataException("未找到数值型字段。");
        Field.ItemsSource = fields;
        var previous = saved.MapPath == path && fields.Contains(saved.Field);
        var depth = fields.FirstOrDefault(f => f.Equals("Depth", StringComparison.OrdinalIgnoreCase));
        Field.SelectedItem = previous ? saved.Field : depth;
        Unit.SelectedIndex = (previous ? saved.Centimeters : depth != null) ? 1 : 0;
        Notice(previous ? "已恢复上次选择，请核对字段和单位。" :
            depth != null ? "已选 Depth，推荐厘米。请核对单位后加载图层。" : "选择播深字段和单位，点击加载图层。");
    });

    private async void Load_Click(object sender, RoutedEventArgs e) => await LoadLayerAsync();

    internal Task LoadLayerAsync() => ImportAsync(async () =>
    {
        var field = Field.SelectedItem as string ?? throw new ArgumentException("请选择播深字段。");
        bool cm = Unit.SelectedIndex == 1, assume = Assume.IsVisible && Assume.IsChecked == true;
        var map = await Task.Run(() => ShapefileLoader.Load(path, field, cm, assume));
        SetMap(map, $"{Path.GetFileName(path)} · {field} ({(cm ? "cm" : "mm")})");
    });

    private async void Demo_Click(object sender, RoutedEventArgs e) => await LoadDemoAsync();

    internal Task LoadDemoAsync() => ImportAsync(async () =>
    {
        var map = await Task.Run(ShapefileLoader.Demo);
        SetMap(map, "演示图 · 双区");
    });

    internal void SetMap(PrescriptionMap map, string title)
    {
        if (closed || locked) { map.Dispose(); return; }
        InvalidateLayer();
        try { MapView.SetLayer(map); }
        catch { map.Dispose(); throw; }
        Layer = map;
        LayerVersion = Guid.NewGuid().ToString("N");
        if (map.IsDemo || map.RequiresAlignment && SourceKind == GnssSourceKind.Serial && string.IsNullOrWhiteSpace(Port.Text))
            SourceBox.SelectedIndex = (int)GnssSourceKind.Simulation;
        AlignmentPanel.Visibility = VisibleIf(map.RequiresAlignment);
        FieldChecked.IsEnabled = SourceKind == GnssSourceKind.Serial;
        LayerTitle.Text = title;
        start = MapView.Start;
        end = MapView.End;
        DescribeRoute();
        LegendItems.Children.Clear();
        foreach (var (label, fill) in MapView.Swatches)
        {
            var key = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 1, 10, 1) };
            key.Children.Add(new Border { Background = fill, Width = 16, Height = 13, CornerRadius = new CornerRadius(3) });
            key.Children.Add(new TextBlock { Text = label, FontSize = 13, Margin = new Thickness(4, 0, 0, 0) });
            LegendItems.Children.Add(key);
        }
        var invalid = map.Polygons.Count(p => p.DepthMm == null && !p.NoPrescription);
        var empty = map.Polygons.Count(p => p.NoPrescription);
        LayerInfo.Text = $"{map.SourceName}\n{MapView.Legend}\n无处方 {empty} 个 · 无效 {invalid} 个";
        Overview.Text = map.RequiresAlignment ? $"CGCS2000 · {map.Polygons.Count} 个图斑 · 无处方 {empty} 个" : MapView.Legend;
        Pages.SelectedIndex = 0;
        Notice(map.IsDemo ? "演示图已加载，可预览或连接模拟设备。" :
            map.RequiresAlignment ? "CGCS2000 图层已加载。实机作业前请核对定位。" : MapView.Legend, invalid > 0);
        Changed?.Invoke();
    }

    private void Fit_Click(object sender, RoutedEventArgs e) => MapView.Fit();

    private void Follow_Click(object sender, RoutedEventArgs e)
    {
        if (!MapView.AutoFollow)
        {
            pickingReference = false;
            MapView.AutoFollow = true;
        }
        else
        {
            MapView.AutoFollow = false;
        }
    }

    private void Recenter_Click(object sender, RoutedEventArgs e)
    {
        pickingReference = false;
        MapView.AutoFollow = true;
    }

    private void Orientation_Click(object sender, RoutedEventArgs e)
    {
        pickingReference = false;
        MapView.HeadingUp = !MapView.HeadingUp;
    }

    private void ZoomIn_Click(object sender, RoutedEventArgs e) => MapView.ZoomIn();
    private void ZoomOut_Click(object sender, RoutedEventArgs e) => MapView.ZoomOut();

    private void UpdateMapControls()
    {
        bool hasLayer = MapView.HasLayer;
        bool follow = MapView.AutoFollow;
        bool headingUp = MapView.HeadingUp;
        bool picking = MapView.Picking;

        FollowButton.Content = follow ? "● 自动跟随" : "○ 自动跟随";
        FollowButton.Background = follow ? (Brush)FindResource("Accent") : SecondaryButtonBackground;
        FollowButton.Foreground = follow ? Brushes.White : (Brush)FindResource("Ink");
        FollowButton.FontWeight = follow ? FontWeights.SemiBold : FontWeights.Normal;

        OrientationText.Text = headingUp ? "车头" : "北向";
        OrientationButton.BorderBrush = headingUp && follow ? (Brush)FindResource("Accent") : HudBorderBrush;
        CompassTransform.Angle = -MapView.ActiveRotationDeg;
        OrientationButton.Visibility = VisibleIf(hasLayer);
        ZoomControls.Visibility = VisibleIf(hasLayer);
        ZoomInButton.IsEnabled = ZoomOutButton.IsEnabled = hasLayer;

        if (!hasLayer)
        {
            FollowStatusBadge.Visibility = Visibility.Collapsed;
            RecenterButton.Visibility = Visibility.Collapsed;
            return;
        }

        if (picking)
        {
            FollowStatusText.Text = "＋ 点选图上位置（暂停跟随）";
            FollowStatusText.Foreground = Brushes.SaddleBrown;
            FollowStatusBadge.Background = PickingBadgeBackground;
            FollowStatusBadge.BorderBrush = PickingBadgeBorder;
            FollowStatusBadge.Visibility = Visibility.Visible;
            RecenterButton.Visibility = Visibility.Collapsed;
        }
        else if (follow && MapView.HasFocus)
        {
            FollowStatusText.Text = headingUp ? "● 车头跟随中" : "● 视角跟随中";
            FollowStatusText.Foreground = (Brush)FindResource("Accent");
            FollowStatusBadge.Background = FollowBadgeBackground;
            FollowStatusBadge.BorderBrush = FollowBadgeBorder;
            FollowStatusBadge.Visibility = Visibility.Visible;
            RecenterButton.Visibility = Visibility.Collapsed;
        }
        else if (!follow && MapView.HasFocus)
        {
            FollowStatusBadge.Visibility = Visibility.Collapsed;
            RecenterButton.Visibility = Visibility.Visible;
        }
        else
        {
            FollowStatusBadge.Visibility = Visibility.Collapsed;
            RecenterButton.Visibility = Visibility.Collapsed;
        }
    }
    private void PickReference_Click(object sender, RoutedEventArgs e)
    {
        pickingReference = MapView.Picking = true;
        Notice("请在地图上点选已测量的参照点。");
    }
    private void PickStart_Click(object sender, RoutedEventArgs e) => Pick(true);
    private void PickEnd_Click(object sender, RoutedEventArgs e) => Pick(false);
    private void Pick(bool first)
    {
        if (Layer == null) { Notice("请先加载处方图。", true); return; }
        pickingReference = false;
        pickingStart = first;
        MapView.Picking = true;
        Notice(first ? "请在图上点选轨迹起点。" : "请在图上点选轨迹终点。");
    }
    private void DescribeRoute()
    {
        Route.Text = $"东、北 (m)    ({start.East:0.#}, {start.North:0.#}) → ({end.East:0.#}, {end.North:0.#})";
    }

    private void Refresh_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var name = Port.Text;
            var ports = SerialGnssSource.GetPortNames();
            Port.ItemsSource = ports;
            Port.Text = name;
            Notice($"发现 {ports.Length} 个串口，请核对 GNSS 设备。");
        }
        catch (Exception ex) { Notice(ex.Message, true); }
    }

    private void Replay_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "定位记录|*.nmea;*.log;*.txt|所有文件|*.*" };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) ReplayPath.Text = dialog.FileName;
    }

    private static double Number(TextBox box, string field) =>
        double.TryParse(box.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out var value) && double.IsFinite(value)
            ? value : throw new ArgumentException($"请输入有效的{field}。");

    private static int Positive(TextBox box, string field) => int.TryParse(box.Text, out var n) && n > 0
        ? n : throw new ArgumentException($"{field}须为正整数。");

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        try { Save(); Notice("处方参数已保存。"); }
        catch (Exception ex) { Notice(ex.Message, true); }
    }

    internal PrescriptionSettings Save()
    {
        var settings = new PrescriptionSettings
        {
            MapPath = IsDemo ? saved.MapPath : path,
            Field = IsDemo ? saved.Field : Field.SelectedItem as string ?? "",
            Centimeters = IsDemo ? saved.Centimeters : Unit.SelectedIndex == 1,
            SerialPort = Port.Text.Trim(), Baud = Positive(Baud, "波特率"),
            Options = new(new(Number(Forward, "前后偏移"), Number(RightOffset, "左右偏移")),
                Number(Lag, "滞后时间"), Number(Minimum, "最低速度"), Positive(FixTimeout, "定位超时"), Positive(Stable, "确认帧数"))
        };
        store!.Save(settings);
        return saved = settings;
    }

    internal FieldAlignment CreateAlignment()
    {
        var map = Layer ?? throw new InvalidOperationException("请先加载处方图。");
        var offset = map.RequiresAlignment
            ? new MapPoint(Number(CorrectionEast, "东向校正量"), Number(CorrectionNorth, "北向校正量")) : default;
        return new FieldAlignment(map, offset, FieldChecked.IsChecked == true);
    }

    internal IGnssSource CreateSource(PrescriptionSettings settings, FieldAlignment map)
    {
        return SourceKind switch
        {
            GnssSourceKind.Serial when settings.SerialPort.Length == 0 => throw new ArgumentException("请在定位页选择 GNSS 串口。"),
            GnssSourceKind.Serial => new SerialGnssSource(settings.SerialPort, settings.Baud),
            GnssSourceKind.Simulation => new SimulatedGnssSource(map.Unproject(start), map.Unproject(end),
                Number(Speed, "模拟速度"), Positive(Interval, "帧间隔"), Repeat.IsChecked == true),
            GnssSourceKind.Replay when File.Exists(ReplayPath.Text) => new ReplayGnssSource(ReplayPath.Text),
            _ => throw new ArgumentException("请在定位页选择回放文件。")
        };
    }
}
