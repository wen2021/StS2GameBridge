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
    /// <summary>仅 screen==hand_select 时附带：战斗内手牌选择模式（NPlayerHand.SimpleSelect/UpgradeSelect）。</summary>
    public HandSelectPayload? HandSelect { get; init; }
    /// <summary>顶栏药水槽 UI（槽位坐标；popup 打开时附带 Use/Discard 按钮坐标）。</summary>
    public List<PotionSlotInfo> PotionSlots { get; init; } = new();
    /// <summary>NTargetManager.IsInSelection：当前是否处于瞄准态（药水/指向卡等待目标）。</summary>
    public bool Targeting { get; init; }
    /// <summary>仅 screen==relic_select 时附带：三选一遗物。</summary>
    public RelicSelectPayload? RelicSelect { get; init; }
    /// <summary>仅 screen==game_over 时附带：终局按钮坐标。</summary>
    public GameOverPayload? GameOver { get; init; }
    /// <summary>screen 属于主菜单族（menu*）时附带：层、按钮、角色列表。</summary>
    public MenuPayload? Menu { get; init; }
    /// <summary>screen==pause 时附带：暂停菜单按钮（含"放弃本局"）。</summary>
    public PausePayload? Pause { get; init; }
    /// <summary>screen==modal 时附带：通用确认弹窗的 yes/no 坐标。</summary>
    public ModalPayload? Modal { get; init; }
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
    /// <summary>卡牌实例地址（CardModel）；0 = 读不到。可直接查 /api/card-text?uid= 拿含数值的完整文本。</summary>
    public ulong Uid { get; init; }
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
    /// <summary>非卡牌选项（跳过 / 重掷 / 献祭…），顺序 = 游戏按钮顺序（_extraOptions 顺序）。</summary>
    public List<CardRewardAlternativeInfo> Alternatives { get; init; } = new();
    /// <summary>非卡牌选项数量（= <see cref="Alternatives"/>.Count，保留旧字段）。</summary>
    public int AlternativeCount { get; init; }
}

/// <summary>卡牌奖励屏的非卡牌选项（NCardRewardSelectionScreen._extraOptions[i]）。</summary>
public sealed record CardRewardAlternativeInfo
{
    /// <summary>在 _extraOptions / _rewardAlternativesContainer 中的序号（0 基）。</summary>
    public int Index { get; init; }
    /// <summary>游戏 OptionId（Skip / REROLL / SACRIFICE …，原样大小写；本地化 key = card_reward_ui/OPTION_&lt;大写&gt;.name）。</summary>
    public string OptionId { get; init; } = "";
    /// <summary>替代按钮客户区中心；null=按钮坐标读不到（observe 不输出该动作）。</summary>
    public ScreenPoint? Screen { get; init; }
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

/// <summary>
/// 主菜单族负载（screen=menu / menu.submenu / menu.patch_notes / menu.modal / menu.character_select）。
/// 字段来源（v0.114 full-decomp）：NMainMenu.<SubmenuStack>k__BackingField 的 Stack 栈顶决定层；
/// NMainMenu._readRunSaveResult 非空 ⇔ HasRunSave（RefreshButtons 据此切换三颗按钮可见性）。
/// </summary>
public sealed record MenuPayload
{
    /// <summary>main | singleplayer | character_select | patch_notes | modal | other | unknown。
    /// 默认 unknown（fail-closed）：读不到层就不给任何按钮，绝不退化成"看起来在主菜单"。</summary>
    public string Layer { get; init; } = "unknown";
    /// <summary>子菜单栈顶运行时类型短名（main 层为 null）。</summary>
    public string? LayerType { get; init; }
    /// <summary>补丁说明屏是否打开（打开时主菜单按钮全被盖住）。</summary>
    public bool PatchNotesOpen { get; init; }
    /// <summary>是否存在可继续的存档（主菜单 continue/abandon 与 singleplayer 互斥）。</summary>
    public bool HasSavedRun { get; init; }
    public List<MenuButtonInfo> Buttons { get; init; } = new();
    /// <summary>layer=character_select 时的角色按钮（顺序即 UI 顺序）。</summary>
    public List<MenuCharacterInfo> Characters { get; init; } = new();
    /// <summary>已选角色 id（未选为 null）。</summary>
    public string? SelectedCharacter { get; init; }
    /// <summary>Embark 是否可用（已选且该角色未锁定）。</summary>
    public bool CanConfirm { get; init; }
    /// <summary>当前激活难度（StartRunLobby.Ascension）。</summary>
    public int Ascension { get; init; }

    // ---- 诊断（layer=character_select 时用来定位"读不到角色"）----------------
    /// <summary>_charButtonContainer 的原生指针是否读到（false=屏还没挂树/字段空）。</summary>
    public bool CharacterContainerNative { get; init; }
    /// <summary>堆里找到且 NativePtr 映射成功的角色按钮数（旧字段，= NativeMapped）。</summary>
    public int CharacterButtonHandles { get; init; }
    /// <summary>FindInstances（含类型名后缀兜底）扫到的角色按钮托管实例数；与上面一起区分
    /// "没扫到实例" 与 "扫到了但 NativePtr 映射失败"。</summary>
    public int CharacterManagedHandles { get; init; }
    /// <summary>容器原生子节点数（0=按钮还没实例化）。</summary>
    public int CharacterContainerChildren { get; init; }
    /// <summary>容器里有子节点却一个角色都没解析出来 → 读不到（不是加载中），调用方应止损上报。</summary>
    public bool CharactersUnreadable { get; init; }
}

public sealed record MenuButtonInfo
{
    /// <summary>按钮语义 id（不含 "menu:" 前缀）：continue | abandon | singleplayer | multiplayer | settings |
    /// standard | daily | dread | blitz | custom | back | confirm | patch_notes_back | modal_yes | modal_no。</summary>
    public string Id { get; init; } = "";
    public string Label { get; init; } = "";
    public bool Enabled { get; init; } = true;
    public bool Visible { get; init; } = true;
    public ScreenPoint? Screen { get; init; }
}

public sealed record MenuCharacterInfo
{
    public int Index { get; init; }
    /// <summary>角色模型 id（如 IRONCLAD）。</summary>
    public string Id { get; init; } = "";
    /// <summary>未解锁：可以点但 Embark 会被禁用。</summary>
    public bool Locked { get; init; }
    public bool Selected { get; init; }
    /// <summary>"随机角色"按钮。</summary>
    public bool Random { get; init; }
    public ScreenPoint? Screen { get; init; }
}

/// <summary>暂停菜单（capstone type=4 → NPauseMenu）：按钮语义 id 与主菜单一致，不含坐标语义。</summary>
public sealed record PausePayload
{
    public List<MenuButtonInfo> Buttons { get; init; } = new();
}

/// <summary>通用确认弹窗（NModalContainer.OpenModal + NVerticalPopup）。</summary>
public sealed record ModalPayload
{
    /// <summary>弹窗运行时类型短名（如 NAbandonRunConfirmPopup）。</summary>
    public string Type { get; init; } = "";
    public ScreenPoint? Yes { get; init; }
    public ScreenPoint? No { get; init; }
}
