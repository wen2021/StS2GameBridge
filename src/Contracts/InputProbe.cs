namespace GameBridge;

/// <summary>探针用：一张手牌的 holder 位置（只读，不产生任何游戏状态变化）。</summary>
public sealed record ProbeHolder
{
    public int Index { get; init; }

    /// <summary>holder 节点的**原生**地址（与 <see cref="HandFocusProbe.FocusedNative"/> 同域，可直接比较）。</summary>
    public ulong Native { get; init; }

    /// <summary>命中区中心（客户区）；读不到为 null。</summary>
    public ScreenPoint? At { get; init; }
}

/// <summary>手牌焦点快照：用来验证"后台通道的鼠标事件有没有被游戏处理"。</summary>
public sealed record HandFocusProbe
{
    public bool Ok { get; init; }
    public string? Error { get; init; }

    /// <summary>当前焦点 holder 的原生地址；0 = 没有焦点。</summary>
    public ulong FocusedNative { get; init; }

    public List<ProbeHolder> Holders { get; init; } = new();

    // 诊断：读不到时能直接看出断在哪一环。
    public ulong CombatRoom { get; init; }
    public ulong Hand { get; init; }
    public ulong Container { get; init; }
    public ulong ContainerNative { get; init; }
}

/// <summary>
/// 输入通道探针结果。<see cref="Verdict"/> 取值：
/// works（后台事件被处理）/ ignored（发了但游戏没反应）/ wrong_target（响应了但不对）/
/// no_holders（不在战斗或手牌不可读）/ error。
/// </summary>
public sealed record InputProbeResult
{
    public bool Ok { get; init; }
    public string? Error { get; init; }
    public string Verdict { get; init; } = "";

    public string Channel { get; init; } = "";
    public int TargetIndex { get; init; }
    public ScreenPoint? TargetScreen { get; init; }
    public ulong ExpectedNative { get; init; }

    public ulong FocusedBefore { get; init; }
    public ulong FocusedAfter { get; init; }

    /// <summary>焦点是否被清空过（前置步骤把鼠标移到空白处）。</summary>
    public bool FocusReset { get; init; }

    /// <summary>物理光标是否被移动过（后台通道必须为 false）。</summary>
    public bool CursorMoved { get; init; }

    /// <summary>前台窗口是否被抢走（后台通道必须为 false）。</summary>
    public bool ForegroundStolen { get; init; }

    /// <summary>目标是否落在客户区内（false 说明坐标本身不可点，与通道无关）。</summary>
    public bool TargetInsideClient { get; init; }

    /// <summary>本次读到的手牌 holder（诊断用）。</summary>
    public List<ProbeHolder> Holders { get; init; } = new();
}
