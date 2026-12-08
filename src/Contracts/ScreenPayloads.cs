namespace GameBridge;

/// <summary>
/// 四类房间屏（事件/商店/休息/宝箱）的负载契约（P3）。
/// 与奖励屏一致：只给"可决策的数据 + 可点坐标"，坐标仅执行层使用。
/// 字段路径见 docs/p0-room-graphs.md；读取实现见 ClrmdStateReader.Screens.cs。
/// </summary>

/// <summary>事件屏（screen=event / event_combat）。</summary>
public sealed record EventPayload
{
    /// <summary>default | combat | ancient | custom（来自布局节点运行时类型）。</summary>
    public string Kind { get; init; } = "default";
    public string ModelId { get; init; } = "";
    /// <summary>EventModel.IsFinished：true 时事件已结束，只剩一个合成 Proceed 选项。</summary>
    public bool IsFinished { get; init; }
    public List<EventOptionInfo> Options { get; init; } = new();
    /// <summary>事件内嵌商店（问号房 FakeMerchant）：商品/价格/坐标；普通事件为 null。</summary>
    public ShopPayload? Shop { get; init; }
}

public sealed record EventOptionInfo
{
    public int Index { get; init; }
    /// <summary>EventOption.TextKey（本地化 key 前缀）。</summary>
    public string TextKey { get; init; } = "";
    /// <summary>EventOption.Title 的 LocString key（如 XX.pages.INITIAL.options.YY.title）。</summary>
    public string TitleKey { get; init; } = "";
    public bool Locked { get; init; }
    /// <summary>是否是"继续"型选项（事件结束后唯一选项）。</summary>
    public bool Proceed { get; init; }
    public bool Chosen { get; init; }
    /// <summary>选项关联遗物（RelicModel.Id.Entry），无则 null。</summary>
    public string? Relic { get; init; }
    public ScreenPoint? Screen { get; init; }
}

/// <summary>商店屏（screen=shop）。</summary>
public sealed record ShopPayload
{
    /// <summary>MerchantInventory.IsOpen（货架是否已展开）。</summary>
    public bool IsOpen { get; init; }
    public int Gold { get; init; }
    /// <summary>点击商人打开货架（NMerchantRoom._merchantButton）；未展开时用。</summary>
    public ScreenPoint? OpenScreen { get; init; }
    public List<ShopEntryInfo> Entries { get; init; } = new();
    /// <summary>快速模式（Blitz）商店：条目来自 _blitzEntries / %BlitzSlots。</summary>
    public bool IsBlitz { get; init; }
    /// <summary>true=事件内嵌商店（screen=event、Event.Shop），动作 id 仍是 shop:&lt;i&gt;。</summary>
    public bool Embedded { get; init; }
    /// <summary>Blitz 剩余选择次数（非 Blitz 为 null）。</summary>
    public int? ChoicesRemaining { get; init; }
    /// <summary>返回按钮（关闭货架）客户区中心；读不到为 null。</summary>
    public ScreenPoint? BackScreen { get; init; }
    /// <summary>离开商店（ProceedButton）客户区中心。</summary>
    public ScreenPoint? ProceedScreen { get; init; }
}

public sealed record ShopEntryInfo
{
    /// <summary>本屏全局索引（顺序：card → colorless → relic → potion → removal），决策 id 用它。</summary>
    public int Index { get; init; }
    /// <summary>card | colorless | relic | potion | removal。</summary>
    public string Category { get; init; } = "";
    /// <summary>该分类内的局部索引。</summary>
    public int LocalIndex { get; init; }
    /// <summary>商品标识：卡牌/遗物/药水 ModelId；删卡服务为 remove_card。</summary>
    public string Item { get; init; } = "";
    /// <summary>卡牌条目的卡牌实例地址（非卡牌条目为 0）。</summary>
    public ulong Uid { get; init; }
    public int Cost { get; init; }
    public bool EnoughGold { get; init; }
    public bool Stocked { get; init; }
    public ScreenPoint? Screen { get; init; }
}

