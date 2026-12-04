namespace GameBridge;

/// <summary>
/// 全流程语义动作（P1：奖励屏选/跳过、选卡屏选卡）。
/// 纪律与批量出牌一致：执行前重读定位，执行后重读验证；失败返回明确状态，不猜不重试狂打。
/// </summary>
public sealed class RunActions
{
    private readonly IRunStateReader _reader;
    private readonly InputSender _input;

    public RunActions(IRunStateReader reader, InputSender input)
    {
        _reader = reader;
        _input = input;
    }

    /// <summary>领取第 index 项奖励（0 基，对应 rewards.items[i].index）。</summary>
    public ActionOutcome PickReward(int index)
    {
        RunSnapshot before = _reader.ReadRun();
        if (!before.Ok)
            return Fail($"run read failed: {before.Error}", Codes.StateReadFailed);

        if (before.Screen != "rewards")
            return Fail($"not on rewards screen (screen={before.Screen})", Codes.NotOnScreen);

        RewardsPayload? rewards = before.Rewards;
        if (rewards is null)
            return Fail("no rewards set on stack");

        RewardItem? item = rewards.Items.FirstOrDefault(i => i.Index == index);
        if (item is null)
            return Fail($"reward index {index} out of range (count={rewards.Items.Count})");

        if (!item.Clickable || item.Screen is null)
            return Fail($"reward {index} ({item.Type}) has no clickable button (already taken?)");

        ScreenPoint at = item.Screen;
        _input.Click(at.X, at.Y);

        RunSnapshot after = WaitForChange(before, Expected.RewardTaken(index), 2500, out bool applied);
        return new ActionOutcome
        {
            Ok = applied,
            Status = applied ? "selected" : "applied_but_unverified",
            ClickedAt = at,
            ScreenBefore = before.Screen,
            ScreenAfter = after.Ok ? after.Screen : null,
            RewardsAfter = after.Rewards?.Items.Count,
            Reason = applied ? null : $"declared transition '{Expected.RewardTaken(index).Name}' not observed after click",
            RetryAfterMs = applied ? null : 150,
            SnapshotAfter = after,
            InputSent = true,
        };
    }

    /// <summary>跳过当前整套奖励（点 ProceedButton，非终局时即 Skip；奖励已全领时也用它退出）。</summary>
    public ActionOutcome SkipRewards()
    {
        RunSnapshot before = _reader.ReadRun();
        if (!before.Ok)
            return Fail($"run read failed: {before.Error}", Codes.StateReadFailed);
        if (before.Screen != "rewards")
            return Fail($"not on rewards screen (screen={before.Screen})", Codes.NotOnScreen);

        ScreenPoint? proceed = before.Ui?.Proceed ?? before.Rewards?.ProceedScreen;
        if (proceed is null)
            return Fail("proceed button coordinate unavailable");

        ScreenPoint at = proceed;
        _input.Click(at.X, at.Y);

        RunSnapshot after = WaitForChange(before, Expected.RewardsLeft, 2500, out bool applied);
        return new ActionOutcome
        {
            Ok = applied,
            Status = applied ? "skipped" : "applied_but_unverified",
            ClickedAt = at,
            ScreenBefore = before.Screen,
            ScreenAfter = after.Ok ? after.Screen : null,
            RewardsAfter = after.Rewards?.Items.Count,
            Reason = applied ? null : $"declared transition '{Expected.RewardsLeft.Name}' not observed after click",
            RetryAfterMs = applied ? null : 150,
            SnapshotAfter = after,
            InputSent = true,
        };
    }

    /// <summary>选卡屏（card_reward）选第 index 张。</summary>
    public ActionOutcome PickCardReward(int index)
    {
        RunSnapshot before = _reader.ReadRun();
        if (!before.Ok)
            return Fail($"run read failed: {before.Error}", Codes.StateReadFailed);
        if (before.Screen != "card_reward")
            return Fail($"not on card_reward screen (screen={before.Screen})", Codes.NotOnScreen);

        CardRewardPayload? payload = before.CardReward;
        if (payload is null || payload.Options.Count == 0)
            return Fail("no card options found");

        if (index < 0 || index >= payload.Options.Count)
            return Fail($"card index {index} out of range (count={payload.Options.Count})");

        RunCardInfo option = payload.Options[index];
        if (option.Screen is null)
            return Fail($"card option {index} has no clickable coordinate");

        ScreenPoint at = option.Screen;
        _input.Click(at.X, at.Y);

        RunSnapshot after = WaitForChange(before, Expected.CardRewardTaken, 2500, out bool applied);
        return new ActionOutcome
        {
            Ok = applied,
            Status = applied ? "selected" : "applied_but_unverified",
            ClickedAt = at,
            ScreenBefore = before.Screen,
            ScreenAfter = after.Ok ? after.Screen : null,
            Reason = applied ? null : $"declared transition '{Expected.CardRewardTaken.Name}' not observed after click",
            RetryAfterMs = applied ? null : 150,
            SnapshotAfter = after,
            InputSent = true,
        };
    }

