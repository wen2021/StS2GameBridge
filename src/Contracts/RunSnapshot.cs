namespace GameBridge;

/// <summary>
/// 全流程快照契约（GET /api/run）：顶层 screen 判别 + run 元信息 + 各屏负载。
/// 判别树来源 docs/p0-screen-machine.md §9；字段路径来源 docs/p0-room-graphs.md。
/// 坐标一律为客户区像素（与 /api/state 一致）。
/// </summary>
public sealed record RunSnapshot
{
    public bool Ok { get; init; } = true;
    public string? Error { get; init; }
    public bool Attached { get; init; }

    /// <summary>粗粒度屏幕枚举（p0-screen-machine §9.4）。</summary>
    public string Screen { get; init; } = "unknown";
    /// <summary>细化信息：子态/栈顶/房间节点运行时类型名（如 NDeckUpgradeSelectScreen）。</summary>
    public string? ScreenDetail { get; init; }
    /// <summary>根场景运行时类型（NRun / NMainMenu / NLogoAnimation / null）。</summary>
    public string RootType { get; init; } = "";

    public RunFlags Flags { get; init; } = new();
    public RunMeta? Run { get; init; }
    public RunPlayer? Player { get; init; }
    public RoomInfo? Room { get; init; }
    /// <summary>当前屏的可点 UI 锚点（奖励屏 proceed 等）。</summary>
    public ScreenUi? Ui { get; init; }
    /// <summary>奖励屏/奖励栈负载（栈非空即给出，不限屏幕）。</summary>
    public RewardsPayload? Rewards { get; init; }
    /// <summary>选卡屏负载（screen=card_reward/card_select 时有）。</summary>
    public CardRewardPayload? CardReward { get; init; }
    /// <summary>战斗负载（screen=combat / combat_post / event_combat 时，等同 /api/state）。</summary>
    public CombatSnapshot? Combat { get; init; }
    /// <summary>仅 screen==map 时附带：整张地图有向图（含坐标）。</summary>
    public MapSnapshot? Map { get; init; }
    /// <summary>仅 screen==event/event_combat 时附带：事件对白/选项。</summary>
    public EventPayload? Event { get; init; }
    /// <summary>仅 screen==shop 时附带：货架条目（含费用）。</summary>
    public ShopPayload? Shop { get; init; }
    /// <summary>仅 screen==rest 时附带：休息处选项。</summary>
    public RestPayload? Rest { get; init; }
    /// <summary>仅 screen==treasure 时附带：宝箱/遗物选择。</summary>
    public TreasurePayload? Treasure { get; init; }
    /// <summary>仅 screen==card_select 时附带：选卡屏（候选/已选/约束）。</summary>
    public CardSelectPayload? CardSelect { get; init; }
    /// <summary>顶栏药水槽 UI（槽位坐标；popup 打开时附带 Use/Discard 按钮坐标）。</summary>
    public List<PotionSlotInfo> PotionSlots { get; init; } = new();
    /// <summary>NTargetManager.IsInSelection：当前是否处于瞄准态（药水/指向卡等待目标）。</summary>
    public bool Targeting { get; init; }
    /// <summary>仅 screen==relic_select 时附带：三选一遗物。</summary>
    public RelicSelectPayload? RelicSelect { get; init; }
    /// <summary>仅 screen==game_over 时附带：终局按钮坐标。</summary>
    public GameOverPayload? GameOver { get; init; }
    public RunEndInfo? End { get; init; }

    public static RunSnapshot Failure(string error, bool attached) => new()
    {
        Ok = false,
        Error = error,
        Attached = attached,
        Screen = "unknown",
    };
}

public sealed record RunFlags
{
    /// <summary>RunManager.IsChangingRooms（换房过渡权威标志）。</summary>
    public bool Transition { get; init; }
    /// <summary>模型栈空 或 房间模型/节点类型不对应。</summary>
    public bool RoomMismatch { get; init; }
    /// <summary>单向异常：CombatManager 在战斗中，但当前无战斗场景（NCombatRoom/事件内嵌战斗）。</summary>
    public bool CombatMismatch { get; init; }
    public bool RewardsComplete { get; init; }
    public bool MapTraveling { get; init; }
    public bool CombatPaused { get; init; }
    public bool RunPaused { get; init; }
    /// <summary>模型侧全员死亡（胜利假结局也为 true）。</summary>
    public bool GameOverModel { get; init; }
}

