using System.Diagnostics;

namespace DepthControl.Core;

public sealed record DepthTestConfig
{
    public const int NodeId = 11;
    private const int MaxOneWaySteps = 499;

    public double StartDepthMm { get; init; } = 20;
    public double EndDepthMm { get; init; } = 80;
    public double StepMm { get; init; } = 20;
    public int DwellMs { get; init; } = 2000;
    public double ToleranceMm { get; init; } = 0.5;
    public int StableSamples { get; init; } = 3;
    public int TimeoutMs { get; init; } = 120_000;
    public int PositionSpeed { get; init; } = 500;
    public int Acceleration { get; init; } = 10_000;

    public IReadOnlyList<double> GetStages()
    {
        if (!double.IsFinite(StartDepthMm) || !double.IsFinite(EndDepthMm) || !double.IsFinite(StepMm)
            || StartDepthMm < 0 || EndDepthMm <= StartDepthMm || StepMm < 1)
            throw new ArgumentException("起始深度应 ≥ 0，终点应大于起点，步长应 ≥ 1 mm");
        double steps = Math.Ceiling((EndDepthMm - StartDepthMm) / StepMm);
        if (steps > MaxOneWaySteps) throw new ArgumentException("试验级数过多，请增大步长或缩小深度范围");

        var outward = Enumerable.Range(0, Math.Max(1, (int)steps)).Select(i => StartDepthMm + i * StepMm)
            .Where(depth => depth < EndDepthMm).Distinct().Append(EndDepthMm).ToArray();
        return outward.Concat(outward.Reverse().Skip(1)).ToArray();
    }

    public IReadOnlyList<double> Validate(ServoCalibration motor)
    {
        var stages = GetStages();
        if (DwellMs is < 0 or > 600_000 || !double.IsFinite(ToleranceMm) || ToleranceMm <= 0
            || StableSamples is < 1 or > 1000 || TimeoutMs is < 1 or > 3_600_000
            || PositionSpeed is < 1 or > 3000 || Acceleration is < 1000 or > 60_000)
            throw new ArgumentException("请检查试验的停留时间、到位容差、连续样本数、单级超时和运动参数");
        if (motor.NodeId != NodeId || !motor.Enabled)
            throw new InvalidOperationException("请先启用被测伺服 ID 11");
        if (!motor.LimitsSet || !motor.FitValid)
            throw new InvalidOperationException("请先完成被测伺服的限位和深度标定");
        CalibrationMath.ValidateCalibration(motor);
        var atFirstLimit = CalibrationMath.DepthAt(motor.LimitMin, motor);
        var atSecondLimit = CalibrationMath.DepthAt(motor.LimitMax, motor);
        var min = Math.Min(atFirstLimit, atSecondLimit);
        var max = Math.Max(atFirstLimit, atSecondLimit);
        if (StartDepthMm < min || EndDepthMm > max)
            throw new ArgumentException($"起止深度超出标定行程（{min:0.###}–{max:0.###} mm）");
        return stages;
    }

    internal int ToPulse(double depth, ServoCalibration motor) => (int)Math.Clamp((depth - motor.FitB) / motor.FitA,
        Math.Min(motor.LimitMin, motor.LimitMax), Math.Max(motor.LimitMin, motor.LimitMax));
}

public enum DepthTestPhase { Idle, Preparing, Moving, Dwelling, Timeout, Stopping, Completed, Aborted, Failed }

public sealed record DepthTestStatus(DepthTestPhase Phase = DepthTestPhase.Idle)
{
    public int StageIndex { get; init; }
    public int StageCount { get; init; }
    public double? TargetDepthMm { get; init; }
    public double? ActualDepthMm { get; init; }
    public int? Position { get; init; }
    public double? SensorVoltageMv { get; init; }
    public string Message { get; init; } = "";
    public IReadOnlyList<int> TimedOutStages { get; init; } = [];
}

public sealed class DepthTestRunner(ServoController controller, Func<DepthNodeSnapshot?>? readSensor = null)
{
    private const int PollMs = 100;
    private const int FeedbackWaitMs = 2000;
    private const int FreshPositionMs = 1500;