    /// <summary>卡牌奖励屏：点 SKIP 替代按钮（跳过本次卡牌奖励，卡组不变）。</summary>
    public ActionOutcome SkipCardReward()
    {
        RunSnapshot before = _reader.ReadRun();
        if (!before.Ok)
            return Fail($"run read failed: {before.Error}", Codes.StateReadFailed);
        if (before.Screen != "card_reward")
            return Fail($"not on card_reward screen (screen={before.Screen})", Codes.NotOnScreen);

        CardRewardAlternativeInfo? skip = before.CardReward?.Alternatives
            .FirstOrDefault(a => string.Equals(a.OptionId, "Skip", StringComparison.OrdinalIgnoreCase));
        if (skip is null)
            return Fail("skip alternative is not available on this card reward");
        if (skip.Screen is null)
            return Fail("skip alternative has no clickable coordinate", null, "not_ready");

        ScreenPoint at = skip.Screen;
        _input.Click(at.X, at.Y);

        RunSnapshot after = WaitForChange(before, Expected.CardRewardTaken, 2500, out bool applied);
        return new ActionOutcome
        {
            Ok = applied,
            Status = applied ? "skipped" : "applied_but_unverified",
            ClickedAt = at,
            ScreenBefore = before.Screen,
            ScreenAfter = after.Ok ? after.Screen : null,
            Reason = applied ? null : $"declared transition '{Expected.CardRewardTaken.Name}' not observed after click",
            RetryAfterMs = applied ? null : 150,
            SnapshotAfter = after,
            InputSent = true,
        };
    }

    /// <summary>卡牌奖励屏：点第 index 个非卡牌替代按钮（重掷 / 献祭…，index 来自 observe 的 card_alt:&lt;index&gt;）。</summary>
    public ActionOutcome PickCardAlternative(int index)
    {
        RunSnapshot before = _reader.ReadRun();
        if (!before.Ok)
            return Fail($"run read failed: {before.Error}", Codes.StateReadFailed);
        if (before.Screen != "card_reward")
            return Fail($"not on card_reward screen (screen={before.Screen})", Codes.NotOnScreen);

        CardRewardPayload? payload = before.CardReward;
        CardRewardAlternativeInfo? alt = payload?.Alternatives.FirstOrDefault(a => a.Index == index);
        if (alt is null)
            return Fail($"card alternative {index} out of range (count={payload?.Alternatives.Count ?? 0})");
        if (alt.Screen is null)
            return Fail($"card alternative {index} ({alt.OptionId}) has no clickable coordinate");

        ScreenPoint at = alt.Screen;
        _input.Click(at.X, at.Y);

        RunSnapshot after = WaitForChange(before, Expected.CardRewardTaken, 2500, out bool applied);
        return new ActionOutcome
        {
            Ok = applied,
            Status = applied ? "selected" : "applied_but_unverified",
            ClickedAt = at,
            ScreenBefore = before.Screen,
            ScreenAfter = after.Ok ? after.Screen : null,
            Reason = applied ? null : $"declared transition '{Expected.CardRewardTaken.Name}' not observed after click",
            RetryAfterMs = applied ? null : 150,
            SnapshotAfter = after,
            InputSent = true,
        };
    }

    /// <summary>轮询重读，直到观测到该动作**声明**的转换（不再用"任何差异"。</summary>
    private RunSnapshot WaitForChange(RunSnapshot before, Transition expected, int timeoutMs, out bool applied)
    {
        long deadline = Environment.TickCount64 + timeoutMs;
        RunSnapshot last = before;
        while (Environment.TickCount64 < deadline)
        {
            Thread.Sleep(150);
            RunSnapshot now = _reader.ReadRun();
            if (!now.Ok)
                continue;
            last = now;
            if (expected.Holds(before, now))
            {
                applied = true;
                return now;
            }
        }
        applied = false;
        return last;
    }

    private static ActionOutcome Fail(string reason, string? code = null, string status = "failed") =>
        ActionOutcome.Fail(reason, status, code);
}
