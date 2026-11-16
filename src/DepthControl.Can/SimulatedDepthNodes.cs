using System.Buffers.Binary;
using DepthControl.Core;

namespace DepthControl.Can;

public sealed partial class SimulatedCanTransport
{
    // Matches the current AI1-only dingoFW: fixed direct preset, configurable channel parameters.
    private sealed class DepthNode(int baseId)
    {
        public int BaseId = baseId;
        public int SavedBaseId = baseId;
        public bool Online = true;
        public bool Dirty;
        public bool InvalidInput;
        public double? FixedInputMv;
        public uint[] Words = DefaultDepthWords();
        public uint[] SavedWords = DefaultDepthWords();
        public long StartedAt;
        public long SampleAt;
        public long StatusAt;
        public long InfoAt;
        public byte Sequence;
        public double PeriodSum;
        public int PeriodCount;
        public double PeriodMin = double.PositiveInfinity;
        public double PeriodMax = double.NegativeInfinity;
        public bool Saturated;
        public bool Overrun;
        public double TickSum;
        public int TickCount;
        public ushort LastTick = ushort.MaxValue;
        public double ResearchSum;
        public int ResearchCount;
        public bool ResearchInvalid;
        public ushort ResearchIndex;
        public readonly ushort[] ResearchPacked = new ushort[3];
        public int PackedCount;
        public ushort PackedIndex;
        public long ResearchStartedAt;
    }

    private readonly Dictionary<int, DepthNode> depthNodes = Enumerable.Range(0, 8)
        .ToDictionary(i => 0x680 + 8 * i, i => new DepthNode(0x680 + 8 * i));

    private static uint[] DefaultDepthWords() =>
        [1, 50, 0, 10, 0x3E19999A, 0x40000000, 0x42C80000, 0x40800000, 0x40400000,
         50, 0, 600, 0, 0, 100, 4800, 0x3F800000, 0];

    private static bool IsDepthBase(int baseId) => baseId == 0x6C0 ||
        baseId is >= 0x680 and <= 0x6B8 && baseId % 8 == 0;

    public void AddDepthNode(int baseId)
    {
        if (!IsDepthBase(baseId)) throw new ArgumentOutOfRangeException(nameof(baseId));
        CanFrame? boot = null;
        lock (sync)
        {
            var node = new DepthNode(baseId);
            if (!depthNodes.TryAdd(baseId, node)) throw new InvalidOperationException("模拟检测节点地址已存在。");
            if (connected) { ResetDepthRuntime(node, Environment.TickCount64); boot = DepthBoot(node); }
        }
        if (boot is not null) Emit(boot);
    }

    public bool RemoveDepthNode(int baseId) { lock (sync) return depthNodes.Remove(baseId); }

    public void SetDepthNodeOnline(int baseId, bool online)
    {
        CanFrame? boot = null;
        lock (sync)
        {
            var node = depthNodes[baseId];
            if (online && !node.Online && connected)
            {
                ResetDepthRuntime(node, Environment.TickCount64);
                boot = DepthBoot(node);
            }
            node.Online = online;
        }
        if (boot is not null) Emit(boot);
    }

    /// <summary>Use null for invalid ADC input; finite values are sensor-terminal millivolts.</summary>
    public void SetDepthNodeInput(int baseId, double? voltageMv)
    {
        if (voltageMv.HasValue && !double.IsFinite(voltageMv.Value)) throw new ArgumentOutOfRangeException(nameof(voltageMv));
        lock (sync)
        {
            depthNodes[baseId].FixedInputMv = voltageMv;
            depthNodes[baseId].InvalidInput = voltageMv is null;
        }
    }

    public void ResetDepthNodeInput(int baseId)
    {
        lock (sync) { depthNodes[baseId].FixedInputMv = null; depthNodes[baseId].InvalidInput = false; }
    }

    /// <summary>Restore the last virtual Flash record, including the saved address; research always stops.</summary>
    public void RebootDepthNode(int baseId)
    {
        CanFrame? boot = null;
        lock (sync)
        {
            var node = depthNodes[baseId];
            if (node.SavedBaseId != baseId && depthNodes.ContainsKey(node.SavedBaseId))
                throw new InvalidOperationException("模拟重启将恢复为已占用的地址。");
            depthNodes.Remove(baseId);
            node.BaseId = node.SavedBaseId;
            node.Words = (uint[])node.SavedWords.Clone();
            node.Dirty = false;
            depthNodes.Add(node.BaseId, node);
            ResetDepthRuntime(node, Environment.TickCount64);
            if (connected && node.Online) boot = DepthBoot(node);
        }
        if (boot is not null) Emit(boot);
    }

    private static CanFrame DepthBoot(DepthNode node) => new((uint)node.BaseId, [0x46, 1, 0, 0, 0, 0, 0, 0]);

