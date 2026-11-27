namespace GameBridge;

/// <summary>
/// 把「游戏操作」翻译成具体输入。
///
/// 键位来自游戏设置（settings.save 的 keyboard_mapping）：
///   1..9,0 选第 N 张手牌（mega_select_card_N）
///   Down   打出/放开选中的牌（mega_release_card）
///   E      结束回合（ui_end_turn）
///   Enter  确认（ui_confirm）
///   Escape 取消（ui_cancel）
///   Space  选择（ui_select）
///   M      地图（mega_view_map）
/// 这些都可以在 <see cref="KeyMap"/> 里改。
/// </summary>
public sealed class GameActions
{
    private readonly GameWindow _window;
    private readonly InputSender _input;

    public GameActions(GameWindow window, InputSender input)
    {
        _window = window;
        _input = input;
    }

    public KeyMap Keys { get; } = new();

    /// <summary>选一张手牌（0 基下标）。</summary>
    public void SelectCard(int index)
        => _input.PressKey(Keys.CardKey(index));

    /// <summary>把选中的牌打出去（无目标牌直接这样就能出）。</summary>
    public void ReleaseCard()
        => _input.PressKey(Keys.ReleaseCard);

    /// <summary>切换目标（左右方向键）。</summary>
    public void MoveTarget(int steps)
    {
        var key = steps >= 0 ? Keys.TargetRight : Keys.TargetLeft;
        for (int i = 0; i < Math.Abs(steps); i++)
        {
            _input.PressKey(key);
            Thread.Sleep(80);
        }
    }

    /// <summary>
    /// 打出手牌：选牌 → 可选地切目标 → 放下打出。
    /// target 为相对偏移（0 = 默认目标，1 = 右移一个，-1 = 左移一个）。
    /// 注意：实测有目标的牌（打击/痛击等）按 Down 不会打出，要用鼠标点目标；
    /// 无目标的牌（防御等）选完直接 Down 即可。
    /// </summary>
    public void PlayCard(int index, int target = 0, int waitMs = 180)
    {
        SelectCard(index);
        Thread.Sleep(waitMs);

        if (target != 0)
        {
            MoveTarget(target);
        }

        ReleaseCard();
    }

    /// <summary>
    /// 打出手牌并点选目标（实测可用的出牌方式）：
    /// 数字键选牌 → 等目标界面出现 → 在客户区坐标 (x,y) 点一下。
    /// </summary>
    public void PlayCardAt(int index, int x, int y, int waitMs = 450)
    {
        SelectCard(index);
        Thread.Sleep(waitMs);
        _input.Click(x, y);
    }

    public void EndTurn() => _input.PressKey(Keys.EndTurn);
    public void Confirm() => _input.PressKey(Keys.Confirm);
    public void Cancel() => _input.PressKey(Keys.Cancel);
    public void Select() => _input.PressKey(Keys.Select);
    public void OpenMap() => _input.PressKey(Keys.Map);

    /// <summary>按顺序按一串键（用于组合操作/调试）。</summary>
    public void PressSequence(IEnumerable<string> keys, int gapMs = 120)
    {
        foreach (var k in keys)
        {
            _input.PressKey(k);
            Thread.Sleep(gapMs);
        }
    }
}

/// <summary>可配置键位表。</summary>
public sealed class KeyMap
{
    public string ReleaseCard { get; set; } = "Down";
    public string EndTurn { get; set; } = "E";
    public string Confirm { get; set; } = "Enter";
    public string Cancel { get; set; } = "Escape";
    public string Select { get; set; } = "Space";
    public string Map { get; set; } = "M";
    public string TargetLeft { get; set; } = "Left";
    public string TargetRight { get; set; } = "Right";

    /// <summary>手牌 0..9 对应的按键：1..9 然后 0。</summary>
    public string CardKey(int index0)
        => index0 is >= 0 and <= 9
            ? ((index0 + 1) % 10).ToString()
            : throw new ArgumentOutOfRangeException(nameof(index0), "手牌下标只支持 0-9");
}