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
            return Fail($"run read failed: {before.Error}");

        if (before.Screen != "rewards")
            return Fail($"not on rewards screen (screen={before.Screen})");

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

        RunSnapshot after = WaitForChange(before, 2500, out bool changed);
        return new ActionOutcome
        {
            Ok = changed,
            Status = changed ? "selected" : "unverified",
            ClickedAt = at,
            ScreenBefore = before.Screen,
            ScreenAfter = after.Ok ? after.Screen : null,
            RewardsAfter = after.Rewards?.Items.Count,
            Reason = changed ? null : "state did not change after click",
        };
    }

    /// <summary>跳过当前整套奖励（点 ProceedButton，非终局时即 Skip；奖励已全领时也用它退出）。</summary>
    public ActionOutcome SkipRewards()
    {
        RunSnapshot before = _reader.ReadRun();
        if (!before.Ok)
            return Fail($"run read failed: {before.Error}");
        if (before.Screen != "rewards")
            return Fail($"not on rewards screen (screen={before.Screen})");

        ScreenPoint? proceed = before.Ui?.Proceed ?? before.Rewards?.ProceedScreen;
        if (proceed is null)
            return Fail("proceed button coordinate unavailable");

        ScreenPoint at = proceed;
        _input.Click(at.X, at.Y);

        RunSnapshot after = WaitForChange(before, 2500, out bool changed);
        return new ActionOutcome
        {
            Ok = changed,
            Status = changed ? "skipped" : "unverified",
            ClickedAt = at,
            ScreenBefore = before.Screen,
            ScreenAfter = after.Ok ? after.Screen : null,
            RewardsAfter = after.Rewards?.Items.Count,
            Reason = changed ? null : "state did not change after click",
        };
    }

    /// <summary>选卡屏（card_reward）选第 index 张。</summary>
    public ActionOutcome PickCardReward(int index)
    {
        RunSnapshot before = _reader.ReadRun();
        if (!before.Ok)
            return Fail($"run read failed: {before.Error}");
        if (before.Screen != "card_reward")
            return Fail($"not on card_reward screen (screen={before.Screen})");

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

        RunSnapshot after = WaitForChange(before, 2500, out bool changed);
        return new ActionOutcome
        {
            Ok = changed,
            Status = changed ? "selected" : "unverified",
            ClickedAt = at,
            ScreenBefore = before.Screen,
            ScreenAfter = after.Ok ? after.Screen : null,
            Reason = changed ? null : "state did not change after click",
        };
    }

    /// <summary>轮询重读，直到与 before 出现可观测差异（屏幕/奖励集合/已领取状态）。</summary>
    private RunSnapshot WaitForChange(RunSnapshot before, int timeoutMs, out bool changed)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        RunSnapshot last = before;
        while (Environment.TickCount64 < deadline)
        {
            Thread.Sleep(150);
            RunSnapshot now = _reader.ReadRun();
            if (!now.Ok)
                continue;
            last = now;
            if (HasChanged(before, now))
            {
                changed = true;
                return now;
            }
        }
        changed = false;
        return last;
    }

    private static bool HasChanged(RunSnapshot before, RunSnapshot after)
    {
        if (before.Screen != after.Screen)
            return true;

        RewardsPayload? b = before.Rewards;
        RewardsPayload? a = after.Rewards;
        if (b is null && a is null)
            return false;
        if (b is null || a is null)
            return true;
        if (b.SetId != a.SetId || b.Items.Count != a.Items.Count || a.ButtonsLeft != b.ButtonsLeft)
            return true;

        for (int i = 0; i < Math.Min(b.Items.Count, a.Items.Count); i++)
        {
            if (b.Items[i].Taken != a.Items[i].Taken)
                return true;
        }
        return false;
    }

    private static ActionOutcome Fail(string reason) => ActionOutcome.Fail(reason);
}
