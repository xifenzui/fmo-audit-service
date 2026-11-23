namespace EmqxMonitor;

/// <summary>
/// 同 UID 多设备限制守护服务。
///
/// 独立于 1 分钟统计采集，每 10 秒拉一次 EMQX 在线客户端：
///  - 同一 UID 在线数超过允许值后开始计时；
///  - 持续达到配置的确认时长（立即 / 30 秒 / 3 分钟，默认 3 分钟）仍超限，
///    永久拉黑该 UID 下全部呼号（踢下线 + 禁连 + 留痕）；
///  - 超限消失（设备主动下线/被踢）立即撤销跟踪，正常重连不会误伤。
///
/// 独立循环是为了让“立即/30 秒”不被 60 秒统计采集周期拖慢；统计采集仍由
/// <see cref="CollectorService"/> 负责，两者互不影响。
/// </summary>
public sealed class DeviceLimitService : BackgroundService
{
    /// <summary>检查周期。立即拉黑最多延迟一个周期（10 秒）；兼顾 30 秒档精度与 EMQX API 负载。</summary>
    public static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(10);

    private readonly EmqxClient _emqx;
    private readonly Database _db;
    private readonly AppSettings _settings;
    private readonly ILogger<DeviceLimitService> _log;

    private readonly Lock _lock = new();
    // uid → 首次发现超限的时间（本地时间）
    private readonly Dictionary<string, DateTime> _firstSeen = new(StringComparer.Ordinal);
    private int _checking;

    /// <summary>是否已配置 EMQX 连接（由配置页/启动恢复控制）</summary>
    public volatile bool IsConfigured;

    /// <summary>最近一次检查时每个 UID 的在线设备数（在线页展示用）</summary>
    public IReadOnlyDictionary<string, int> LastUidOnline { get; private set; } = new Dictionary<string, int>();

    /// <summary>最近一次检查时仍超限的 UID → 在线设备数（在线页展示用）</summary>
    public IReadOnlyDictionary<string, int> LastOverLimitUids { get; private set; } = new Dictionary<string, int>();

    /// <summary>最近一次检查实际使用的设备上限</summary>
    public int LastDeviceLimit { get; private set; } = DeviceLimitPolicy.DefaultDevices;

    /// <summary>最近一次检查实际使用的确认时长（秒）</summary>
    public int LastBanDelaySeconds { get; private set; } = DeviceLimitPolicy.DefaultDelaySeconds;

    public DateTime? LastCheckAt { get; private set; }
    public string? LastError { get; private set; }

    public DeviceLimitService(EmqxClient emqx, Database db, AppSettings settings, ILogger<DeviceLimitService> log)
    {
        _emqx = emqx;
        _db = db;
        _settings = settings;
        _log = log;
    }

    /// <summary>清空观察状态（完全重置时调用）</summary>
    public void ResetState()
    {
        lock (_lock)
        {
            _firstSeen.Clear();
        }

        LastUidOnline = new Dictionary<string, int>();
        LastOverLimitUids = new Dictionary<string, int>();
        LastDeviceLimit = DeviceLimitPolicy.DefaultDevices;
        LastBanDelaySeconds = DeviceLimitPolicy.DefaultDelaySeconds;
        LastCheckAt = null;
        LastError = null;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(CheckInterval);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await timer.WaitForNextTickAsync(ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (IsConfigured) await CheckNowAsync();
        }
    }

    /// <summary>立即检查一次（配置变更/手动刷新时调用）；正在检查时忽略本次触发。</summary>
    public async Task CheckNowAsync()
    {
        if (!IsConfigured || Interlocked.Exchange(ref _checking, 1) != 0) return;
        try
        {
            await CheckAsync();
        }
        finally
        {
            Interlocked.Exchange(ref _checking, 0);
        }
    }

