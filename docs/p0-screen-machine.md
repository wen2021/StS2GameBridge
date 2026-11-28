# P0 — Slay the Spire 2 v0.114.0 屏幕状态机勘察（IL 核实）

- 目的：为统一快照 `GET /api/run` 的顶层 `screen` 判别字段提供**可抄的只读字段链 + 决策树**。
- 来源：全部结论出自 `docs/full-decomp/<命名空间目录>/<类型名>.cs`（0.114 全量反编译，权威）。下文引用简写为 `类型名.cs L行号`，完整路径见 §12 来源索引。**未使用根目录 `decomp/`（0.113.1 过期）。**
- 读取约定：遵循 `docs/state-map.md` §0 —— 自动属性读 `<Prop>k__BackingField`；静态单例读静态 `<Instance>k__BackingField`；主构造函数捕获参数 `<param>P`；虚属性无实例字段（按运行时类型/MethodTable 名判别）；`List<T>` = `_items`+`_size`；Godot 节点 `Visible`/`Position` 等是原生属性，托管侧无字段（只有 `NativePtr`）。
- 只读勘察：未运行游戏、未附加进程、未改游戏文件。标 **UNVERIFIED** 的条目需活体验证（§11）。

---

## 1. 结论速览

1. **权威"当前屏幕"表达是 `ActiveScreenContext.GetCurrentScreen()`**（`ActiveScreenContext.cs L41-139`）：一个**按优先级现算的函数**，横跨 5 套屏幕系统（modal / 主菜单 submenu / capstone / map / overlay / 房间）。**没有缓存字段、没有屏幕枚举**——外部快照必须按 §9 决策树重放这条优先级链。
2. 游戏有两层场景容器：`NGame.RootSceneContainer._currentScene`（**NMainMenu / NRun / NLogoAnimation** 三选一，决定 menu vs 局内）与 `NRun._roomContainer._currentScene`（**当前房间节点**，NCombatRoom/NEventRoom/…）。两者都是普通字段 `NSceneContainer._currentScene`（`NSceneContainer.cs L47`）。
3. 局内覆盖层有 4 套独立系统，判别字段各自独立：
   - **modal**：`NModalContainer.<OpenModal>k__BackingField`（静态单例，FTUE/确认弹窗）；
   - **capstone**：`NGlobalUi.<CapstoneContainer>k__BackingField.<CurrentCapstoneScreen>k__BackingField`（暂停菜单/设置/图鉴/牌堆查看/牌组查看）；
   - **map**：`NGlobalUi.<MapScreen>k__BackingField.<IsOpen>k__BackingField`（地图不是 overlay，是 GlobalUi 的一部分）；
   - **overlay**：`NGlobalUi.<Overlays>k__BackingField._overlays`（List，末元素=栈顶；奖励屏/选卡屏/**game_over** 都在这）。
4. **游戏结束屏 `NGameOverScreen` 是 overlay**（`NGameOverScreen.cs L47`），不是房间也不是 capstone；触发时 `RunManager.State` **仍非 null**（`NRun.cs L242-247`、`CreatureCmd.cs L692`）。
5. **奖励屏 `NRewardsScreen` 也是 overlay**，叠在仍然存在的 CombatRoom 节点上；战斗结束后 `NCombatRoom.<Mode>k__BackingField` **不会**变成 FinishedCombat（该值只在读档预完成战斗创建时使用，`CombatRoom.cs L239`）——判"战斗已结束"要用 `CombatManager._turnState.<IsInProgress>k__BackingField == false` + overlay 栈。
6. **纠正 state-map §1**：`NGame.Instance` 在主菜单时**不置 null**。全量反编译中唯一置 null 处是测试专用 `NGame.Reset()`（`NGame.cs L971-975`）；正常流程 `_EnterTree` 赋值后常驻（`NGame.cs L541`）。主菜单时为 null 的是 **`NRun.Instance`**（= `NGame.Instance?.CurrentRunNode`，计算属性，`NRun.cs L148`）与 `RunManager.State`（CleanUp 末尾置 null，`RunManager.cs L1772`）。→ 列入 §11 活体复核。
7. 官方自动游玩框架 **AutoSlay** 的判别语义（§7）与本文决策树一致：房间用 `RunState.CurrentRoom.RoomType`（模型侧），覆盖屏用 `NOverlayStack.Peek()` 的**运行时类型**，战斗用 `CombatManager.IsInProgress`，地图用 `NMapScreen.IsOpen`。
8. **`NetScreenType`**（`NetScreenType.cs L6-65`，15 值）是联机屏幕同步分类，可借鉴为 `/api/run` 枚举基础，但它是"覆盖层分类"，房间类型需另用 `RoomType`（§8.1）展开。注意 `ScreenStateTracker` 的缓存字段**只在多人联局更新**，单人不可用（§8.3）。

---

## 2. 屏幕上下文机制：ActiveScreenContext（勘察项 1）

### 2.1 类型与静态入口

`MegaCrit.Sts2.Core.Nodes.Screens.ScreenContext.ActiveScreenContext`（`ActiveScreenContext.cs`）：

| 成员 | 行号 | 说明 |
|---|---|---|
| `private static ActiveScreenContext? _instance` | L21 | **普通静态字段**（不是自动属性！读法：类型静态字段 `_instance`，可能为 null 直到首次访问） |
| `Instance => _instance ?? (_instance = new ...)` | L23 | 惰性单例 |
| `event Action? Updated` | L29 | 屏幕可能变化时广播（各栈 Push/Pop/Open/Close 后调 `Update()`） |
| `GetCurrentScreen()` | L41-139 | **权威判别函数**，返回 `IScreenContext?`，现算无缓存 |
| `IsCurrent(screen)` | L141-144 | `screen == GetCurrentScreen()` |

`IScreenContext`（`IScreenContext.cs L9-21`）只有 `DefaultFocusedControl`/`FocusedControlFromTopBar` 两个焦点属性，**无状态字段**。`ScreenContextUtils.UpdateControllerNavEnabled`（`ScreenContextUtils.cs L12-24`）只做手柄焦点使能，与判别无关。

**结论**：它是权威"当前屏幕"表达，但外部不能读一个字段拿到结果——必须重放下面的优先级链（§9 决策树即其字段化版本）。

### 2.2 GetCurrentScreen 优先级链（IL 逐行核实）

按顺序短路返回（`ActiveScreenContext.cs L41-139`）：

| 序 | 条件（属性级） | 返回 | 行号 |
|---|---|---|---|
| 1 | `NGame.Instance?.FeedbackScreen != null && .Visible` | FeedbackScreen | L43-46 |
| 2 | `NModalContainer.Instance?.OpenModal != null` | OpenModal | L47-50 |
| 3 | `NGame.Instance?.InspectCardScreen != null && .Visible` | InspectCardScreen | L51-54 |
| 4 | `NGame.Instance?.InspectRelicScreen != null && .Visible` | InspectRelicScreen | L55-58 |
| 5 | `NGame.Instance?.LogoAnimation != null` | LogoAnimation | L59-62 |
| 6 | `NGame.Instance?.MainMenu != null` | 见 6a-6c | L63-80 |
| 6a | `mainMenu.PatchNotesScreen.IsOpen` | PatchNotesScreen | L66-69 |
| 6b | `mainMenu.SubmenuStack.SubmenusOpen` → `Peek()`；若 Peek 是 `NTimelineScreen` 且 `CurrentUnlockScreen != null` 则返回后者 | submenu 栈顶 | L70-78 |
| 6c | 否则 | MainMenu | L79 |
| 7 | `NRun.Instance != null`（= `NGame.Instance?.CurrentRunNode`） | 见 7a-7h | L81-137 |
| 7a | `NCapstoneContainer.Instance.CurrentCapstoneScreen != null` | capstone 屏 | L84-87 |
| 7b | `NMapScreen.Instance.IsOpen` | MapScreen | L88-91 |
| 7c | `NOverlayStack.Instance.ScreenCount > 0` | `Peek()`（overlay 栈顶） | L92-95 |
| 7d | `instance.EventRoom != null`：`CustomEventNode != null` → 其 `CurrentScreenContext`；`Layout is NCombatEventLayout` → `HasCombatStarted ? EmbeddedCombatRoom : EventRoom`；否则 EventRoom | 事件屏 | L96-111 |
| 7e | `instance.CombatRoom != null` | CombatRoom | L112-115 |
| 7f | `instance.TreasureRoom != null` | TreasureRoom | L116-119 |
| 7g | `instance.RestSiteRoom != null` | RestSiteRoom | L120-123 |
| 7h | `instance.MapRoom != null` | MapRoom | L124-127 |
| 7i | `instance.MerchantRoom != null`：`Inventory.IsOpen ? Inventory : MerchantRoom` | 商店屏 | L128-136 |
| 8 | 都不满足 | null | L138 |

**外部化注意**：
- 序 1/3/4 的 `.Visible` 是 **Godot 原生属性，托管无字段**（state-map §0.7）。且 InspectCard/InspectRelic/FeedbackScreen 是**惰性创建后常驻**的对象（`NGame.cs L922-940`、`L1476-1485`）——非 null 不代表正在显示。纯托管决策树**跳过这三项**（或经 `NativePtr` 读原生 visible，UNVERIFIED），把它们降级为可选 detail。对粗粒度 `screen` 影响极小（查看卡/遗物是瞬时悬浮屏）。
- 序 7d-7i 的房间属性都是 `_roomContainer.CurrentScene as N*` 类型转换（`NRun.cs L150-175`），**同一时刻只有一个非 null**（除 7e 的 CombatRoom 属性在 NEventRoom 时返回 EmbeddedCombatRoom，但 7d 先短路）。所以房间分支等价于对 `_roomContainer._currentScene` 做运行时类型 switch。
- `CurrentScene` getter 带 `IsInstanceValid`/`IsQueuedForDeletion` 原生守卫（`NSceneContainer.cs L49-71`）；外部直接读 `_currentScene` 字段**可能拿到已 QueueFree 的旧节点**（撕裂窗口，§10）。

---

## 3. 静态根与根场景切换（勘察项 2/5）

### 3.1 静态根（全部 IL 核实）

| 读取链 | 类型 | 来源 |
|---|---|---|
| `NGame.<Instance>k__BackingField`（静态） | NGame? | NGame.cs L442；赋值 L541（_EnterTree）；**唯一置 null：L974 Reset()，注释 L969 "Only meant to be called from tests"** |
| `RunManager.<Instance>k__BackingField`（静态） | RunManager | RunManager.cs L81（get-only 自动属性，初始化器 new） |
| `RunManager.<State>k__BackingField`（实例，private） | RunState? | RunManager.cs L313；null=不在局内（IsInProgress L107）；置 null 仅在 CleanUp finally L1772 |
| `CombatManager.<Instance>k__BackingField`（静态） | CombatManager | CombatManager.cs L91 |
| `NModalContainer.<Instance>k__BackingField`（静态） | NModalContainer? | NModalContainer.cs L82；_Ready 赋值 L95 |
| `ActiveScreenContext._instance`（静态普通字段） | ActiveScreenContext? | ActiveScreenContext.cs L21 |
| `LocalContext.<NetId>k__BackingField`（静态） | ulong? | state-map §1（LocalContext.cs L19）；CleanUp 置 null（RunManager.cs L1771） |

**派生单例全是计算属性，无静态字段，外部必须走字段链**：
- `NRun.Instance` = `NGame.Instance?.CurrentRunNode`（NRun.cs L148）= `NGame.<Instance>k__BackingField.<RootSceneContainer>k__BackingField._currentScene as NRun`（NGame.cs L450）。
- `NOverlayStack.Instance` = `NRun.Instance?.GlobalUi.Overlays`（NOverlayStack.cs L118）。
- `NCapstoneContainer.Instance` = `NRun.Instance?.GlobalUi.CapstoneContainer`（NCapstoneContainer.cs L130）。
- `NMapScreen.Instance` = `NRun.Instance?.GlobalUi.MapScreen`（NMapScreen.cs L602）。
- `NMerchantRoom.Instance` = `NRun.Instance?.MerchantRoom`（NMerchantRoom.cs L147）。

### 3.2 NGame 根场景字段表

| 属性/字段 | 实际读取 | 行号（NGame.cs） |
|---|---|---|
| `RootSceneContainer` | `<RootSceneContainer>k__BackingField`（NSceneContainer） | L444；_EnterTree 从 `%RootSceneContainer` 取 L542 |
| `MainMenu` | 计算：`RootSceneContainer.CurrentScene as NMainMenu` | L448 |
| `CurrentRunNode` | 计算：`... as NRun` | L450 |
| `LogoAnimation` | 计算：`... as NLogoAnimation` | L452 |
| `FeedbackScreen` | `<FeedbackScreen>k__BackingField`（NSendFeedbackScreen?，惰性常驻） | L466；创建 L1476-1485 |
| `InspectRelicScreen` | `<InspectRelicScreen>k__BackingField`（惰性常驻） | L493；创建 L922-930 |
| `InspectCardScreen` | `<InspectCardScreen>k__BackingField`（惰性常驻） | L495；创建 L932-940 |

### 3.3 NSceneContainer 切换逻辑

`NSceneContainer.cs`：
- `_currentScene`（L47，普通字段 Control?）——**唯一托管可读的场景指针**。
- `CurrentScene` getter（L49-71）：null / `!IsInstanceValid` / `IsQueuedForDeletion` 都返回 null（后两者是原生调用）。
- `SetCurrentScene(node)`（L73-89）：**先**遍历移除并 QueueFree 全部旧子节点（L75-79）→ **写 `_currentScene = node`**（L80）→ **后** AddChild/Reparent（L81-88）。→ 字段先变、原生树后变（§10 撕裂窗口 T4）。

### 3.4 主菜单 ↔ 对局 ↔ Logo 切换流程（只记录，不注入）

```
启动: NGame._EnterTree (L531-561) → Instance=this, RootSceneContainer=...
  LaunchMainMenu(skipLogo=false) (L1017-1043):
    RootSceneContainer.SetCurrentScene(NLogoAnimation) (L1028)   ← root=NLogoAnimation
    → logo 动画 → LoadMainMenu (L1117-1134):
      NMainMenu.Create → RootSceneContainer.SetCurrentScene(mainMenu) (L1132-1133)  ← root=NMainMenu
开局: StartNewSingleplayerRun (L1148-1154) → RunManager.SetUpNewSingleplayer → StartRun (L1192-1203):
    RunManager.Launch() (L1199) → RootSceneContainer.SetCurrentScene(NRun.Create(runState)) (L1200)  ← root=NRun
    → RunManager.EnterAct(0) (L1201)
读档: LoadRun (L1177-1190): Launch → SetCurrentScene(NRun.Create) (L1182) → GenerateMap → LoadIntoLatestMapCoord
回菜单: ReturnToMainMenu (L1086-1092) / GoToTimeline (L1078-1084):
    FadeOut → RunManager.CleanUp() (State=null, L1772) → LoadMainMenu (root=NMainMenu)
```

**主菜单时的状态**（IL 核实）：`NGame.Instance != null`；root `_currentScene` 运行时类型 = `NMainMenu`；`RunManager.State == null`（CleanUp 已执行）；`NRun.Instance == null`（计算属性）。**state-map §1 "NGame.Instance 主菜单时置 null" 与 0.114 反编译不符**（唯一 null 点是测试 Reset），需活体复核（§11-V3）。

---

## 4. 局内四套覆盖系统 + 房间容器（勘察项 2）

### 4.1 NRun / NGlobalUi 字段链（照抄用）

```
NGame.<Instance>k__BackingField
  └─ <RootSceneContainer>k__BackingField          (NSceneContainer)
       └─ _currentScene                            (Control?; 运行时 NRun)
            [NRun]
            ├─ _state                              (RunState, 普通字段, NRun.cs L138; 与 RunManager.State 同一对象)
            ├─ _roomContainer                      (NSceneContainer, 普通字段, L140)
            │    └─ _currentScene                  (当前房间节点, §5)
            ├─ <GlobalUi>k__BackingField           (NGlobalUi, L177)
            │    ├─ <Overlays>k__BackingField          (NOverlayStack,      NGlobalUi.cs L150)
            │    ├─ <CapstoneContainer>k__BackingField (NCapstoneContainer, L152)
            │    ├─ <MapScreen>k__BackingField         (NMapScreen,         L166)
            │    ├─ <SubmenuStack>k__BackingField      (NCapstoneSubmenuStack, L172)
            │    └─ <TopBar>k__BackingField            (NTopBar,            L148)
            └─ <ScreenStateTracker>k__BackingField (ScreenStateTracker, L181; 单人不可靠, §8.3)
```
NGlobalUi 各属性在 `_Ready` 从场景唯一节点取（`NGlobalUi.cs L186-190`）。NRun._Ready 见 `NRun.cs L190-201`。

### 4.2 NOverlayStack（overlay 栈）

`NOverlayStack.cs`：
- `_overlays`：**`List<IOverlayScreen>`，readonly 普通字段**（L110）。读法：`_items` + `_size`；**栈顶 = `_items[_size-1]`**（`Peek() => _overlays.LastOrDefault()`，L302-305；`ScreenCount => _overlays.Count`，L120）。
- `Push(screen)`（L173-202）：旧栈顶 AfterOverlayHidden → AddChildSafely（L176）→ `_overlays.Add`（L177）→ 新屏回调 → backstop → `ActiveScreenContext.Update()`（L200）。
- `Remove(screen)`（L211-245）：栈顶则 HideBackstop+AfterOverlayHidden → **AfterOverlayClosed（L219，NRewardsScreen 在此 QueueFree 自身，见 §6.2）→ `_overlays.Remove`（L220）** → 新栈顶 AfterOverlayShown → Update。→ **已 free 的对象可能短暂留在列表里**（§10-T6）。
- `Clear()`（L247-253）：循环 Remove 栈顶。
- `StackIsCovered`（L122-133）：map 打开或 capstone 在用 → overlay 被盖住（仍留在栈里，只是隐藏/失活）。**overlay 在栈 ≠ 玩家正在交互**，优先级以 §2.2 为准。

**overlay 类型目录**（类声明行 + ScreenType 行，全部 IL 核实）：

| 运行时类型 | 声明 | ScreenType（NetScreenType） | 语义 |
|---|---|---|---|
| `NRewardsScreen` | NRewardsScreen.cs L33 | Rewards（L326） | 奖励结算屏（战斗/宝箱/遗物/事件） |
| `NCardRewardSelectionScreen` | NCardRewardSelectionScreen.cs L40 | **CardSelection**（L210） | 战斗奖励三选一卡 |
| `NCardGridSelectionScreen`（抽象） | NCardGridSelectionScreen.cs L32 | CardSelection（L131） | 网格选卡基类 |
| ├ `NSimpleCardSelectScreen` | NSimpleCardSelectScreen.cs L25 | 继承 | 简单选卡 |
| ├ `NDeckUpgradeSelectScreen` | NDeckUpgradeSelectScreen.cs L29 | 继承 | 牌组升级选卡（铁匠） |
| ├ `NDeckTransformSelectScreen` | NDeckTransformSelectScreen.cs L27 | 继承 | 牌组变形选卡 |
| ├ `NDeckEnchantSelectScreen` | NDeckEnchantSelectScreen.cs L27 | 继承 | 牌组附魔选卡 |
| ├ `NDeckCardSelectScreen` | NDeckCardSelectScreen.cs L33 | 继承 | 牌组选卡（移除等） |
| └ `NCombatPileCardSelectScreen` | NCombatPileCardSelectScreen.cs L28 | 继承 | 战斗牌堆选卡 |
| `NChooseACardSelectionScreen` | NChooseACardSelectionScreen.cs L39 | CardSelection（L221） | "选一张卡"类 |
| `NChooseABundleSelectionScreen` | NChooseABundleSelectionScreen.cs L27 | CardSelection（L217） | 卡包选择 |
| `NChooseARelicSelection` | NChooseARelicSelection.cs L28 | **Rewards**（L159） | 遗物选择 |
| `NGameOverScreen` | NGameOverScreen.cs L47 | GameOver（L412） | **游戏结束（胜利/失败）** |
| `NCrystalSphereScreen` | NCrystalSphereScreen.cs L28 | None（L233） | 水晶球事件自定义屏 |
| `NByrdEvolutionVfx` | NByrdEvolutionVfx.cs L23 | None（L325） | Byrd 进化动画屏 |

### 4.3 NCapstoneContainer（capstone：盖住全屏的"顶石"屏）

`NCapstoneContainer.cs`：
- `<CurrentCapstoneScreen>k__BackingField`（ICapstoneScreen?，自动属性 L126）——**判别字段**。`InUse => != null`（L128，计算）。
- `Open(screen)`（L174-210）：旧 capstone CloseInternal → `NOverlayStack.HideOverlays()`（L183）→ **写字段（L197）** → AddChild（L200）→ AfterCapstoneOpened → **单人时 `CombatManager.Pause()`（L204-207）** → Update。
- `Close()`（L212-221）/`CloseInternal()`（L223-248）：单人 Unpause（L225-228）→ ShowOverlays → **字段置 null（L241）** → AfterCapstoneClosed。
- capstone 打开时 overlay 栈**不清空**，只是被盖住（§4.2 StackIsCovered）。

**capstone 类型目录**（ICapstoneScreen 实现，全量 grep 核实仅 4 族）：

| 运行时类型 | 声明 | ScreenType | 打开者 |
|---|---|---|---|
| `NCapstoneSubmenuStack` | NCapstoneSubmenuStack.cs L26 | 由 `<Type>k__BackingField` 决定（L110, L136-146） | 自身 ShowScreen（L116-134）：ESC 暂停/设置/图鉴/反馈 |
| `NCardPileScreen` | NCardPileScreen.cs L32 | CardPile（L149） | NCombatCardPile.cs L275（战斗抽牌堆/弃牌堆/消耗堆查看）；`<Pile>k__BackingField`（L151）指向 CardPile |
| `NDeckViewScreen`（NCardsViewScreen 子类） | NDeckViewScreen.cs L31 | DeckView（L157） | NTopBarDeckButton.cs L188（顶栏牌组按钮） |
| `NSimpleCardsViewScreen`（NCardsViewScreen 子类） | NSimpleCardsViewScreen.cs L32 | SimpleCardsView（L91） | PandorasBox.cs L28 等（查看一组卡） |
| `NMultiplayerPlayerExpandedState` | NMultiplayerPlayerExpandedState.cs L34 | RemotePlayerExpandedState（L212） | NMultiplayerPlayerState.cs L1024（多人点击远程玩家） |

**NCapstoneSubmenuStack 内部**（暂停菜单的宿主）：
- `<Type>k__BackingField`：`CapstoneSubmenuType`（L106）。枚举值（`CapstoneSubmenuType.cs L3-10`）：**None=0, Settings=1, Compendium=2, Feedback=3, PauseMenu=4**。
- `<Stack>k__BackingField`：`NRunSubmenuStack`（L108；_Ready 从 `%Submenus` 取，L150）。
- `ShowScreen(type)`（L116-134）：清空 Stack → 按 type push 对应 NSubmenu（L122-129：Compendium→NCompendiumSubmenu、Feedback→NSendFeedbackScreen、**PauseMenu→NPauseMenu**、Settings→NSettingsScreen）→ `Type=type`（L131）→ `NCapstoneContainer.Open(this)`（L132）。
- Stack 空时自动 Close capstone（L154-160）。
- **暂停的模型侧标志**：`NPauseMenu.OnSubmenuOpened` 置 `RunManager.IsPaused=true`（NPauseMenu.cs L331-336），关闭置 false（L338-344）。`RunManager.IsPaused` 包装普通字段 **`_isPaused`**（RunManager.cs L73, L150-177）——**这是"ESC 暂停"的托管可读判据**。
- 注意区分：`CombatManager.<IsPaused>k__BackingField`（CombatManager.cs L99）是**战斗暂停**，map/capstone 打开时单人自动置位（NMapScreen.cs L1518-1520 / NCapstoneContainer.cs L204-207；Pause/Unpause 实现 CombatManager.cs L2015-2032）。

### 4.4 NMapScreen（地图屏，GlobalUi 成员，非 overlay）

`NMapScreen.cs`：
- `<IsOpen>k__BackingField`（bool，自动属性 L604）——**判别字段**。
- `<IsTravelEnabled>k__BackingField`（L606）：是否允许选点旅行（战斗结束后置 true，CombatManager.cs L1420）。
- `<IsTraveling>k__BackingField`（L612）：选点后的旅行动画中（TravelToMapCoord 置 true，L1040；进房后置 false，RunManager.cs L1014）。
- `Open()`（L1501-1521）：**IsOpen=true（L1507）→ Visible=true（L1508）** → 单人 CombatManager.Pause（L1518-1520）。
- `Close()`（L1448-1475）：**IsOpen=false（L1452）立即** → Unpause → Visible=false 在 0.25s 动画后（L1477-1493）或立即（L1471）。→ **IsOpen 与原生 Visible 有动画窗口差**，托管读 IsOpen 为准。
- 打开者：`RunManager.Proceed()`（L1548-1555，奖励屏 proceed/各房间 proceed）、顶栏地图按钮、`NMapRoom._Ready`（NMapRoom.cs L97-101，**幕首 MapRoom 自动开图**）。

### 4.5 NSubmenuStack 族（主菜单子菜单 / 局内子菜单）

- 基类 `NSubmenuStack`（抽象，NSubmenuStack.cs L16）：**`_submenus` = `Stack<NSubmenu>` readonly 普通字段（L84）**；`SubmenusOpen => Count>0`（L90）；`Peek() => TryPeek`（L167-174）；Push（L118-134）/Pop（L136-155）后都 `ActiveScreenContext.Update()`。
  - **Stack<T> 外部读法**：.NET 9 BCL 标准布局 `_array`(T[]) + `_size`(int)，栈顶 = `_array[_size-1]`。与 List 约定同源，但 BCL 不在 full-decomp 内，**标 UNVERIFIED-BCL**（§11-V2）。
- `NMainMenuSubmenuStack`（NMainMenuSubmenuStack.cs L31）：主菜单用。`NMainMenu.<SubmenuStack>k__BackingField`（NMainMenu.cs L404）指向它；`<PatchNotesScreen>k__BackingField`（L398），其 `<IsOpen>k__BackingField`（NPatchNotesScreen.cs L195）。子菜单类型目录（GetSubmenuType，L274-517）：NSingleplayerSubmenu / NMultiplayerSubmenu / NMultiplayerHostSubmenu / NJoinFriendScreen / NCharacterSelectScreen / NMultiplayerLoadGameScreen / NCompendiumSubmenu / NBestiary / NRelicCollection / NPotionLab / NCardLibrary / NRunHistory / NStatsScreen / NTimelineScreen / NSettingsScreen / NDailyRunScreen / NDailyRunLoadScreen / NCustomRunScreen / NCustomRunLoadScreen / NModdingScreen / NProfileScreen / NDreadScreen / NBlitzScreen。
- `NRunSubmenuStack`（NRunSubmenuStack.cs L25）：局内用，作为 `NCapstoneSubmenuStack.<Stack>k__BackingField` 存在。类型目录（L168-251）：NCompendiumSubmenu / NBestiary / NRelicCollection / NPotionLab / NCardLibrary / NRunHistory / NSettingsScreen / NStatsScreen / **NPauseMenu**（L251）。
- 主菜单分支的 Timeline 特例：Peek 是 `NTimelineScreen` 且 `CurrentUnlockScreen != null` 时返回解锁屏（ActiveScreenContext.cs L73-76）。

### 4.6 NModalContainer（modal，最高优先级覆盖）

`NModalContainer.cs`：静态 `<Instance>k__BackingField`（L82，_Ready 赋值 L95）；**`<OpenModal>k__BackingField`（IScreenContext?，L84）——判别字段**。`Add`（L103-118）：已有 modal 则拒绝（L105-109）→ 写 OpenModal（L110）→ AddChild → Update。`Clear`（L120-133）：free 子节点 → OpenModal=null（L129）。
常见 modal（调用点 grep 核实）：FTUE 教学弹窗（NRelicRewardFtue / NCombatRewardFtue / NRestSiteFtue / NMerchantFtue / NObtainPotionFtue / NCanPlayCardsFtue / NCannotPlayCardFtue / NPowerCardFtue / NShuffleFtue / NMapSelectFtue 等）、确认弹窗（NAbandonRunConfirmPopup / NDisconnectConfirmPopup / NConfirmModLoadingPopup / NEarlyAccessDisclaimer）、NErrorPopup、通用 popup。**modal 出现会盖住一切（含暂停菜单）**，决策树放最前（§9）。

---

## 5. 房间模型 ↔ 节点映射（勘察项 3）

### 5.1 RoomType 枚举（RoomType.cs L32-43，IL 核实）

`Unassigned=0, Monster=1, Elite=2, Boss=3, Treasure=4, Shop=5, Event=6, RestSite=7, Map=8`

注意（RoomType.cs L3-31 官方注释）：MapPointType（地图点类型）≠ RoomType；"?" 点可解析为 Event/Monster 等；**事件里开打会把 RoomType 从 Event 变成 Monster（房间栈压入 CombatRoom）**。

### 5.2 模型侧（Core.Rooms）

`AbstractRoom`（AbstractRoom.cs L10）：**`RoomType` 是抽象虚属性（L12），无实例字段**——外部判别用 `_currentRooms` 末元素的**运行时类型名**（MethodTable）。`Id` 自动属性 int?（L32）。

`RunState`（RunState.cs）：
- `_currentRooms`：`List<AbstractRoom>` 普通字段（L49）。**末元素 = 当前房间**（`CurrentRoom => LastOrDefault`，L178；`CurrentRoomCount => Count`，L176；`BaseRoom => FirstOrDefault`，L188）。
- `PushRoom`（L522-529）/`PopCurrentRoom`（L507-519）。
- **`IsGameOver` 是计算属性**（L193-203）：`Players.All(p => p.Creature.IsDead)`。外部等价：`_players` 每项 `<Creature>k__BackingField._currentHp <= 0`。
- BaseRoom 注释（L185-186）：**旅行途中 `_currentRooms` 可能短暂为空**（§10-T1）。

| 模型类 | 声明 | RoomType override | 关键字段（实际读取） | 对应节点创建 |
|---|---|---|---|---|
| `CombatRoom` | CombatRoom.cs L23 | `=> Encounter.RoomType`（L29，计算，Monster/Elite/Boss） | `<CombatState>k__BackingField`（L41）；`_isPreFinished`（L25）；`_extraRewards` Dictionary<Player,List<Reward>>（L27）；`<GoldProportion>k__BackingField`（L51） | StartCombat：`NCombatRoom.Create(this, ActiveCombat)`（L216）；读档预完成：`Create(this, FinishedCombat)`（L239） |
| `EventRoom` | EventRoom.cs L16 | `=> Event`（L20，常量） | `<CanonicalEvent>k__BackingField`（EventModel，L29）；`_isPreFinished`（L18） | `NEventRoom.Create(localEvent, runState, _isPreFinished)`（L80-81）；Resume 重建（L110） |
| `MerchantRoom` | MerchantRoom.cs L17 | `=> Shop`（L21） | （无实例状态字段；库存模型在节点侧） | Blitz：`NBlitzMerchantRoom.Create`（L54）；普通：`NStandardMerchantRoom.Create`（L60） |
| `RestSiteRoom` | RestSiteRoom.cs L15 | `=> RestSite`（L19） | `_synchronizer`（RestSiteSynchronizer?，L17） | `NRestSiteRoom.Create(this, runState)`（L57） |
| `TreasureRoom` | TreasureRoom.cs L18 | `=> Treasure`（L22） | `_runState`（L20） | `NTreasureRoom.Create(this, runState)`（L43） |
| `MapRoom` | MapRoom.cs L12 | `=> Map`（L14） | 无 | `NMapRoom.Create(act, actIndex)`（L28-29） |

### 5.3 节点侧（Nodes.Rooms）

| 节点类 | 声明 | 关键字段 |
|---|---|---|
| `NCombatRoom` | NCombatRoom.cs L34 | `<Mode>k__BackingField`（CombatRoomMode，L309）；`<Ui>k__BackingField`（NCombatUi）；`_creatureNodes`（state-map §6.1）。**Mode 只在 Create 时赋值（L345）与 VisualOnly→ActiveCombat 转换（L971-975）；正常战斗结束不改 Mode**（全量 grep：FinishedCombat 仅 CombatRoom.cs L239 一处创建用） |
| `NEventRoom` | NEventRoom.cs L32 | `_eventContainer`（NSceneContainer，L126）；`Layout => _eventContainer.CurrentScene as NEventLayout`（L138）；`CustomEventNode => ... as ICustomEventNode`（L143）；`EmbeddedCombatRoom => (Layout as NCombatEventLayout)?.EmbeddedCombatRoom`（L145） |
| `NMerchantRoom`（抽象） | NMerchantRoom.cs L34 | `<Inventory>k__BackingField`（NMerchantInventory，L151）；子类 `NStandardMerchantRoom`（L18）/`NBlitzMerchantRoom`（L18） |
| `NRestSiteRoom` | NRestSiteRoom.cs L37 | IRoomWithProceedButton |
| `NTreasureRoom` | NTreasureRoom.cs L32 | IRoomWithProceedButton |
| `NMapRoom` | NMapRoom.cs L20 | `_Ready` 自动 `NMapScreen.Open()+SetTravelEnabled(true)`（L97-101） |

事件布局子类：`NCombatEventLayout`（NCombatEventLayout.cs L17）——**`<EmbeddedCombatRoom>k__BackingField`（NCombatRoom?，L82）+ `<HasCombatStarted>k__BackingField`（bool，L84）**；`NAncientEventLayout`（NAncientEventLayout.cs L28）。自定义事件节点接口 `ICustomEventNode`（ICustomEventNode.cs L6-8，`CurrentScreenContext`）唯一实现 **`NFakeMerchant`**（NFakeMerchant.cs L32；CurrentScreenContext L168-178：`Inventory.IsOpen ? Inventory : this`）。

商店库存：`NMerchantInventory`（Nodes.Screens.Shops/NMerchantInventory.cs）——`<IsOpen>k__BackingField`（L259；Open 置 true L420，Close 置 false L481）；`<Inventory>k__BackingField`（MerchantInventory 模型，L257）。

### 5.4 RunManager 房间推进流程（只记录）

```
地图选点: NMapScreen.TravelToMapCoord (NMapScreen.cs L1038: IsTraveling=true)
  → RunManager.EnterMapPointInternal (RunManager.cs L952-1023):
      SetIsChangingRooms(true) (L958)
      → ExitCurrentRooms (L968 → L1240-1250: 循环 ExitCurrentRoom)
           ExitCurrentRoom (L1252-1263): RewardsSetSynchronizer.BeforeLeavingRoom
             → State.PopCurrentRoom() (L1259)  ← 模型栈先弹
             → room.Exit(State) (L1260)        ← CombatRoom.Exit 调 CombatManager.Reset (CombatRoom.cs L144) → _turnState=null
      → ClearScreens (L973 → L1162-1170: overlay.Clear + capstone.Close + map.Close(false))
      → CreateRoom(roomType) (L996) → EnterRoom (L1010 → L1334-1338)
           EnterRoomInternal (L1270-1326): State.PushRoom(room) (L1298)  ← 模型栈先压
             → room.Enter(State) (L1303) → EnterInternal: 预加载资产(异步!) → NRun.SetCurrentRoom(N*Room.Create(...))  ← 节点后换
             → RoomEntered 事件 (L1318)
      → NMapScreen.IsTraveling=false (L1014)
      → SetIsChangingRooms(false) (L1021)
事件内开打: EnterRoomWithoutExitingCurrentRoom (L1356-1392) —— 不弹旧房, CombatRoom 压在 EventRoom 上
事件战斗结束返回: ResumePreviousRoom (L1605-1622): ClearScreens → ExitCurrentRoom(弹CombatRoom) → EventRoom.Resume (重建NEventRoom, EventRoom.cs L110)
幕切换: EnterAct (L1431-1461): FadeOut → ClearScreens → ExitCurrentRooms → SetActInternal → EnterRoomInternal(new MapRoom()) (L1446)
```

**关键时序**：模型房间栈（`_currentRooms`）与节点场景（`_roomContainer._currentScene`）**不是同时变的**——PushRoom 在前、room.Enter 内异步预加载后才 SetCurrentRoom；ExitCurrentRooms 弹栈在前、ClearScreens/换节点在后。`<IsChangingRooms>k__BackingField`（RunManager.cs L292）覆盖整个窗口，是外部"过渡中"的权威标志。

---

## 6. 奖励屏表达（勘察项 4）

### 6.1 模型侧：RewardsSet 挂在哪

- **不挂在 RunState，也不挂在房间**。`RewardsSet`（RewardsSet.cs L33）由 `RewardsCmd.GenerateForRoomEnd`/事件/遗物现场创建，`<Room>k__BackingField`（AbstractRoom?，L45）反向关联房间，`<Player>k__BackingField`（L47）、`<Rewards>k__BackingField`（List<Reward>，L49）、`Id`（L60）。
- **持久锚点在 `RunManager.RewardsSetSynchronizer`**（RewardsSet.cs L65 引用）：读链 `rm.<RewardsSetSynchronizer>k__BackingField`（自动属性，RunManager.cs L203）→ `_rewardStates`（List<PlayerRewardState>，RewardsSetSynchronizer.cs L115）→ 每玩家 `rewardsStack`（List<RewardsSetState>，L66）→ `set`（RewardsSet，L93）。**奖励也是一个栈**（事件/遗物可在战斗奖励上再叠）。嵌套私有类字段名已 IL 核实；按玩家过滤需比对 `_localPlayerId`（L107）/Player.NetId。
- `Reward` 基类（Reward.cs）：`<Player>k__BackingField`（L31）、`<SuccessfullySelected>k__BackingField`（L51）、`<ParentRewardSet>k__BackingField`（L72）；**RewardType 是抽象虚属性（L33）无字段**——按运行时类型判别：GoldReward / CardReward / RelicReward / PotionReward / SpecialCardReward / CardUpgradeReward / CardRemovalReward / LinkedRewardSet（Core.Rewards 目录）。
- 战斗奖励生成规则（RewardsSet.cs L207-247）：Monster=金币+药水roll+CardReward(3张)；Elite=+RelicReward；Boss=金币+药水roll+CardReward。
- `CardReward`（CardReward.cs）：`_cards`（List<CardCreationResult>，L40）；`_currentlyShownScreen`（NCardRewardSelectionScreen?，L50）；Claim 时调 `NCardRewardSelectionScreen.ShowScreen(_cards, ...)`（L199）。

### 6.2 UI 侧：NRewardsScreen（overlay）

- 出现：`RewardsSet.Offer()`（RewardsSet.cs L154-197）对本地玩家调 `NRewardsScreen.ShowScreen(this, isTerminal: Room is CombatRoom, runState)`（L161, L193）→ `NOverlayStack.Push`（NRewardsScreen.cs L371-379）。
- 字段：`_rewardsSet`（L288）、`_isTerminal`（L301）、`_skipDisallowed`（L306）、**`<IsComplete>k__BackingField`（L324）**。
- 拿完/跳完所有奖励 → `UpdateScreenState`（L511-551）：terminal → **IsComplete=true（L529）+ Completed 信号**，proceed 按钮变"继续"；non-terminal → 直接 `Remove(this)`（L534）。
- proceed（L566-615）：terminal → `RunManager.ProceedFromTerminalRewardsScreen()`（L578/594/607）；最终 Boss → ActChangeSynchronizer.SetLocalPlayerReady（L588）；non-terminal 跳过 → SkipLocalRewardsSet + Remove（L612-613）。
- `AfterOverlayClosed` → **QueueFreeSafely 自身（L641）**（发生在 `_overlays.Remove` 之前，§10-T6）。
- **战斗结束后奖励屏与房间的关系**：CombatRoom 仍是当前房间（模型+节点都在），NCombatRoom.Mode 仍 ActiveCombat；奖励屏只是 overlay。proceed → `ProceedFromTerminalRewardsScreenAsync`（RunManager.cs L1519-1540）：房间栈>1 且 CombatRoom.ShouldResumeParentEventAfterCombat → 回事件；否则 `Proceed()`（L1548-1555）→ **开地图**（此时 overlay 可能还在栈里，但 map 优先级更高，§2.2 序 7b>7c；AutoSlay 也据此 break，AutoSlayer.cs L381）。真正离开 CombatRoom 发生在地图选点后的 ExitCurrentRooms。

### 6.3 战斗结束 → 奖励屏的驱动链（时序要点）

```
CombatManager.EndCombatInternal (CombatManager.cs L1377-1443):
  turnState.IsInProgress=false (L1384)          ← 战斗结束判据先变
  → room.MarkPreFinished (L1418) → 存档 → NMapScreen.SetTravelEnabled(true) (L1420)
  → CombatEnded 事件 (L1441)
NCombatUi.OnCombatEnded (订阅 NCombatUi.cs L324) → ShowRewards (L390-419):
  等死亡动画 (0.5s ~ 动画时长+1s, L412/416)      ← 延迟窗口!
  → room.OfferRoomEndRewards (L418 → CombatRoom.cs L258-271)
  → RewardsSet.Offer → NRewardsScreen Push     ← overlay 后出现
```
**窗口**：`IsInProgress=false` 之后、奖励 overlay 出现之前有 0.5~2+s 的"战斗已结束但无任何覆盖屏"阶段（§9 的 `combat_post` 子态）。无奖励战斗走 `ProceedWithoutRewards`（NCombatUi.cs L384-388，等 1s 直接 proceed）。

### 6.4 NCardRewardSelectionScreen（选卡 overlay）

- 出现：CardReward.Claim → ShowScreen（NCardRewardSelectionScreen.cs L227-239）→ `NOverlayStack.Push`（L237），**叠在 NRewardsScreen 之上**。
- 字段：`_options`（IReadOnlyList<CardCreationResult>，L184）、`_extraOptions`（L186）、`_completionSource`（TaskCompletionSource<int?>，L192）。
- ScreenType=**CardSelection**（L210）——注意它不是 Rewards；NetScreenType 把所有选卡屏归为一类（NetScreenType.cs L37-40 注释）。
- 其余选卡屏（NCardGridSelectionScreen 子类、NChooseACard/Bundle）同理由各自命令/事件驱动 Push；AutoSlay 按运行时类型分发（§7）。

---

## 7. game_over 与 menu（勘察项 5）

### 7.1 NGameOverScreen（overlay）

- 类：`NGameOverScreen : NClickableControl, IOverlayScreen, IScreenContext`（NGameOverScreen.cs L47）。ScreenType=GameOver（L412）。
- 字段：`_runState`（L340）、`_result`（PostRunProgressUpdateResult，L342）、`_history`（RunHistory，L344）、`_localPlayer`（L346）。Create（L570-581）。
- **触发（两条路，均 IL 核实）**：
  - 失败：`CreatureCmd.Kill`（CreatureCmd.cs L663-695）——所有玩家死亡（L678）→ LoseCombat（L682）→ `RunManager.OnEnded(isVictory:false)`（L691）→ `NRun.ShowGameOverScreen(result)`（L692）。
  - 胜利：`RunManager.WinRun`（RunManager.cs L1421-1429）→ OnEnded(true) → GuaranteeKillAllPlayers → ShowGameOverScreen（L1427）。
- `NRun.ShowGameOverScreen`（NRun.cs L242-247）：capstone.Close → map.Close → **`NOverlayStack.Push(NGameOverScreen.Create(_state, result))`**。
- `AfterOverlayOpened`（L967-971）：把生物节点移到背板之上、战斗 UI AnimOut（L977-989）。
- 继续按钮 → OnMainMenuButtonPressed（L930-945）→ GoToTimelineAfterRun / ReturnToMainMenuAfterRun（L957-965）→ **RunManager.CleanUp（State=null）→ LoadMainMenu**。
- **game_over 期间模型状态**：`RunManager.State != null`；`<HasRunEnded>k__BackingField == true`（RunManager.cs L148, L1790）；`State.IsGameOver`（全玩家死亡）为 true（胜利路也为 true：GuaranteeKillAllPlayers 强制 Kill 全部玩家，RunManager.cs L1684-1695）；`_currentRooms` 末元素仍是死亡时所在房间（CombatRoom/MerchantRoom/RestSiteRoom…，见 L981-1009 对各房间的处理）。**判别 game_over 必须看 overlay 栈顶类型，不能只看模型**（模型上"全灭"与"胜利假死"无法区分胜负，且 CleanUp 前 State 一直在）。

### 7.2 menu / logo / teardown

| 状态 | NGame.Instance | root._currentScene | RunManager.State | 来源 |
|---|---|---|---|---|
| 启动前 | null | — | null | NGame.cs L541 之前 |
| Logo 动画 | 非 null | NLogoAnimation | null | NGame.cs L1028 |
| 主菜单 | **非 null** | NMainMenu | null（CleanUp 后） | NGame.cs L1133；RunManager.cs L1772 |
| 主菜单子菜单 | 非 null | NMainMenu | null | NMainMenu.cs L404 + NSubmenuStack.cs L84 |
| 局内 | 非 null | NRun | 非 null | NGame.cs L1182/L1200 |
| 回菜单过渡 | 非 null | NRun(旧,可能已free)→NMainMenu | **先 null**（CleanUp）后换场景 | RunManager.cs L1086-1092 顺序：CleanUp → LoadMainMenu |
| 测试 Reset | null | — | — | NGame.cs L971-975（仅测试） |

`CleanUp`（RunManager.cs L1729-1776）：`<IsCleaningUp>k__BackingField = true`（L114, L1736）→ 清 overlay/capstone/map/modal、CombatManager.Reset → finally：IsCleaningUp=false、**LocalContext.NetId=null（L1771）、State=null（L1772）**。→ **State=null 但 root 仍是 NRun 的窗口存在**（§10-T8），用 IsCleaningUp + root 类型联合判别。

---

## 8. AutoSlay 官方判别语义（勘察项 6）与 NetScreenType（勘察项 7）

### 8.1 AutoSlay 分发架构（AutoSlayer.cs）

- 房间处理器按 **RoomType** 注册（L80-90：Monster/Elite/Boss→CombatRoomHandler、Event、Shop、Treasure、RestSite）；屏幕处理器按 **精确运行时 Type** 注册（L91-105：NRewardsScreen、NCardRewardSelectionScreen、NDeckUpgrade/Transform/Enchant/CardSelect、NSimpleCardSelect、NChooseACard/Bundle/Relic、NGameOverScreen、NCrystalSphereScreen、NByrdEvolutionVfx）。
- 主循环（L216-285）：`roomType = runState.CurrentRoom.RoomType`（L225，**模型侧**）→ HandleRoomAsync（L291-302）→ 战斗类房间（`(uint)(roomType-1) <= 2`，L233）后 **WaitForRewardsScreenAsync**（L460-464：`NOverlayStack.Peek() is NRewardsScreen || RunPosition.HasLeft`）→ **DrainOverlayScreensAsync**（L347-407：循环 `Peek().GetType()` 查处理器，L362-369；处理前后比较 ScreenCount/Peek 判断进展，L391；**NRewardsScreen 处理完且 map.IsOpen → break**，L381）。
- `GetCurrentScreen<T>()`（L144-152）= `NOverlayStack.Instance?.Peek()` 强转——**官方把 overlay 栈顶当"当前屏幕"**（与 ActiveScreenContext 序 7c 一致）。
- 等待条件摘录（全部 IL 核实）：
  - 开局：`NGame.Instance != null`（L193）→ `RunManager.DebugOnlyGetState() != null`（L209）→ `CurrentRoom != null && RoomType != Unassigned`（L214）。
  - 战斗开始/结束：`CombatManager.Instance.IsInProgress`（CombatRoomHandler.cs L66 / L134）；可出牌回合：`Phase==Play && TurnNumber>last`（L79）。
  - 事件战斗：同样用 IsInProgress（EventRoomHandler.cs L187 / L238）。
  - 商店：`NMerchantRoom.Instance?.Visible`（ShopRoomHandler.cs L39，原生 Visible）。
  - 宝箱：proceedButton.IsEnabled（TreasureRoomHandler.cs L47）。
  - 地图：原生路径 `/root/Game/RootSceneContainer/Run` + `GlobalUi.MapScreen.IsVisibleInTree()`（MapScreenHandler.cs L31-32）；点 IsEnabled（L37）；点击后等 `RunManager.RoomEntered` 事件（L46-50）。
  - 奖励屏关闭：`!IsInstanceValid(screen) || Peek()!=screen || map.IsOpen`（RewardsScreenHandler.cs L60）。
  - game_over：`Peek() is NGameOverScreen`（AutoSlayer.cs L469）；continue 按钮 IsEnabled（GameOverScreenHandler.cs L31）。
  - 主菜单：原生路径 `/root/Game/RootSceneContainer/MainMenu` IsVisibleInTree（AutoSlayer.cs L476）。
  - **RunPosition.HasLeft**（RunPosition.cs L23-31）：`map.IsOpen || (CurrentActIndex, CurrentMapCoord) 变化`——官方"离开当前房间"判据。
- `ScreenInvariants`（ScreenInvariants.cs L17-54）：一致性检查（blocking screen 必须在树内；OpenModal 必须是容器子节点）——可借鉴为快照自检。
- 原生节点路径常量（AutoSlayer.cs L414/L426）：`/root/Game/RootSceneContainer/Run/RoomContainer/{RestSiteRoom|EventRoom}/...`——印证托管字段链与原生树一一对应。

### 8.2 NetScreenType 枚举（NetScreenType.cs L6-65，IL 核实）

```
None=0, Room=1, Map=2, Settings=3, Compendium=4, DeckView=5, CardPile=6,
SimpleCardsView=7, CardSelection=8, GameOver=9, PauseMenu=10, Rewards=11,
Feedback=12, SharedRelicPicking=13, RemotePlayerExpandedState=14
```
语义：联机同步"玩家在哪个屏"。**Room=1 是占位**（"当前房间"，具体房间类型不在枚举里）。各屏 ScreenType 映射见 §4.2/§4.3 表。注意两处反直觉：NCardRewardSelectionScreen→CardSelection（不是 Rewards）；NChooseARelicSelection→Rewards。

### 8.3 ScreenStateTracker（多人同步缓存，单人陷阱）

`ScreenStateTracker`（Multiplayer.Game.PeerInput/ScreenStateTracker.cs）：
- 字段：`_capstoneScreen`/`_overlayScreen`（NetScreenType，L16-18）、`_mapScreenVisible`（bool，L20）、`_isInSharedRelicPicking`（bool，L22）。
- 由 `NRun._Ready` 创建（NRun.cs L195），读链 `NRun.<ScreenStateTracker>k__BackingField`。
- **陷阱（IL 核实）**：`OnCapstoneScreenChanged`/`OnOverlayStackChanged` 都有 `if (!RunManager.Instance.IsSingleplayerOrFakeMultiplayer)` 守卫（L41, L50）——**单人/假多人时 _capstoneScreen/_overlayScreen 永远是 None**。只有 `_mapScreenVisible` 无条件更新（L70-74）。
- 其 `GetCurrentScreen()`（L86-112）优先级：capstone → map → overlay（Rewards 且 IsComplete 时跳过）→ sharedRelicPicking → Room。
- SharedRelicPicking 由 `NTreasureRoomRelicCollection`（L366/L379）手动置位——多人宝箱共享选遗物屏。
- **结论**：外部快照**不要依赖 ScreenStateTracker 字段**（单人失真）；直接读 §4 各系统原始字段。它的价值是印证优先级与 NetScreenType 映射。

---

## 9. 核心交付：`screen` 判别决策树

### 9.1 设计原则

- 重放 `ActiveScreenContext.GetCurrentScreen()` 优先级（§2.2），但**全部换成托管字段读**；原生 Visible 检查（Feedback/Inspect 屏）降级跳过（§2.2 注）。
- **模型侧（RunManager/CombatManager）与 UI 侧（NGame 树）双读交叉校验**：不一致 → 打 `transition` 标志而不是猜。
- 粗粒度 `screen`（枚举）+ 细粒度 `screen_detail`（栈顶/房间运行时类型名）+ 子态标志。

### 9.2 读取准备（符号定义，全部 state-map §0 约定）

```text
rm    = static RunManager.<Instance>k__BackingField
state = rm.<State>k__BackingField                      # RunState?
ng    = static NGame.<Instance>k__BackingField         # NGame?
root  = ng.<RootSceneContainer>k__BackingField._currentScene   # Control?
run   = root as NRun                                   # 按 MethodTable 类型名判
gui   = run.<GlobalUi>k__BackingField
ovl   = gui.<Overlays>k__BackingField._overlays        # List<IOverlayScreen>
ovTop = ovl._size > 0 ? ovl._items[ovl._size-1] : null
cap   = gui.<CapstoneContainer>k__BackingField.<CurrentCapstoneScreen>k__BackingField
map   = gui.<MapScreen>k__BackingField
modal = static NModalContainer.<Instance>k__BackingField.<OpenModal>k__BackingField
cm    = static CombatManager.<Instance>k__BackingField
ts    = cm._turnState                                  # CombatTurnState?
rooms = state._currentRooms                            # List<AbstractRoom>
roomM = rooms._size > 0 ? rooms._items[rooms._size-1] : null   # 当前房间模型
roomN = run._roomContainer._currentScene               # 当前房间节点
```

### 9.3 决策树（按序短路；★=IL 核实判据）

```
D0. ng == null                                    → screen="boot"          ★NGame.cs L541/L974
D1. rm.<IsCleaningUp>k__BackingField == true      → screen="teardown"      ★RunManager.cs L1736
    （或 state==null 且 root 是 NRun → "teardown"，CleanUp→LoadMainMenu 窗口 ★L1772/NGame.cs L1086-1092）
D2. root 类型 == NLogoAnimation                   → screen="logo"          ★NGame.cs L452/L1028
D3. root 类型 == NMainMenu                        → menu 分支:
      mm = root
      D3a. mm.<PatchNotesScreen>k__BackingField.<IsOpen>k__BackingField
                                                  → "menu.patch_notes"     ★NPatchNotesScreen.cs L195
      D3b. mm.<SubmenuStack>k__BackingField._submenus._size > 0
           top = _array[_size-1]  (UNVERIFIED-BCL)
                                                  → "menu.submenu" + detail=top类型名
                                                    ★NSubmenuStack.cs L84/L90; NMainMenu.cs L404
      D3c. 否则                                   → "menu"                 ★NGame.cs L448
      （交叉校验: state 应为 null；非 null → 附 transition 标志）
D4. root 类型 == NRun                             → 局内分支（D5-D9）
    （state==null 却 root=NRun → 回 D1 teardown）
D5. modal != null                                 → "modal" + detail=modal类型名
                                                    ★NModalContainer.cs L84; ActiveScreenContext.cs L47-50
D6. cap != null                                   → capstone 分支:
      cap 类型 == NCapstoneSubmenuStack:
        t = cap.<Type>k__BackingField             ★NCapstoneSubmenuStack.cs L106
        t==4 → "pause"   ★（交叉校验 rm._isPaused==true ★NPauseMenu.cs L334/RunManager.cs L73）
        t==1 → "settings"; t==2 → "compendium"; t==3 → "feedback"
      cap 类型 == NCardPileScreen                 → "card_pile"（detail: <Pile>k__BackingField.<Type>k__BackingField）
      cap 类型 == NDeckViewScreen                 → "deck_view"
      cap 类型 == NSimpleCardsViewScreen          → "simple_cards_view"
      cap 类型 == NMultiplayerPlayerExpandedState → "remote_player"
                                                    ★NCapstoneContainer.cs L126; ActiveScreenContext.cs L84-87
D7. map.<IsOpen>k__BackingField == true           → "map"
      子态: map.<IsTraveling>k__BackingField → traveling
             map.<IsTravelEnabled>k__BackingField → 可选点
                                                    ★NMapScreen.cs L604/606/612; ActiveScreenContext.cs L88-91
D8. ovTop != null                                 → overlay 分支（按运行时类型名）:
      NGameOverScreen                → "game_over"        ★NGameOverScreen.cs L47/L412
      NRewardsScreen                 → "rewards"
          子态: <IsComplete>k__BackingField → 待 proceed  ★NRewardsScreen.cs L324/L529
      NCardRewardSelectionScreen     → "card_reward"      ★NCardRewardSelectionScreen.cs L40/L210
      NCardGridSelectionScreen 子类 / NChooseACardSelectionScreen / NChooseABundleSelectionScreen
                                     → "card_select" + detail=类型名
                                                          ★NCardGridSelectionScreen.cs L32/L131 等
      NChooseARelicSelection         → "relic_select"     ★NChooseARelicSelection.cs L28/L159
      NCrystalSphereScreen           → "event.crystal_sphere"  ★NCrystalSphereScreen.cs L28
      NByrdEvolutionVfx              → "vfx.byrd_evolution"    ★NByrdEvolutionVfx.cs L23
      其他                           → "overlay" + detail=类型名
      （被 capstone/map 盖住的 overlay 不会走到这——D6/D7 先短路，与官方优先级一致）
D9. 房间分支: roomN = run._roomContainer._currentScene 运行时类型:
      NEventRoom → "event"
          子态: ev = roomN._eventContainer._currentScene   ★NEventRoom.cs L126/L138
            ev 是 NCombatEventLayout 且 <HasCombatStarted>k__BackingField
              → "event.combat"（此时 roomM 应为 CombatRoom， EmbeddedCombatRoom 非 null）
                                                    ★NCombatEventLayout.cs L82/L84; ActiveScreenContext.cs L102-109
            ev 是 NFakeMerchant → detail 其 Inventory.IsOpen
      NCombatRoom → 战斗分支:
          ts != null && ts.<IsInProgress>k__BackingField → "combat"
                                                    ★CombatManager.cs L477; CombatTurnState.cs L96
          否则 → "combat_post"（战斗已结束, 等奖励屏/proceed; §6.3 窗口）
                                                    ★CombatManager.cs L1384; NCombatUi.cs L390-418
          子态: ts.<IsStarting>k__BackingField → 战斗初始化中 ★CombatTurnState.cs L98
                cm.<IsPaused>k__BackingField → 战斗被暂停（map/capstone 打开时单人自动）★CombatManager.cs L99
      NTreasureRoom → "treasure"                      ★TreasureRoom.cs L43
      NRestSiteRoom → "rest"                          ★RestSiteRoom.cs L57
      NMapRoom → "map"（幕首房间, _Ready 自动开图; 若 D7 未命中说明 IsOpen 尚未置位 → "map.opening"）
                                                    ★NMapRoom.cs L97-101
      NMerchantRoom 子类(NStandardMerchantRoom/NBlitzMerchantRoom) → "shop"
          子态: <Inventory>k__BackingField.<IsOpen>k__BackingField → shop.inventory
                                                    ★NMerchantRoom.cs L151; NMerchantInventory.cs L259
      null/其他 → "unknown"（过渡或异常, 附 transition 标志）
D10. 交叉校验（不改变 screen, 产生 flags）:
      flag.transition  = rm.<IsChangingRooms>k__BackingField   ★RunManager.cs L292
      flag.room_mismatch = roomM 类型与 roomN 类型不对应（§5.2 映射表）
                           或 rooms._size==0（旅行窗口 ★RunState.cs L185-186）
      flag.combat_mismatch = (roomM 是 CombatRoom) != (ts!=null && ts.<IsInProgress>k__BackingField)
                           （combat_post/event.combat 属预期不一致, 按子态解释）
      flag.game_over_model = state!=null && _players 全部 <Creature>k__BackingField._currentHp<=0
                           ★RunState.cs L193-203（与 D8 game_over 互证; 胜利假死也为 true）
```

### 9.4 建议 `/api/run` 顶层枚举

借鉴 NetScreenType（§8.2）但把 Room 展开为具体房间，并补主菜单/过渡态：

```
boot, logo, menu, teardown,
map, combat, combat_post, event, event_combat, shop, rest, treasure,
rewards, card_reward, card_select, relic_select, game_over,
pause, settings, compendium, feedback, deck_view, card_pile, simple_cards_view,
modal, remote_player, overlay_other, unknown
```
- `screen_detail`：栈顶/子菜单/房间节点的运行时类型名（如 `NDeckUpgradeSelectScreen`），免枚举爆炸。
- `flags`：transition / room_mismatch / combat_mismatch / rewards_complete / map_traveling / combat_paused / run_paused(`rm._isPaused`)。
- 与 NetScreenType 的映射：Room→{map(房间=MapRoom时)/combat/event/shop/rest/treasure}，CardSelection→{card_reward/card_select}，其余同名。**注意 NCardRewardSelectionScreen 官方归 CardSelection**，本 API 单列 card_reward 是细化（与 lead 需求一致）。

### 9.5 判别核实状态汇总

| 判别 | 状态 |
|---|---|
| menu/logo（root 类型）、主菜单 submenu/patchnotes | IL 核实（Stack 布局 UNVERIFIED-BCL） |
| map（IsOpen）、traveling | IL 核实 |
| overlay 栈顶类型（rewards/card_reward/card_select/game_over/relic_select） | IL 核实 |
| capstone（pause/settings/compendium/deck_view/card_pile） | IL 核实 |
| modal | IL 核实 |
| 房间节点类型 ↔ 模型类型映射 | IL 核实 |
| combat vs combat_post（IsInProgress） | IL 核实 |
| event.combat（HasCombatStarted + 模型栈） | IL 核实（时序待活体） |
| shop.inventory（IsOpen） | IL 核实（切换时序待活体） |
| teardown（IsCleaningUp / State=null+root=NRun） | IL 核实（窗口时长待活体） |
| Feedback/InspectCard/InspectRelic 屏 | **未纳入**（原生 Visible，UNVERIFIED，§11-V1） |
| ScreenStateTracker 字段 | **禁用**（单人失真，IL 核实） |

---

## 10. 屏幕切换时序与撕裂窗口（外部快照必读）

| # | 窗口 | 字段变化顺序（IL 核实） | 外部对策 |
|---|---|---|---|
| T1 | 地图旅行换房 | IsChangingRooms=true → **模型栈弹出（可能短暂为空）** → ClearScreens → PushRoom(新房) → room.Enter 异步预加载 → **节点后换** → IsTraveling=false → IsChangingRooms=false（RunManager.cs L958-1021；RunState.cs L185-186） | 读 `<IsChangingRooms>k__BackingField`；room_mismatch/空栈时输出 transition 而非猜；双采样 |
| T2 | 战斗结束→奖励屏 | IsInProgress=false（CombatManager.cs L1384）→ 死亡动画等待 0.5~2+s（NCombatUi.cs L412/416）→ NRewardsScreen Push | 设 combat_post 子态；不要在此窗口断言"奖励屏必在" |
| T3 | 奖励 proceed→地图 | map.IsOpen=true（NMapScreen.cs L1507）**先于** overlay 移除/房间退出；ActiveScreenContext map 优先于 overlay（L88-95） | 决策树 D7 在 D8 前，与官方一致；rewards+map 共存是正常态（AutoSlayer.cs L381） |
| T4 | NSceneContainer 换场景 | 旧子节点 QueueFree → **写 _currentScene** → AddChild（NSceneContainer.cs L75-88） | 字段可能指向尚未入树/已 free 节点；类型 sanity+双采样；CurrentScene 的原生守卫外部无法调用 |
| T5 | 地图关闭动画 | IsOpen=false 立即（L1452）；Visible=false 延迟 0.25s（L1490） | 以 IsOpen 为准（托管权威） |
| T6 | overlay 移除 | AfterOverlayClosed（**NRewardsScreen 在此 QueueFree 自身**，NRewardsScreen.cs L641）→ `_overlays.Remove`（NOverlayStack.cs L219-220） | `_items` 里可能短暂含已 free 对象；ClrMD 读前校验对象有效性/双采样 `_size` 与数组长度（state-map §0.8） |
| T7 | capstone 开/关 | Open：写字段（L197）→ AddChild（L200）；Close：Unpause → 字段=null（L241）→ AfterCapstoneClosed；overlay 栈不清空只隐藏（L183/L229） | capstone 非 null 时 overlay 仍在栈属正常；D6 先于 D8 |
| T8 | 回主菜单 | CleanUp：IsCleaningUp=true → 清 UI → **State=null（L1772）** → 返回 NGame → LoadMainMenu 换 root（NGame.cs L1086-1092） | State=null 且 root=NRun → teardown；IsCleaningUp 是权威标志 |
| T9 | 暂停菜单 | ShowScreen：Stack.Push → Type=type → Capstone.Open（NCapstoneSubmenuStack.cs L130-132）；NPauseMenu.OnSubmenuOpened → rm._isPaused=true（NPauseMenu.cs L334） | pause 判别用 capstone Type==4；_isPaused 互证；关闭顺序相反（L154-160 自动 Close） |
| T10 | 事件内开打 | EnterRoomWithoutExitingCurrentRoom：模型栈压 CombatRoom（EventRoom 仍在底）→ NCombatEventLayout.EmbeddedCombatRoom/HasCombatStarted（NCombatEventLayout.cs L82/84）；**root 房间节点仍是 NEventRoom** | event.combat 子态；roomM=CombatRoom 而 roomN=NEventRoom 是**预期** mismatch |

---

## 11. 待活体验证清单（UNVERIFIED）

| # | 事项 | 静态依据 | 验证方法（只读快照） |
|---|---|---|---|
| V1 | Feedback/InspectCard/InspectRelic 屏的原生 Visible 读法（是否需纳入 screen） | ActiveScreenContext.cs L43/51/55；Visible 无托管字段（state-map §0.7） | 打开查看卡屏时对比 NativePtr 原生 visible；确认粗粒度判别可忽略 |
| V2 | `Stack<NSubmenu>` BCL 布局 `_array`/`_size`（栈顶=_array[_size-1]） | NSubmenuStack.cs L84；.NET 9 标准布局推断 | ✅ **已实测**（2026-11-28）：`_array`/`_size` 在 **Stack 对象**上，不在 `NSubmenuStack` 上（先读 `<SubmenuStack>k__BackingField` → `_submenus` 再读 `_size`/`_array[_size-1]`）。主菜单→单人子菜单→角色选择屏栈顶类型分别为 NMainMenu 空栈 / NSingleplayerSubmenu / NCharacterSelectScreen，与原生树一致 |
| V3 | **state-map §1 "NGame.Instance 主菜单置 null" 纠错复核** | NGame.cs L541/L974（仅测试 Reset 置 null） | 主菜单快照：Instance 应非 null、root=NMainMenu、State=null；确认 lead 此前观察是否把 NRun.Instance 误记 |
| V4 | 旅行途中 `_currentRooms` 空栈窗口时长与 IsChangingRooms 覆盖性 | RunState.cs L185-186；RunManager.cs L958-1021 | 地图选点瞬间连续快照，捕获空栈/mismatch |
| V5 | combat_post 窗口实际时长（死亡动画 0.5~2+s） | NCombatUi.cs L390-418 | 战斗最后一击后高频快照，测 IsInProgress=false → NRewardsScreen 出现间隔 |
| V6 | ScreenStateTracker 单人失真（_capstoneScreen/_overlayScreen 恒 None） | ScreenStateTracker.cs L41/L50 | 单人开暂停/奖励屏读 tracker 字段确认 |
| V7 | event.combat 时序：HasCombatStarted 置位 vs EmbeddedCombatRoom 非 null vs 模型栈压入的先后 | NCombatEventLayout.cs L82/84；RunManager.cs L1356-1392 | 事件选"开打"选项时连续快照 |
| V8 | shop.inventory IsOpen 切换与 NMerchantRoom 子类（Standard/Blitz）实际出现 | NMerchantInventory.cs L420/481；MerchantRoom.cs L54/60 | 进店/开背包快照 |
| V9 | T6 已 free overlay 残留窗口（_items 含 freed 对象） | NOverlayStack.cs L219-220；NRewardsScreen.cs L641 | 奖励屏关闭瞬间双采样，验证容错逻辑 |
| V10 | NMapRoom._Ready 自动开图延迟（roomN=NMapRoom 但 IsOpen=false 的窗口） | NMapRoom.cs L97-101 | 新幕开始瞬间快照 |
| V11 | game_over 胜利路"假死"（GuaranteeKillAllPlayers 后全玩家 IsDead）与失败路的模型区分 | RunManager.cs L1421-1429；NGameOverScreen._result | 胜利/失败各快照一次，读 _result（PostRunProgressUpdateResult）找胜负字段 |
| V12 | 多人 SharedRelicPicking / RemotePlayerExpandedState（本期单人桥可暂不覆盖） | ScreenStateTracker.cs L80-84；NTreasureRoomRelicCollection.cs L366 | 联局时再验 |

---

## 12. 来源索引（full-decomp 相对路径，0.114 权威）

前缀 `docs/full-decomp/`。命名空间目录 → 本文引用类型：

| 目录 | 类型（本文引用行号见各节） |
|---|---|
| `MegaCrit.Sts2.Core.Nodes.Screens.ScreenContext/` | ActiveScreenContext.cs, IScreenContext.cs, ScreenContextUtils.cs |
| `MegaCrit.Sts2.Core.Nodes/` | NGame.cs, NRun.cs, NSceneContainer.cs |
| `MegaCrit.Sts2.Core.Nodes.CommonUi/` | NGlobalUi.cs, NModalContainer.cs |
| `MegaCrit.Sts2.Core.Nodes.Screens.Overlays/` | NOverlayStack.cs, IOverlayScreen.cs |
| `MegaCrit.Sts2.Core.Nodes.Screens.Capstones/` | NCapstoneContainer.cs, ICapstoneScreen.cs |
| `MegaCrit.Sts2.Core.Nodes.Screens/` | NCapstoneSubmenuStack.cs, CapstoneSubmenuType.cs, NRunSubmenuStack.cs, NRewardsScreen.cs, NCardPileScreen.cs, NDeckViewScreen.cs, NSimpleCardsViewScreen.cs, NCardsViewScreen.cs, NChooseARelicSelection.cs |
| `MegaCrit.Sts2.Core.Nodes.Screens.MainMenu/` | NSubmenuStack.cs, NMainMenuSubmenuStack.cs, NMainMenu.cs, NPatchNotesScreen.cs, NLogoAnimation.cs |
| `MegaCrit.Sts2.Core.Nodes.Screens.Map/` | NMapScreen.cs |
| `MegaCrit.Sts2.Core.Nodes.Screens.CardSelection/` | NCardRewardSelectionScreen.cs, NCardGridSelectionScreen.cs, NSimpleCardSelectScreen.cs, NDeckUpgradeSelectScreen.cs, NDeckTransformSelectScreen.cs, NDeckEnchantSelectScreen.cs, NDeckCardSelectScreen.cs, NCombatPileCardSelectScreen.cs, NChooseACardSelectionScreen.cs, NChooseABundleSelectionScreen.cs |
| `MegaCrit.Sts2.Core.Nodes.Screens.GameOverScreen/` | NGameOverScreen.cs |
| `MegaCrit.Sts2.Core.Nodes.Screens.PauseMenu/` | NPauseMenu.cs |
| `MegaCrit.Sts2.Core.Nodes.Screens.Shops/` | NMerchantInventory.cs |
| `MegaCrit.Sts2.Core.Nodes.Screens.TreasureRoomRelic/` | NTreasureRoomRelicCollection.cs |
| `MegaCrit.Sts2.Core.Nodes.Rooms/` | NCombatRoom.cs, NEventRoom.cs, NMerchantRoom.cs, NStandardMerchantRoom.cs, NBlitzMerchantRoom.cs, NRestSiteRoom.cs, NTreasureRoom.cs, NMapRoom.cs |
| `MegaCrit.Sts2.Core.Nodes.Events/` | NCombatEventLayout.cs, NAncientEventLayout.cs, ICustomEventNode.cs |
| `MegaCrit.Sts2.Core.Nodes.Events.Custom/` | NFakeMerchant.cs |
| `MegaCrit.Sts2.Core.Nodes.Events.Custom.CrystalSphere/` | NCrystalSphereScreen.cs |
| `MegaCrit.Sts2.Core.Nodes.Vfx/` | NByrdEvolutionVfx.cs |
| `MegaCrit.Sts2.Core.Nodes.Combat/` | NCombatUi.cs, NCombatCardPile.cs |
| `MegaCrit.Sts2.Core.Nodes.Multiplayer/` | NMultiplayerPlayerExpandedState.cs, NMultiplayerPlayerState.cs |
| `MegaCrit.sts2.Core.Nodes.TopBar/`（注意目录小写 sts2） | NTopBarDeckButton.cs |
| `MegaCrit.Sts2.Core.Rooms/` | AbstractRoom.cs, RoomType.cs, CombatRoom.cs, EventRoom.cs, MerchantRoom.cs, RestSiteRoom.cs, TreasureRoom.cs, MapRoom.cs |
| `MegaCrit.Sts2.Core.Runs/` | RunManager.cs, RunState.cs |
| `MegaCrit.Sts2.Core.Combat/` | CombatManager.cs, CombatTurnState.cs |
| `MegaCrit.Sts2.Core.Commands/` | CreatureCmd.cs |
| `MegaCrit.Sts2.Core.Rewards/` | RewardsSet.cs, Reward.cs, CardReward.cs（+GoldReward/RelicReward/PotionReward/SpecialCardReward/CardUpgradeReward/CardRemovalReward/LinkedRewardSet） |
| `MegaCrit.Sts2.Core.Multiplayer.Game/` | RewardsSetSynchronizer.cs |
| `MegaCrit.Sts2.Core.Multiplayer.Game.PeerInput/` | ScreenStateTracker.cs |
| `MegaCrit.Sts2.Core.Entities.Multiplayer/` | NetScreenType.cs |
| `MegaCrit.Sts2.Core.AutoSlay/` | AutoSlayer.cs |
| `MegaCrit.Sts2.Core.AutoSlay.Helpers/` | ScreenInvariants.cs, WaitHelper.cs |
| `MegaCrit.Sts2.Core.AutoSlay.Navigation/` | RunPosition.cs, RoomNavigators.cs, MapNavigator.cs |
| `MegaCrit.Sts2.Core.AutoSlay.Handlers.Rooms/` | CombatRoomHandler.cs, EventRoomHandler.cs, ShopRoomHandler.cs, TreasureRoomHandler.cs, RestSiteRoomHandler.cs, VictoryRoomHandler.cs |
| `MegaCrit.Sts2.Core.AutoSlay.Handlers.Screens/` | MapScreenHandler.cs, RewardsScreenHandler.cs, CardRewardScreenHandler.cs, GameOverScreenHandler.cs, ChooseACardScreenHandler.cs, ChooseABundleScreenHandler.cs, ChooseARelicScreenHandler.cs, Deck*ScreenHandler.cs, SimpleCardSelectScreenHandler.cs, CrystalSphereScreenHandler.cs, ByrdEvolutionScreenHandler.cs |
| `MegaCrit.Sts2.Core.Models.Relics/` | PandorasBox.cs |

---

## 13. P1 落地与活体验证（2026-11-27，GameBridge /api/run）

实现：`tools/GameBridge/src/Reading/ClrmdStateReader.Run.cs`（判别 + 负载）、`src/Contracts/RunSnapshot.cs`（契约）、
`src/Native/NativeUi.cs`（通用 UI 定位）、`src/Actions/RunActions.cs`（奖励屏动作）。契约见 `docs/bridge-state-api.md §6/§7`。

### 13.1 实机走过的链路（同一测试局，逐屏快照）

`event`（Neow 对话态）→ `map`（D7 命中）→ `combat`（NIBBIT）→ `combat_post` → `rewards`（金+卡）
→ 点金（gold 99→117，按钮消失、模型项 taken=true）→ 点卡（`card_reward`，3 候选带坐标）
→ 选 TREMBLE（deck 10→11）→ proceed → `map`。

判别一次未错：D6/D7 先于 D8 已活体确认（奖励 proceed 后 map.IsOpen 先置位的 T3 窗口内 `screen` 直接是 map）。

### 13.2 与勘察文档的偏差 / 新增事实

| # | 事实 | 影响 |
|---|---|---|
| P1-1 | `netMode` 运行时类型短名是 `NetSingleplayerGameService`/`NetHostGameService`/`NetClientGameService`/`NetReplayGameService`（§12.1-6 写的是 `NetSingleplayer`/`NetHost`/`NetClient`） | 模式判别按短名映射表实现；README 纠错 |
| P1-2 | 奖励项与按钮**必须按对象地址对齐**：`_rewardButtons[i].<Reward>` ↔ `set.<Rewards>` 对象地址。领取后按钮被移除、模型项保留（`<SuccessfullySelected>=true`），按序号会在首次领取后错位 | 见 §7 已有说明；实现按地址匹配 |
| P1-3 | 奖励**全领完时奖励栈已 pop**（`rewardsStack` 空），但屏幕仍 `rewards` 等 proceed | proceed 坐标改从 `NRewardsScreen._proceedButton` 取（`ui.proceed`），不依赖奖励负载 |
| P1-4 | `NCardRewardSelectionScreen._cardRow` 与 `NGridCardHolder` 自身 **size=0×0**；可点矩形在 `Hitbox` 后代（活体 300×422，中心与手牌一致 x=432.4/680.5/928.6，y=435.8） | `NativeUi.TryClickPoint`：自身矩形 → Hitbox 后代 → 最大可见后代 |
| P1-5 | 事件屏进场先是对白态（只有"继续"按钮），选项按钮尚未生成；对白每次"继续"推进一层，选项未出现前 OptionsContainer 无 children | 事件读取（P3）必须加 `event_dialogue` 子态，判据用 `OptionsContainer` 无子 + 继续按钮可见 |
| P1-6 | `combatMismatch` 原公式（roomM 是 CombatRoom != IsInProgress）在 map/combat_post 恒为 true（房间节点残留）→ 改为单向异常（在打但无战斗场景） | 契约语义已收紧，见 §10-D10 注 |

### 13.3 §11 清单更新

- V4（换房空栈窗口）：P1 期间选点进战斗、战斗后 proceed 各走过一次，未捕获空栈；`transition` 标志工作正常，仍需高频采样专项验证。
- V5（combat_post 时长）：实测最后一击到 `rewards` 出现约 1.5~2s（本次两次采样均落在 `combat_post`），与 0.5~2+s 推断一致。
- V9（T6 已 free overlay 残留）：奖励 proceed 后连续读未出现残留（`_overlays` 末元素直接变空/回到房间），容错逻辑保留。
- 新增 **V13**：事件对白态（P1-5）——对白推进与选项生成时序仍 UNVERIFIED，P3 实现时补。
- V1/V2/V3/V6~V8/V10~V12：本次未触及，保持 UNVERIFIED。

（完）
