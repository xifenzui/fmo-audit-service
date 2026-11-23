namespace EmqxMonitor;

/// <summary>
/// 同 UID 多设备限制的纯策略：设备数上限、超限确认时长、分组与判定。
/// 不依赖 EMQX/数据库，便于单元测试；真正执行拉黑的是 <see cref="DeviceLimitService"/>。
/// </summary>
public static class DeviceLimitPolicy
{
    public const int MinDevices = 1;
    public const int MaxDevices = 5;
    /// <summary>默认只允许 1 台，与上游「重复登录」行为一致；需要多设备由管理员显式调大。</summary>
    public const int DefaultDevices = 1;

    /// <summary>立即封禁（首次发现超限即处置）</summary>
    public const int ImmediateDelaySeconds = 0;

    /// <summary>发现超限后持续 30 秒仍超限才处置</summary>
    public const int ShortDelaySeconds = 30;

    /// <summary>默认：发现超限后持续 3 分钟仍超限才处置</summary>
    public const int DefaultDelaySeconds = 180;

    /// <summary>页面可选的确认时长；顺序即展示顺序。</summary>
    public static readonly IReadOnlyList<int> DelayOptions = [ImmediateDelaySeconds, ShortDelaySeconds, DefaultDelaySeconds];

    public static int ClampDevices(int value) => Math.Clamp(value, MinDevices, MaxDevices);

    public static int ParseDevices(string? raw)
        => int.TryParse(raw, out var value) ? ClampDevices(value) : DefaultDevices;

    /// <summary>只接受 0 / 30 / 180；其他值（含历史脏数据）回落到默认 3 分钟。</summary>
    public static int NormalizeDelay(int seconds)
        => DelayOptions.Contains(seconds) ? seconds : DefaultDelaySeconds;

    public static int ParseDelay(string? raw)
        => int.TryParse(raw, out var seconds) ? NormalizeDelay(seconds) : DefaultDelaySeconds;

    public static bool IsOverLimit(int onlineCount, int allowed)
        => onlineCount > ClampDevices(allowed);

    /// <summary>从首次发现超限起，是否已到处置时间。立即封禁（0 秒）恒为 true。</summary>
    public static bool IsDue(DateTime firstSeen, DateTime now, int delaySeconds)
        => delaySeconds <= 0 || (now - firstSeen).TotalSeconds >= delaySeconds;

    public static string DescribeDelay(int seconds) => NormalizeDelay(seconds) switch
    {
        ImmediateDelaySeconds => "立即",
        ShortDelaySeconds => "30 秒",
        DefaultDelaySeconds => "3 分钟",
        _ => $"{seconds} 秒",
    };

    public static string BanReasonBase(int allowed, int delaySeconds)
    {
        var devices = ClampDevices(allowed);
        var delay = NormalizeDelay(delaySeconds);
        // 1 台沿用上游「UID 重复登录」的措辞，便于对照历史黑名单记录
        var subject = devices == 1
            ? "身份控制: UID 重复登录（仅允许 1 台设备）"
            : $"身份控制: UID 多设备登录超限（允许 {devices} 台）";
        return delay == ImmediateDelaySeconds
            ? subject + "，立即处置"
            : subject + $"，持续 {DescribeDelay(delay)}后处置";
    }

    /// <summary>
    /// 按 UID 分组找出在线设备数超限的组。uid 为空（匿名/未认证）不参与；
    /// 组内呼号去重，便于一次拉黑该 UID 下全部身份。
    /// </summary>
    public static List<OverLimitUidGroup> SelectOverLimitGroups(IEnumerable<EmqxClientInfo> clients, int allowed)
    {
        var limit = ClampDevices(allowed);
        return clients
            .Where(c => !string.IsNullOrEmpty(c.Uid))
            .GroupBy(c => c.Uid!, StringComparer.Ordinal)
            .Where(g => IsOverLimit(g.Count(), limit))
            .Select(g => new OverLimitUidGroup
            {
                Uid = g.Key,
                Online = g.Count(),
                Callsigns = g.Select(c => (c.Callsign ?? c.Username)?.Trim())
                    .Where(w => !string.IsNullOrEmpty(w))
                    .Select(w => w!)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList(),
                ClientIds = g.Select(c => c.ClientId).ToList(),
            })
            .OrderByDescending(g => g.Online)
            .ThenBy(g => g.Uid, StringComparer.Ordinal)
            .ToList();
    }
}

/// <summary>一个超限 UID 的在线快照。</summary>
public sealed class OverLimitUidGroup
{
    public string Uid { get; init; } = "";
    public int Online { get; init; }
    public List<string> Callsigns { get; init; } = [];
    public List<string> ClientIds { get; init; } = [];
}
