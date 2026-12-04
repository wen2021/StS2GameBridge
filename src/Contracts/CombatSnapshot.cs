namespace GameBridge;

/// <summary>
/// 战斗快照契约（见 docs/bridge-state-api.md）。
/// StateReader 实现产出这些记录；SequencePlayer 与 HTTP 层消费它们。
/// 所有坐标为客户区像素；uid 为托管对象地址（进程内稳定，跨进程重启失效）。
/// </summary>
public sealed record CombatSnapshot
{
    public bool Ok { get; init; } = true;
    public string? Error { get; init; }
    public bool Attached { get; init; }
    public bool InCombat { get; init; }
    public int Turn { get; init; }
    public bool PlayerTurn { get; init; }
    /// <summary>玩家回合阶段：None=0 Start=1 AutoPrePlay=2 Play=3 AutoPostPlay=4 End=5。</summary>
    public int Phase { get; init; }
    /// <summary>本地玩家是否已点"结束回合"（多人下等队友时仍为 true）。</summary>
    public bool LocalEndTurnReady { get; init; }
    /// <summary>已结束回合的玩家数（CombatTurnState.PlayersReadyToEndTurn）。</summary>
    public int PlayersReadyToEndTurn { get; init; }
    /// <summary>玩家方人数（_allies 数量；单人=1）。</summary>
    public int PlayerCount { get; init; }
    public PlayerSnapshot? Player { get; init; }
    /// <summary>多人局队友（_allies 中排除本地 Creature 与宠物）；单人局/非战斗为空数组，字段始终存在。</summary>
    public List<AllySnapshot> Allies { get; init; } = new();
    public List<CardSnapshot> Hand { get; init; } = new();
    public List<EnemySnapshot> Enemies { get; init; } = new();
    public PileSnapshot Piles { get; init; } = new();
    /// <summary>当前是否处于瞄准态（GlobalUi.TargetManager._targetMode != 0，指向牌/药水等待目标）。</summary>
    public bool Targeting { get; init; }
    /// <summary>false=瞄准态读取链断（不在 NRun/GlobalUi 或 TargetManager 未挂）；此时不要用 <see cref="Targeting"/> 判断。</summary>
    public bool TargetingKnown { get; init; }
}

public sealed record PlayerSnapshot
{
    public int Hp { get; init; }
    public int MaxHp { get; init; }
    public int Block { get; init; }
    public int Energy { get; init; }
    public int MaxEnergy { get; init; }
    public List<PowerSnapshot> Powers { get; init; } = new();
}

/// <summary>队友快照（多人局其他玩家；本地玩家在 Player，宠物不算队友）。
/// 顺序 = _allies 顺序（去掉本地）；死亡队友保留，Alive=false。</summary>
public sealed record AllySnapshot
{
    public ulong NetId { get; init; }
    public uint? CombatId { get; init; }
    public string Character { get; init; } = "";
    public int Hp { get; init; }
    public int MaxHp { get; init; }
    public int Block { get; init; }
    public bool Alive { get; init; }
    public List<PowerSnapshot> Powers { get; init; } = new();
}

public sealed record PowerSnapshot
{
    public string Id { get; init; } = "";
    public int Amount { get; init; }
}

