namespace DepthControl.Core;

/// <summary>
/// One CANopen SDO transaction at a time. Motion sequences are serialized; safety stops cancel
/// the current sequence and every command that was waiting before the stop. No motion is replayed.
/// </summary>
public sealed partial class ServoController : IAsyncDisposable
{
    private const int HeartbeatTimeoutMs = 3000;
    private const int PositionFeedbackTimeoutMs = 2000;
    private const int PositionFreshMs = 1500;
    private const int SdoTimeoutMs = 300;
    private readonly ICanTransport _transport;
    private readonly object _sync = new();
    private readonly SemaphoreSlim _lifecycleGate = new(1);
    private readonly SemaphoreSlim _operationGate = new(1);
    private readonly SemaphoreSlim _sdoGate = new(1);
    private readonly SemaphoreSlim _priorityGate = new(1);
    private AppSettings _settings;
    private readonly Dictionary<int, ServoSnapshot> _snapshots = [];
    private readonly Dictionary<int, (int Pulse, bool Limited)> _positionTargets = [];
    private readonly HashSet<int> _activeMotors = [];
    private readonly HashSet<int> _positionInitializedNodes = [];
    // An SDO reply proves reachability, not CANopen Operational state. Only our explicit
    // directed NMT start can satisfy a node's start requirement after boot-up/offline.
    private readonly HashSet<int> _nmtStartRequestedNodes = [];
    private readonly Dictionary<int, int> _nodeEpochs = [];
    private string? _pendingSafetyReason;
    private CancellationTokenSource _lifetime = new();
    private CancellationTokenSource _motion = new();
    private CancellationTokenSource? _jogStop;
    private Task _background = Task.CompletedTask;
    private PendingSdo? _pending;
    private long _lastSendMs;
    private long _transmitCount;
    private int _stopRequests;
    private int _emergencyEpoch;
    private int? _calibrationMotor;
    private int? _jogMotor;
    private int _jogDirection;
    private int _jogSpeed;
    private int _jogAcceleration;
    private bool _connected;
    private bool _masterEnabled;
    private bool _disposed;

    private sealed record PendingSdo(int NodeId, ushort Index, byte SubIndex, bool Write,
        TaskCompletionSource<CanOpenProtocol.SdoResponse> Completion);

    public ServoController(ICanTransport transport, AppSettings settings)
    {
        _transport = transport;
        _settings = CloneAndValidate(settings);
        foreach (var motor in _settings.Motors)
            _snapshots[motor.MotorIndex] = new ServoSnapshot(motor.MotorIndex, motor.NodeId);
        _transport.FrameReceived += OnFrameReceived;
        _transport.Faulted += OnTransportFaulted;
    }

    public bool MasterEnabled { get { lock (_sync) return _masterEnabled; } }
    public bool IsStopping { get { lock (_sync) return _stopRequests != 0 || _pendingSafetyReason is not null; } }
    public int? CalibrationMotorIndex { get { lock (_sync) return _calibrationMotor; } }
    public bool IsConnected { get { lock (_sync) return _connected && _transport.IsConnected; } }
    public IReadOnlyList<ServoSnapshot> Snapshots
    {
        get { lock (_sync) return _snapshots.Values.OrderBy(s => s.MotorIndex).ToArray(); }
    }
    public event Action<ServoSnapshot>? StateChanged;
    public event Action<CanLogEntry>? Log;
    public event Action<string>? Error;

    public void UpdateSettings(AppSettings settings)
    {
        var updated = CloneAndValidate(settings);
        List<ServoSnapshot> changed = [];
        lock (_sync)
        {
            EnsureNoDepthTestLocked();
            EnsureNoPrescriptionLocked();
            var addressesChanged = !updated.Motors.Select(m => (m.MotorIndex, m.NodeId)).Order()
                .SequenceEqual(_settings.Motors.Select(m => (m.MotorIndex, m.NodeId)).Order());
            if (_connected && addressesChanged)
                throw new InvalidOperationException("修改节点地址前请先断开 CAN 连接");
            if (_activeMotors.Count != 0)
                throw new InvalidOperationException("电机工作期间请先全部停止，再修改参数或标定");
            _settings = updated;
            _positionInitializedNodes.Clear();
            if (addressesChanged) { _nmtStartRequestedNodes.Clear(); _nodeEpochs.Clear(); }
            var keys = updated.Motors.Select(m => m.MotorIndex).ToHashSet();
            foreach (var key in _snapshots.Keys.Where(k => !keys.Contains(k)).ToArray()) _snapshots.Remove(key);
            foreach (var motor in updated.Motors)
            {
                var state = _snapshots.GetValueOrDefault(motor.MotorIndex);
                state = state is null || state.NodeId != motor.NodeId
                    ? new ServoSnapshot(motor.MotorIndex, motor.NodeId)
                    : state with { DepthMm = Depth(state.Position, motor) };
                _snapshots[motor.MotorIndex] = state;
                changed.Add(state);
            }
        }
        foreach (var state in changed) Publish(StateChanged, state);
    }

