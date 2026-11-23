using System.Security.Cryptography;

namespace EmqxMonitor;

/// <summary>
/// settings 表强类型访问层：消灭散落的魔法字符串键名。
/// 未设置（null）时返回安全默认值。
/// </summary>
public class AppSettings
{
    private readonly Database _db;

    public AppSettings(Database db) => _db = db;

    // ---- EMQX 连接 ----
    public string EmqxUrl { get => _db.GetSetting("emqx_url") ?? ""; set => _db.SetSetting("emqx_url", value); }
    public string EmqxApiKey { get => _db.GetSetting("emqx_api_key") ?? ""; set => _db.SetSetting("emqx_api_key", value); }
    public string EmqxApiSecret { get => _db.GetSetting("emqx_api_secret") ?? ""; set => _db.SetSetting("emqx_api_secret", value); }

    // ---- 身份控制 / 引导 / 反代 ----
    /// <summary>身份控制开关（默认启用 = 最高保护）</summary>
    public bool IdentityControlEnabled
    {
        get => _db.GetSetting("identity_control") != "0";
        set => _db.SetSetting("identity_control", value ? "1" : "0");
    }

    // ---- 同 UID 多设备限制 ----
    /// <summary>同一 UID 允许同时在线的设备数（1–5，默认 3）</summary>
    public int MaxDevicesPerUid
    {
        get => DeviceLimitPolicy.ParseDevices(_db.GetSetting("max_devices_per_uid"));
        set => _db.SetSetting("max_devices_per_uid", DeviceLimitPolicy.ClampDevices(value).ToString());
    }

    /// <summary>数据库里的原始值（不做范围修正），仅供管理页提示越界脏数据</summary>
    public string? StoredMaxDevicesRaw => _db.GetSetting("max_devices_per_uid");

    /// <summary>拉黑时间原始值（不做归一），仅供启动时校验脏数据</summary>
    public string? StoredBanDelayRaw => _db.GetSetting("device_ban_delay_seconds");

    /// <summary>超限后持续多久才自动拉黑（秒）：0=立即，30=30 秒，180=3 分钟（默认）</summary>
    public int DeviceBanDelaySeconds
    {
        get => DeviceLimitPolicy.ParseDelay(_db.GetSetting("device_ban_delay_seconds"));
        set => _db.SetSetting("device_ban_delay_seconds", DeviceLimitPolicy.NormalizeDelay(value).ToString());
    }

    public bool TrustProxy
    {
        get => _db.GetSetting("trust_proxy") == "1";
        set => _db.SetSetting("trust_proxy", value ? "1" : "0");
    }

    public bool WizardDone
    {
        get => _db.GetSetting("wizard_done") == "1";
        set => _db.SetSetting("wizard_done", value ? "1" : "0");
    }

    /// <summary>webhook 内部 token（首次读取时生成并持久化）</summary>
    public string IngestToken
    {
        get
        {
            var t = _db.GetSetting("ingest_token");
            if (string.IsNullOrEmpty(t))
            {
                t = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
                _db.SetSetting("ingest_token", t);
            }
            return t;
        }
    }

    // ---- 主题统计 ----
    public bool TopicEnabled
    {
        get => _db.GetSetting("topic_enabled") == "1";
        set => _db.SetSetting("topic_enabled", value ? "1" : "0");
    }

    public string TopicName { get => _db.GetSetting("topic_name") ?? "FMO/RAW"; set => _db.SetSetting("topic_name", value); }
    public string TopicWebhookUrl { get => _db.GetSetting("topic_webhook_url") ?? ""; set => _db.SetSetting("topic_webhook_url", value); }
    public string? TopicPending { get => _db.GetSetting("topic_pending"); set => _db.SetSetting("topic_pending", value ?? ""); }
    public string? TopicFailed { get => _db.GetSetting("topic_failed"); set => _db.SetSetting("topic_failed", value ?? ""); }
}
