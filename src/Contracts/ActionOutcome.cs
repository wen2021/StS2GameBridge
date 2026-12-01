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

    /// <summary>
    /// 可判别的失败原因（程序分支用它，<see cref="Reason"/> 给人看）。
    /// 取值见 <see cref="Codes"/>；未归类时为 null（调用方回落到 status）。
    /// </summary>
    public string? Code { get; init; }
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

    /// <summary>
    /// 是否发过输入（点击/按键）。**由生产端显式声明**：status 是开放的具体动词表，
    /// 用字符串白/黑名单反推必然追不上（`skipped` 有的路径表示"点了且验证成功"，有的表示"没发输入"）。
    /// </summary>
    public bool InputSent { get; init; }

    public static ActionOutcome Fail(string error, string status = "failed", string? code = null) =>
        new() { Ok = false, Error = error, Status = status, Reason = error, InputSent = false, Code = code };
}

/// <summary>
/// 失败码字典：只放"调用方真的会用分支处理"的几类，不追求穷举。
/// 新增时同步 docs/bridge-state-api.md §9.2。
/// </summary>
public static class Codes
{
    /// <summary>游戏窗口不在前台且抢不到前台：输入被拒绝，局面未变。</summary>
    public const string WindowFocusFailed = "window_focus_failed";
    /// <summary>找不到游戏进程/窗口（游戏没开或已退出）。</summary>
    public const string GameProcessMissing = "game_process_missing";
    /// <summary>target 指向的敌人/卡牌不存在或已死亡。</summary>
    public const string TargetNotFound = "target_not_found";
    /// <summary>输入已发出，但没观测到该动作声明的转换（需要重读，不要重点）。</summary>
    public const string VerifyFailed = "verify_failed";
    /// <summary>当前不在该动作要求的屏幕上（选择已过期，重读后重选）。</summary>
    public const string NotOnScreen = "not_on_screen";
    /// <summary>选择数量已达上限。</summary>
    public const string SelectionFull = "selection_full";
    /// <summary>这张牌已经在已选集合里（不是新选择）。</summary>
    public const string AlreadySelected = "already_selected";
    /// <summary>调用方给的 stateVersion 无法解析。</summary>
    public const string BadVersion = "bad_version";
    /// <summary>读状态失败（附加到了进程但读取报错）。</summary>
    public const string StateReadFailed = "state_read_failed";
    /// <summary>预览态确认按钮读不到有效坐标（按钮未挂树/坐标在窗口外）。</summary>
    public const string PreviewConfirmUnavailable = "preview_confirm_unavailable";
    /// <summary>预览态取消按钮读不到有效坐标（按钮未挂树/坐标在窗口外）。</summary>
    public const string PreviewCancelUnavailable = "preview_cancel_unavailable";
    /// <summary>这张牌此刻打不出（费用不足/被费用 hook 禁打/费用无法确认）；局面未变。</summary>
    public const string CardUnplayable = "card_unplayable";
}