    public async Task<DepthTestStatus> RunAsync(DepthTestConfig config, IProgress<DepthTestStatus>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        ServoController.DepthTestSession? session = null;
        var status = new DepthTestStatus(DepthTestPhase.Preparing) { Message = "检查试验参数和伺服反馈" };
        var outcome = DepthTestPhase.Failed;
        string message;

        void Publish()
        {
            try { progress?.Report(status); }
            catch { /* A presentation failure must not interrupt or prevent a stop. */ }
        }

        void ReportFeedback(ServoSnapshot? feedback)
        {
            status = status with
            {
                ActualDepthMm = feedback?.DepthMm,
                Position = feedback?.Position,
                SensorVoltageMv = ReadSensorVoltage()
            };
            Publish();
        }

        Publish();
        try
        {
            session = controller.BeginDepthTest(config, cancellationToken);
            status = status with { StageCount = session.Stages.Count };
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, session.Lifetime.Token);
            var token = linked.Token;
            ReportFeedback(await WaitForFeedbackAsync(session, token).ConfigureAwait(false));

            for (int index = 0; index < session.Stages.Count; index++)
            {
                token.ThrowIfCancellationRequested();
                double target = session.Stages[index];
                status = status with
                {
                    Phase = DepthTestPhase.Moving,
                    StageIndex = index + 1,
                    TargetDepthMm = target,
                    Message = $"前往 {target:0.###} mm"
                };
                Publish();
                await controller.MoveDepthTestStageAsync(session, config, target, token).ConfigureAwait(false);
                if (await WaitForArrivalAsync(session, config, target, ReportFeedback, token).ConfigureAwait(false))
                {
                    status = status with { Phase = DepthTestPhase.Dwelling, Message = "到位停留" };
                    Publish();
                    await DwellAsync(session, config.DwellMs, ReportFeedback, token).ConfigureAwait(false);
                }
                else
                {
                    status = status with
                    {
                        Phase = DepthTestPhase.Timeout,
                        Message = $"第 {index + 1} 级（{target:0.###} mm）到位超时",
                        TimedOutStages = [.. status.TimedOutStages, index + 1]
                    };
                    Publish();
                }
            }
            token.ThrowIfCancellationRequested();
            outcome = DepthTestPhase.Completed;
            message = $"已完成 {status.StageCount} 级，{status.TimedOutStages.Count} 级到位超时";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            outcome = DepthTestPhase.Aborted;
            message = "试验已中止";
        }
        catch (OperationCanceledException) when (session?.Lifetime.IsCancellationRequested == true)
        {
            message = controller.IsConnected ? "控制器触发停止，试验已中断" : "CAN 连接中断，试验已停止";
        }
        catch (Exception error)
        {
            message = error.Message;
        }

        if (session is not null)
        {
            status = status with { Phase = DepthTestPhase.Stopping, Message = "正在停止试验电机" };
            Publish();
            try { await controller.StopDepthTestAsync(session).ConfigureAwait(false); }
            catch (Exception error)
            {
                outcome = DepthTestPhase.Failed;
                message = $"{message}。{error.Message}";
            }
            finally { controller.EndDepthTest(session); }
        }
        status = status with { Phase = outcome, Message = message };
        Publish();
        return status;
    }

    private async Task<ServoSnapshot> WaitForFeedbackAsync(ServoController.DepthTestSession session, CancellationToken token)
    {
        long started = Stopwatch.GetTimestamp();
        do
        {
            token.ThrowIfCancellationRequested();
            var feedback = controller.ReadDepthTestFeedback(session);
            if (IsFresh(feedback))
            {
                CheckFault(feedback);
                return feedback;
            }
            await Task.Delay(PollMs, token).ConfigureAwait(false);
        } while (Stopwatch.GetElapsedTime(started).TotalMilliseconds < FeedbackWaitMs);
        throw new InvalidOperationException("未收到伺服 ID 11 的新鲜位置反馈");
    }

    private async Task<bool> WaitForArrivalAsync(ServoController.DepthTestSession session, DepthTestConfig config,
        double target, Action<ServoSnapshot> reportFeedback, CancellationToken token)
    {
        long started = Stopwatch.GetTimestamp();
        long positionAt = controller.ReadDepthTestFeedback(session).PositionAtMs;
        int stable = 0;
        while (Stopwatch.GetElapsedTime(started).TotalMilliseconds < config.TimeoutMs)
        {
            token.ThrowIfCancellationRequested();
            var feedback = RequireFeedback(session);
            reportFeedback(feedback);
            if (feedback.PositionAtMs > positionAt)
            {
                positionAt = feedback.PositionAtMs;
                stable = Math.Abs(feedback.DepthMm!.Value - target) <= config.ToleranceMm ? stable + 1 : 0;
                if (stable >= config.StableSamples) return true;
            }
            await Task.Delay(PollMs, token).ConfigureAwait(false);
        }
        return false;
    }

    private async Task DwellAsync(ServoController.DepthTestSession session, int durationMs,
        Action<ServoSnapshot> reportFeedback, CancellationToken token)
    {
        long started = Stopwatch.GetTimestamp();
        double remaining;
        while ((remaining = durationMs - Stopwatch.GetElapsedTime(started).TotalMilliseconds) > 0)
        {
            token.ThrowIfCancellationRequested();
            reportFeedback(RequireFeedback(session));
            await Task.Delay(Math.Min(PollMs, (int)Math.Ceiling(remaining)), token).ConfigureAwait(false);
        }
    }

    private ServoSnapshot RequireFeedback(ServoController.DepthTestSession session)
    {
        var feedback = controller.ReadDepthTestFeedback(session);
        CheckFault(feedback);
        if (!IsFresh(feedback)) throw new InvalidOperationException("伺服 ID 11 的位置反馈中断");
        return feedback;
    }

    private static bool IsFresh(ServoSnapshot feedback) => feedback.Online && feedback.Position.HasValue
        && feedback.DepthMm is { } depth && double.IsFinite(depth)
        && Environment.TickCount64 - feedback.PositionAtMs is >= 0 and <= FreshPositionMs;

    private static void CheckFault(ServoSnapshot feedback)
    {
        if ((feedback.StatusWord & 0x0808) != 0)
            throw new InvalidOperationException($"伺服 ID 11 故障或内部限位，状态字 0x{feedback.StatusWord:X4}");
    }

    private double? ReadSensorVoltage()
    {
        try
        {
            if (readSensor?.Invoke() is { Online: true, VersionCompatible: true, LatestMv: { } voltage }
                && double.IsFinite(voltage)) return voltage;
        }
        catch { /* Optional sensor telemetry does not control the test motion. */ }
        return null;
    }
}
