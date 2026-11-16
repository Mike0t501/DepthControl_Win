using DepthControl.Core;

namespace DepthControl.Can;

/// <summary>GCAN classic USBCAN-II C/C+ x64 adapter. Every SDK call is serialized.</summary>
public sealed class GcanTransport : ICanTransport, ICanTrafficSource
{
    private const uint DeviceType = 4;
    private static readonly SemaphoreSlim ApiGate = new(1, 1);
    private readonly SemaphoreSlim lifecycleGate = new(1, 1);
    private CancellationTokenSource? receiveCancellation;
    private Task? receiveTask;
    private CanConnectionOptions options = new();
    private bool deviceOpened;
    private volatile bool connected;
    private bool trafficSessionOpened;
    public bool IsConnected => connected;
    public string BoardDescription { get; private set; } = "未连接";
    public event Action<CanFrame>? FrameReceived;
    public event Action<string>? Faulted;
    public event Action<CanTrafficEntry>? TrafficObserved;

    public async Task ConnectAsync(CanConnectionOptions connectionOptions, CancellationToken cancellationToken = default)
    {
        try { await ConnectCoreAsync(connectionOptions, cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            CanTraffic.Publish(TrafficObserved, CanTrafficKind.Fault, "GCAN", connectionOptions ?? options,
                message: "连接失败：" + ex.Message);
            throw;
        }
    }

    private async Task ConnectCoreAsync(CanConnectionOptions connectionOptions, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connectionOptions);
        if (connectionOptions.Channel > 1) throw new ArgumentOutOfRangeException(nameof(connectionOptions), "CAN 通道必须为 0 或 1。");
        var timing = BitTiming(connectionOptions.Bitrate);
        GcanNativeAbi.Validate();
        await lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (deviceOpened) throw new InvalidOperationException("请先断开当前 CAN 设备。");
            options = connectionOptions;
            await ApiGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (GcanNative.OpenDevice(DeviceType, options.DeviceIndex, 0) != 1)
                    throw new IOException("打开 GCAN 设备失败。请检查驱动、设备索引，或关闭占用设备的 GCANTools。");
                deviceOpened = true;
                if (GcanNative.ReadBoardInfo(DeviceType, options.DeviceIndex, out var info) != 1)
                    throw new IOException("读取 GCAN 板卡信息失败。");
                if (info.Channels <= options.Channel) throw new IOException("所选 CAN 通道不在设备通道范围内。");
                BoardDescription = info.Description();
                var config = new GcanNative.InitConfig
                {
                    AccMask = uint.MaxValue, Timing0 = timing.Timing0, Timing1 = timing.Timing1,
                    Mode = options.ListenOnly ? (byte)1 : (byte)0
                };
                if (GcanNative.InitCAN(DeviceType, options.DeviceIndex, options.Channel, ref config) != 1)
                    throw new IOException("初始化 GCAN 通道失败。");
                if (GcanNative.StartCAN(DeviceType, options.DeviceIndex, options.Channel) != 1)
                    throw new IOException("启动 GCAN 通道失败。");
                // Required by the vendor: no Transmit within 10ms of StartCAN.
                await Task.Delay(10, cancellationToken).ConfigureAwait(false);
                connected = true;
            }
            catch
            {
                if (deviceOpened) GcanNative.CloseDevice(DeviceType, options.DeviceIndex);
                deviceOpened = false;
                connected = false;
                BoardDescription = "未连接";
                throw;
            }
            finally { ApiGate.Release(); }
            trafficSessionOpened = true;
            Observe(CanTrafficKind.Connected);
            receiveCancellation = new CancellationTokenSource();
            receiveTask = ReceiveLoopAsync(receiveCancellation.Token);
        }
        finally { lifecycleGate.Release(); }
    }

    public async Task SendAsync(CanFrame frame, CancellationToken cancellationToken = default)
    {
        try { await SendCoreAsync(frame, cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Observe(CanTrafficKind.TxFailed, frame?.Data is null ? null : frame, ex.Message);
            throw;
        }
    }

    private async Task SendCoreAsync(CanFrame frame, CancellationToken cancellationToken)
    {
        ValidateFrame(frame);
        await ApiGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        string? failure = null;
        try
        {
            if (!connected) throw new IOException("CAN 设备未连接。");
            if (options.ListenOnly) throw new InvalidOperationException("只听模式禁止发送报文。");
            if (TransmitFrame(frame) != 1)
            {
                failure = ErrorText("CAN 报文发送失败");
                connected = false;
                receiveCancellation?.Cancel();
            }
            else Observe(CanTrafficKind.Tx, frame);
        }
        finally { ApiGate.Release(); }
        if (failure is not null)
        {
            Observe(CanTrafficKind.Fault, message: failure);
            Faulted?.Invoke(failure);
            throw new IOException(failure);
        }
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        await lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            connected = false;
            receiveCancellation?.Cancel();
            if (receiveTask is not null)
            {
                try { await receiveTask.ConfigureAwait(false); }
                catch (OperationCanceledException) { }
            }
            await ApiGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                if (deviceOpened)
                {
                    try { GcanNative.ResetCAN(DeviceType, options.DeviceIndex, options.Channel); }
                    finally { GcanNative.CloseDevice(DeviceType, options.DeviceIndex); deviceOpened = false; }
                }
                BoardDescription = "未连接";
            }
            finally { ApiGate.Release(); }
            receiveCancellation?.Dispose();
            receiveCancellation = null;
            receiveTask = null;
            if (trafficSessionOpened)
            {
                trafficSessionOpened = false;
                Observe(CanTrafficKind.Disconnected);
            }
        }
        finally { lifecycleGate.Release(); }
    }

    private async Task ReceiveLoopAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested && connected)
            {
                CanFrame[] frames;
                await ApiGate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    if (!connected) return;
                    frames = ReceiveBatch();
                }
                finally { ApiGate.Release(); }
                foreach (var frame in frames)
                {
                    if (!connected || token.IsCancellationRequested) return;
                    FrameReceived?.Invoke(frame);
                }
                await Task.Delay(frames.Length == 256 ? 1 : 10, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            connected = false;
            var failure = $"GCAN 接收中断：{ex.Message}";
            Observe(CanTrafficKind.Fault, message: failure);
            Faulted?.Invoke(failure);
        }
    }

    private unsafe CanFrame[] ReceiveBatch()
    {
        GcanNative.CanObject* buffer = stackalloc GcanNative.CanObject[256];
        var count = GcanNative.Receive(DeviceType, options.DeviceIndex, options.Channel, buffer, 256, 0);
        if (count == uint.MaxValue || count > 256) throw new IOException(ErrorText("GCAN 接收失败"));
        var frames = new CanFrame[count];
        for (var i = 0; i < count; i++)
        {
            var native = buffer[i];
            if (native.DataLen > 8) throw new IOException("GCAN 返回了无效的 CAN 数据长度。");
            var data = new byte[native.DataLen];
            for (var j = 0; j < data.Length; j++) data[j] = native.Data[j];
            frames[i] = new CanFrame(native.Id, data, Environment.TickCount64,
                native.ExternFlag != 0, native.RemoteFlag != 0);
            CanTraffic.Publish(TrafficObserved, CanTrafficKind.Rx, "GCAN", options, frames[i],
                native.TimeStamp, native.TimeFlag);
        }
        return frames;
    }

    private unsafe uint TransmitFrame(CanFrame frame)
    {
        var native = new GcanNative.CanObject
        {
            Id = frame.Id, DataLen = (byte)frame.Data.Length,
            ExternFlag = frame.Extended ? (byte)1 : (byte)0,
            RemoteFlag = frame.Remote ? (byte)1 : (byte)0
        };
        for (var i = 0; i < frame.Data.Length; i++) native.Data[i] = frame.Data[i];
        return GcanNative.Transmit(DeviceType, options.DeviceIndex, options.Channel, &native, 1);
    }

    private string ErrorText(string prefix) =>
        GcanNative.ReadErrInfo(DeviceType, options.DeviceIndex, options.Channel, out var error) == 1
            ? $"{prefix}，设备错误码 0x{error.ErrorCode:X8}。请检查 USB、接线和波特率。"
            : $"{prefix}，无法读取错误码。请检查设备是否已拔出。";

    public static (byte Timing0, byte Timing1) BitTiming(int bitrate) => bitrate switch
    {
        5_000 => (0xBF, 0xFF), 10_000 => (0x31, 0x1C), 20_000 => (0x18, 0x1C),
        40_000 => (0x87, 0xFF), 50_000 => (0x09, 0x1C), 80_000 => (0x83, 0xFF),
        100_000 => (0x04, 0x1C), 125_000 => (0x03, 0x1C), 200_000 => (0x81, 0xFA),
        250_000 => (0x01, 0x1C), 400_000 => (0x80, 0xFA), 500_000 => (0x00, 0x1C),
        800_000 => (0x00, 0x16), 1_000_000 => (0x00, 0x14),
        _ => throw new ArgumentOutOfRangeException(nameof(bitrate), "不支持的 CAN 波特率。")
    };

    internal static void ValidateFrame(CanFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentNullException.ThrowIfNull(frame.Data);
        if (frame.Data.Length > 8 || frame.Id > (frame.Extended ? 0x1FFFFFFFu : 0x7FFu))
            throw new ArgumentOutOfRangeException(nameof(frame), "无效的 CAN 2.0 帧。");
    }

    private void Observe(CanTrafficKind kind, CanFrame? frame = null, string message = "") =>
        CanTraffic.Publish(TrafficObserved, kind, "GCAN", options, frame, message: message);

    public async ValueTask DisposeAsync() => await DisconnectAsync().ConfigureAwait(false);
}