public sealed record RunMeta
{
    public string Seed { get; init; } = "";
    /// <summary>GameMode：1=Standard 2=Daily 3=Dread 4=Blitz。</summary>
    public int GameMode { get; init; }
    public string GameModeName { get; init; } = "";
    public int Ascension { get; init; }
    public int ActIndex { get; init; }
    public int ActFloor { get; init; }
    public int TotalFloor { get; init; }
    public string ActId { get; init; } = "";
    /// <summary>singleplayer | host | client | replay | unknown。</summary>
    public string NetMode { get; init; } = "unknown";
    public int PlayerCount { get; init; }
    public ulong? LocalNetId { get; init; }
}

public sealed record RunPlayer
{
    public ulong NetId { get; init; }
    public string Character { get; init; } = "";
    public int Hp { get; init; }
    public int MaxHp { get; init; }
    public int Block { get; init; }
    public int Gold { get; init; }
    public int MaxPotionSlots { get; init; }
    public List<RelicInfo> Relics { get; init; } = new();
    public List<PotionInfo> Potions { get; init; } = new();
    public int DeckCount { get; init; }
    public List<RunCardInfo> Deck { get; init; } = new();
}

public sealed record RelicInfo
{
    public string Id { get; init; } = "";
    public int Stack { get; init; }
    /// <summary>0=Normal 1=Active 2=Disabled。</summary>
    public int Status { get; init; }
}

public sealed record PotionInfo
{
    public int Slot { get; init; }
    public string Id { get; init; } = "";
    public bool Queued { get; init; }
}

public sealed record RunCardInfo
{
    public string Id { get; init; } = "";
    public bool Upgraded { get; init; }
    /// <summary>候选/卡组卡牌的可点击中心（客户区）；无 UI 锚点则 null。</summary>
    public ScreenPoint? Screen { get; init; }
}

/// <summary>当前屏幕的可点 UI 锚点。</summary>
public sealed record ScreenUi
{
    /// <summary>奖励屏 ProceedButton（非终局时为 Skip）客户区中心。</summary>
    public ScreenPoint? Proceed { get; init; }
}

public sealed record RoomInfo{
    /// <summary>模型运行时类型短名（CombatRoom/EventRoom/MerchantRoom/RestSiteRoom/TreasureRoom/MapRoom）。</summary>
    public string ModelType { get; init; } = "";
    /// <summary>房间节点运行时类型短名（NCombatRoom/NEventRoom/...）。</summary>
    public string NodeType { get; init; } = "";
    public int? Id { get; init; }
    public string ModelId { get; init; } = "";
}

public sealed record RewardsPayload
{
    public int SetId { get; init; }
    public bool DisallowSkipping { get; init; }
    /// <summary>关联房间运行时类型短名（可空）。</summary>
    public string RoomType { get; init; } = "";
    public List<RewardItem> Items { get; init; } = new();
    /// <summary>ProceedButton（=跳过整套奖励）客户区中心。</summary>
    public ScreenPoint? ProceedScreen { get; init; }
    /// <summary>已从 UI 上取走的按钮数（模型项可能仍在列表里但 SuccessfullySelected=true）。</summary>
    public int ButtonsLeft { get; init; }
}

public sealed record RewardItem
{
    public int Index { get; init; }
    /// <summary>gold | card | relic | potion | special_card | remove_card | upgrade_card | linked | other。</summary>
    public string Type { get; init; } = "other";
    public bool Taken { get; init; }
    /// <summary>该奖励当前是否还有可点的 UI 按钮（已领取则按钮已移除）。</summary>
    public bool Clickable { get; init; }
    public ScreenPoint? Screen { get; init; }

    public int? Gold { get; init; }
    public List<RunCardInfo>? Cards { get; init; }
    public string? Relic { get; init; }
    public string? Potion { get; init; }
    public string? Card { get; init; }
    public bool? CanSkip { get; init; }
    public bool? CanReroll { get; init; }
    /// <summary>LinkedRewardSet 子项。</summary>
    public List<RewardItem>? Children { get; init; }
}

public sealed record CardRewardPayload
{
    public List<RunCardInfo> Options { get; init; } = new();
    /// <summary>额外选项（如重掷/其它）按钮文字不可读时给 index。</summary>
    public int AlternativeCount { get; init; }
}

public sealed record RunEndInfo
{
    public bool HasRunEnded { get; init; }
    public bool IsAbandoned { get; init; }
    public long WinTime { get; init; }
    public bool? Win { get; init; }
    public bool? WasAbandoned { get; init; }
    public string? KilledByEncounter { get; init; }
    public string? KilledByEvent { get; init; }
}

/// <summary>全流程读取器抽象（ClrMD 实现与测试假实现都走这个接口）。</summary>
public interface IRunStateReader
{
    RunSnapshot ReadRun();
}