    private async Task CheckAsync()
    {
        var now = DateTime.Now;
        var result = await _emqx.GetClientsAsync();
        if (result.Error != null)
        {
            LastError = result.Error;
            LastCheckAt = now;
            return;
        }

        var allowed = LastDeviceLimit = _settings.MaxDevicesPerUid;
        var delay = LastBanDelaySeconds = _settings.DeviceBanDelaySeconds;

        var byUid = result.Clients
            .Where(c => !string.IsNullOrEmpty(c.Uid))
            .GroupBy(c => c.Uid!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        LastUidOnline = byUid;
        LastOverLimitUids = byUid
            .Where(kv => DeviceLimitPolicy.IsOverLimit(kv.Value, allowed))
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
        var groups = DeviceLimitPolicy.SelectOverLimitGroups(result.Clients, allowed);

        var alreadyBanned = _db.QueryActiveBlacklist(now)
            .Select(b => b.Who)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var due = new List<(OverLimitUidGroup Group, DateTime FirstSeen)>();
        lock (_lock)
        {
            // 不再超限（设备下线/被踢/恢复正常）→ 撤销跟踪
            foreach (var uid in _firstSeen.Keys.Where(k => !LastOverLimitUids.ContainsKey(k)).ToList())
                _firstSeen.Remove(uid);

            foreach (var group in groups)
            {
                // 没有可识别呼号（匿名连接）无法拉黑，跳过
                if (group.Callsigns.Count == 0) continue;

                // 该 UID 下所有呼号都已在黑名单，不再重复处置
                if (group.Callsigns.All(alreadyBanned.Contains))
                {
                    _firstSeen.Remove(group.Uid);
                    continue;
                }

                if (!_firstSeen.TryGetValue(group.Uid, out var firstSeen))
                {
                    firstSeen = now;
                    _firstSeen[group.Uid] = firstSeen;
                    _log.LogInformation(
                        "uid 多设备 uid={Uid} 在线 {Online} 台 > 允许 {Allowed} 台，开始计时，{How}",
                        group.Uid, group.Online, allowed,
                        delay == 0 ? "立即处置" : $"持续 {DeviceLimitPolicy.DescribeDelay(delay)}后处置");
                }

                if (DeviceLimitPolicy.IsDue(firstSeen, now, delay))
                    due.Add((group, firstSeen));
            }
        }

        var allSucceeded = true;
        foreach (var (group, firstSeen) in due)
        {
            var ok = await BanGroupAsync(group, firstSeen, allowed, delay, now, alreadyBanned);
            allSucceeded &= ok;
            if (ok)
            {
                lock (_lock)
                {
                    _firstSeen.Remove(group.Uid);
                }
            }
        }

        LastCheckAt = now;
        LastError = allSucceeded ? null : "部分呼号拉黑失败，详见服务日志";
    }

    private async Task<bool> BanGroupAsync(
        OverLimitUidGroup group,
        DateTime firstSeen,
        int allowed,
        int delaySeconds,
        DateTime now,
        HashSet<string> alreadyBanned)
    {
        var heldSeconds = Math.Max(0, (int)(now - firstSeen).TotalSeconds);
        var detail =
            $"uid={group.Uid} 在线 {group.Online} 台 > 允许 {allowed} 台 " +
            $"呼号={string.Join("/", group.Callsigns)} " +
            $"clientid={string.Join(",", group.ClientIds)} " +
            $"持续{heldSeconds}秒";
        var reason = $"{DeviceLimitPolicy.BanReasonBase(allowed, delaySeconds)}（{detail}）";

        var allOk = true;
        foreach (var who in group.Callsigns)
        {
            if (alreadyBanned.Contains(who)) continue;

            var (err, kicked) = await _emqx.BanAsync(who, reason, null); // null = 永久拉黑
            if (err != null)
            {
                _log.LogWarning("uid 多设备拉黑 {Who} 失败: {Error}", who, err);
                allOk = false;
                continue;
            }

            _db.AddBlacklistEvent("ban", "username", who, reason, null, "auto-uid-dup", now);
            _log.LogWarning("uid 多设备已永久拉黑 {Who}（踢出 {Kicked} 个连接，{Detail}）", who, kicked, detail);
        }

        return allOk;
    }
}
