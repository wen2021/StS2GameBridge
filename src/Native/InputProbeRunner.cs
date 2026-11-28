namespace GameBridge;

/// <summary>
/// 后台输入通道探针（零副作用）：把手牌 hover 当作"游戏有没有收到鼠标事件"的观测点。
///
/// 步骤：
/// 1. 读一次手牌 holder 的原生地址与命中区中心，以及当前焦点 holder；
/// 2. 把鼠标移到客户区角落，让焦点回到"无"，避免上一次悬停造成的假阳性；
/// 3. 通过被测通道把鼠标移到目标 holder 中心；
/// 4. 再读焦点：等于目标 holder → 通道有效；没变 → 通道被忽略；变成别的 → 响应了但不对。
///
/// 全程只发 WM_MOUSEMOVE / 移动光标，不点任何东西，不改变游戏状态。
/// 同时记录物理光标与前台窗口前后状态，用来证明"后台通道没有抢光标/前台"。
/// </summary>
public static class InputProbeRunner
{
    public static InputProbeResult Run(
        GameWindow window,
        InputSender input,
        ClrmdStateReader reader,
        int? targetIndex = null,
        int waitMs = 250)
    {
        HandFocusProbe before = reader.ReadHandFocusProbe();
        if (!before.Ok)
        {
            return new InputProbeResult { Ok = false, Error = before.Error, Verdict = "no_holders" };
        }

        List<ProbeHolder> usable = before.Holders.Where(x => x.At is not null).ToList();
        if (usable.Count == 0)
        {
            string diag = $"combatRoom=0x{before.CombatRoom:X} hand=0x{before.Hand:X} "
                          + $"container=0x{before.Container:X} containerNative=0x{before.ContainerNative:X} "
                          + $"holders={before.Holders.Count}";
            return new InputProbeResult
            {
                Ok = false,
                Error = before.Holders.Count == 0
                    ? $"手牌 holder 容器读不到子节点（{diag}）"
                    : $"手牌 holder 都读不到命中区中心（{diag}）",
                Verdict = "no_holders",
            };
        }

        ProbeHolder target = targetIndex is { } wanted
            ? usable.FirstOrDefault(x => x.Index == wanted) ?? usable[usable.Count / 2]
            : usable[usable.Count / 2];

        // 前置：移到客户区左上角空白，清掉上一次的悬停焦点（这一步只影响 hover，不改变游戏状态）。
        input.MoveMouse(5, 5);
        Thread.Sleep(waitMs);
        HandFocusProbe reset = reader.ReadHandFocusProbe();
        bool focusReset = reset.Ok && reset.FocusedNative == 0;

        Native.GetCursorPos(out Native.POINT cursorBefore);
        IntPtr foregroundBefore = Native.GetForegroundWindow();

        ScreenPoint at = target.At!;
        bool inside = at.X >= 0 && at.Y >= 0
                      && at.X < window.ClientRect.Width && at.Y < window.ClientRect.Height;

        input.MoveMouse(at.X, at.Y);
        Thread.Sleep(waitMs);

        HandFocusProbe after = reader.ReadHandFocusProbe();
        Native.GetCursorPos(out Native.POINT cursorAfter);
        IntPtr foregroundAfter = Native.GetForegroundWindow();

        bool cursorMoved = cursorBefore.X != cursorAfter.X || cursorBefore.Y != cursorAfter.Y;
        bool stoleForeground = foregroundBefore != foregroundAfter;

        string verdict;
        bool ok;
        if (!after.Ok)
        {
            verdict = "error";
            ok = false;
        }
        else if (after.FocusedNative == target.Native)
        {
            verdict = "works";
            ok = true;
        }
        else if (after.FocusedNative == reset.FocusedNative)
        {
            verdict = "ignored";
            ok = false;
        }
        else
        {
            verdict = "wrong_target";
            ok = false;
        }

        return new InputProbeResult
        {
            Ok = ok,
            Error = after.Ok ? null : after.Error,
            Verdict = verdict,
            Channel = input.ChannelName,
            TargetIndex = target.Index,
            TargetScreen = at,
            ExpectedNative = target.Native,
            FocusedBefore = reset.Ok ? reset.FocusedNative : before.FocusedNative,
            FocusedAfter = after.FocusedNative,
            FocusReset = focusReset,
            CursorMoved = cursorMoved,
            ForegroundStolen = stoleForeground,
            TargetInsideClient = inside,
            Holders = before.Holders,
        };
    }
}
