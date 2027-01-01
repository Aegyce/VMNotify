using System.Diagnostics;
using System.IO;
using System.Text;
using System.Diagnostics.CodeAnalysis;

namespace VMNotify;

internal sealed class Receiver
{
    // At most one unconsumed event per active app. A busy app cannot evict another's first alert.
    private readonly OrderedDictionary<string, AgentEvent> pending = new();
    public bool TryReadNotification([NotNullWhen(true)] out AgentEvent? ev) {
        lock (selectionLock) {
            if (pending.Count == 0) { ev = null; return false; }
            ev = pending.GetAt(0).Value;
            pending.RemoveAt(0);
            return true;
        }
    }
    private void ClearAlert(string id) { activeAlerts.Remove(id); pending.Remove(id); }
    private readonly object selectionLock = new();
    private sealed class Alert(AgentEvent ev, long now) {
        public AgentEvent Original = ev;
        public AgentEvent Pending = ev;
        public long LastQueued = now;
    }
    private readonly Dictionary<string, Alert> activeAlerts = new();
    private Dictionary<string, NotificationRule> rules = new();
    private CancellationTokenSource? currentSession;
    private string? agentVersion;
    private long inventoryRevision;
    private long discoverySessionRevision;
    public AgentBundle Bundle { get; init; } = new(Path.Combine(AppContext.BaseDirectory, "linux-agent"));
    public string? AgentVersion => Volatile.Read(ref agentVersion);
    public long InventoryRevision => Interlocked.Read(ref inventoryRevision);
    public long DiscoverySessionRevision => Interlocked.Read(ref discoverySessionRevision);
    public bool CanRediscover { get { lock (selectionLock) return currentSession is { IsCancellationRequested: false }
        && ConnectionState is ConnectionState.Connected or ConnectionState.Degraded; } }
    public bool RequestRediscovery() {
        lock (selectionLock) {
            if (!CanRediscover) return false;
            SetStatus("正在重新探测托盘图标…", ConnectionState.Connecting);
            currentSession!.Cancel();
            return true;
        }
    }
    private long Expires(string id, long seen) =>
        seen + clock.TimestampFrequency * Math.Max(8000, (rules.GetValueOrDefault(id)?.SampleMilliseconds ?? 250) * 2 + 6000) / 1000;
    private long nextExpiry = long.MaxValue;
    private long iconRevision;
    public long IconRevision => Interlocked.Read(ref iconRevision);
    private void RemoveObservation((string App, string Instance) key) {
        if (!observations.Remove(key)) return;
        Interlocked.Increment(ref iconRevision);
        RefreshRuleAlert(key.App);
    }
    // Renewals may leave an earlier deadline, never a later one. Recompute only when due.
    private void Expire(long now) {
        if (now < nextExpiry) return;
        nextExpiry = long.MaxValue;
        foreach (var (key, observation) in observations) {
            var deadline = Expires(key.App, observation.Seen);
            if (now >= deadline) RemoveObservation(key);
            else nextExpiry = Math.Min(nextExpiry, deadline);
        }
    }
    private readonly Dictionary<string, AgentEvent> legacyAttention = new();
    private sealed class Observed(AgentEvent ev, long now) {
        public AgentEvent Event = ev;
        public long Seen = now;
        public RuleState State = new();
    }
    private readonly Dictionary<(string App, string Instance), Observed> observations = new();
    public void SetRules(Dictionary<string, NotificationRule> values) {
        if (values.Count > 64) throw new ArgumentException("通知规则最多支持 64 个应用。");
        foreach (var value in values.Values) { if (value == null) throw new ArgumentException("通知规则不能为空。"); value.Validate(); }
        lock (selectionLock) {
            var changed = rules.Keys.Union(values.Keys).Where(id => rules.GetValueOrDefault(id) != values.GetValueOrDefault(id)).ToArray();
            bool samplingChanged = changed.Any(id => (rules.GetValueOrDefault(id)?.SampleMilliseconds ?? 250) != (values.GetValueOrDefault(id)?.SampleMilliseconds ?? 250));
            var now = clock.GetTimestamp();
            Expire(now);
            rules = new(values);
            if (samplingChanged) { nextExpiry = long.MinValue; Expire(now); }
            foreach (var id in changed) {
                ClearAlert(id);
                foreach (var pair in observations.Where(p => p.Key.App == id)) {
                    pair.Value.State = new();
                    if (rules.TryGetValue(id, out var rule))
                        pair.Value.State.Update(rule, pair.Value.Event.Icon!, clock);
                }
                RefreshRuleAlert(id);
                if (!rules.ContainsKey(id) && legacyAttention.TryGetValue(id, out var original)) ApplyAttention(original);
            }
            if (samplingChanged) currentSession?.Cancel();
        }
    }
    public IconObservation[] GetIcons(string appId) {
        lock (selectionLock) {
            Expire(clock.GetTimestamp());
            return observations.Where(p => p.Key.App == appId).Select(p => p.Value.Event.Icon!).ToArray();
        }
    }
    public ILookup<string, IconObservation> SnapshotIcons() {
        lock (selectionLock) {
            Expire(clock.GetTimestamp());
            return observations.ToLookup(p => p.Key.App, p => p.Value.Event.Icon!);
        }
    }
    internal void ApplyObservation(AgentEvent ev) {
        if (ev.Icon == null || ev.AppId == null) return;
        lock (selectionLock) {
            var now = clock.GetTimestamp();
            Expire(now);
            var key = (ev.AppId, ev.Icon.InstanceId);
            if (ev.Icon.Removed) { RemoveObservation(key); return; }
            if (!observations.TryGetValue(key, out var observed)) {
                if (observations.Count >= 64) throw new InvalidDataException("代理发送了过多托盘实例");
                observations[key] = observed = new(ev, now);
                Interlocked.Increment(ref iconRevision);
            } else {
                var old = observed.Event.Icon!;
                if (old.Preview != ev.Icon.Preview || old.Fingerprint != ev.Icon.Fingerprint ||
                    old.Colorful != ev.Icon.Colorful || old.IconName != ev.Icon.IconName)
                    Interlocked.Increment(ref iconRevision);
                observed.Event = ev; observed.Seen = now;
            }
            nextExpiry = Math.Min(nextExpiry, Expires(ev.AppId, now));
            if (!rules.TryGetValue(ev.AppId, out var rule)) return;
            observed.State.Update(rule, ev.Icon, clock);
            RefreshRuleAlert(ev.AppId);
        }
    }
    private void RefreshRuleAlert(string appId) {
        if (!rules.TryGetValue(appId, out var rule)) return;
        var active = observations.Where(p => p.Key.App == appId).Select(p => p.Value).FirstOrDefault(o => o.State.Active);
        if (active == null) { ClearAlert(appId); return; }
        // During the quiet buffer, retain the last matching frame's notification text.
        if (rule.FlashingNotification && rule.Matches(active.Event.Icon!) != true && activeAlerts.ContainsKey(appId)) return;
        var notification = active.Event with { Kind = "attention", Icon = null,
            Message = rule.NotificationText(active.Event.AppName ?? appId, active.Event.Icon!) };
        if (activeAlerts.TryGetValue(appId, out var existing)) existing.Original = notification;
        else ApplyAttention(notification);
    }
    private readonly TimeProvider clock;
    public Func<string, CancellationToken, Task<bool>>? ConfirmHost { get; set; }
    public string? AuthorizationHelper { get; set; }
    private sealed class AuthorizationRejectedException : Exception;
    public Receiver(TimeProvider? clock = null) { this.clock = clock ?? TimeProvider.System; }
    public void QueueReminders() {
        lock (selectionLock) {
            Expire(clock.GetTimestamp());
            foreach (var alert in activeAlerts.Values) {
                var repeat = rules.GetValueOrDefault(alert.Original.AppId!)?.RepeatSeconds ?? 180;
                if (repeat == 0 || pending.ContainsKey(alert.Original.AppId!) || !IsEnabled(alert.Original.AppId!) || clock.GetElapsedTime(alert.LastQueued) < TimeSpan.FromSeconds(repeat)) continue;
                alert.Pending = alert.Original with { Kind = "reminder" };
                alert.LastQueued = clock.GetTimestamp();
                pending[alert.Original.AppId!] = alert.Pending;
            }
        }
    }
    public bool ShouldDisplay(AgentEvent ev) {
        lock (selectionLock) {
            Expire(clock.GetTimestamp());
            return IsEnabled(ev.AppId!) && activeAlerts.TryGetValue(ev.AppId!, out var alert) && ReferenceEquals(alert.Pending, ev);
        }
    }
    public void MarkDelivered(AgentEvent ev) {
        lock (selectionLock) if (activeAlerts.TryGetValue(ev.AppId!, out var alert) && ReferenceEquals(alert.Pending, ev)) alert.LastQueued = clock.GetTimestamp();
    }
    private string status = "未连接";
    private int connectionState;
    public ConnectionState ConnectionState => (ConnectionState)Volatile.Read(ref connectionState);
    private AvailableApp[] availableApps = [];
    private string[] enabledApps = [];
    public AvailableApp[] AvailableApps => Volatile.Read(ref availableApps);
    public void SetEnabledApps(string[] ids)
    {
        lock (selectionLock)
        {
            var previous = enabledApps;
            Volatile.Write(ref enabledApps, ids.Distinct().ToArray());
            foreach (var id in previous.Except(enabledApps)) pending.Remove(id);
            foreach (var id in enabledApps.Except(previous))
                if (activeAlerts.TryGetValue(id, out var alert)) {
                    alert.Pending = alert.Original with { };
                    alert.LastQueued = clock.GetTimestamp();
                    pending[id] = alert.Pending;
                }
        }
    }
    internal void ApplyAttention(AgentEvent ev)
    {
        lock (selectionLock)
        {
            if (ev.Kind == "cleared") { ClearAlert(ev.AppId!); return; }
            if (activeAlerts.ContainsKey(ev.AppId!)) return;
            if (activeAlerts.Count >= 64) throw new InvalidDataException("代理发送了过多应用");
            // Replaying a legacy event after a rule change must not revive a dequeued token.
            ev = ev with { };
            activeAlerts.Add(ev.AppId!, new Alert(ev, clock.GetTimestamp()));
            if (IsEnabled(ev.AppId!)) pending[ev.AppId!] = ev;
        }
    }
    private void ClearAttention() { lock (selectionLock) {
        pending.Clear(); activeAlerts.Clear(); observations.Clear(); legacyAttention.Clear();
        nextExpiry = long.MaxValue; Interlocked.Increment(ref iconRevision);
    } }
    internal void ApplyLegacyAttention(AgentEvent ev) { lock (selectionLock) {
        if (ev.Kind == "attention") {
            var icons = GetIcons(ev.AppId!);
            string reason = icons.Any(i => i.Attention == true) ? "应用上报需要关注" : icons.Any(i => i.Flashing == true) ? "检测到托盘图标持续闪烁" : "采集端上报托盘提醒";
            ev = ev with { Message = reason + "。" };
            Diagnostics.Write($"Tray trigger: app={ev.AppId}; reason={reason}; instances=" + string.Join(";", icons.Select(i => $"{i.InstanceId}: flashing={i.Flashing}, attention={i.Attention}, fingerprint={i.Fingerprint}")));
        }
        if (ev.Kind == "cleared") legacyAttention.Remove(ev.AppId!);
        else {
            if (legacyAttention.Count >= 64 && !legacyAttention.ContainsKey(ev.AppId!)) throw new InvalidDataException("代理发送了过多应用");
            legacyAttention[ev.AppId!] = ev;
        }
        if (!rules.ContainsKey(ev.AppId!)) ApplyAttention(ev);
    } }
    public bool IsEnabled(string id) => Volatile.Read(ref enabledApps).Contains(id);
    public string Status => Volatile.Read(ref status);
    internal void SetStatus(string text, ConnectionState state = ConnectionState.Connecting) {
        Volatile.Write(ref status, text); Volatile.Write(ref connectionState, (int)state); Diagnostics.Write("Status: " + text);
    }

