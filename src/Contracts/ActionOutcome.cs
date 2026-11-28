using System.Text.Json.Serialization;

namespace GameBridge;

/// <summary>
/// 执行层动作结果（RunActions / DecisionActions 共用）。
/// 坐标等 UI 细节只做调试字段，决策层不依赖。
///
/// status 的语义（循环只用这三种反应）：
///   applied                  —— 点击已生效，且**声明的转换**被观测到；用 <see cref="State"/> 继续。
///   applied_but_unverified   —— 输入已发出，但超时没观测到声明转换；必须重读，绝不盲目重点。
///   not_ready                —— 没发输入：游戏过渡中 / 按钮未启用；等 retryAfterMs 后重读，选择仍有效。
///   stale_choice             —— 没发输入：id 指向的实体已消失或屏幕已变；丢弃该选择，重读后重选。
///   failed                   —— 没发输入：真错误（id 非法 / 参数错 / 附加断开）。
/// </summary>
public sealed record ActionOutcome
{
    public bool Ok { get; init; }
    public string? Error { get; init; }
    public string Status { get; init; } = "";
    public string? Reason { get; init; }
    public string? ScreenBefore { get; init; }
    public string? ScreenAfter { get; init; }
    public ScreenPoint? ClickedAt { get; init; }
    public int? RewardsAfter { get; init; }

    /// <summary>not_ready / unverified 时建议的重读间隔。</summary>
    public int? RetryAfterMs { get; init; }

    /// <summary>动作结束时读到的那份快照（用于派生 <see cref="State"/>，不序列化）。</summary>
    [JsonIgnore]
    public RunSnapshot? SnapshotAfter { get; init; }

    /// <summary>动作结束后的决策视图（= 下一次循环该看到的东西），由 DecisionActions 填充。</summary>
    public ObserveSnapshot? State { get; init; }

    /// <summary>是否发过输入（区分"没动手"与"动了手但没验证到"）。</summary>
    public bool InputSent => Status is "applied" or "applied_but_unverified";

    public static ActionOutcome Fail(string error, string status = "failed") =>
        new() { Ok = false, Error = error, Status = status, Reason = error };
}
