using Xunit;

namespace EmqxMonitor.Tests;

public class DeviceLimitPolicyTests
{
    private static EmqxClientInfo Client(string uid, string callsign, string clientId) => new()
    {
        Username = callsign,
        ClientId = clientId,
        ClientAttrs = new Dictionary<string, string> { ["uid"] = uid, ["callsign"] = callsign },
    };

    [Theory]
    [InlineData(-1, 1)]
    [InlineData(0, 1)]
    [InlineData(3, 3)]
    [InlineData(5, 5)]
    [InlineData(6, 5)]
    public void ClampDevices_限制在1到5(int input, int expected)
        => Assert.Equal(expected, DeviceLimitPolicy.ClampDevices(input));

    [Theory]
    [InlineData(null, 1)]
    [InlineData("", 1)]
    [InlineData("abc", 1)]
    [InlineData("1", 1)]
    [InlineData("9", 5)]
    public void ParseDevices_未设置或非法值回落默认1(string? raw, int expected)
        => Assert.Equal(expected, DeviceLimitPolicy.ParseDevices(raw));

    [Theory]
    [InlineData(0, 0)]
    [InlineData(30, 30)]
    [InlineData(180, 180)]
    [InlineData(60, 180)]
    [InlineData(-1, 180)]
    public void NormalizeDelay_只接受0_30_180(int input, int expected)
        => Assert.Equal(expected, DeviceLimitPolicy.NormalizeDelay(input));

    [Fact]
    public void IsDue_立即封禁恒为真()
    {
        var now = new DateTime(2026, 11, 23, 10, 0, 0);
        Assert.True(DeviceLimitPolicy.IsDue(now, now, 0));
    }

    [Fact]
    public void IsDue_持续30秒_未到时间不处置()
    {
        var first = new DateTime(2026, 11, 23, 10, 0, 0);
        Assert.False(DeviceLimitPolicy.IsDue(first, first.AddSeconds(29), 30));
        Assert.True(DeviceLimitPolicy.IsDue(first, first.AddSeconds(30), 30));
    }

    [Fact]
    public void IsDue_默认3分钟()
    {
        var first = new DateTime(2026, 11, 23, 10, 0, 0);
        Assert.False(DeviceLimitPolicy.IsDue(first, first.AddSeconds(179), 180));
        Assert.True(DeviceLimitPolicy.IsDue(first, first.AddSeconds(180), 180));
    }

    [Fact]
    public void SelectOverLimitGroups_超过上限才返回()
    {
        var clients = new[]
        {
            Client("1001", "BG5AAA", "c1"),
            Client("1001", "BG5BBB", "c2"),
            Client("1001", "BG5AAA", "c3"),
            Client("1001", "BG5CCC", "c4"),
            Client("1002", "BG5DDD", "c5"),
            Client("1002", "BG5EEE", "c6"),
            Client("", "匿名", "c7"),
        };

        var groups = DeviceLimitPolicy.SelectOverLimitGroups(clients, 3);
        var g = Assert.Single(groups);
        Assert.Equal("1001", g.Uid);
        Assert.Equal(4, g.Online);
        Assert.Equal(4, g.ClientIds.Count);
        Assert.Equal(3, g.Callsigns.Count); // BG5AAA 去重
        Assert.Contains("BG5AAA", g.Callsigns);
        Assert.Contains("BG5BBB", g.Callsigns);
        Assert.Contains("BG5CCC", g.Callsigns);
    }

    [Fact]
    public void SelectOverLimitGroups_等于上限不处置()
    {
        var clients = new[]
        {
            Client("1001", "BG5AAA", "c1"),
            Client("1001", "BG5BBB", "c2"),
            Client("1001", "BG5CCC", "c3"),
        };

        Assert.Empty(DeviceLimitPolicy.SelectOverLimitGroups(clients, 3));
    }

    [Fact]
    public void BanReason_包含允许台数与确认时长()
    {
        var reason = DeviceLimitPolicy.BanReasonBase(3, 30);
        Assert.Contains("允许 3 台", reason);
        Assert.Contains("持续 30 秒", reason);

        var immediate = DeviceLimitPolicy.BanReasonBase(1, 0);
        Assert.Contains("仅允许 1 台设备", immediate);
        Assert.Contains("立即处置", immediate);
    }

    [Fact]
    public void BanReason_单设备沿用上游重复登录措辞()
    {
        var reason = DeviceLimitPolicy.BanReasonBase(1, 180);
        Assert.StartsWith("身份控制: UID 重复登录", reason);
        Assert.Contains("持续 3 分钟后处置", reason);
    }

    [Fact]
    public void 默认配置只允许1台设备()
    {
        Assert.Equal(1, DeviceLimitPolicy.DefaultDevices);
        Assert.Equal(1, DeviceLimitPolicy.ParseDevices(null));
        Assert.False(DeviceLimitPolicy.IsOverLimit(1, DeviceLimitPolicy.DefaultDevices));
        Assert.True(DeviceLimitPolicy.IsOverLimit(2, DeviceLimitPolicy.DefaultDevices));
    }
}