    public async Task StartAsync(CanConnectionOptions options, CancellationToken cancellationToken = default)
    {
        if (options.ListenOnly) throw new InvalidOperationException("控制器需要正常 CAN 模式；只听检查请直接使用传输接口");
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (IsConnected) return;
            lock (_sync)
            {
                EnsureNoDepthTestLocked();
                RetirePrescriptionLocked();
            }
            _lifetime.Cancel();
            try { await _background.ConfigureAwait(false); } catch (OperationCanceledException) { }
            _lifetime.Dispose();
            _lifetime = new CancellationTokenSource();
            await _transport.ConnectAsync(options, cancellationToken).ConfigureAwait(false);
            lock (_sync)
            {
                _connected = true;
                _masterEnabled = false;
                _calibrationMotor = _jogMotor = null;
                _activeMotors.Clear();
                _positionInitializedNodes.Clear();
                _nmtStartRequestedNodes.Clear();
                _nodeEpochs.Clear();
                _pendingSafetyReason = null;
                _positionTargets.Clear();
                foreach (var motor in _settings.Motors)
                    _snapshots[motor.MotorIndex] = new ServoSnapshot(motor.MotorIndex, motor.NodeId);
                RenewMotionToken();
            }
            foreach (var state in Snapshots) Publish(StateChanged, state);
            // Start only the explicitly configured servo nodes. Never broadcast onto a shared bus.
            foreach (var motor in Settings().Motors.Where(m => m.Enabled))
                await SendNodeStartAsync(motor.NodeId, cancellationToken).ConfigureAwait(false);
            _background = MonitorAsync(_lifetime.Token);
        }
        catch
        {
            lock (_sync) _connected = _masterEnabled = false;
            _lifetime.Cancel();
            await _transport.DisconnectAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        finally { _lifecycleGate.Release(); }
    }

