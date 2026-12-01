namespace DepthControl.Core;

/// <summary>Independent, session-scoped voltage monitoring on the existing CAN connection.</summary>
public sealed class DepthNodeService : IDisposable
{
    private readonly ICanTransport _transport;
    private readonly Func<long> _nowMs;
    private readonly object _sync = new();
    private readonly SemaphoreSlim _operations = new(1);
    private readonly Dictionary<int, NodeState> _nodes = [];
    private CancellationTokenSource _session = new();
    private Pending? _pending;
    private bool _active;
    private bool _disposed;

    private sealed class NodeState(int baseId)
    {
        public DepthNodeSnapshot Snapshot = new(baseId);
        public bool HasStatus;
        public bool HasActivity;
        public bool BreakBefore = true;
        public long LastInfoMs;
        public long InfoRevision;
        // Kept independently of the display snapshot: stale STATUS cannot prove that a stream stopped.
        public bool ResearchMayBeActive;
        public Queue<DepthVoltageSample> Samples = new();
        public Queue<long> ResearchFrames = new();
    }
    private sealed record Pending(int BaseId, byte Command, ushort Index, byte SubIndex,
        TaskCompletionSource<DepthNodeProtocol.Reply> Completion);

    public DepthNodeService(ICanTransport transport, Func<long>? nowMs = null)
    {
        _transport = transport;
        _nowMs = nowMs ?? (() => Environment.TickCount64);
        ResetNodes();
        _transport.FrameReceived += OnFrame;
        _transport.Faulted += OnFault;
    }

    public event Action<CanLogEntry>? Log;
    public bool IsActive { get { lock (_sync) return _active && _transport.IsConnected; } }
    public IReadOnlyList<DepthNodeSnapshot> Snapshots
    {
        get
        {
            lock (_sync)
                return _nodes.OrderBy(n => n.Key).Select(n => Refresh(n.Value)).ToArray();
        }
    }