public sealed record CardSnapshot
{
    /// <summary>当前手牌序号（0 基），对应数字键 slot+1。</summary>
    public int Slot { get; init; }
    /// <summary>托管对象地址，稳定实例 id。</summary>
    public ulong Uid { get; init; }
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    /// <summary>印刷基础费用。</summary>
    public int Cost { get; init; }
    /// <summary>当前生效费用（_base + 本地修正重放；X 卡=当前能量）。</summary>
    public int CurrentCost { get; init; }
    public bool CostsX { get; init; }
    /// <summary>enemy | none | all | self | ally（TargetType 映射）。</summary>
    public string Target { get; init; } = "none";
    /// <summary>attack | skill | power | status | curse | quest。</summary>
    public string Type { get; init; } = "";
    /// <summary>当前显示伤害（_previewValue，含 hook 修正的最近显示值）。</summary>
    public int Damage { get; init; }
    /// <summary>基础伤害（_baseValue）。</summary>
    public int DamageBase { get; init; }
    public int Block { get; init; }
    public bool Upgraded { get; init; }
    public List<string> Keywords { get; init; } = new();
    /// <summary>true=当前费用已按游戏完整规则重放（_base→本地修正→全局 hook）；
    /// false 时 <see cref="CurrentCost"/> 只是下界，不要据此给出"可打出"。</summary>
    public bool CostVerified { get; init; }
    public bool Playable { get; init; }
    /// <summary>不可打出的可判别原因：unplayable_keyword | cost_unverified | not_enough_energy | turn_phase；
    /// 可打出时为 null。</summary>
    public string? PlayableReason { get; init; }
    /// <summary>打出后变形目标卡 id（_transformIntoAfterPlay），无则 null。</summary>
    public string? TransformsInto { get; init; }
}

public sealed record EnemySnapshot
{
    public int Slot { get; init; }
    public ulong Uid { get; init; }
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public int Hp { get; init; }
    public int MaxHp { get; init; }
    public int Block { get; init; }
    public bool Alive { get; init; }
    public IntentSnapshot? Intent { get; init; }
    public List<PowerSnapshot> Powers { get; init; } = new();
    /// <summary>客户区坐标（可点击）；null=未解出，见 ScreenSource / PositionError。</summary>
    public ScreenPoint? Screen { get; init; }
    /// <summary>锚点来源：bounds | centerpos | hitbox | origin | native | null。</summary>
    public string? ScreenSource { get; init; }
    /// <summary>true=NCreature 节点已找到；false 时坐标必为 null。</summary>
    public bool NodeMapped { get; init; }
    /// <summary>坐标解不出时的原因（creature_node_missing / position_outside_client / no_anchor …）。</summary>
    public string? PositionError { get; init; }
    /// <summary>战斗内目标 id（Creature.CombatId）。</summary>
    public uint? CombatId { get; init; }
}

public sealed record ScreenPoint
{
    public int X { get; init; }
    public int Y { get; init; }
}

public sealed record IntentSnapshot
{
    /// <summary>attack | multi-attack | defend | buff | debuff | heal | escape | summon | sleep | stun | status | death | unknown。</summary>
    public string Type { get; init; } = "unknown";
    /// <summary>单段伤害；null=未知（动态委托闭包读不到），不要当 0 使用。</summary>
    public int? Value { get; init; }
    /// <summary>攻击段数；null=未知（动态次数闭包读不到）；非攻击意图为 null。</summary>
    public int? Hits { get; init; }
}

public sealed record PileSnapshot
{
    public int Draw { get; init; }
    public int Discard { get; init; }
    public int Exhaust { get; init; }
}

/// <summary>牌堆里的一张牌（/api/piles 用；不含坐标，不进高频快照）。</summary>
public sealed record CardRefSnapshot
{
    public string Id { get; init; } = "";
    public bool Upgraded { get; init; }
    /// <summary>印刷基础费用（-1=本回合不可打出，见 docs §4.3）。</summary>
    public int Cost { get; init; }
    public string Type { get; init; } = "";
}

/// <summary>战斗三个牌堆的完整内容（按需读取）。</summary>
public sealed record PileContentsSnapshot
{
    public bool Ok { get; init; } = true;
    public string? Error { get; init; }
    public List<CardRefSnapshot> Draw { get; init; } = new();
    public List<CardRefSnapshot> Discard { get; init; } = new();
    public List<CardRefSnapshot> Exhaust { get; init; } = new();
}

/// <summary>牌堆内容读取能力（ClrmdStateReader 实现；测试假读器可不实现）。</summary>
public interface IPileReader
{
    PileContentsSnapshot ReadPiles();
}

/// <summary>状态读取器抽象：ClrMD 实现与（测试用）假实现都走这个接口。</summary>
public interface IStateReader
{
    /// <summary>读一份快照。内部处理附加/重附加；失败返回 Ok=false。</summary>
    CombatSnapshot Read();
}