    private void ResetDepthSession(long now, List<CanFrame> frames)
    {
        foreach (var node in depthNodes.Values)
        {
            ResetDepthRuntime(node, now);
            if (node.Online) frames.Add(DepthBoot(node));
        }
    }

    private static int DepthReportPeriod(DepthNode node) => (int)((node.Words[9] + 5) / 10) * 10;

    private static void ResetDepthRuntime(DepthNode node, long now)
    {
        node.StartedAt = node.SampleAt = now;
        node.StatusAt = now + DepthReportPeriod(node);
        node.InfoAt = now + 1000;
        node.Sequence = 0;
        node.TickSum = 0; node.TickCount = 0; node.LastTick = ushort.MaxValue;
        ClearDepthPeriod(node);
        node.Words[10] = 0;
        ResetDepthResearch(node, now);
    }

    private static void ClearDepthPeriod(DepthNode node)
    {
        node.PeriodSum = 0; node.PeriodCount = 0;
        node.PeriodMin = double.PositiveInfinity; node.PeriodMax = double.NegativeInfinity;
        node.Saturated = node.Overrun = false;
    }

    private static void ResetDepthResearch(DepthNode node, long now)
    {
        node.ResearchSum = 0; node.ResearchCount = 0; node.ResearchInvalid = false;
        node.ResearchIndex = 0; node.PackedCount = 0; node.ResearchStartedAt = now;
    }

