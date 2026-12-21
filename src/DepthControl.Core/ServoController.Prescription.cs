namespace DepthControl.Core;

public sealed partial class ServoController
{
    private PrescriptionSession? _prescription;

    public bool IsPrescriptionRunning { get { lock (_sync) return _prescription is not null; } }

    public sealed class PrescriptionSession
    {
        private readonly CancellationTokenSource _ended = new();
        private readonly ServoCalibration _motor;
        private readonly double _minDepth;
        private readonly double _maxDepth;

        public int MotorIndex => _motor.MotorIndex;
        public ServoCalibration Calibration => _motor;
        public CancellationToken Token { get; }
        internal TaskCompletionSource<Exception?>? StopCompletion { get; set; }

        internal PrescriptionSession(ServoCalibration motor)
        {
            _motor = motor;
            Token = _ended.Token;
            var first = CalibrationMath.DepthAt(motor.LimitMin, motor);
            var second = CalibrationMath.DepthAt(motor.LimitMax, motor);
            _minDepth = Math.Min(first, second);
            _maxDepth = Math.Max(first, second);
        }

        internal int TargetPulse(double depthMm)
        {
            // Reject the requested depth itself, before rounding could mask an overrun.
            if (!double.IsFinite(depthMm) || depthMm <= 0 || depthMm < _minDepth || depthMm > _maxDepth)
                throw new ArgumentOutOfRangeException(nameof(depthMm), $"处方播深无效或超出标定行程（{_minDepth:0.###}–{_maxDepth:0.###} mm）");
            var target = CalibrationMath.ToPulse(depthMm, _motor);
            if (target.RawPulse != target.SafePulse)
                throw new ArgumentOutOfRangeException(nameof(depthMm), "处方播深超出软件限位");
            return target.SafePulse;
        }

        // CancelAsync sets IsCancellationRequested immediately but keeps observers out of
        // the controller lock and the transport receive callback.
        internal async Task RetireAsync()
        {
            try { await _ended.CancelAsync().ConfigureAwait(false); }
            catch (AggregateException) { /* No observer can interrupt a stop. */ }
            finally { _ended.Dispose(); }
        }
    }

    public PrescriptionSession BeginPrescription(GnssSourceKind source, bool demoMap = false, bool needsFieldCheck = false)
    {
        if (!Enum.IsDefined(source)) throw new ArgumentOutOfRangeException(nameof(source));
        if ((demoMap || source != GnssSourceKind.Serial) && !_transport.IsSimulation)
            throw new InvalidOperationException("演示图、模拟轨迹和文件回放仅允许连接模拟设备");
        if (needsFieldCheck && !_transport.IsSimulation)
            throw new InvalidOperationException("请在图层页用现场控制点核对 WGS84 定位与 CGCS2000 图层。");
        // Do not arm behind an in-flight manual movement, even if feedback arrives
        // before that movement's final acknowledgement.
        if (!_operationGate.Wait(0)) throw new InvalidOperationException("控制器忙，请等待当前操作结束");
        try
        {
            lock (_sync)
            {
                EnsureConnected();
                EnsureNoPrescriptionLocked();
                EnsureNoDepthTestLocked();
                if (_lifecycleGate.CurrentCount == 0 || _stopRequests != 0 || _pendingSafetyReason is not null)
                    throw new InvalidOperationException("正在停止，请等待停止完成");
                if (_background.IsCompleted || _lifetime.IsCancellationRequested)
                    throw new InvalidOperationException("伺服安全监控已停止，请先断开并重新连接 CAN");
                if (!_masterEnabled) throw new InvalidOperationException("请先打开播深总开关");
                if (_calibrationMotor.HasValue || _jogMotor.HasValue || _activeMotors.Count != 0)
                    throw new InvalidOperationException("请先退出标定并结束当前运动");
                var motor = _settings.Motors.FirstOrDefault(m => m.NodeId == 11 && m.Enabled)
                    ?? throw new InvalidOperationException("请先配置并启用伺服 ID 11");
                CalibrationMath.ValidateCalibration(motor);
                if (!motor.LimitsSet || !motor.FitValid)
                    throw new InvalidOperationException("请先完成 ID 11 的软件限位和播深标定");
                EnsureMotionFeedbackLocked(motor.MotorIndex);
                return _prescription = new PrescriptionSession(motor);
            }
        }
        finally { _operationGate.Release(); }
    }

    /// <summary>
    /// Returns false when the session or candidate expired before dispatch. A GNSS
    /// hold must not cancel a positioning sequence that has already started.
    /// </summary>
    public async Task<bool> MovePrescriptionAsync(PrescriptionSession session, double depthMm, Func<bool> stillValid)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(stillValid);
        if (session.Token.IsCancellationRequested || !stillValid()) return false;
        var pulse = session.TargetPulse(depthMm);
        return await RunMotionAsync(session.MotorIndex, false,
            (motor, settings, token) => MoveCoreAsync(motor, pulse, settings, token),
            CancellationToken.None, prescription: session, stillValid: stillValid).ConfigureAwait(false);
    }

    public Task StopPrescriptionAsync(PrescriptionSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        return StopAllCoreAsync(prescription: session);
    }

    private void EnsureNoPrescriptionLocked()
    {
        if (_prescription is not null) throw new InvalidOperationException("请先停止处方播深作业");
    }

    private void RetirePrescriptionLocked()
    {
        if (_prescription is not { } session) return;
        _prescription = null;
        _ = session.RetireAsync();
    }

    private void FailPrescriptionLocked(int motorIndex, string reason)
    {
        if (_prescription?.MotorIndex != motorIndex) return;
        _pendingSafetyReason = reason;
        _masterEnabled = false;
        RetirePrescriptionLocked();
        _motion.Cancel();
        // MonitorAsync performs the stop outside the receive callback.
    }
}