    public static string SshPath()
    {
        var system = Environment.Is64BitOperatingSystem && !Environment.Is64BitProcess ? "Sysnative" : "System32";
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), system, "OpenSSH", "ssh.exe");
        if (!File.Exists(path)) throw new FileNotFoundException("请先在 Windows 可选功能中安装 OpenSSH 客户端");
        return path;
    }

    public async Task Run(Settings settings, CancellationToken stop)
    {
        SetRules(settings.Rules);
        int retry = 1;
        bool rejected = false;
        while (!stop.IsCancellationRequested)
        {
            var started = Stopwatch.StartNew();
            using var restart = CancellationTokenSource.CreateLinkedTokenSource(stop);
            Settings sessionSettings;
            lock (selectionLock) { currentSession = restart; sessionSettings = settings with { Rules = new(rules) }; }
            try { await Session(sessionSettings, restart.Token); }
            catch (AuthorizationRejectedException) { rejected = true; break; }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            catch (OperationCanceledException) when (restart.IsCancellationRequested) { continue; }
            catch (Exception ex) { SetStatus("连接中断：" + ex.Message[..Math.Min(300, ex.Message.Length)], ConnectionState.Disconnected); }
            finally { lock (selectionLock) { if (ReferenceEquals(currentSession, restart)) currentSession = null; } }
            if (stop.IsCancellationRequested) break;
            if (started.Elapsed > TimeSpan.FromMinutes(1)) retry = 1;
            SetStatus(Status + $"（{retry} 秒后重试）");
            try { await Task.Delay(TimeSpan.FromSeconds(retry), stop); }
            catch (OperationCanceledException) { break; }
            retry = Math.Min(30, retry * 2);
        }
        SetStatus(rejected ? "SSH 授权已取消；点击“保存并连接”重试" : "已断开", ConnectionState.Disconnected);
        Volatile.Write(ref availableApps, []);
    }

    private async Task Session(Settings settings, CancellationToken stop)
    {
        var discoveryRevision = Interlocked.Increment(ref discoverySessionRevision);
        SetStatus("正在通过 SSH 连接…");
        Volatile.Write(ref agentVersion, null);
        ClearAttention();
        Volatile.Write(ref availableApps, []);
        var info = new ProcessStartInfo(SshPath()) { RedirectStandardOutput = true, RedirectStandardError = true,
            RedirectStandardInput = true, UseShellExecute = false, CreateNoWindow = true,
            StandardOutputEncoding = new UTF8Encoding(false, true), StandardErrorEncoding = Encoding.UTF8 };
        bool authorize = ConfirmHost != null && AuthorizationHelper != null;
        var arguments = settings.SshArguments(authorize, includeVersion: true);
        bool bundled = Bundle.Exists;
        if (bundled) arguments[^1] = Bundle.Command(settings);
        foreach (var arg in arguments) info.ArgumentList.Add(arg);
        using var session = CancellationTokenSource.CreateLinkedTokenSource(stop);
        using var authorization = authorize ? new SshAuthorization(info, AuthorizationHelper!) : null;
        using var process = Process.Start(info) ?? throw new IOException("无法启动 SSH");
        if (!bundled) process.StandardInput.Close();
        session.CancelAfter(TimeSpan.FromSeconds(45));
        var authorizationTask = authorization?.Listen(async (prompt, ct) => {
            session.CancelAfter(Timeout.InfiniteTimeSpan);
            SetStatus("等待确认 SSH 主机指纹…");
            try { return await ConfirmHost!(prompt, ct); }
            finally { if (!ct.IsCancellationRequested) session.CancelAfter(TimeSpan.FromSeconds(45)); }
        }, session.Token) ?? Task.CompletedTask;
        string lastError = "SSH 已结束，请检查密钥登录、主机指纹和代理路径";
        var errors = Task.Run(async () => {
            var chars = new char[512];
            try {
                int n;
                while ((n = await process.StandardError.ReadAsync(chars, session.Token)) > 0)
                    Volatile.Write(ref lastError, new string(chars, 0, n).Trim());
            } catch (OperationCanceledException) { }
        }, CancellationToken.None);
        bool ready = false;
        try
        {
            await foreach (var line in Protocol.Lines(process.StandardOutput, session.Token))
            {
                if (bundled && line.StartsWith("vmnotify-bootstrap ", StringComparison.Ordinal)) {
                    var (agent, install) = Bundle.Select(line);
                    if (install) {
                        SetStatus($"正在安装或升级 Linux 采集端至 {agent.Version}…");
                        session.CancelAfter(TimeSpan.FromMinutes(2));
                        var bytes = await Bundle.ReadVerified(agent, session.Token);
                        await process.StandardInput.WriteAsync("install\n".AsMemory(), session.Token);
                        await process.StandardInput.FlushAsync(session.Token);
                        await process.StandardInput.BaseStream.WriteAsync(bytes, session.Token);
                    } else {
                        await process.StandardInput.WriteAsync("keep\n".AsMemory(), session.Token);
                    }
                    process.StandardInput.Close();
                    bundled = false;
                    continue;
                }
                var ev = AgentEvent.Parse(line);
                if (ev.Kind != "heartbeat" && ev.Kind != "apps") Diagnostics.Write("Agent event: " + ev.Kind + " app=" + ev.AppId + " enabled=" + (ev.AppId != null && IsEnabled(ev.AppId)));
                session.CancelAfter(TimeSpan.FromSeconds(45));
                if (ev.Kind == "agent_info") Volatile.Write(ref agentVersion, ev.AgentVersion);
                if (ev.Kind == "ready") { ready = true; SetStatus("已连接 · 正在监听", ConnectionState.Connected); }
                if (ev.Kind == "degraded") { ClearAttention(); SetStatus("已连接 · 桌面托盘接口暂不可用", ConnectionState.Degraded); }
                if (ev.Kind == "apps") {
                    Volatile.Write(ref availableApps, ev.Apps!);
                    Interlocked.Exchange(ref inventoryRevision, discoveryRevision);
                    lock (selectionLock) {
                        foreach (var key in observations.Keys.Where(k => !ev.Apps!.Any(a => a.Id == k.App && a.Running)).ToArray()) {
                            RemoveObservation(key);
                        }
                    }
                }
                if (ev.Icon != null && ready) ApplyObservation(ev);
                if (ev.Kind == "cleared" || (ev.Kind == "attention" && ready)) ApplyLegacyAttention(ev);
            }
            if (authorization?.Rejected == true) throw new AuthorizationRejectedException();
            throw new IOException(Volatile.Read(ref lastError));
        }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested)
        { throw new IOException("45 秒未收到代理心跳"); }
        finally
        {
            SetStatus("已断开", ConnectionState.Disconnected);
            ClearAttention();
            session.Cancel();
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            await process.WaitForExitAsync(CancellationToken.None);
            await errors;
            await authorizationTask;
        }
    }
}