    public async Task SetMasterEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        if (!enabled) { await StopAllAsync(cancellationToken).ConfigureAwait(false); return; }
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            EnsureConnected();
            EnsureNoDepthTestLocked();
            if (_stopRequests != 0) throw new InvalidOperationException("正在停止，请等待停止完成");
            if (_pendingSafetyReason is not null) throw new InvalidOperationException("正在执行安全停止，请稍候");
            if (_calibrationMotor.HasValue) throw new InvalidOperationException("请先退出标定模式");
            _masterEnabled = true;
        }
    }

    public Task MoveDepthAsync(int motorIndex, double depth, CancellationToken cancellationToken = default) =>
        RunMotionAsync(motorIndex, false, async (motor, settings, token) =>
        {
            var target = CalibrationMath.ToPulse(depth, motor);
            SetStatus(motorIndex, target.RawPulse == target.SafePulse
                ? $"正在下发 {depth:0.##} mm" : $"目标受软件限位限制：{target.SafePulse} pulse");
            await MoveCoreAsync(motor, target.SafePulse, settings, token, target.RawPulse != target.SafePulse).ConfigureAwait(false);
        }, cancellationToken);

    public Task MovePositionAsync(int motorIndex, int pulse, CancellationToken cancellationToken = default) =>
        RunMotionAsync(motorIndex, true, async (motor, settings, token) =>
        {
            if (!motor.LimitsSet || motor.LimitMin == motor.LimitMax)
                throw new InvalidOperationException("请先记录并保存最浅、最深限位");
            var safe = Math.Clamp(pulse, Math.Min(motor.LimitMin, motor.LimitMax), Math.Max(motor.LimitMin, motor.LimitMax));
            await MoveCoreAsync(motor, safe, settings, token, safe != pulse).ConfigureAwait(false);
        }, cancellationToken);

    public async Task BeginCalibrationAsync(int motorIndex, CancellationToken cancellationToken = default)
    {
        Motor(motorIndex);
        if (!IsConnected) throw new InvalidOperationException("请先连接 CAN 设备");
        await StopAllCoreAsync(enteringCalibration: true).ConfigureAwait(false);
        lock (_sync)
        {
            EnsureConnected();
            EnsureNoDepthTestLocked();
            EnsureNoPrescriptionLocked();
            if (_stopRequests != 0) throw new InvalidOperationException("正在停止，请稍后进入标定");
            _calibrationMotor = motorIndex;
        }
        SetStatus(motorIndex, "标定独占模式；按住点动，松开停止");
    }

    public Task EndCalibrationAsync(CancellationToken cancellationToken = default) => StopAllAsync(cancellationToken);

    public Task JogAsync(int motorIndex, int direction, CancellationToken cancellationToken = default)
    {
        if (direction is not (-1 or 1)) throw new ArgumentOutOfRangeException(nameof(direction));
        return RunMotionAsync(motorIndex, true, async (motor, settings, token) =>
        {
            var position = Snapshot(motorIndex).Position!.Value;
            if (motor.LimitsSet && (direction > 0 && position >= Math.Max(motor.LimitMin, motor.LimitMax)
                || direction < 0 && position <= Math.Min(motor.LimitMin, motor.LimitMax)))
                throw new InvalidOperationException("已到达该方向的软件限位");
            lock (_sync)
            {
                _jogMotor = motorIndex;
                _jogDirection = direction;
                _jogSpeed = settings.JogSpeed;
                _jogAcceleration = settings.Acceleration;
                // Velocity mode invalidates the position-mode initialization state. Even after
                // the two-phase stop, the next absolute move will normalize DS402 explicitly.
                _positionInitializedNodes.Remove(motor.NodeId);
                _positionTargets.Remove(motorIndex);
                _activeMotors.Add(motorIndex);
            }
            SetStatus(motorIndex, "正在点动；松开按钮停止");
            await SequenceAsync(CanOpenProtocol.JogSequence(motor.NodeId,
                direction * settings.JogSpeed, settings.Acceleration), token).ConfigureAwait(false);
        }, cancellationToken);
    }

    public async Task StopJogAsync(int motorIndex, CancellationToken cancellationToken = default)
    {
        ServoCalibration motor;
        CancellationTokenSource stopToken;
        int epoch, speed, acceleration;
        lock (_sync)
        {
            // The release can arrive while a press is still waiting behind a read transaction.
            // Cancel that queued press too; otherwise it could enable velocity mode after release.
            if (_jogMotor != motorIndex && _calibrationMotor != motorIndex) return;
            if (_stopRequests != 0 && _jogMotor != motorIndex) return;
            motor = MotorLocked(motorIndex);
            _stopRequests++;
            _motion.Cancel();
            _jogMotor = null;
            _activeMotors.Remove(motorIndex);
            speed = _jogSpeed > 0 ? _jogSpeed : _settings.JogSpeed;
            acceleration = _jogAcceleration > 0 ? _jogAcceleration : _settings.Acceleration;
            epoch = _emergencyEpoch;
            stopToken = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            _jogStop = stopToken;
        }
        var priorityTaken = false;
        var operationTaken = false;
        try
        {
            // Caller cancellation must not abandon a released jog button's safety sequence.
            await _priorityGate.WaitAsync(stopToken.Token).ConfigureAwait(false);
            priorityTaken = true;
            await _operationGate.WaitAsync(stopToken.Token).ConfigureAwait(false);
            operationTaken = true;
            if (!IsConnected) return;
            for (var i = 0; i < 3; i++)
            {
                await SendOnlyAsync(CanOpenProtocol.Write(motor.NodeId, 0x60FF, 4, 0), stopToken.Token).ConfigureAwait(false);
                await Task.Delay(50, stopToken.Token).ConfigureAwait(false);
            }
            await Task.Delay((int)Math.Ceiling(speed * 1000.0 / acceleration) + 200, stopToken.Token).ConfigureAwait(false);
            try
            {
                for (var round = 0; round < 2; round++)
                {
                    var p1 = unchecked((int)(await RequestAsync(CanOpenProtocol.Read(motor.NodeId, 0x6064),
                        stopToken.Token).ConfigureAwait(false)).Value);
                    await Task.Delay(150, stopToken.Token).ConfigureAwait(false);
                    var p2 = unchecked((int)(await RequestAsync(CanOpenProtocol.Read(motor.NodeId, 0x6064),
                        stopToken.Token).ConfigureAwait(false)).Value);
                    if (Math.Abs((long)p2 - p1) <= 100) break;
                    await SendOnlyAsync(CanOpenProtocol.Write(motor.NodeId, 0x60FF, 4, 0), stopToken.Token).ConfigureAwait(false);
                }
            }
            catch (TimeoutException e) { EmitError($"停止位置校验未完成：{e.Message}；继续禁止运行"); }
            // These final writes do not depend on feedback/ACK or a vendor-specific DS402 mask.
            await SendOnlyAsync(CanOpenProtocol.Write(motor.NodeId, 0x6040, 2, 0x0007), stopToken.Token).ConfigureAwait(false);
            await SendOnlyAsync(CanOpenProtocol.Write(motor.NodeId, 0x6060, 1, 1), stopToken.Token).ConfigureAwait(false);
            SetStatus(motorIndex, "点动停止，已禁止运行并切回位置模式");
        }
        catch (OperationCanceledException) when (stopToken.IsCancellationRequested) { }
        catch (Exception e)
        {
            SetStatus(motorIndex, "停机未确认，请现场检查电机");
            EmitError($"点动停止发送失败：{e.Message}；请检查现场电机是否停止");
            // A failing read must never skip the disable-operation fallback.
            if (epoch == EmergencyEpoch() && IsConnected)
            {
                await BestEffortSendAsync(CanOpenProtocol.Write(motor.NodeId, 0x6040, 2, 7)).ConfigureAwait(false);
                await BestEffortSendAsync(CanOpenProtocol.Write(motor.NodeId, 0x6060, 1, 1)).ConfigureAwait(false);
            }
        }
        finally
        {
            if (operationTaken) _operationGate.Release();
            if (priorityTaken) _priorityGate.Release();
            lock (_sync)
            {
                if (ReferenceEquals(_jogStop, stopToken)) _jogStop = null;
                FinishStopLocked();
            }
            stopToken.Dispose();
        }
    }

    public Task StopAllAsync(CancellationToken cancellationToken = default) => StopAllCoreAsync();

    private Task StopAllCoreAsync(DepthTestSession? test = null, PrescriptionSession? prescription = null,
        bool enteringCalibration = false)
    {
        List<ServoCalibration> motors;
        HashSet<int> online;
        HashSet<int> moving;
        TaskCompletionSource<Exception?>? sessionStop = null;
        lock (_sync)
        {
            if (enteringCalibration)
            {
                EnsureNoDepthTestLocked();
                EnsureNoPrescriptionLocked();
            }
            if ((test?.StopCompletion ?? prescription?.StopCompletion) is { } existingStop)
                return AwaitStopCompletionAsync(existingStop.Task);
            if (prescription is not null && !ReferenceEquals(_prescription, prescription)) return Task.CompletedTask;
            if (test is not null && (!ReferenceEquals(_depthTest, test) || test.ConnectionToken.IsCancellationRequested || !IsConnected))
                throw new IOException("CAN 连接已断开，无法确认试验电机已停止");
            online = _snapshots.Values.Where(s => s.Online).Select(s => s.MotorIndex).ToHashSet();
            moving = _activeMotors.ToHashSet();
            _stopRequests++;
            _emergencyEpoch++;
            if (_prescription is { } active)
            {
                moving.Add(active.MotorIndex);
                active.StopCompletion = sessionStop = new(TaskCreationOptions.RunContinuationsAsynchronously);
                RetirePrescriptionLocked();
            }
            _motion.Cancel();
            _jogStop?.Cancel();
            _masterEnabled = false;
            _calibrationMotor = _jogMotor = null;
            _activeMotors.Clear();
            _positionInitializedNodes.Clear();
            _pendingSafetyReason = null;
            _positionTargets.Clear();
            var stopMotor = test?.MotorIndex ?? prescription?.MotorIndex;
            motors = _settings.Motors.Where(m => m.Enabled && (!stopMotor.HasValue || m.MotorIndex == stopMotor)).ToList();
            if (_depthTest is { RequiresStop: true, StopCompletion: null } activeTest)
            {
                moving.Add(activeTest.MotorIndex);
                activeTest.StopCompletion = sessionStop = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
        return ExecuteStopAsync(motors, online, moving, sessionStop);
    }

    private static async Task AwaitStopCompletionAsync(Task<Exception?> completion)
    {
        if (await completion.ConfigureAwait(false) is { } failure) throw new IOException(failure.Message, failure);
    }

    private async Task ExecuteStopAsync(List<ServoCalibration> motors, HashSet<int> online, HashSet<int> moving,
        TaskCompletionSource<Exception?>? sessionStop)
    {
        await _priorityGate.WaitAsync().ConfigureAwait(false);
        await _operationGate.WaitAsync().ConfigureAwait(false);
        Exception? error = null;
        try
        {
            var failed = new HashSet<int>();
            var zeroVelocityModeConfirmed = new HashSet<int>();
            if (IsConnected)
            {
                // This YZ firmware acknowledges 000B/0006/0007 without stopping velocity motion.
                // Halt is the immediate first pass. Never clear it until zero target velocity and
                // velocity mode have both been read back, or an old position/velocity could resume.
                foreach (var motor in motors)
                    if (!await BestEffortSendAsync(CanOpenProtocol.Write(motor.NodeId, 0x6040, 2, 0x010F)).ConfigureAwait(false))
                        failed.Add(motor.MotorIndex);
                foreach (var motor in motors)
                {
                    if (!online.Contains(motor.MotorIndex))
                    {
                        for (var attempt = 0; attempt < 3; attempt++)
                            if (!await BestEffortSendAsync(CanOpenProtocol.Write(motor.NodeId, 0x60FF, 4, 0)).ConfigureAwait(false))
                                failed.Add(motor.MotorIndex);
                        if (moving.Contains(motor.MotorIndex)) failed.Add(motor.MotorIndex);
                        continue;
                    }
                    try
                    {
                        await RequestAsync(CanOpenProtocol.Write(motor.NodeId, 0x60FF, 4, 0), _lifetime.Token, 120).ConfigureAwait(false);
                        var velocity = await RequestAsync(CanOpenProtocol.Read(motor.NodeId, 0x60FF), _lifetime.Token, 120).ConfigureAwait(false);
                        if (velocity.DataLength != 4 || velocity.Value != 0)
                            throw new IOException($"节点 {motor.NodeId} 零速目标回读未确认，保持 Halt");
                        await RequestAsync(CanOpenProtocol.Write(motor.NodeId, 0x6060, 1, 3), _lifetime.Token, 120).ConfigureAwait(false);
                        var mode = await RequestAsync(CanOpenProtocol.Read(motor.NodeId, 0x6060), _lifetime.Token, 120).ConfigureAwait(false);
                        if (mode.DataLength != 1 || mode.Value != 3)
                            throw new IOException($"节点 {motor.NodeId} 速度模式回读未确认，保持 Halt");
                        zeroVelocityModeConfirmed.Add(motor.MotorIndex);
                        for (var attempt = 0; attempt < 2; attempt++)
                            if (!await BestEffortSendAsync(CanOpenProtocol.Write(motor.NodeId, 0x60FF, 4, 0)).ConfigureAwait(false))
                                failed.Add(motor.MotorIndex);
                    }
                    catch (Exception e)
                    {
                        failed.Add(motor.MotorIndex);
                        EmitError($"节点 {motor.NodeId} 停机未确认：{e.Message}；保持 Halt，请现场检查");
                    }
                }
                foreach (var motor in motors.Where(m => zeroVelocityModeConfirmed.Contains(m.MotorIndex)))
                    if (!await BestEffortSendAsync(CanOpenProtocol.Write(motor.NodeId, 0x6040, 2, 0x000B)).ConfigureAwait(false))
                        failed.Add(motor.MotorIndex);
                foreach (var motor in motors.Where(m => zeroVelocityModeConfirmed.Contains(m.MotorIndex)))
                    if (!await BestEffortSendAsync(CanOpenProtocol.Write(motor.NodeId, 0x6040, 2, 0x0006)).ConfigureAwait(false))
                        failed.Add(motor.MotorIndex);
            }
            else if (sessionStop is not null) failed.UnionWith(moving);
            foreach (var motor in motors) SetStatus(motor.MotorIndex, failed.Contains(motor.MotorIndex)
                ? "停机未确认：停止帧发送失败，请现场检查" : IsConnected
                    ? zeroVelocityModeConfirmed.Contains(motor.MotorIndex)
                        ? "零速和速度模式已回读确认；总开关关闭，请观察停稳反馈"
                        : "节点离线，已尝试 Halt/零速；无法确认现场电机是否停止"
                    : "连接已断开，无法确认现场电机是否停止");
            if (failed.Count != 0)
                throw new IOException($"第 {string.Join("、", failed.Select(i => i + 1))} 行停机未确认：停止帧发送失败，请现场检查");
        }
        catch (Exception e)
        {
            error = e;
            throw;
        }
        finally
        {
            _operationGate.Release();
            _priorityGate.Release();
            lock (_sync) FinishStopLocked();
            sessionStop?.TrySetResult(error);
        }
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            try { await StopAllAsync(CancellationToken.None).ConfigureAwait(false); }
            finally
            {
                _lifetime.Cancel();
                try { await _background.ConfigureAwait(false); } catch (OperationCanceledException) { }
                lock (_sync) { _connected = false; _nmtStartRequestedNodes.Clear(); }
                await _transport.DisconnectAsync(CancellationToken.None).ConfigureAwait(false);
                MarkAllOffline("已断开；重连后需重新打开总开关");
            }
        }
        finally { _lifecycleGate.Release(); }
    }

    private void EnsureMotionFeedbackLocked(int motorIndex)
    {
        var state = _snapshots[motorIndex];
        var now = Environment.TickCount64;
        if (!state.Online || now - state.LastHeardMs > HeartbeatTimeoutMs)
            throw new InvalidOperationException("节点离线，禁止下发运动");
        if (state.Position is null || now - state.PositionAtMs > PositionFreshMs)
            throw new InvalidOperationException("位置反馈过期，请等待新反馈");
        if ((state.StatusWord & 0x0808) != 0)
            throw new InvalidOperationException("伺服故障或内部限位已触发，请先现场排查；不会自动复位");
    }

    private async Task<bool> RunMotionAsync(int motorIndex, bool calibration,
        Func<ServoCalibration, AppSettings, CancellationToken, Task> action, CancellationToken cancellationToken,
        DepthTestSession? test = null, PrescriptionSession? prescription = null, Func<bool>? stillValid = null)
    {
        CancellationTokenSource linked;
        lock (_sync)
        {
            if (prescription is null) EnsureNoPrescriptionLocked();
            else if (!ReferenceEquals(_prescription, prescription)) return false;
            EnsureConnected();
            if (test is null) EnsureNoDepthTestLocked();
            if (_stopRequests != 0) throw new InvalidOperationException("正在停止，请等待停止完成");
            linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _motion.Token, _lifetime.Token);
        }
        using (linked)
        {
            await _operationGate.WaitAsync(linked.Token).ConfigureAwait(false);
            long initialSendCount = -1;
            try
            {
                if (stillValid is not null) await WaitSendGapAsync(linked.Token).ConfigureAwait(false);
                ServoCalibration motor;
                AppSettings settings;
                lock (_sync)
                {
                    linked.Token.ThrowIfCancellationRequested();
                    if (prescription is null) EnsureNoPrescriptionLocked();
                    else if (!ReferenceEquals(_prescription, prescription)) return false;
                    EnsureConnected();
                    motor = MotorLocked(motorIndex);
                    settings = _settings;
                    if (!motor.Enabled) throw new InvalidOperationException("该行未启用");
                    if (test is null)
                    {
                        EnsureNoDepthTestLocked();
                        if (calibration ? _calibrationMotor != motorIndex : !_masterEnabled || _calibrationMotor.HasValue)
                            throw new InvalidOperationException(calibration ? "请先进入该行的标定模式" : "请先打开播深总开关");
                    }
                    else if (!ReferenceEquals(_depthTest, test)) throw new InvalidOperationException("试验已结束");
                    if (_jogMotor.HasValue) throw new InvalidOperationException("请先松开点动按钮并等待停止");
                    EnsureMotionFeedbackLocked(motorIndex);
                }
                // Only the first frame is conditional. After dispatch, complete the DS402
                // sequence even if the GNSS source subsequently goes into hold.
                if (stillValid is not null && !stillValid()) return false;
                initialSendCount = Interlocked.Read(ref _transmitCount);
                await EnsureNodeStartedAsync(motor.NodeId, linked.Token).ConfigureAwait(false);
                await action(motor, settings, linked.Token).ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException) when (linked.IsCancellationRequested)
            {
                bool needsStop;
                lock (_sync) needsStop = test is null && cancellationToken.IsCancellationRequested && _stopRequests == 0
                    && initialSendCount >= 0 && initialSendCount != Interlocked.Read(ref _transmitCount);
                if (needsStop)
                {
                    // Claim/cancel the motion generation before releasing the sequence lock, so a
                    // queued command cannot take the gap between the failure and the safety stop.
                    var stop = calibration ? StopJogAsync(motorIndex) : StopAllAsync();
                    _operationGate.Release();
                    try { await stop.ConfigureAwait(false); }
                    finally { await _operationGate.WaitAsync().ConfigureAwait(false); }
                }
                throw;
            }
            catch (Exception e)
            {
                SetStatus(motorIndex, $"下发中止：{e.Message}");
                EmitError(e.Message);
                // Invalid/offline rows have not sent a frame. Leave other rows usable.
                if (test is not null || prescription is null &&
                    (initialSendCount < 0 || initialSendCount == Interlocked.Read(ref _transmitCount))) throw;
                // Release the sequence lock before the high-priority stop takes ownership.
                var stop = prescription is null ? StopAllAsync() : StopPrescriptionAsync(prescription);
                _operationGate.Release();
                try { await stop.ConfigureAwait(false); }
                finally { await _operationGate.WaitAsync().ConfigureAwait(false); }
                throw;
            }
            finally { _operationGate.Release(); }
        }
    }

    private async Task MoveCoreAsync(ServoCalibration motor, int pulse, AppSettings settings, CancellationToken token, bool limited = false)
    {
        bool initialize;
        lock (_sync)
        {
            token.ThrowIfCancellationRequested();
            _activeMotors.Add(motor.MotorIndex);
            _positionTargets.Remove(motor.MotorIndex);
            initialize = !_positionInitializedNodes.Contains(motor.NodeId);
        }
        if (initialize)
        {
            await SequenceAsync(CanOpenProtocol.InitializePositionSequence(motor.NodeId), token).ConfigureAwait(false);
            lock (_sync)
            {
                token.ThrowIfCancellationRequested();
                _positionInitializedNodes.Add(motor.NodeId);
            }
        }
        await SequenceAsync(CanOpenProtocol.PositionSequence(motor.NodeId, pulse, settings), token).ConfigureAwait(false);
        lock (_sync)
        {
            token.ThrowIfCancellationRequested();
            var state = _snapshots[motor.MotorIndex];
            var now = Environment.TickCount64;
            var reached = state.Online && state.Position.HasValue && now - state.PositionAtMs <= PositionFreshMs
                && Math.Abs((long)state.Position.Value - pulse) <= 50;
            if (reached) _activeMotors.Remove(motor.MotorIndex);
            else _positionTargets[motor.MotorIndex] = (pulse, limited);
            state = state with { CommandStatus = reached ? ReachedStatus(limited)
                : limited ? $"已下发软件限位 {pulse} pulse，原目标受限；等待反馈"
                    : $"已下发 {pulse} pulse，等待实际位置反馈" };
            _snapshots[motor.MotorIndex] = state;
            // Publish the committed state before a subsequent feedback callback can complete it.
            Publish(StateChanged, state);
        }
    }

    private async Task EnsureNodeStartedAsync(int nodeId, CancellationToken token)
    {
        lock (_sync) if (_nmtStartRequestedNodes.Contains(nodeId)) return;
        await SendNodeStartAsync(nodeId, token).ConfigureAwait(false);
        lock (_sync)
        {
            token.ThrowIfCancellationRequested();
            if (!_nmtStartRequestedNodes.Contains(nodeId))
                throw new InvalidOperationException($"节点 {nodeId} 在启动过程中再次掉线或重启，请等待新反馈后手动下发");
        }
    }

    private async Task SendNodeStartAsync(int nodeId, CancellationToken token)
    {
        int epoch;
        lock (_sync) epoch = _nodeEpochs.GetValueOrDefault(nodeId);
        await SendOnlyAsync(CanOpenProtocol.StartNode(nodeId), token).ConfigureAwait(false);
        lock (_sync)
        {
            token.ThrowIfCancellationRequested();
            // A boot-up arriving while the USB send completes must win over the old request.
            if (_nodeEpochs.GetValueOrDefault(nodeId) == epoch) _nmtStartRequestedNodes.Add(nodeId);
        }
    }

    private async Task SequenceAsync(IReadOnlyList<CanFrame> frames, CancellationToken token)
    {
        foreach (var frame in frames)
        {
            token.ThrowIfCancellationRequested();
            var index = (ushort)(frame.Data[1] | frame.Data[2] << 8);
            if (index == 0x6084)
                await SendOnlyAsync(frame, token).ConfigureAwait(false); // YZ firmware is known to remain silent.
            else await RequestAsync(frame, token).ConfigureAwait(false);
        }
    }

    private async Task<CanOpenProtocol.SdoResponse> RequestAsync(CanFrame frame, CancellationToken token, int timeoutMs = SdoTimeoutMs)
    {
        await _sdoGate.WaitAsync(token).ConfigureAwait(false);
        var pending = new PendingSdo((int)frame.Id - 0x600,
            (ushort)(frame.Data[1] | frame.Data[2] << 8), frame.Data[3], frame.Data[0] != 0x40,
            new TaskCompletionSource<CanOpenProtocol.SdoResponse>(TaskCreationOptions.RunContinuationsAsynchronously));
        try
        {
            await WaitSendGapAsync(token).ConfigureAwait(false);
            lock (_sync) _pending = pending;
            await TransmitAsync(frame, token).ConfigureAwait(false);
            try { return await pending.Completion.Task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs), token).ConfigureAwait(false); }
            catch (TimeoutException)
            {
                throw new TimeoutException($"节点 {pending.NodeId}，对象 0x{pending.Index:X4}:{pending.SubIndex:X2} 无应答");
            }
        }
        finally
        {
            lock (_sync) if (ReferenceEquals(_pending, pending)) _pending = null;
            _sdoGate.Release();
        }
    }

    private async Task SendOnlyAsync(CanFrame frame, CancellationToken token)
    {
        await _sdoGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await WaitSendGapAsync(token).ConfigureAwait(false);
            await TransmitAsync(frame, token).ConfigureAwait(false);
        }
        finally { _sdoGate.Release(); }
    }

    private async Task WaitSendGapAsync(CancellationToken token)
    {
        // Windows timer completion and TickCount64 can advance in different-sized ticks.
        // Recheck elapsed time instead of treating one completed delay as the send deadline.
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var remaining = 20 - (Environment.TickCount64 - _lastSendMs);
            if (remaining <= 0) return;
            await Task.Delay((int)remaining, token).ConfigureAwait(false);
        }
    }

    private async Task TransmitAsync(CanFrame frame, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Interlocked.Increment(ref _transmitCount);
        // A shared USB-CAN transport may wait for its SDK gate before it dispatches this frame.
        // Start the next frame's gap after that wait; failed/uncertain sends also retain the gap.
        try { await _transport.SendAsync(frame, token).ConfigureAwait(false); }
        finally { _lastSendMs = Environment.TickCount64; }
        Publish(Log, new CanLogEntry(DateTimeOffset.Now, "TX", frame.Id, frame.Data.ToArray()));
    }

    private async Task<bool> BestEffortSendAsync(CanFrame frame)
    {
        try { await SendOnlyAsync(frame, _lifetime.Token).ConfigureAwait(false); return true; }
        catch (Exception e) { EmitError($"停止帧发送失败：{e.Message}；请检查现场电机是否停止"); return false; }
    }

    private void OnFrameReceived(CanFrame frame)
    {
        Publish(Log, new CanLogEntry(DateTimeOffset.Now, "RX", frame.Id, frame.Data.ToArray()));
        if (frame.Extended || frame.Remote) return;
        if (CanOpenProtocol.TryParseSdo(frame, out var parsed) && parsed is not null)
        {
            PendingSdo? pending;
            lock (_sync) pending = _pending;
            if (pending is not null && pending.NodeId == parsed.NodeId && pending.Index == parsed.Index
                && pending.SubIndex == parsed.SubIndex)
            {
                if (parsed.IsAbort)
                    pending.Completion.TrySetException(new InvalidOperationException(
                        $"节点 {parsed.NodeId} SDO 拒绝 0x{parsed.Index:X4}:{parsed.SubIndex:X2}，代码 0x{parsed.Value:X8}"));
                else if (pending.Write ? parsed.Command == 0x60 : parsed.Command is 0x4F or 0x4B or 0x47 or 0x43)
                    pending.Completion.TrySetResult(parsed);
            }
        }
        else if (CanOpenProtocol.TryParseTpdo1(frame, out var node, out var position, out var status))
            UpdatePdoFeedback(node, position, status);
        else if (frame.Id is >= 0x701 and <= 0x77F && frame.Data.Length == 1)
            OnHeartbeat((int)frame.Id - 0x700, frame.Data[0]);
    }

    private void OnHeartbeat(int nodeId, byte state)
    {
        if (state is not (0 or 4 or 5 or 0x7F)) return;
        if (state != 0)
        {
            ServoSnapshot heartbeat;
            lock (_sync)
            {
                if (!_connected) return;
                var motor = _settings.Motors.FirstOrDefault(m => m.NodeId == nodeId);
                if (motor is null) return;
                if (state != 5)
                {
                    InvalidateNodeStartLocked(nodeId);
                    FailPrescriptionLocked(motor.MotorIndex, $"节点 {nodeId} 已退出运行态，停止处方播深");
                }
                heartbeat = _snapshots[motor.MotorIndex] with
                {
                    Online = true, LastHeardMs = Environment.TickCount64
                };
                _snapshots[motor.MotorIndex] = heartbeat;
            }
            Publish(StateChanged, heartbeat);
            return;
        }

        ServoSnapshot changed;
        lock (_sync)
        {
            if (!_connected) return;
            var motor = _settings.Motors.FirstOrDefault(m => m.NodeId == nodeId);
            if (motor is null) return;
            var moving = _activeMotors.Count != 0 || _jogStop is not null || _prescription is not null;
            InvalidateNodeStartLocked(nodeId);
            _masterEnabled = false;
            _calibrationMotor = null;
            RetirePrescriptionLocked();
            _motion.Cancel(); // Invalidates both the active command and every queued old command.
            _jogStop?.Cancel();
            _positionTargets.Remove(motor.MotorIndex);
            _activeMotors.Remove(motor.MotorIndex);
            if (_jogMotor == motor.MotorIndex) _jogMotor = null;
            changed = _snapshots[motor.MotorIndex] with
            {
                Online = true, Position = null, DepthMm = null, StatusWord = 0,
                PositionAtMs = 0, LastHeardMs = Environment.TickCount64,
                CommandStatus = "节点重新启动；总开关关闭，等待新位置反馈及手动下发"
            };
            _snapshots[motor.MotorIndex] = changed;
            if (moving)
                _pendingSafetyReason = $"节点 {nodeId} 在运动期间重新启动，触发全部停止；旧命令已取消";
            else if (_stopRequests == 0 && _pendingSafetyReason is null) RenewMotionToken();
        }
        Publish(StateChanged, changed);
        EmitError($"节点 {nodeId} 重新启动，已关闭总开关并取消旧命令；收到新反馈后需手动重新下发");
        // The existing monitor claims StopAll asynchronously. Never wait for an SDO or send
        // from this receive callback: it can run inside a transport send holding the SDO gate.
    }

    private void InvalidateNodeStartLocked(int nodeId)
    {
        _positionInitializedNodes.Remove(nodeId);
        _nmtStartRequestedNodes.Remove(nodeId);
        _nodeEpochs[nodeId] = _nodeEpochs.GetValueOrDefault(nodeId) + 1;
    }

    private void UpdatePdoFeedback(int nodeId, int position, ushort status)
    {
        ServoSnapshot? changed = null;
        lock (_sync)
        {
            if (!_connected) return;
            var motor = _settings.Motors.FirstOrDefault(m => m.NodeId == nodeId);
            if (motor is null) return;
            var state = _snapshots[motor.MotorIndex];
            var now = Environment.TickCount64;
            if ((status & 0x0808) != 0)
                FailPrescriptionLocked(motor.MotorIndex, $"节点 {nodeId} 故障或内部限位，停止处方播深");
            state = state with
            {
                Position = position, DepthMm = Depth(position, motor), StatusWord = status,
                PositionAtMs = now
            };
            if (_positionTargets.TryGetValue(motor.MotorIndex, out var target)
                && Math.Abs((long)position - target.Pulse) <= 50)
            {
                _positionTargets.Remove(motor.MotorIndex);
                _activeMotors.Remove(motor.MotorIndex);
                state = state with { CommandStatus = ReachedStatus(target.Limited) };
            }
            _snapshots[motor.MotorIndex] = changed = state;
        }
        Publish(StateChanged, changed);
    }

    private async Task MonitorAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(50, token).ConfigureAwait(false);
                List<ServoSnapshot> changes = [];
                string? reason = null;
                int? jogAtLimit = null;
                lock (_sync)
                {
                    var now = Environment.TickCount64;
                    foreach (var state in _snapshots.Values.ToArray())
                    {
                        if (state.Online && now - state.LastHeardMs > HeartbeatTimeoutMs)
                        {
                            InvalidateNodeStartLocked(state.NodeId);
                            var offline = state with { Online = false };
                            _snapshots[state.MotorIndex] = offline;
                            changes.Add(offline);
                        }
                    }
                    if (_stopRequests == 0)
                    {
                        // Keep supervising the selected servo while awaiting the first
                        // zone, after arrival, and during any GNSS/low-speed hold.
                        if (_prescription is { } session)
                        {
                            var servo = _snapshots[session.MotorIndex];
                            if (!_transport.IsConnected || !servo.Online || now - servo.PositionAtMs > PositionFeedbackTimeoutMs)
                                FailPrescriptionLocked(session.MotorIndex, $"节点 {servo.NodeId} 反馈中断，停止处方播深");
                        }
                        reason = _pendingSafetyReason;
                        foreach (var index in _activeMotors)
                        {
                            var state = _snapshots[index];
                            var motor = MotorLocked(index);
                            if (!state.Online || now - state.PositionAtMs > PositionFeedbackTimeoutMs)
                                reason = $"第 {index + 1} 行运动期间反馈中断，触发全部停止";
                            else if ((state.StatusWord & 0x0808) != 0)
                                reason = $"第 {index + 1} 行故障或内部限位，触发全部停止";
                            else if (_jogMotor == index && motor.LimitsSet && state.Position.HasValue
                                && (_jogDirection > 0 && state.Position.Value >= Math.Max(motor.LimitMin, motor.LimitMax)
                                    || _jogDirection < 0 && state.Position.Value <= Math.Min(motor.LimitMin, motor.LimitMax)))
                                jogAtLimit = index;
                        }
                    }
                }
                foreach (var state in changes) Publish(StateChanged, state);
                if (reason is not null)
                {
                    EmitError(reason);
                    await StopAllAsync(CancellationToken.None).ConfigureAwait(false);
                }
                else if (jogAtLimit.HasValue)
                    await StopJogAsync(jogAtLimit.Value, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception e)
        {
            EmitError($"安全监控异常：{e.Message}");
            try { await StopAllAsync().ConfigureAwait(false); }
            catch (IOException stopError) { EmitError(stopError.Message); }
        }
    }

    private void OnTransportFaulted(string message)
    {
        lock (_sync)
        {
            _connected = _masterEnabled = false;
            RetirePrescriptionLocked();
            _motion.Cancel();
            _jogStop?.Cancel();
            _lifetime.Cancel();
            _calibrationMotor = _jogMotor = null;
            _activeMotors.Clear();
            _positionInitializedNodes.Clear();
            _nmtStartRequestedNodes.Clear();
            _pendingSafetyReason = null;
            _positionTargets.Clear();
        }
        MarkAllOffline("通信中断，禁止自动恢复运动");
        EmitError($"CAN 通信中断：{message}。请确认现场电机已停止；重连后需手动重新下发");
    }

    private void MarkAllOffline(string message)
    {
        ServoSnapshot[] states;
        lock (_sync)
        {
            foreach (var key in _snapshots.Keys.ToArray())
                _snapshots[key] = _snapshots[key] with { Online = false, CommandStatus = message };
            states = _snapshots.Values.ToArray();
        }
        foreach (var state in states) Publish(StateChanged, state);
    }

    private void SetStatus(int motorIndex, string status)
    {
        ServoSnapshot? state;
        lock (_sync)
        {
            if (!_snapshots.TryGetValue(motorIndex, out state)) return;
            state = state with { CommandStatus = status };
            _snapshots[motorIndex] = state;
        }
        Publish(StateChanged, state);
    }

    private static double? Depth(int? position, ServoCalibration motor) => position.HasValue && motor.FitValid
        ? CalibrationMath.DepthAt(position.Value, motor) : null;
    private static string ReachedStatus(bool limited) => limited
        ? "已到软件限位，原目标受限（实际位置反馈）" : "已到目标（实际位置反馈）";
    private ServoSnapshot Snapshot(int motorIndex) { lock (_sync) return _snapshots[motorIndex]; }
    private AppSettings Settings() { lock (_sync) return _settings; }
    private ServoCalibration Motor(int motorIndex) { lock (_sync) return MotorLocked(motorIndex); }
    private ServoCalibration MotorLocked(int motorIndex) => _settings.Motors.FirstOrDefault(m => m.MotorIndex == motorIndex)
        ?? throw new ArgumentOutOfRangeException(nameof(motorIndex), "未配置该行");
    private void EnsureConnected()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_connected || !_transport.IsConnected) throw new InvalidOperationException("请先连接 CAN 设备");
    }
    private int EmergencyEpoch() { lock (_sync) return _emergencyEpoch; }
    private void FinishStopLocked() { if (--_stopRequests == 0) RenewMotionToken(); }
    private void RenewMotionToken() { _motion.Dispose(); _motion = new CancellationTokenSource(); }
    private void EmitError(string text) => Publish(Error, text);
    private static void Publish<T>(Action<T>? action, T value)
    {
        if (action is null) return;
        foreach (Action<T> handler in action.GetInvocationList())
            try { handler(value); } catch { /* A presentation event must never interrupt a stop sequence. */ }
    }
    private static AppSettings CloneAndValidate(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.JogSpeed <= 0 || settings.PositionSpeed <= 0 || settings.Acceleration <= 0)
            throw new ArgumentException("速度和加速度必须大于零", nameof(settings));
        if (settings.Motors.Count > 8 || settings.Motors.Any(m => m.MotorIndex is < 0 or > 7 || m.NodeId is < 1 or > 127)
            || settings.Motors.Select(m => m.MotorIndex).Distinct().Count() != settings.Motors.Count
            || settings.Motors.Select(m => m.NodeId).Distinct().Count() != settings.Motors.Count)
            throw new ArgumentException("最多 8 行，行号和节点地址必须合法且不重复", nameof(settings));
        return settings with { Motors = settings.Motors.Select(m => m with
            { CalibrationPoints = m.CalibrationPoints.ToList(), IndirectPoints = m.IndirectPoints.ToList() }).ToList() };
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        try { await DisconnectAsync().ConfigureAwait(false); }
        finally
        {
            _disposed = true;
            _transport.FrameReceived -= OnFrameReceived;
            _transport.Faulted -= OnTransportFaulted;
            await _transport.DisposeAsync().ConfigureAwait(false);
            _lifetime.Dispose();
            _motion.Dispose();
            _lifecycleGate.Dispose();
            _operationGate.Dispose();
            _sdoGate.Dispose();
            _priorityGate.Dispose();
        }
    }
}