    /// <summary>The caller owns connection lifecycle; a non-500K session never transmits node requests.</summary>
    public void StartSession(int bitrate = 500_000)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            StopSessionLocked();
            _session.Dispose();
            _session = new CancellationTokenSource();
            ResetNodes();
            _active = bitrate == 500_000;
        }
    }
    public void StopSession()
    {
        lock (_sync) StopSessionLocked();
    }
    public IReadOnlyList<DepthVoltageSample> GetRecentSamples(int baseId)
    {
        lock (_sync)
        {
            var node = Node(baseId);
            TrimSamples(node, _nowMs());
            return node.Samples.ToArray();
        }
    }

    public async Task<DepthNodeParameterSet> ReadParametersAsync(int baseId, CancellationToken cancellationToken = default)
    {
        using var session = LinkSession(cancellationToken);
        await _operations.WaitAsync(session.Token).ConfigureAwait(false);
        try
        {
            var channel = new Dictionary<byte, uint>();
            var device = new Dictionary<byte, uint>();
            var errors = new List<string>();
            var version = "--";
            for (byte sub = 0; sub < 18; sub++)
                try { channel[sub] = await ReadAsync(baseId, DepthNodeProtocol.ChannelIndex, sub, session.Token).ConfigureAwait(false); }
                catch (Exception e) when (e is not OperationCanceledException) { errors.Add($"0x2300:{sub} {e.Message}"); }
            foreach (byte sub in new byte[] { 0, 1, 3 })
                try { device[sub] = await ReadAsync(baseId, 0, sub, session.Token).ConfigureAwait(false); }
                catch (Exception e) when (e is not OperationCanceledException) { errors.Add($"0x0000:{sub} {e.Message}"); }
            try
            {
                var reply = await ExchangeAsync(DepthNodeProtocol.Version(baseId), baseId, session.Token).ConfigureAwait(false);
                version = DepthNodeProtocol.ParseVersion(reply.Value);
            }
            catch (Exception e) when (e is not OperationCanceledException) { errors.Add($"核心版本 {e.Message}"); }
            session.Token.ThrowIfCancellationRequested();
            lock (_sync)
            {
                session.Token.ThrowIfCancellationRequested();
                var node = Node(baseId);
                node.Snapshot = node.Snapshot with
                {
                    ReportPeriodMs = channel.TryGetValue(9, out var period) && period is >= 10 and <= 1000
                        ? DepthNodeProtocol.ActualReportPeriod(period) : null,
                    ConfigError = errors.Count == 0 ? null : string.Join("；", errors)
                };
            }
            if (errors.Count != 0) Emit("CFG", (uint)baseId, [], string.Join("；", errors));
            return new DepthNodeParameterSet(channel, device, version, errors);
        }
        finally { _operations.Release(); }
    }

    /// <summary>Current firmware exposes direct acquisition; only operational voltage settings are writable.</summary>
    public async Task WriteParametersAsync(int baseId, IReadOnlyDictionary<byte, uint> changes,
        CancellationToken cancellationToken = default)
    {
        foreach (var (sub, value) in changes) DepthNodeProtocol.ValidateChannelWrite(sub, value);
        using var session = LinkSession(cancellationToken);
        await _operations.WaitAsync(session.Token).ConfigureAwait(false);
        try
        {
            EnsureWritable(baseId);
            foreach (var (sub, value) in changes.OrderBy(p => p.Key))
            {
                if (sub == 11) InvalidateResearchValue(baseId, sub, session.Token);
                await WriteVerifiedAsync(baseId, DepthNodeProtocol.ChannelIndex, sub, value, baseId, session.Token).ConfigureAwait(false);
                if (sub == 9)
                    lock (_sync)
                    {
                        session.Token.ThrowIfCancellationRequested();
                        Node(baseId).Snapshot = Node(baseId).Snapshot with
                        { ReportPeriodMs = DepthNodeProtocol.ActualReportPeriod(value) };
                    }
            }
            SetConfigError(baseId, null, session.Token);
        }
        catch (Exception e) when (e is not OperationCanceledException && !session.IsCancellationRequested)
        {
            var recovery = changes.ContainsKey(11) ? await RefreshResearchAfterFailureAsync(baseId, session.Token).ConfigureAwait(false) : null;
            SetConfigError(baseId, e.Message + recovery, session.Token);
            throw;
        }
        finally { _operations.Release(); }
    }

    /// <summary>Checks other online nodes before writing the timeout and then restarting the selected research stream.</summary>
    public async Task<DepthResearchStartResult> StartResearchAsync(int baseId, byte rate, uint timeoutSeconds,
        CancellationToken cancellationToken = default)
    {
        if (rate is < 1 or > 4) throw new ArgumentOutOfRangeException(nameof(rate), "研究档位必须为 1–4");
        DepthNodeProtocol.ValidateChannelWrite(11, timeoutSeconds);
        using var session = LinkSession(cancellationToken);
        await _operations.WaitAsync(session.Token).ConfigureAwait(false);
        try
        {
            EnsureWritable(baseId);
            var targetRate = await ReadAsync(baseId, DepthNodeProtocol.ChannelIndex, 10, session.Token).ConfigureAwait(false);
            if (targetRate > 4) throw new InvalidOperationException($"节点 0x{baseId:X3} 返回不支持的研究档位 {targetRate}");
            await ReadAsync(baseId, DepthNodeProtocol.ChannelIndex, 11, session.Token).ConfigureAwait(false);
            int[] otherNodes;
            lock (_sync)
                otherNodes = _nodes.Values.Where(node => node.Snapshot.BaseId != baseId && (node.ResearchMayBeActive || Refresh(node).Online ||
                    node.Snapshot.ResearchFrameCount > 0 && _nowMs() - node.Snapshot.LastResearchMs < 1000))
                    .Select(node => node.Snapshot.BaseId).ToArray();
            foreach (var otherBase in otherNodes)
            {
                uint otherRate;
                try { otherRate = await ReadAsync(otherBase, DepthNodeProtocol.ChannelIndex, 10, session.Token).ConfigureAwait(false); }
                catch (Exception error) when (error is not OperationCanceledException)
                { throw new InvalidOperationException($"无法确认节点 0x{otherBase:X3} 的研究状态，尚未下发研究设置", error); }
                if (otherRate != 0)
                    throw new InvalidOperationException($"节点 0x{otherBase:X3} 的研究档位为 {otherRate}，请先关闭该节点研究流");
            }

            EnsureWritable(baseId);
            InvalidateResearchValue(baseId, 11, session.Token);
            await WriteVerifiedAsync(baseId, DepthNodeProtocol.ChannelIndex, 11, timeoutSeconds, baseId, session.Token).ConfigureAwait(false);
            EnsureWritable(baseId);
            InvalidateResearchValue(baseId, 10, session.Token);
            lock (_sync)
            {
                session.Token.ThrowIfCancellationRequested();
                Node(baseId).ResearchMayBeActive = true;
            }
            var acknowledged = await WriteVerifiedAsync(baseId, DepthNodeProtocol.ChannelIndex, 10, rate, baseId, session.Token).ConfigureAwait(false);
            SetConfigError(baseId, acknowledged ? null : "研究档位已回读；写入应答超时，重新计时未确认。", session.Token);
            return new DepthResearchStartResult(rate, timeoutSeconds, acknowledged);
        }
        catch (Exception error) when (error is not OperationCanceledException && !session.IsCancellationRequested)
        {
            var recovery = await RefreshResearchAfterFailureAsync(baseId, session.Token).ConfigureAwait(false);
            SetConfigError(baseId, error.Message + recovery, session.Token);
            throw;
        }
        finally { _operations.Release(); }
    }

    /// <summary>Can stop a node even after an incomplete parameter read; no Flash write or automatic retry is performed.</summary>
    public async Task StopResearchAsync(int baseId, CancellationToken cancellationToken = default)
    {
        using var session = LinkSession(cancellationToken);
        await _operations.WaitAsync(session.Token).ConfigureAwait(false);
        try
        {
            EnsureWritable(baseId);
            InvalidateResearchValue(baseId, 10, session.Token);
            await WriteVerifiedAsync(baseId, DepthNodeProtocol.ChannelIndex, 10, 0, baseId, session.Token).ConfigureAwait(false);
            SetConfigError(baseId, null, session.Token);
        }
        catch (Exception error) when (error is not OperationCanceledException && !session.IsCancellationRequested)
        {
            var recovery = await RefreshResearchAfterFailureAsync(baseId, session.Token).ConfigureAwait(false);
            SetConfigError(baseId, error.Message + recovery, session.Token);
            throw;
        }
        finally { _operations.Release(); }
    }

    public async Task SaveFlashAsync(int baseId, CancellationToken cancellationToken = default)
    {
        using var session = LinkSession(cancellationToken);
        await _operations.WaitAsync(session.Token).ConfigureAwait(false);
        try
        {
            EnsureWritable(baseId);
            await BurnAsync(baseId, session.Token).ConfigureAwait(false);
            SetConfigError(baseId, null, session.Token);
        }
        catch (Exception e) when (e is not OperationCanceledException && !session.IsCancellationRequested) { SetConfigError(baseId, e.Message, session.Token); throw; }
        finally { _operations.Release(); }
    }

    /// <summary>Observe the target for 3 seconds before moving a physically isolated factory node.</summary>
    public async Task ProvisionAsync(int rowIndex, CancellationToken cancellationToken = default)
    {
        var destination = DepthNodeProtocol.AssignedBase(rowIndex);
        using var session = LinkSession(cancellationToken);
        await _operations.WaitAsync(session.Token).ConfigureAwait(false);
        var addressMayHaveChanged = false;
        try
        {
            var observationStart = _nowMs();
            await Task.Delay(3000, session.Token).ConfigureAwait(false);
            lock (_sync)
            {
                var target = Node(destination);
                if (target.HasActivity && target.Snapshot.LastActivityMs >= observationStart)
                    throw new InvalidOperationException("目标行在观察期间有 CAN 活动，请选择空闲行");
                var factory = Node(DepthNodeProtocol.FactoryBase);
                if (!factory.HasActivity || _nowMs() - factory.Snapshot.LastActivityMs > 3000)
                    throw new InvalidOperationException("未发现在线的 0x6C0 出厂节点");
            }
            EnsureWritable(DepthNodeProtocol.FactoryBase);
            long priorInfoRevision;
            lock (_sync)
            {
                session.Token.ThrowIfCancellationRequested();
                priorInfoRevision = Node(destination).InfoRevision;
            }
            addressMayHaveChanged = true;
            await WriteVerifiedAsync(DepthNodeProtocol.FactoryBase, 0, 0, (uint)destination,
                destination, session.Token).ConfigureAwait(false);
            if (await ReadAsync(destination, 0, 0, session.Token).ConfigureAwait(false) != (uint)destination)
                throw new InvalidOperationException("新基址回读不一致");
            await BurnAsync(destination, session.Token).ConfigureAwait(false);
            var deadline = _nowMs() + 2200;
            while (true)
            {
                session.Token.ThrowIfCancellationRequested();
                lock (_sync)
                {
                    var node = Node(destination);
                    if (node.InfoRevision > priorInfoRevision && node.Snapshot.VersionCompatible) break;
                }
                if (_nowMs() >= deadline) throw new TimeoutException("新地址的兼容 INFO 未确认");
                await Task.Delay(20, session.Token).ConfigureAwait(false);
            }
            lock (_sync)
            {
                session.Token.ThrowIfCancellationRequested();
                _nodes[DepthNodeProtocol.FactoryBase] = new NodeState(DepthNodeProtocol.FactoryBase);
            }
            SetConfigError(destination, null, session.Token);
        }
        catch (Exception e) when (addressMayHaveChanged && e is not DepthNodeProvisionException)
        {
            var message = $"配号后续确认未完成；节点可能已在 0x{destination:X3}，请在新地址回读并确认 Flash：{e.Message}";
            if (!session.IsCancellationRequested) SetConfigError(destination, message, session.Token);
            throw new DepthNodeProvisionException(message, destination, e);
        }
        finally { _operations.Release(); }
    }

    private async Task<uint> ReadAsync(int baseId, ushort index, byte sub, CancellationToken token)
    {
        try
        {
            var response = await ExchangeAsync(DepthNodeProtocol.Read(baseId, index, sub), baseId, token).ConfigureAwait(false);
            if (response.Command == 5) throw new InvalidOperationException("节点不支持此参数");
            if (index == DepthNodeProtocol.ChannelIndex && sub is 10 or 11)
                lock (_sync)
                {
                    token.ThrowIfCancellationRequested();
                    var node = Node(baseId);
                    if (sub == 10) node.ResearchMayBeActive = response.Value != 0;
                    node.Snapshot = sub == 10
                        ? node.Snapshot with { ResearchRate = response.Value <= 4 ? (byte)response.Value : null }
                        : node.Snapshot with { ResearchTimeoutSeconds = response.Value <= 3600 ? response.Value : null };
                }
            return response.Value;
        }
        catch
        {
            if (index == DepthNodeProtocol.ChannelIndex && sub is 10 or 11) InvalidateResearchValue(baseId, sub, token);
            throw;
        }
    }
    private async Task<bool> WriteVerifiedAsync(int baseId, ushort index, byte sub, uint value, int replyBase, CancellationToken token)
    {
        var acknowledged = false;
        try
        {
            var reply = await ExchangeAsync(DepthNodeProtocol.Write(baseId, index, sub, value), replyBase, token).ConfigureAwait(false);
            if (reply.Value != value) throw new InvalidOperationException($"参数 {sub} 写入应答不一致");
            acknowledged = true;
        }
        catch (TimeoutException) { /* Rejected writes have no response; a real read distinguishes them. */ }
        var actual = await ReadAsync(replyBase, index, sub, token).ConfigureAwait(false);
        if (actual != value) throw new InvalidOperationException($"参数 {sub} 未生效，回读 {actual}，期望 {value}");
        return acknowledged;
    }

    private void InvalidateResearchValue(int baseId, byte sub, CancellationToken token)
    {
        lock (_sync)
        {
            if (token.IsCancellationRequested) return;
            var node = Node(baseId);
            node.Snapshot = sub == 10 ? node.Snapshot with { ResearchRate = null }
                : node.Snapshot with { ResearchTimeoutSeconds = null };
        }
    }

    private async Task<string?> RefreshResearchAfterFailureAsync(int baseId, CancellationToken token)
    {
        if (token.IsCancellationRequested) return null;
        InvalidateResearchValue(baseId, 10, token);
        InvalidateResearchValue(baseId, 11, token);
        var errors = new List<string>();
        foreach (byte sub in new byte[] { 10, 11 })
        {
            try { await ReadAsync(baseId, DepthNodeProtocol.ChannelIndex, sub, token).ConfigureAwait(false); }
            catch (Exception error)
            {
                if (token.IsCancellationRequested) break;
                errors.Add($"{sub}: {error.Message}");
            }
        }
        return errors.Count == 0 ? "；已重新读取实际研究设置，之前成功的写入不会自动撤销。"
            : "；部分研究设置无法确认：" + string.Join("；", errors);
    }
    private async Task BurnAsync(int baseId, CancellationToken token)
    {
        DepthNodeProtocol.Reply response;
        try { response = await ExchangeAsync(DepthNodeProtocol.Burn(baseId), baseId, token).ConfigureAwait(false); }
        catch (TimeoutException e) { throw new TimeoutException("Flash 保存无应答，保存状态未知，请回读确认", e); }
        if (response.Value != 1) throw new InvalidOperationException("节点 Flash 保存失败");
    }
    private async Task<DepthNodeProtocol.Reply> ExchangeAsync(CanFrame frame, int replyBase, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var request = DepthNodeProtocol.ParseReply(frame.Data)!;
        var pending = new Pending(replyBase, request.Command, request.Index, request.SubIndex,
            new TaskCompletionSource<DepthNodeProtocol.Reply>(TaskCreationOptions.RunContinuationsAsynchronously));
        lock (_sync)
        {
            token.ThrowIfCancellationRequested();
            EnsureActiveLocked();
            if (_pending is not null) throw new InvalidOperationException("已有配置请求正在处理");
            _pending = pending;
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(200);
        try
        {
            Emit("TX", frame.Id, frame.Data, "CANBoard 配置请求");
            await _transport.SendAsync(frame, deadline.Token).WaitAsync(deadline.Token).ConfigureAwait(false);
            var response = await pending.Completion.Task.WaitAsync(deadline.Token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return response;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new TimeoutException($"节点 0x{replyBase:X3} 请求超时（200ms）"); }
        finally
        {
            lock (_sync) if (ReferenceEquals(_pending, pending)) _pending = null;
        }
    }

    private void OnFrame(CanFrame frame)
    {
        if (!DepthNodeProtocol.IsNodeFrame(frame)) return;
        lock (_sync)
        {
            if (!_active || _disposed || !_transport.IsConnected) return;
            var baseId = DepthNodeProtocol.BaseOf(frame.Id);
            var node = Node(baseId);
            var now = _nowMs();
            node.HasActivity = true;
            node.Snapshot = node.Snapshot with { LastActivityMs = now };
            switch ((int)frame.Id - baseId)
            {
                case 0:
                    if (frame.Data.AsSpan().SequenceEqual(new byte[] { 0x46, 1, 0, 0, 0, 0, 0, 0 }))
                    {
                        ResetNode(node, now);
                        if (_pending?.BaseId == baseId) _pending.Completion.TrySetException(new InvalidOperationException("配置期间节点已重启，请重新回读"));
                    }
                    else if (DepthNodeProtocol.ParseReply(frame.Data) is { } reply && _pending is { } pending &&
                        pending.BaseId == baseId && pending.Index == reply.Index && pending.SubIndex == reply.SubIndex &&
                        (pending.Command == reply.Command || pending.Command == 1 && reply.Command == 5))
                        pending.Completion.TrySetResult(reply);
                    break;
                case 2:
                    if (!node.Snapshot.VersionCompatible) return;
                    var status = DepthNodeProtocol.ParseStatus(frame.Data);
                    var fresh = !node.HasStatus || now - node.Snapshot.LastStatusMs > TimeoutMs(node);
                    var delta = (status.Sequence - node.Snapshot.Sequence) & 255;
                    if (!fresh && delta == 0) return;
                    var lost = fresh ? 0 : delta - 1;
                    node.Snapshot = node.Snapshot with
                    {
                        Online = true, LastStatusMs = now, LatestMv = status.LatestMv, MeanMv = status.MeanMv,
                        SpanMv = status.SpanMv, Flags = status.Flags, CfgCrc = status.CfgCrc,
                        Sequence = status.Sequence, LostFrames = node.Snapshot.LostFrames + lost,
                        ResearchRate = (status.Flags & (byte)DepthNodeFlags.Research) == 0 ? (byte)0
                            : (node.HasStatus && fresh || node.Snapshot.ResearchRate == 0) ? null : node.Snapshot.ResearchRate
                    };
                    node.Samples.Enqueue(new DepthVoltageSample(now, status.LatestMv, status.MeanMv,
                        node.BreakBefore || fresh || lost > 0 || (status.Flags & 128) != 0));
                    node.BreakBefore = false;
                    node.HasStatus = true;
                    node.ResearchMayBeActive = (status.Flags & (byte)DepthNodeFlags.Research) != 0;
                    TrimSamples(node, now);
                    break;
                case 3:
                    var info = DepthNodeProtocol.ParseInfo(frame.Data);
                    if (node.Snapshot.UptimeSeconds is { } previous && info.UptimeSeconds < previous)
                    {
                        var forward = (info.UptimeSeconds - previous) & 0xFFFF;
                        var allowed = Math.Max(5L, (now - node.LastInfoMs) / 1000 + 3);
                        if (forward > allowed) ResetNode(node, now);
                    }
                    node.LastInfoMs = now;
                    node.InfoRevision++;
                    var compatible = info.IcdVersion >> 4 == DepthNodeProtocol.IcdVersion >> 4;
                    node.Snapshot = node.Snapshot with
                    {
                        IcdVersion = info.IcdVersion, FirmwareRevision = info.FirmwareRevision,
                        UptimeSeconds = info.UptimeSeconds, VddaMv = info.VddaMv, TemperatureC = info.TemperatureC,
                        TxDrop = info.TxDrop, VersionCompatible = compatible,
                        Online = compatible && Refresh(node).Online
                    };
                    if (!compatible)
                    {
                        node.HasStatus = false; node.BreakBefore = true;
                        node.ResearchFrames.Clear();
                        node.Snapshot = node.Snapshot with { ResearchRate = null, ResearchTimeoutSeconds = null, ResearchFps = 0 };
                    }
                    break;
                case 4:
                    if (!node.Snapshot.VersionCompatible) return;
                    node.ResearchMayBeActive = true;
                    node.ResearchFrames.Enqueue(now);
                    TrimResearchFrames(node, now);
                    node.Snapshot = node.Snapshot with
                    {
                        ResearchFrameCount = node.Snapshot.ResearchFrameCount + 1,
                        LastResearchMs = now
                    };
                    break;
                // Requests and reserved offsets are consumed but never interpreted as CANopen.
            }
        }
    }

    private DepthNodeSnapshot Refresh(NodeState node)
    {
        var now = _nowMs();
        TrimResearchFrames(node, now);
        var stale = node.HasStatus && now - node.Snapshot.LastStatusMs > TimeoutMs(node);
        var available = _active && _transport.IsConnected && node.Snapshot.VersionCompatible;
        if (!available) node.Snapshot = node.Snapshot with { ResearchRate = null, ResearchTimeoutSeconds = null, ResearchFps = 0 };
        if (stale) node.Snapshot = node.Snapshot with { ResearchRate = null };
        var online = available && node.HasStatus && !stale;
        return node.Snapshot with
        {
            Online = online,
            ResearchFps = online && (node.Snapshot.Flags & (byte)DepthNodeFlags.Research) != 0 ? node.ResearchFrames.Count : 0
        };
    }
    private static int TimeoutMs(NodeState node) => node.Snapshot.ReportPeriodMs is { } period ? Math.Max(1000, 3 * period) : 3000;
    private static void TrimSamples(NodeState node, long now)
    {
        while (node.Samples.Count != 0 && (node.Samples.Count > 6000 || node.Samples.Peek().TimestampMs < now - 60_000)) node.Samples.Dequeue();
    }
    private static void TrimResearchFrames(NodeState node, long now)
    {
        while (node.ResearchFrames.Count != 0 &&
            (node.ResearchFrames.Count > 4096 || node.ResearchFrames.Peek() <= now - 1000)) node.ResearchFrames.Dequeue();
    }
    private static void ResetNode(NodeState node, long now)
    {
        node.Snapshot = new DepthNodeSnapshot(node.Snapshot.BaseId) { LastActivityMs = now };
        node.HasStatus = false;
        node.LastInfoMs = 0;
        node.BreakBefore = true;
        node.ResearchMayBeActive = false;
        node.ResearchFrames.Clear();
    }
    private void ResetNodes()
    {
        _nodes.Clear();
        for (var row = 0; row < 8; row++) _nodes[DepthNodeProtocol.AssignedBase(row)] = new NodeState(DepthNodeProtocol.AssignedBase(row));
        _nodes[DepthNodeProtocol.FactoryBase] = new NodeState(DepthNodeProtocol.FactoryBase);
    }
    private NodeState Node(int baseId) => _nodes.TryGetValue(baseId, out var node) ? node : throw new ArgumentOutOfRangeException(nameof(baseId));
    private CancellationTokenSource LinkSession(CancellationToken token)
    {
        lock (_sync)
        {
            EnsureActiveLocked();
            return CancellationTokenSource.CreateLinkedTokenSource(token, _session.Token);
        }
    }
    private void EnsureActiveLocked()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_active || !_transport.IsConnected) throw new InvalidOperationException("请先以500 kbit/s连接CAN，再配置CANBoard");
    }
    private void EnsureWritable(int baseId)
    {
        lock (_sync)
        {
            EnsureActiveLocked();
            if (!Node(baseId).Snapshot.VersionCompatible) throw new InvalidOperationException("ICD主版本不兼容，禁止写入节点配置");
        }
    }
    private void SetConfigError(int baseId, string? error, CancellationToken token)
    {
        lock (_sync)
        {
            // An old operation must not publish configuration errors into a replacement session.
            if (token.IsCancellationRequested) return;
            Node(baseId).Snapshot = Node(baseId).Snapshot with { ConfigError = error };
        }
        if (error is not null) Emit("CFG", (uint)baseId, [], error);
    }
    private void OnFault(string _) => StopSession();
    private void StopSessionLocked()
    {
        _active = false;
        if (!_session.IsCancellationRequested) _session.Cancel();
        _pending?.Completion.TrySetCanceled();
        _pending = null;
        foreach (var node in _nodes.Values)
        {
            node.BreakBefore = true;
            node.Snapshot = node.Snapshot with { ResearchRate = null, ResearchTimeoutSeconds = null, ResearchFps = 0 };
        }
    }
    private void Emit(string direction, uint id, byte[] data, string message)
    {
        var entry = new CanLogEntry(DateTimeOffset.Now, direction, id, data, message);
        if (Log is not { } callbacks) return;
        foreach (Action<CanLogEntry> callback in callbacks.GetInvocationList())
            try { callback(entry); } catch { /* UI/log subscribers must never interrupt CAN receive. */ }
    }
    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            StopSessionLocked();
            _session.Dispose();
            _disposed = true;
        }
        _transport.FrameReceived -= OnFrame;
        _transport.Faulted -= OnFault;
    }
}