/// <summary>休息处屏（screen=rest）。</summary>
public sealed record RestPayload
{
    public List<RestOptionInfo> Options { get; init; } = new();
    /// <summary>跳过/离开按钮（剩余选项清空后出现）客户区中心。</summary>
    public ScreenPoint? ProceedScreen { get; init; }
}

public sealed record RestOptionInfo
{
    public int Index { get; init; }
    /// <summary>RestSiteOption.OptionId（HEAL/SMITH/MEND/...）。</summary>
    public string OptionId { get; init; } = "";
    public bool Enabled { get; init; } = true;
    public ScreenPoint? Screen { get; init; }
}

/// <summary>宝箱屏（screen=treasure）。</summary>
public sealed record TreasurePayload
{
    /// <summary>遗物选择界面是否展开（开箱之后）。</summary>
    public bool RelicCollectionOpen { get; init; }
    /// <summary>NTreasureRoom._proceedButtonState：0=None 1=Hidden 2=Skip 3=Proceed。</summary>
    public int ProceedState { get; init; }
    /// <summary>ProceedButton 当前文字是否为 Skip。</summary>
    public bool ProceedIsSkip { get; init; }
    public ScreenPoint? ChestScreen { get; init; }
    public ScreenPoint? ProceedScreen { get; init; }
    public List<TreasureRelicInfo> Relics { get; init; } = new();
    /// <summary>玩家数（TreasureRoomRelicSynchronizer._votes 条数；单人=1）。</summary>
    public int PlayerCount { get; init; }
    /// <summary>已投票人数（PlayerVote.voteReceived）。</summary>
    public int VotesReceived { get; init; }
    public bool LocalVoted { get; init; }
    /// <summary>本地玩家投的遗物 index（null=跳过或还没投）。</summary>
    public int? LocalVoteIndex { get; init; }
    /// <summary>本地已选但还有队友未选：此时不应再给可执行选项。</summary>
    public bool WaitingForOthers { get; init; }
}

public sealed record TreasureRelicInfo
{
    public int Index { get; init; }
    public string Id { get; init; } = "";
    public ScreenPoint? Screen { get; init; }
}

/// <summary>
/// 选卡屏（screen=card_select，P4）。
/// 语义全部来自模型/节点字段：候选牌 = NCardGrid._cards，已选 = _selectedCards，约束 = CardSelectorPrefs；
/// 坐标不进决策层。点击点由网格布局公式算出（不遍历卡牌节点）。
/// </summary>
public sealed record CardSelectPayload
{
    /// <summary>屏节点运行时类型短名（NDeckCardSelectScreen / NDeckUpgradeSelectScreen / ...）。</summary>
    public string Kind { get; init; } = "";
    public int MinSelect { get; init; }
    public int MaxSelect { get; init; }
    /// <summary>prefs 是否读到（false 时约束字段不可信）。</summary>
    public bool PrefsRead { get; init; }
    public bool Cancelable { get; init; }
    public int SelectedCount { get; init; }
    /// <summary>选满 MaxSelect 后自动进入预览态（NDeckCardSelectScreen 家族行为）。</summary>
    public bool PreviewActive { get; init; }
    /// <summary>主确认按钮可点（MinSelect != MaxSelect 且已选数 ≥ MinSelect，见 RefreshConfirmButtonVisibility）。</summary>
    public bool ConfirmEnabled { get; init; }
    public List<CardSelectCardInfo> Cards { get; init; } = new();
    /// <summary>NChooseABundleSelectionScreen：整组选牌（每项若干张卡）。</summary>
    public List<CardSelectBundleInfo> Bundles { get; init; } = new();
    /// <summary>跳过按钮（%SkipButton，CanSkip 时可用）。</summary>
    public ScreenPoint? SkipScreen { get; init; }
    public bool CanSkip { get; init; }
    /// <summary>主确认按钮（%Confirm）客户区中心；预览态下不可点。</summary>
    public ScreenPoint? ConfirmScreen { get; init; }
    /// <summary>预览态确认按钮（%PreviewConfirm / NDeckUpgrade|Enchant 的 single|multi PreviewConfirm）客户区中心。</summary>
    public ScreenPoint? PreviewConfirmScreen { get; init; }
    /// <summary>预览态取消按钮（退回选卡网格）；预览态下用它，不用被禁用的 %Close。</summary>
    public ScreenPoint? PreviewCancelScreen { get; init; }
    /// <summary>关闭/取消按钮（%Close，Cancelable 时可用）客户区中心。</summary>
    public ScreenPoint? CancelScreen { get; init; }
    /// <summary>网格可视区（客户区纵向范围与中心），执行层滚动判定用。</summary>
    public int? GridTopY { get; init; }
    public int? GridBottomY { get; init; }
    public ScreenPoint? GridCenter { get; init; }
}

