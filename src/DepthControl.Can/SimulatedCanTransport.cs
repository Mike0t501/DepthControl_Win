using System.Buffers.Binary;
using System.Collections.Concurrent;
using DepthControl.Core;

namespace DepthControl.Can;

/// <summary>Offline servo and voltage-node bench. Never opens a native adapter or emits physical CAN traffic.</summary>
public sealed partial class SimulatedCanTransport : ICanTransport, ICanTrafficSource
{
    private sealed class Node(int id)
    {
        public readonly int Id = id;
        public bool Online = true;
        public bool Fault;
        public byte Nmt = 127;
        public int Mode = 1;
        public ushort Control;
        public bool DriveEnabled;
        public ushort Status = 0x0040;
        public double Position;
        public int TargetPosition;
        public int TargetVelocity;
        public double Velocity;
        public int ProfileVelocity = 500;
        public int Acceleration = 10_000;
        public bool PositionActive;
        public int HeartbeatMs = 500;
        public int[] PdoPeriods = [100, 0, 100, 0];
        public long HeartbeatAt;
        public long[] PdoAt = new long[4];
    }

    private readonly object sync = new();
    private readonly Dictionary<int, Node> nodes = Enumerable.Range(11, 8).ToDictionary(i => i, i => new Node(i));
    private CancellationTokenSource? cancellation;
    private Task? worker;
    private volatile bool connected;
    private bool listenOnly;
    private CanConnectionOptions connectionOptions = new();
    private bool trafficSessionOpened;
    public bool IsConnected => connected;
    public bool IsSimulation => true;
    public string BoardDescription => "离线模拟 · 8 路播深伺服与电压监测";
    public double SimulationSpeedFactor { get; set; } = 1;
    public ConcurrentQueue<CanFrame> SentFrames { get; } = new();
    public event Action<CanFrame>? FrameReceived;
    public event Action<string>? Faulted;
    public event Action<CanTrafficEntry>? TrafficObserved;

