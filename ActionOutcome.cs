namespace GameBridge;

/// <summary>
/// 执行层动作结果（RunActions / DecisionActions 共用）。
/// 坐标等 UI 细节只做调试字段，决策层不依赖。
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

    public static ActionOutcome Fail(string error) => new() { Ok = false, Error = error, Status = "rejected" };
}