/// <summary>独立三选一遗物屏（screen=relic_select，P4）。数据取 _relics（IReadOnlyList&lt;RelicModel&gt;）。</summary>
public sealed record RelicSelectPayload
{
    public List<RelicChoiceInfo> Relics { get; init; } = new();
    /// <summary>跳过按钮（"SkipButton"）中心。</summary>
    public ScreenPoint? SkipScreen { get; init; }
    /// <summary>是否已有选中的遗物（_relicSelected）。</summary>
    public bool Selected { get; init; }
}

public sealed record RelicChoiceInfo
{
    public int Index { get; init; }
    public string Id { get; init; } = "";
    /// <summary>遗物 holder 中心（客户区）。</summary>
    public ScreenPoint? Screen { get; init; }
}

/// <summary>终局屏（screen=game_over，P4）。结局数据在 run.end。</summary>
public sealed record GameOverPayload
{
    public ScreenPoint? ContinueScreen { get; init; }
    public ScreenPoint? ViewRunScreen { get; init; }
    public ScreenPoint? MainMenuScreen { get; init; }
    /// <summary>按钮是否已启用（NClickableControl._isEnabled）。终局动画期间为 false，此刻点击会被吞。</summary>
    public bool ContinueEnabled { get; init; }
    public bool ViewRunEnabled { get; init; }
    public bool MainMenuEnabled { get; init; }
    public bool? Win { get; init; }

    /// <summary>该 verb 的按钮此刻是否可点：有坐标且已启用。</summary>
    public bool CanPress(string verb) => verb switch
    {
        "continue" => ContinueScreen is not null && ContinueEnabled,
        "view_run" => ViewRunScreen is not null && ViewRunEnabled,
        "main_menu" => MainMenuScreen is not null && MainMenuEnabled,
        _ => false,
    };
}

/// <summary>顶栏药水槽（P4 药水动作）。坐标由 topbar → PotionContainer._holders 读取。</summary>
public sealed record PotionSlotInfo
{
    public int Index { get; init; }
    public string Id { get; init; } = "";
    /// <summary>药水槽中心（客户区）。</summary>
    public ScreenPoint? Screen { get; init; }
    /// <summary>popup 已打开时：%UseButton 中心。</summary>
    public ScreenPoint? PopupUseScreen { get; init; }
    /// <summary>popup 已打开时：%DiscardButton 中心。</summary>
    public ScreenPoint? PopupDiscardScreen { get; init; }
    /// <summary>已点 Use 并进入瞄准态（NPotionHolder._potionTargeting）。</summary>
    public bool Targeting { get; init; }
}

public sealed record CardSelectBundleInfo
{
    public int Index { get; init; }
    public List<string> CardIds { get; init; } = new();
    /// <summary>组中心（按 _bundleRow 中心 + 400 间距推算）。</summary>
    public ScreenPoint? Screen { get; init; }
}

public sealed record CardSelectCardInfo
{
    public int Index { get; init; }
    public string Id { get; init; } = "";
    /// <summary>卡牌实例地址（可直接喂 /api/card-text?uid=… 取含数值的完整文本）。</summary>
    public ulong Uid { get; init; }
    public bool Upgraded { get; init; }
    public bool Selected { get; init; }
    /// <summary>是否落在网格可视区内（false 时需滚动）。</summary>
    public bool Visible { get; init; }
    /// <summary>不可见时的方向：above | below | 空。</summary>
    public string Direction { get; init; } = "";
    /// <summary>按网格几何算出的点击中心（客户区）；不可见或算不出为 null。</summary>
    public ScreenPoint? Screen { get; init; }
}