    private void ProcessDepthRequest(CanFrame frame, List<CanFrame> responses)
    {
        if (!depthNodes.TryGetValue((int)frame.Id - 1, out var node) || !node.Online) return;
        var data = frame.Data;
        var index = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(1));
        var sub = data[3];
        var reply = new byte[8];
        data.AsSpan(0, 4).CopyTo(reply);
        if (data[0] == 1)
        {
            if (!ReadDepthWord(node, index, sub, out var value)) reply[0] = 5;
            BinaryPrimitives.WriteUInt32LittleEndian(reply.AsSpan(4), value);
        }
        else if (data[0] == 2)
        {
            var value = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4));
            if (!WriteDepthWord(node, index, sub, value)) return; // Invalid writes are silent, as on the board.
            ReadDepthWord(node, index, sub, out value);
            BinaryPrimitives.WriteUInt32LittleEndian(reply.AsSpan(4), value);
        }
        else if (data[0] == 30 && index == 0x0301 && sub == 8)
        {
            node.SavedBaseId = node.BaseId;
            node.SavedWords = (uint[])node.Words.Clone();
            node.SavedWords[10] = 0;
            node.Dirty = false;
            node.Overrun = true; // Saving the real board interrupts acquisition.
            reply[4] = 1;
        }
        else if (data[0] == 31) reply = [31, 0, 0, 0, 0, 5, 0, 8];
        else return;
        responses.Add(new CanFrame((uint)node.BaseId, reply));
    }

    private static bool ReadDepthWord(DepthNode node, ushort index, byte sub, out uint value)
    {
        value = 0;
        if (index == 0)
        {
            if (sub == 0) value = (uint)node.BaseId;
            else if (sub == 1) value = 1;
            else if (sub != 3) return false;
            return true;
        }
        if (index != 0x2300 || sub >= node.Words.Length) return false;
        value = node.Words[sub];
        return true;
    }

    private bool WriteDepthWord(DepthNode node, ushort index, byte sub, uint value)
    {
        if (!ReadDepthWord(node, index, sub, out var previous)) return false;
        if (index == 0)
        {
            if (sub == 0)
            {
                if (value > int.MaxValue || !IsDepthBase((int)value) ||
                    value != node.BaseId && depthNodes.ContainsKey((int)value)) return false;
                depthNodes.Remove(node.BaseId);
                node.BaseId = (int)value;
                depthNodes.Add(node.BaseId, node);
            }
            else if (previous != value) return false;
        }
        else
        {
            var scalar = BitConverter.UInt32BitsToSingle(value);
            var valid = sub switch
            {
                < 9 => value == previous,
                9 => value is >= 10 and <= 1000,
                10 => value <= 4,
                11 => value <= 3600,
                >= 12 and <= 15 => value <= 5000,
                16 => float.IsFinite(scalar) && scalar is >= 0.9f and <= 1.1f,
                17 => float.IsFinite(scalar) && scalar is >= -100 and <= 100,
                _ => false
            };
            if (!valid) return false;
            node.Words[sub] = value;
            if (sub == 10) ResetDepthResearch(node, Environment.TickCount64);
        }
        node.Dirty = true;
        return true;
    }

    private void AdvanceDepthNodes(long now, List<CanFrame> frames)
    {
        foreach (var node in depthNodes.Values.Where(n => n.Online))
        {
            if (node.Words[10] != 0 && node.Words[11] != 0 &&
                now - node.ResearchStartedAt >= node.Words[11] * 1000L)
            {
                node.Words[10] = 0;
                ResetDepthResearch(node, now);
            }
            while (node.SampleAt < now)
            {
                node.SampleAt++;
                var elapsed = node.SampleAt - node.StartedAt;
                var raw = node.FixedInputMv ?? 2200 + (node.BaseId - 0x680) / 8 * 100 + 75 * Math.Sin(elapsed * 0.002);
                var mv = Math.Max(0, raw * BitConverter.UInt32BitsToSingle(node.Words[16]) + BitConverter.UInt32BitsToSingle(node.Words[17]));
                var valid = !node.InvalidInput;
                if (valid)
                {
                    node.PeriodSum += mv; node.PeriodCount++;
                    node.PeriodMin = Math.Min(node.PeriodMin, mv); node.PeriodMax = Math.Max(node.PeriodMax, mv);
                    node.TickSum += mv; node.TickCount++;
                    node.Saturated |= raw >= 4840;
                }
                else node.Overrun = true;
                if (elapsed % 10 == 0)
                {
                    node.LastTick = node.TickCount == 10 ? EncodeDepthVoltage(node.TickSum / 10) : ushort.MaxValue;
                    node.TickSum = 0; node.TickCount = 0;
                }
                AdvanceDepthResearch(node, mv, valid, frames);
                if (node.SampleAt >= node.StatusAt)
                {
                    frames.Add(DepthStatus(node));
                    node.StatusAt += DepthReportPeriod(node);
                }
            }
            if (now >= node.InfoAt)
            {
                byte[] info = [0x10, 1, 0, 0, 0xE4, 0x0C, 35, 0];
                BinaryPrimitives.WriteUInt16LittleEndian(info.AsSpan(2), unchecked((ushort)((now - node.StartedAt) / 1000)));
                frames.Add(new CanFrame((uint)(node.BaseId + 3), info));
                node.InfoAt = now + 1000;
            }
        }
    }

    private static ushort EncodeDepthVoltage(double mv) => (ushort)Math.Clamp(Math.Floor(mv * 10 + 0.5), 0, 65534);

    private static CanFrame DepthStatus(DepthNode node)
    {
        var mean = node.PeriodCount > 0 ? node.PeriodSum / node.PeriodCount : double.NaN;
        byte flags = 0;
        if (double.IsFinite(mean) && (mean < node.Words[14] || mean > node.Words[15])) flags |= 1;
        if (node.Saturated) flags |= 2;
        if (node.LastTick != ushort.MaxValue)
        {
            if (node.Words[12] > 0 && node.LastTick / 10d <= node.Words[12]) flags |= 4;
            if (node.Words[13] > 0 && node.LastTick / 10d >= node.Words[13]) flags |= 8;
        }
        if (node.Words[10] > 0) flags |= 32;
        if (node.Dirty) flags |= 64;
        if (node.Overrun) flags |= 128;
        byte[] data = [0, 0, 0, 0, 0, 0xD1, flags, node.Sequence++];
        BinaryPrimitives.WriteUInt16LittleEndian(data, node.LastTick);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(2), double.IsFinite(mean) ? EncodeDepthVoltage(mean) : ushort.MaxValue);
        if (node.PeriodCount > 0) data[4] = (byte)Math.Clamp(Math.Floor((node.PeriodMax - node.PeriodMin) / 2 + 0.5), 0, 255);
        ClearDepthPeriod(node);
        return new CanFrame((uint)(node.BaseId + 2), data);
    }

    private static void AdvanceDepthResearch(DepthNode node, double mv, bool valid, List<CanFrame> frames)
    {
        if (node.Words[10] == 0) return;
        var divisor = node.Words[10] switch { 1 => 1, 2 => 2, 3 => 4, _ => 10 };
        node.ResearchSum += mv; node.ResearchCount++; node.ResearchInvalid |= !valid;
        if (node.ResearchCount < divisor) return;
        if (node.ResearchInvalid) node.PackedCount = 0;
        else
        {
            if (node.PackedCount == 0) node.PackedIndex = node.ResearchIndex;
            node.ResearchPacked[node.PackedCount++] = EncodeDepthVoltage(node.ResearchSum / divisor);
            if (node.PackedCount == 3)
            {
                var data = new byte[8];
                BinaryPrimitives.WriteUInt16LittleEndian(data, node.PackedIndex);
                for (var i = 0; i < 3; i++) BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(2 + i * 2), node.ResearchPacked[i]);
                frames.Add(new CanFrame((uint)(node.BaseId + 4), data));
                node.PackedCount = 0;
            }
        }
        node.ResearchIndex++;
        node.ResearchSum = 0; node.ResearchCount = 0; node.ResearchInvalid = false;
    }
}