    public async Task ConnectAsync(CanConnectionOptions options, CancellationToken cancellationToken = default)
    {
        try { await ConnectCoreAsync(options, cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            CanTraffic.Publish(TrafficObserved, CanTrafficKind.Fault, "Simulation", options ?? connectionOptions,
                message: "连接失败：" + ex.Message);
            throw;
        }
    }

    private async Task ConnectCoreAsync(CanConnectionOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        cancellationToken.ThrowIfCancellationRequested();
        if (connected) throw new InvalidOperationException("模拟设备已连接。");
        await DisconnectAsync(cancellationToken).ConfigureAwait(false);
        var startupFrames = new List<CanFrame>();
        lock (sync)
        {
            connectionOptions = options;
            listenOnly = options.ListenOnly;
            foreach (var node in nodes.Values)
            {
                node.Control = 0;
                node.DriveEnabled = false;
                node.Status = node.Fault ? (ushort)0x0008 : (ushort)0x0040;
                node.Nmt = 127;
                node.Velocity = 0;
                node.TargetVelocity = 0;
                node.PositionActive = false;
                node.HeartbeatAt = 0;
                Array.Clear(node.PdoAt);
            }
            ResetDepthSession(Environment.TickCount64, startupFrames);
            connected = true;
            trafficSessionOpened = true;
            Observe(CanTrafficKind.Connected);
            cancellation = new CancellationTokenSource();
            worker = RunAsync(cancellation.Token);
        }
        foreach (var frame in startupFrames) Emit(frame);
    }

    public Task SendAsync(CanFrame frame, CancellationToken cancellationToken = default)
    {
        var accepted = false;
        try { return SendCore(frame, cancellationToken, ref accepted); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            if (!accepted) Observe(CanTrafficKind.TxFailed, frame?.Data is null ? null : frame, ex.Message);
            throw;
        }
    }

    private Task SendCore(CanFrame frame, CancellationToken cancellationToken, ref bool accepted)
    {
        cancellationToken.ThrowIfCancellationRequested();
        GcanTransport.ValidateFrame(frame);
        var responses = new List<CanFrame>();
        lock (sync)
        {
            if (!connected) throw new IOException("模拟 CAN 设备未连接。");
            if (listenOnly) throw new InvalidOperationException("只听模式禁止发送报文。");
            SentFrames.Enqueue(frame with { Data = (byte[])frame.Data.Clone(), TimestampMs = Environment.TickCount64 });
            accepted = true;
            Observe(CanTrafficKind.Tx, frame);
            if (frame.Extended || frame.Remote) return Task.CompletedTask;
            if (frame.Id == 0 && frame.Data.Length >= 2)
            {
                foreach (var node in nodes.Values.Where(n => n.Online && (frame.Data[1] == 0 || n.Id == frame.Data[1])))
                {
                    node.Nmt = frame.Data[0] switch { 1 => (byte)5, 2 => (byte)4, 128 => (byte)127, _ => node.Nmt };
                    if (frame.Data[0] is 129 or 130)
                    {
                        node.Nmt = 127;
                        node.Control = 0;
                        node.DriveEnabled = false;
                        node.Status = 0x40;
                        node.PositionActive = false;
                        node.TargetVelocity = 0;
                        node.Velocity = 0;
                        responses.Add(new CanFrame((uint)(0x700 + node.Id), [0]));
                    }
                }
            }
            else if (frame.Id is >= 0x60B and <= 0x612 && frame.Data.Length == 8)
            {
                var node = nodes[(int)frame.Id - 0x600];
                if (node.Online && node.Nmt != 4) ProcessSdo(node, frame.Data, responses);
            }
            else if (frame.Data.Length == 8) ProcessDepthRequest(frame, responses);
        }
        foreach (var response in responses) Emit(response);
        return Task.CompletedTask;
    }

    private static void ProcessSdo(Node node, byte[] data, List<CanFrame> output)
    {
        var index = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(1, 2));
        var sub = data[3];
        // The field servo silently ignores 6084 rather than returning an SDO abort.
        if (index == 0x6084) return;
        var response = new byte[8];
        response[1] = data[1]; response[2] = data[2]; response[3] = sub;
        if (data[0] == 0x40)
        {
            var (value, size) = ReadObject(node, index, sub);
            if (size == 0) { response[0] = 0x80; BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(4), 0x06020000); }
            else
            {
                response[0] = size switch { 1 => (byte)0x4F, 2 => (byte)0x4B, _ => (byte)0x43 };
                BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(4), unchecked((uint)value));
            }
        }
        else if (data[0] is 0x2F or 0x2B or 0x27 or 0x23)
        {
            var value = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(4));
            var size = 4 - ((data[0] >> 2) & 3);
            if (size < 4) value &= (1 << (size * 8)) - 1;
            if (!WriteObject(node, index, sub, value))
            {
                response[0] = 0x80;
                BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(4), 0x06020000);
            }
            else response[0] = 0x60;
        }
        else
        {
            response[0] = 0x80;
            BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(4), 0x05040001);
        }
        output.Add(new CanFrame((uint)(0x580 + node.Id), response));
    }

    private static (int Value, int Size) ReadObject(Node node, ushort index, byte sub) => (index, sub) switch
    {
        (0x6040, 0) => (node.Control, 2), (0x6041, 0) => (node.Status, 2),
        (0x6060 or 0x6061, 0) => (node.Mode, 1), (0x6064, 0) => ((int)node.Position, 4),
        (0x606C, 0) => (unchecked((ushort)(short)Math.Clamp(node.Velocity * 10, short.MinValue, short.MaxValue)), 2),
        (0x607A, 0) => (node.TargetPosition, 4), (0x60FF, 0) => (node.TargetVelocity, 4),
        (0x6081, 0) => (node.ProfileVelocity, 4), (0x6083, 0) => (node.Acceleration, 4),
        (0x1017, 0) => (node.HeartbeatMs, 2), (0x1000, 0) => (0x00020192, 4),
        (>= 0x1800 and <= 0x1803, 5) => (node.PdoPeriods[index - 0x1800], 2),
        (>= 0x1800 and <= 0x1803, 2) => (255, 1),
        (>= 0x1800 and <= 0x1803, 1) => (0x180 + (index - 0x1800) * 0x100 + node.Id, 4),
        _ => (0, 0)
    };

    private static bool WriteObject(Node node, ushort index, byte sub, int value)
    {
        if (sub != 0 && !(index is >= 0x1800 and <= 0x1803 && sub == 5)) return false;
        switch (index)
        {
            case 0x6040:
                var previous = node.Control;
                node.Control = (ushort)value;
                if ((value & 0x80) != 0) node.Fault = false;
                if (node.Fault) { node.Status = 8; break; }
                node.Status = (value & 0xF) switch { 6 => 0x0434, 7 or 15 => 0x0437, 11 => 0x0417, _ => 0x0040 };
                // Node12 field evidence: 000B/0006/0007 are acknowledged but do not revoke
                // the already-enabled drive or cancel its old target. Halt (bit8) brakes it;
                // clearing Halt can resume the target until zero speed/mode are confirmed.
                if ((value & 0xF) == 15) node.DriveEnabled = true;
                if (node.DriveEnabled && node.Mode == 1 && (value & 0x10) != 0 && (previous & 0x10) == 0)
                {
                    node.PositionActive = true;
                    node.Status = (ushort)(node.Status & ~0x0400);
                }
                break;
            case 0x6060: node.Mode = unchecked((sbyte)value); node.PositionActive = false; break;
            case 0x607A: node.TargetPosition = value; break;
            case 0x60FF: node.TargetVelocity = value; break;
            case 0x6081: node.ProfileVelocity = Math.Clamp(value, 1, 100_000); break;
            case 0x6083: node.Acceleration = Math.Clamp(value, 1, 1_000_000); break;
            case 0x1017: node.HeartbeatMs = Math.Clamp(value, 0, ushort.MaxValue); break;
            case >= 0x1800 and <= 0x1803: node.PdoPeriods[index - 0x1800] = Math.Clamp(value, 0, ushort.MaxValue); break;
            default: return false;
        }
        return true;
    }

    private async Task RunAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(10));
        var previous = Environment.TickCount64;
        try
        {
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                var frames = new List<CanFrame>();
                lock (sync)
                {
                    if (!connected) return;
                    var now = Environment.TickCount64;
                    var dt = Math.Min((now - previous) / 1000d, 0.2) * Math.Clamp(SimulationSpeedFactor, 0.01, 100);
                    previous = now;
                    foreach (var node in nodes.Values.Where(n => n.Online))
                    {
                        AdvanceMotion(node, dt);
                        if (node.HeartbeatMs > 0 && now - node.HeartbeatAt >= node.HeartbeatMs)
                        {
                            node.HeartbeatAt = now;
                            frames.Add(new CanFrame((uint)(0x700 + node.Id), [node.Nmt]));
                        }
                        if (node.Nmt != 5) continue;
                        for (var pdo = 0; pdo < 4; pdo++)
                        {
                            if (node.PdoPeriods[pdo] <= 0 || now - node.PdoAt[pdo] < node.PdoPeriods[pdo]) continue;
                            node.PdoAt[pdo] = now;
                            var payload = new byte[pdo == 2 ? 8 : 6];
                            BinaryPrimitives.WriteInt32LittleEndian(payload, (int)node.Position);
                            // Field TPDO3 uses whole RPM, unlike the I16 SDO 606Ch value in 0.1 RPM.
                            if (pdo == 2) BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(4), (int)node.Velocity);
                            else BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(4), node.Status);
                            frames.Add(new CanFrame((uint)(0x180 + pdo * 0x100 + node.Id), payload));
                        }
                    }
                    AdvanceDepthNodes(now, frames);
                }
                foreach (var frame in frames) { if (!connected) return; Emit(frame); }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            connected = false;
            var failure = "模拟 CAN 接收中断：" + ex.Message;
            Observe(CanTrafficKind.Fault, message: failure);
            Faulted?.Invoke(failure);
        }
    }

    private static void AdvanceMotion(Node node, double dt)
    {
        const double pulsesPerRevolution = 10_000;
        var desired = 0d;
        if (!node.Fault && node.DriveEnabled && (node.Control & 0x0100) == 0 && node.Nmt == 5)
        {
            if (node.Mode == 3) desired = node.TargetVelocity;
            else if (node.Mode == 1 && node.PositionActive)
                desired = Math.Sign(node.TargetPosition - node.Position) * node.ProfileVelocity;
        }
        var delta = node.Acceleration * dt;
        node.Velocity += Math.Clamp(desired - node.Velocity, -delta, delta);
        var step = node.Velocity * pulsesPerRevolution / 60 * dt;
        if (node.Mode == 1 && node.PositionActive && Math.Abs(node.TargetPosition - node.Position) <= Math.Abs(step))
        {
            node.Position = node.TargetPosition;
            node.PositionActive = false;
            node.Velocity = 0;
            node.Status |= 0x0400;
        }
        else node.Position = Math.Clamp(node.Position + step, int.MinValue, int.MaxValue);
    }

    private void Emit(CanFrame frame)
    {
        var received = frame with { TimestampMs = Environment.TickCount64 };
        Observe(CanTrafficKind.Rx, received);
        FrameReceived?.Invoke(received);
    }

    private void Observe(CanTrafficKind kind, CanFrame? frame = null, string message = "") =>
        CanTraffic.Publish(TrafficObserved, kind, "Simulation", connectionOptions, frame, message: message);

    public int ReadNodePosition(int nodeId) { lock (sync) return (int)nodes[nodeId].Position; }
    public void SetNodeOnline(int nodeId, bool online) { lock (sync) nodes[nodeId].Online = online; }
    public void SetNodeFault(int nodeId, bool fault)
    {
        lock (sync)
        {
            var node = nodes[nodeId]; node.Fault = fault;
            if (fault) { node.Status = 8; node.DriveEnabled = false; node.PositionActive = false; node.TargetVelocity = 0; }
            else node.Status = 0x40;
        }
    }
    public void InjectDisconnect(string reason = "模拟 USB-CAN 拔出")
    {
        connected = false;
        cancellation?.Cancel();
        Observe(CanTrafficKind.Fault, message: reason);
        Faulted?.Invoke(reason);
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        connected = false;
        cancellation?.Cancel();
        if (worker is not null)
        {
            try { await worker.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
        lock (sync)
        {
            cancellation?.Dispose(); cancellation = null; worker = null;
            foreach (var node in nodes.Values) { node.Control = 0; node.DriveEnabled = false; node.Velocity = 0; node.TargetVelocity = 0; node.PositionActive = false; }
            if (trafficSessionOpened)
            {
                trafficSessionOpened = false;
                Observe(CanTrafficKind.Disconnected);
            }
        }
    }
    public async ValueTask DisposeAsync() => await DisconnectAsync().ConfigureAwait(false);
}