/// <summary>
/// 战斗内手牌选择模式（screen=hand_select，v0.114 实测）：
/// 没有 overlay、没有网格，而是 NPlayerHand 进入 Mode.SimpleSelect / UpgradeSelect，
/// 手牌按数字键选中后落进 _selectedHandCardContainer，最后点 _selectModeConfirmButton 确认。
/// 此时出牌（play:）全部无效，必须走 select:* 协议。
///
/// 定位方式（v0.114 校正）：**不再用数字键**。数字键取的是 NPlayerHand.ActiveHolders
/// （= Holders.Where(IsVisibleInTree())），带过滤的选牌会把不合格的 holder 置为不可见，
/// 下标随之左移 → 数字键会静默选错牌。现在按 uid 点 holder 命中区，并用 _selectedCards 回读校验。
/// </summary>
public sealed record HandSelectPayload
{
    /// <summary>simple_select | upgrade_select。</summary>
    public string Mode { get; init; } = "";
    /// <summary>NPlayerHand._currentMode 原始值（2=SimpleSelect 3=UpgradeSelect）。</summary>
    public int ModeCode { get; init; }
    public int MinSelect { get; init; }
    public int MaxSelect { get; init; }
    /// <summary>prefs 是否读到（false 时约束字段不可信）。</summary>
    public bool PrefsRead { get; init; }
    public bool RequireManualConfirmation { get; init; }
    public bool Cancelable { get; init; }
    public int SelectedCount { get; init; }
    /// <summary>已选卡牌实例地址（uid），与 hand 卡片的 Uid 对应。</summary>
    public List<ulong> SelectedUids { get; init; } = new();
    /// <summary>NConfirmButton._isEnabled：选够 MinSelect 后才会滑出并可点。</summary>
    public bool ConfirmEnabled { get; init; }
    public ScreenPoint? ConfirmScreen { get; init; }
    /// <summary>取消入口（仅 Cancelable 时有；读不到为 null）。</summary>
    public ScreenPoint? CancelScreen { get; init; }

    /// <summary>触发屏：combat（NCombatRoom）| event（NEventRoom 内嵌战斗）。</summary>
    public string RoomKind { get; init; } = "";

    /// <summary>
    /// holder 容器子节点数是否与"手牌 - 已选"一致：false 时坐标不可信（cards[].screen 一律 null）。
    /// 正常选牌态下容器顺序 = 牌堆顺序，被选中的 holder 会移出手牌容器，所以可以按下标对齐。
    /// </summary>
    public bool LayoutExact { get; init; }

    /// <summary>候选手牌（容器顺序；不含已被选走的牌）。</summary>
    public List<HandSelectCardInfo> Cards { get; init; } = new();
}

public sealed record HandSelectCardInfo
{
    /// <summary>在 handSelect.cards[] 中的顺序（0 起；= holder 容器内顺序）。</summary>
    public int Index { get; init; }
    /// <summary>PlayerCombatState.Hand 的槽位（与 /api/state 的 hand[].slot 一致）；select:slot:&lt;N&gt; 用它。</summary>
    public int Slot { get; init; }
    /// <summary>卡牌实例地址（与 /api/state 的 hand[].uid 一致）；select:&lt;uid&gt; 用它。</summary>
    public ulong Uid { get; init; }
    public string Id { get; init; } = "";
    public bool Upgraded { get; init; }
    public bool Selected { get; init; }
    /// <summary>holder 命中区中心（客户区）。容器对齐失败时为 null（不猜坐标）。</summary>
    public ScreenPoint? Screen { get; init; }
    /// <summary>
    /// 能否被选中（holder 原生 visible）。**目前恒为 null**：原生 CanvasItem.visible 位尚未标定
    /// （见 docs/unified-state-recommendations.md D3）。null = 未知，不要当 true。
    /// 过滤型选牌时请按 uid 选、并依赖服务端的 uid 级校验。
    /// </summary>
    public bool? Visible { get; init; }
}
