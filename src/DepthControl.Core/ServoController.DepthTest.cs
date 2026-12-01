namespace DepthControl.Core;

public sealed partial class ServoController
{
    private DepthTestSession? _depthTest;

    internal sealed class DepthTestSession(int motorIndex, IReadOnlyList<double> stages,
        CancellationToken connectionToken, CancellationTokenSource lifetime)
    {
        public int MotorIndex { get; } = motorIndex;
        public IReadOnlyList<double> Stages { get; } = stages;
        public CancellationToken ConnectionToken { get; } = connectionToken;
        public CancellationTokenSource Lifetime { get; } = lifetime;
        public bool RequiresStop { get; set; }
        public TaskCompletionSource<Exception?>? StopCompletion { get; set; }
    }

    private void EnsureNoDepthTestLocked()
    {
        if (_depthTest is not null) throw new InvalidOperationException("播深性能试验进行中，请先停止试验");
    }

    internal DepthTestSession BeginDepthTest(DepthTestConfig config, CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureConnected();
            EnsureNoDepthTestLocked();
            if (_stopRequests != 0 || _pendingSafetyReason is not null)
                throw new InvalidOperationException("正在停止，请等待停止完成");
            if (_masterEnabled || _calibrationMotor.HasValue || _activeMotors.Count != 0)
                throw new InvalidOperationException("请先关闭播深总开关并退出标定模式");
            var motor = _settings.Motors.FirstOrDefault(m => m.NodeId == DepthTestConfig.NodeId);
            if (motor is null) throw new InvalidOperationException("请先配置被测伺服 ID 11");
            var stages = config.Validate(motor);
            _depthTest = new DepthTestSession(motor.MotorIndex, stages, _lifetime.Token,
                CancellationTokenSource.CreateLinkedTokenSource(_motion.Token, _lifetime.Token));
            return _depthTest;
        }
    }

    internal ServoSnapshot ReadDepthTestFeedback(DepthTestSession test) => Snapshot(test.MotorIndex);

    internal Task MoveDepthTestStageAsync(DepthTestSession test, DepthTestConfig config, double depth,
        CancellationToken cancellationToken) => RunMotionAsync(test.MotorIndex, false, async (motor, settings, token) =>
        {
            int pulse = config.ToPulse(depth, motor);
            lock (_sync)
            {
                token.ThrowIfCancellationRequested();
                test.RequiresStop = true;
            }
            SetStatus(test.MotorIndex, $"试验下发 {depth:0.##} mm");
            await MoveCoreAsync(motor, pulse, settings with
            {
                PositionSpeed = config.PositionSpeed,
                Acceleration = config.Acceleration
            }, token).ConfigureAwait(false);
        }, cancellationToken, test);

    internal Task StopDepthTestAsync(DepthTestSession test) => test.RequiresStop ? StopAllCoreAsync(test) : Task.CompletedTask;

    private static async Task AwaitDepthTestStopAsync(Task<Exception?> completion)
    {
        if (await completion.ConfigureAwait(false) is { } failure) throw new IOException(failure.Message, failure);
    }

    internal void EndDepthTest(DepthTestSession test)
    {
        lock (_sync)
        {
            if (ReferenceEquals(_depthTest, test)) _depthTest = null;
        }
        test.Lifetime.Dispose();
    }
}
