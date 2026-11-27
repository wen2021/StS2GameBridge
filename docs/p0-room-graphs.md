# Slay the Spire 2 v0.114.0 — 非战斗屏幕托管对象图（P0 Room Graphs）

- 来源程序集：`D:\Steam\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64\sts2.dll`（Godot 4.5.1 Mono + .NET 9，x86_64）。
- 全部结论来自 `docs/full-decomp/<命名空间目录>/<类型名>.cs`（0.114 全量 ilspycmd 输出，权威）。**根目录 `decomp/`（0.113.1）禁用。**
- 本文是 `docs/state-map.md` 的非战斗屏扩展；读取约定（自动属性 `<Prop>k__BackingField`、主构造捕获 `<param>P`、静态单例 `<Instance>k__BackingField`、List=`_items`+`_size`、Dictionary=`_entries`+`_count`、虚属性无字段）完全沿用 state-map §0，不再重复。
- 只读静态勘察：未运行游戏、未附加进程。凡标 **UNVERIFIED** 的条目需要活体验证。
- 行号均指 full-decomp 对应 `.cs` 文件。来源用短前缀，见 §0.2 图例。

---

## 0. 约定与来源图例

### 0.1 与 state-map 的衔接（静态根 recap）

```text
rm    = static MegaCrit.Sts2.Core.Runs.RunManager.<Instance>k__BackingField   # RunManager 单例 (Runs/RunManager.cs L81)
state = rm.<State>k__BackingField                                            # RunState? ; null = 不在对局中 (L313)
room  = state._currentRooms._items[ state._currentRooms._size - 1 ]          # 当前房间 = 栈末元素 (Runs/RunState.cs L49,L178)
me    = state._players._items[0]                                             # 单人；多人按 LocalContext.<NetId>k__BackingField 匹配 <NetId>k__BackingField
```

**核心结论（本次勘察最重要发现）**：非战斗房间的"屏幕状态"大多**不在房间对象上**，而在 `RunManager` 的各 **Synchronizer**（多人同步器，单人同样使用）里。房间对象（`EventRoom`/`MerchantRoom`/`RestSiteRoom`/`TreasureRoom`）基本是壳，只持有 canonical 模型或反向指针。真正的选项/库存/奖励栈在：

| 屏幕 | 状态所在（rm 的字段） | 类型 | 来源 |
|---|---|---|---|
| 事件 | `<EventSynchronizer>k__BackingField` | EventSynchronizer | Runs/RunManager.cs L199 |
| 商店 | `<MerchantSynchronizer>k__BackingField` | MerchantSynchronizer | L207 |
| 休息 | `<RestSiteSynchronizer>k__BackingField` | RestSiteSynchronizer | L205 |
| 奖励 | `<RewardsSetSynchronizer>k__BackingField` | RewardsSetSynchronizer | L203 |
| 宝箱遗物 | `<TreasureRoomRelicSynchronizer>k__BackingField` | TreasureRoomRelicSynchronizer | L211 |
| 宝箱金币/一次性 | `<OneOffSynchronizer>k__BackingField` | OneOffSynchronizer | L209 |
| 地图投票 | `<MapSelectionSynchronizer>k__BackingField` | MapSelectionSynchronizer | L193 |
| 卡牌选择(升级/移除弹窗) | `<PlayerChoiceSynchronizer>k__BackingField` / `<CardSelectorStack>k__BackingField` | — | L197 / L225 |

这些 synchronizer 内部几乎都用 `List<T> _xxx`，**按玩家槽位索引**（`_playerCollection.GetPlayerSlotIndex(player)` = `state._players.IndexOf(player)`，单人恒 0）。索引 0 即本地玩家（单人）。

### 0.2 来源短前缀图例（全部相对 `docs/full-decomp/`）

| 前缀 | 完整命名空间目录 |
|---|---|
| `Runs/` | MegaCrit.Sts2.Core.Runs |
| `RunsHistory/` | MegaCrit.Sts2.Core.Runs.History |
| `Rooms/` | MegaCrit.Sts2.Core.Rooms |
| `Map/` | MegaCrit.Sts2.Core.Map |
| `Models/` | MegaCrit.Sts2.Core.Models |
| `ModelsEvents/` | MegaCrit.Sts2.Core.Models.Events |
| `Acts/` | MegaCrit.Sts2.Core.Models.Acts |
| `Events/` | MegaCrit.Sts2.Core.Events |
| `Merchant/` | MegaCrit.Sts2.Core.Entities.Merchant |
| `RestSite/` | MegaCrit.Sts2.Core.Entities.RestSite |
| `Rewards/` | MegaCrit.Sts2.Core.Rewards |
| `Potions/` | MegaCrit.Sts2.Core.Entities.Potions |
| `Relics/` | MegaCrit.Sts2.Core.Entities.Relics |
| `Players/` | MegaCrit.Sts2.Core.Entities.Players |
| `Cards/` | MegaCrit.Sts2.Core.Entities.Cards |
| `Creatures/` | MegaCrit.Sts2.Core.Entities.Creatures |
| `Rngs/` | MegaCrit.Sts2.Core.Entities.Rngs |
| `Save/` | MegaCrit.Sts2.Core.Entities.Save |
| `TreasurePicking/` | MegaCrit.Sts2.Core.Entities.TreasureRelicPicking |
| `MGame/` | MegaCrit.Sts2.Core.Multiplayer.Game |
| `Random/` | MegaCrit.Sts2.Core.Random |
| `Localization/` | MegaCrit.Sts2.Core.Localization |
| `Helpers/` | MegaCrit.Sts2.Core.Helpers |
| `Commands/` | MegaCrit.Sts2.Core.Commands |
| `Nodes/` | MegaCrit.Sts2.Core.Nodes |
| `NRooms/` | MegaCrit.Sts2.Core.Nodes.Rooms |
| `NMap/` | MegaCrit.Sts2.Core.Nodes.Screens.Map |
| `NEvents/` | MegaCrit.Sts2.Core.Nodes.Events |
| `NShops/` | MegaCrit.Sts2.Core.Nodes.Screens.Shops |
| `NRestSite/` | MegaCrit.Sts2.Core.Nodes.RestSite |
| `NRewards/` | MegaCrit.Sts2.Core.Nodes.Rewards |
| `NScreens/` | MegaCrit.Sts2.Core.Nodes.Screens |
| `NGameOver/` | MegaCrit.Sts2.Core.Nodes.Screens.GameOverScreen |
| `NCommonUi/` | MegaCrit.Sts2.Core.Nodes.CommonUi |

### 0.3 集合/值类型补充约定

- **Dictionary**（.NET 9）：`_entries`(Entry[]) + `_count`。按项目约定遍历 `_entries[0.._count)`，**以 key 引用非空判有效**（别信 hashCode）。Entry 内布局 `hashCode:int, next:int, key, value`。
- **HashSet<T>**（.NET 9 BCL，**非游戏 IL，UNVERIFIED 需活体**）：字段 `_buckets`(int[]) + `_slots`(Slot[]) + `_count`；Slot=`hashCode:int,next:int,value:T`。有效项判据建议活体确认（本项目 Dictionary 用 key 非空；HashSet 的 Slot 无独立 key，value 即元素，可能需 `hashCode>=0`）。`MapPoint.Children`/`parents`、`ActMap.startMapPoints` 都是 HashSet，读地图边时务必先活体校准。
- **二维数组 `MapPoint?[,]`**（`ActMap.Grid`）：CLR 多维数组行主序，`Grid[col,row]` 的元素下标 = `col * rowCount + row`（rowCount=第二维长度）。ClrMD `ArrayObject` 可读 rank/各维长度。
- **MapCoord** struct：`col`(int,@0) + `row`(int,@4)，共 8 字节（Map/MapCoord.cs L14,L17，主构造参数直接赋给同名字段，是普通字段非自动属性）。
- **Nullable<MapCoord>**：hasValue(bool,@0) + col(@4) + row(@8)，共 12 字节。
- **MapLocation** struct：`actIndex`(int,@0) + `coord`(Nullable<MapCoord>,@4)，共 16 字节（Runs/MapLocation.cs L18,L24）。
- **RunLocation** struct：`mapLocation`(MapLocation,@0,16B) + `roomId`(int?,@16: hasValue@16,value@20)，共 24 字节（Runs/RunLocation.cs L20,L26）。
- **MapVote** record struct：`mapGenerationCount`(int,@0) + `coord`(MapCoord,@4)，共 12 字节（MGame/MapVote.cs L17,L22）。
- 以上 struct 偏移按 IL 字段顺序 + x64 对齐推断，**偏移数值 UNVERIFIED 需活体**（字段名与顺序已 IL 核实）。

---

## 1. 公共基础

### 1.1 RunState 全字段表（Runs/RunState.cs）

| 字段 | 类型 | 说明 | 来源行 |
|---|---|---|---|
| `_players` | List\<Player> | 所有玩家 | L28 |
| `_currentActIndex` | int | 当前幕索引（0 起） | L30 |
| `_visitedMapCoords` | List\<MapCoord> | **当前幕已访问坐标**；末元素=当前位置 | L32 |
| `_mapPointHistory` | List\<List\<MapPointHistoryEntry>> | 每幕一个内层 List，每个访问过的地图点一条 | L34 |
| `_currentRooms` | List\<AbstractRoom> | **房间栈**；末元素=当前房间 | L49 |
| `_visitedEventIds` | HashSet\<ModelId> | 本 run 已见事件 id | L51 |
| `_allCards` | List\<CardModel> | run 内创建过的所有卡 | L58 |
| `<Acts>k__BackingField` | IReadOnlyList\<ActModel> | 各幕模型（实际 List） | L68 |
| `<NextRoomId>k__BackingField` | int | 当前坐标内下一个房间 Id | L95 |
| `<Map>k__BackingField` | ActMap | **当前幕地图图结构**（默认 NullActMap.Instance） | L105 |
| `<ActFloor>k__BackingField` | int | 当前幕楼层 = 当前 coord.row+1 | L155 |
| `<GameMode>k__BackingField` | GameMode 枚举 | 模式 | L208 |
| `<IsCustomGame>k__BackingField` | bool | 自定义局 | L213 |
| `<AscensionLevel>k__BackingField` | int | 进阶等级 | L218 |
| `<Rng>k__BackingField` | RunRngSet | run 随机数集（种子） | L223 |
| `<Odds>k__BackingField` | RunOddsSet | 概率集 | L228 |
| `<SharedRelicGrabBag>k__BackingField` | RelicGrabBag | 共享遗物池 | L233 |
| `<UnlockState>k__BackingField` | UnlockState | 解锁状态 | L242 |
| `<Modifiers>k__BackingField` | IReadOnlyList\<ModifierModel> | 自定义/每日修饰 | L253 |
| `<BadgeModels>k__BackingField` | IReadOnlyList\<BadgeModel> | 徽章 | L258 |
| `<RunModels>k__BackingField` | IReadOnlyList\<RunModel> | run 级单例模型 | L263 |
| `<Dominion>k__BackingField` | DominionModel? | Dread 模式支配 | L269 |
| `<ExtraFields>k__BackingField` | ExtraRunFields | 额外字段(StartedWithNeow 等) | L274 |

**计算属性（无字段，需替代读法）**：
- `CurrentMapCoord` = `_visitedMapCoords` 末元素（空则 null）(L115-125)。
- `CurrentMapPoint` = `Map.GetPoint(CurrentMapCoord)` (L130-140)。
- `CurrentRoom` = `_currentRooms` 末元素 (L178)；`BaseRoom` = 首元素 (L188)。
- `MapLocation` = `new MapLocation(CurrentMapCoord, _currentActIndex)` (L150)；`RunLocation` = `new RunLocation(MapLocation, CurrentRoom?.Id)` (L145)。**外部直接由 `_visitedMapCoords`+`_currentActIndex`+`CurrentRoom.<Id>k__BackingField` 组装。**
- `TotalFloor` = `_mapPointHistory` 各内层 Count 之和 (L161)。
- `IsGameOver` = `_players` 非空且全部 `Creature.IsDead` (L193-203)；`IsDead`=`_currentHp<=0`（Creatures/Creature.cs L206,L208）。
- `Act` = `Acts[_currentActIndex]` (L100)。

### 1.2 AbstractRoom 与房间类型判别（Rooms/AbstractRoom.cs）

| 字段 | 类型 | 说明 | 来源行 |
|---|---|---|---|
| `<Id>k__BackingField` | int? | 当前坐标内房间序号（hasValue@0,value@4） | L32 |
| `RoomType` | **抽象虚属性，无字段** | 按运行时类型映射 | L12 |
| `ModelId` | **抽象虚属性，无字段** | 战斗/事件房间返回模型 Id | L17 |
| `IsPreFinished` | 虚属性，默认 false | 子类用 `_isPreFinished` 字段 | L24 |

**RoomType 判别（按 `_currentRooms` 末元素的运行时类型）**：

| 运行时类型 | RoomType | ModelId | 来源 |
|---|---|---|---|
| CombatRoom | Encounter.RoomType(Monster/Elite/Boss) | Encounter.Id | Rooms/CombatRoom.cs L29,L31 |
| EventRoom | Event(6) | CanonicalEvent.Id | Rooms/EventRoom.cs L20,L22 |
| MerchantRoom | Shop(5) | null | Rooms/MerchantRoom.cs L21,L23 |
| RestSiteRoom | RestSite(7) | null | Rooms/RestSiteRoom.cs L19,L21 |
| TreasureRoom | Treasure(4) | null | Rooms/TreasureRoom.cs L22,L24 |
| MapRoom | Map(8) | null | Rooms/MapRoom.cs L14,L16 |

`IsVictoryRoom`（计算）= 是 EventRoom 且 `CanonicalEvent is TheArchitect`（AbstractRoom.cs L37-47）。外部判别：`CanonicalEvent.<Id>k__BackingField.<Entry>k__BackingField == "THE_ARCHITECT"`（Id 由类名 Slugify 而来，Models/ModelDb.cs L563-566 + Helpers/StringHelper.cs L95-100）。

**CombatRoom 补充字段**（Rooms/CombatRoom.cs，奖励/事件桥接用）：`_isPreFinished`(L25)、`_extraRewards` Dictionary\<Player,List\<Reward>>(L27)、`<CombatState>k__BackingField`(L41)、`<GoldProportion>k__BackingField` float(L51)、`<ShouldCreateCombat>k__BackingField`(L60)、`<ShouldResumeParentEventAfterCombat>k__BackingField`(L67)、`<ParentEventId>k__BackingField` ModelId?(L73)。

### 1.3 AbstractModel / ModelId 公共字段

- `AbstractModel`：`<Id>k__BackingField`(ModelId, Models/AbstractModel.cs L33)、`<IsMutable>k__BackingField`(bool,L35)、`<CategorySortingId>k__BackingField`(int,L44)、`<EntrySortingId>k__BackingField`(int,L51)。
- `ModelId`（record）：`<Category>k__BackingField`(string, Models/ModelId.cs L9)、`<Entry>k__BackingField`(string,L11)。读法 `model.<Id>k__BackingField.<Entry>k__BackingField`。
- **canonical vs mutable**：房间/奖励里的模型多为 mutable 副本，`_canonicalInstance` 字段指回规范版。事件选项、商店卡等读 mutable 实例即可。

---

## 2. 地图屏

> **实现状态（P2 已落地）**：`GET /api/map` 一次返回整张有向图；读取走 §2.4 的
> `_mapPointDictionary`（坐标↔节点）+ `NMapPoint.<Point>` 模型 + `Children`/`parents` + `_state` + 原生矩形，
> **因此 §2.1 的 `Grid` 二维数组实际不需要读**（其 [7,N] 偏移仍未验证，但不影响功能）。
> 实测 Act1 测试局：70 节点 / 85 边，`children↔parents` 双向互证通过。
> 选点动作 `POST /api/act {"id":"map:col,row"}` 只点 `_state==Travelable` 且有屏幕坐标的节点。

### 2.1 图结构存哪

**地图图结构在 `RunState.<Map>k__BackingField`（ActMap），不在 ActModel。** ActModel（`state.<Acts>k__BackingField[_currentActIndex]`）只持有房间池 `_rooms`(RoomSet) 与生成参数，地图由 `ActModel.CreateMap`→`StandardActMap.CreateFor` 生成后赋给 `State.Map`（Runs/RunManager.cs L899 `State.Map = map`）。

`ActMap` 是抽象基类；**所有子类都用同名 get-only 自动属性**，故可按基类字段名统一读：

| 字段（各子类同名） | 类型 | 说明 | 来源 |
|---|---|---|---|
| `startMapPoints` | HashSet\<MapPoint>（公共普通字段） | 第一层可选起点 | Map/ActMap.cs L11 |
| `<BossMapPoint>k__BackingField` | MapPoint | Boss 点（在 Grid 之外，row=rowCount） | StandardActMap.cs L67 |
| `<StartingMapPoint>k__BackingField` | MapPoint | 起点（col=3,row=0） | L69 |
| `<SecondBossMapPoint>k__BackingField` | MapPoint? | 双 Boss（A10+），否则 null | L71 |
| `<Grid>k__BackingField` | MapPoint?[,] | **二维网格 [7, _mapLength]** | L79 |

子类：`StandardActMap`(常规)、`SavedActMap`(读档重建, Map/SavedActMap.cs L18-24 同名字段)、`BlitzActMap`、`GoldenPathActMap`、`SpoilsActMap`、`NullActMap`(默认空图, Grid=[0,0])。**GoldenPath/Spoils 不 override SecondBossMapPoint → 基类虚属性返回 null，无该字段**（读前先判运行时类型）。

StandardActMap 私有字段：`_pointTypeCounts`(MapPointTypeCounts,L21)、`_mapLength`(int,L23)、`_rng`(Rng,L25)、`<ShouldReplaceTreasureWithElites>k__BackingField`(bool,L77)。构造：`Grid=new MapPoint[7,_mapLength]`(L95)，`_mapLength=actModel.GetNumberOfRooms(isMultiplayer)+1`(L93)。

### 2.2 MapPoint 节点字段（Map/MapPoint.cs）

| 字段 | 类型 | 说明 | 来源行 |
|---|---|---|---|
| `coord` | MapCoord（公共普通字段） | 坐标 col/row | L15 |
| `<PointType>k__BackingField` | MapPointType 枚举 | 节点类型 | L23 |
| `<CanBeModified>k__BackingField` | bool | 是否可被模型改写 | L21 |
| `<Children>k__BackingField` | HashSet\<MapPoint> | **子节点（向下边）** | L27 |
| `parents` | HashSet\<MapPoint>（公共普通字段） | 父节点（向上边） | L13 |
| `_quests` | List\<AbstractModel> | 节点上的任务标记(SpoilsMap 等) | L11 |
| `NodeMarkedChanged` | event Action?（委托字段） | UI 刷新事件 | L29 |

**MapPoint 本身没有"已访问/可达"字段**——这些是 run 级/UI 级状态（见 §2.3）。

### 2.3 当前位置 / 已访问 / 下一步可选

- **当前位置** = `state._visitedMapCoords` 末元素（MapCoord）。`CurrentMapPoint`=`Map.GetPoint(coord)`。
- **已访问** = `_visitedMapCoords` 全体（仅当前幕；换幕清空，RunState.cs L83）。
- **下一步可选**（权威逻辑 `MapTravel.GetTravelablePointsFrom`，Map/MapTravel.cs L14-21）：
  - 一般 = `currentPoint.Children`；
  - 若 `Hook.ShouldAllowFreeTravel` 为真 = 整个 `row+1` 行（`Map.GetPointsInRow`）。**hook 结果无托管缓存，外部默认按 Children，自由旅行需活体/重放 hook。**
- **UI 侧状态**（NMapScreen.RecalculateTravelability，NMap/NMapScreen.cs L907-954）：
  - 所有已访问 coord → `Traveled`；
  - 末 coord == Boss 且有二 Boss → 二 Boss `Travelable`；
  - 末 coord.row == Grid rowCount-1 → Boss `Travelable`；
  - 否则 Children → `Travelable`；
  - 无已访问 → StartingMapPoint `Travelable`。
- `MapPointState` 枚举：None=0, Travelable=1, Traveled=2, Untravelable=3（Map/MapPointState.cs）。**该枚举只存在于 UI 节点 `NMapPoint._state`，模型层没有。**

### 2.4 地图 UI 桥接（NMapScreen / NMapPoint）

`NMapScreen`（NMap/NMapScreen.cs）：`_map`(ActMap,L502)、`_mapPointDictionary` Dictionary\<MapCoord,NMapPoint>(L552)、`_marker`(NMapMarker,L520)、`_bossPointNode`(L512)、`_secondBossPointNode`(L514)、`_startingPointNode`(L516)、`_runState`(RunState,L592)、`<IsOpen>k__BackingField`(L604)、`<IsTravelEnabled>k__BackingField`(L606)、`<IsTraveling>k__BackingField`(L612)、`<Drawings>k__BackingField`(L614)。

`NMapPoint`（NMap/NMapPoint.cs）：`_state`(MapPointState,L165)、`<Point>k__BackingField`(MapPoint,L215)、`_screen`(NMapScreen,L177)、`_runState`(L167)、`<VoteContainer>k__BackingField`(L191)。`State` 属性读写 `_state`(L220-234)。

`NMapMarker`（NMap/NMapMarker.cs）：`_posOffset`(Vector2,L84)、`_isEnabled`(L86)、`_isInverted`(L88)；**屏幕位置是原生属性，需 NativePtr**（state-map §6）。

**地图屏 UI 根链**：`NGame.<Instance>k__BackingField.<RootSceneContainer>k__BackingField._currentScene`(NRun) `.<GlobalUi>k__BackingField.<MapScreen>k__BackingField`(NMapScreen)（Nodes/NRun.cs L177、NCommonUi/NGlobalUi.cs L166）。注意 NMapScreen 挂在 GlobalUi 下，**不是** `_roomContainer` 的房间；`_roomContainer._currentScene` 在幕首是 `NMapRoom`。

### 2.5 地图投票（多人）

`MapSelectionSynchronizer`（MGame/MapSelectionSynchronizer.cs）：`_votes` List\<MapVote?>(L25)、`_predictedVote`(MapVote?,L33)、`_predictedVoteSet`(bool,L38)、`_acceptingVotesFromSource`(MapLocation,L23)。`GetVote(player)`=`_votes[slot]`(L128-134)。单人可忽略。

### 2.6 地图读取链（照抄）

```text
rm    = static RunManager.<Instance>k__BackingField
state = rm.<State>k__BackingField
map   = state.<Map>k__BackingField                       # ActMap(实际 StandardActMap/SavedActMap)
grid  = map.<Grid>k__BackingField                        # MapPoint?[,] ; rowCount=第二维长度
boss  = map.<BossMapPoint>k__BackingField
start = map.<StartingMapPoint>k__BackingField
secondBoss = map.<SecondBossMapPoint>k__BackingField     # 可能无字段(GoldenPath/Spoils)→先判类型

# 当前位置
visited = state._visitedMapCoords                        # List<MapCoord>
curCoord = visited._items[visited._size-1]               # {col,row}
curPoint = grid[curCoord.col * rowCount + curCoord.row]  # 或 boss/start 特判

# 节点类型 / 边
foreach p in grid 非空元素:
  type   = p.<PointType>k__BackingField                  # MapPointType
  coord  = p.coord                                       # {col,row}
  children = p.<Children>k__BackingField                 # HashSet<MapPoint> (布局需活体校准)
  parents  = p.parents                                   # HashSet<MapPoint>

# 下一步可选(默认)
next = curPoint.<Children>k__BackingField                # 自由旅行 hook 时=整 row+1 行(UNVERIFIED)
# 已访问判定: coord ∈ visited
# UI 状态(可选): NMapScreen._mapPointDictionary[coord]._state
```

### 2.7 地图 UNVERIFIED
- HashSet 内部布局（_buckets/_slots/_count 与有效项判据）——BCL 推断，需活体。
- 二维数组元素偏移公式 `col*rowCount+row`——需活体确认 ClrMD 读法。
- `Hook.ShouldAllowFreeTravel` 无缓存，自由旅行（如遗物）场景的"下一步"需重放 hook。
- struct 偏移（MapCoord/MapLocation 等）数值需活体。

---

## 3. 事件屏

### 3.1 模型类型与桥接

- 房间：`EventRoom`（Rooms/EventRoom.cs）。字段：`_isPreFinished`(bool,L18)、`<CanonicalEvent>k__BackingField`(EventModel,**canonical**,L29)、`<OnStart>k__BackingField`(Action\<EventModel>?,L37)。`LocalMutableEvent` 是计算属性=`RunManager.Instance.EventSynchronizer.GetLocalEvent()`(L35)。
- **本地可变事件实例**在 `rm.<EventSynchronizer>k__BackingField._events[slot]`（MGame/EventSynchronizer.cs L28）。`_events` 每玩家一个 mutable 副本（BeginEvent 里 `canonicalEvent.ToMutable()`，L118-125）。`GetLocalEvent()`=`GetEventForPlayer(LocalPlayer)`=`_events[slot]`(L341-350)。
- EventSynchronizer 其它字段：`_canonicalEvent`(EventModel?,L33)、`_playerVotes` List\<uint?>(L38,共享事件投票)、`_pageIndex`(uint,L43,选项页码)、`_localPlayerId`(ulong,L26)、`_playerCollection`(L24)、`_combatSynchronizer`(EventCombatSynchronizer,L59)。
- 事件模型基类 `EventModel`（Models/EventModel.cs，抽象）；具体事件在 `ModelsEvents/`（如 TheArchitect、DenseVegetation）。Ancient（幕首）用 `AncientEventModel`（Models/AncientEventModel.cs）。

### 3.2 EventModel 字段（Models/EventModel.cs）

| 字段 | 类型 | 说明 | 来源行 |
|---|---|---|---|
| `_currentOptions` | List\<EventOption>? | **当前页选项列表** | L39 |
| `_isFinished` | bool | 事件是否结束 | L41 |
| `_cleanupCalled` | bool | 清理已调用 | L43 |
| `_dynamicVars` | DynamicVarSet? | 动态数值 | L45 |
| `_canonicalInstance` | EventModel | 规范版 | L47 |
| `_combatSynchronizer` | EventCombatSynchronizer? | 事件内战斗 | L37 |
| `<Owner>k__BackingField` | Player? | 所属玩家（canonical 为 null） | L74 |
| `<Description>k__BackingField` | LocString? | 当前描述 | L84 |
| `<Rng>k__BackingField` | Rng | 事件私有 RNG | L145 |
| `<Node>k__BackingField` | Control? | 事件 UI 节点 | L177 |
| `StateChanged` | event（委托字段） | 状态变化 | L219 |

**虚属性（无字段，按 Id/子类映射）**：`LayoutType`(EventLayoutType,L171)、`IsShared`(bool,L82)、`IsDeterministic`(L57)、`LocTable`(string,L61,默认"events")、`CanonicalEncounter`(L90)。
`CurrentOptions` 属性 getter 惰性初始化 `_currentOptions`(L111-122)——**外部直接读 `_currentOptions`，可能为 null（未初始化）**。
`IsFinished` 读写 `_isFinished`(L98-109)。

`AncientEventModel` 补充（Models/AncientEventModel.cs）：`_dialogueSet`(L28)、`_generatedOptions` List\<EventOption>?(L30)、`<HealedAmount>k__BackingField`(int,L124)、`LayoutType`=>Ancient(L95)、`LocTable`=>"ancients"(L34)。

### 3.3 EventOption 字段（Events/EventOption.cs）

| 字段 | 类型 | 说明 | 来源行 |
|---|---|---|---|
| `<TextKey>k__BackingField` | string | 本地化键前缀 | L14 |
| `<Title>k__BackingField` | LocString | 标题 | L16 |
| `<Description>k__BackingField` | LocString | 描述 | L18 |
| `<OnChosen>k__BackingField` | Func\<Task>? | 选中回调（**委托，效果不可外部读**） | L20 |
| `<HoverTips>k__BackingField` | IEnumerable\<IHoverTip> | 悬停提示 | L22 |
| `<IsLocked>k__BackingField` | bool | 锁定(=OnChosen==null) | L24 |
| `<IsProceed>k__BackingField` | bool | 是否"继续"按钮 | L26 |
| `<WasChosen>k__BackingField` | bool | **是否已选** | L28 |
| `<Relic>k__BackingField` | RelicModel? | 关联遗物（给遗物的选项） | L30 |
| `<DisableOnChosen>k__BackingField` | bool | 选后禁用 | L32 |
| `<WillKillPlayer>k__BackingField` | Func\<Player,bool>? | 致死预警回调 | L34 |
| `<ShouldSaveChoiceToHistory>k__BackingField` | bool | 记入历史 | L36 |
| `<HistoryName>k__BackingField` | LocString | 历史名 | L38 |
| `<ShouldSaveVariablesToHistory>k__BackingField` | bool | 历史存变量 | L40 |

**选项效果**：`OnChosen` 是委托，外部无法读"效果"。替代：用 `TextKey`+事件 `LocTable` 查本地化文本，`Description`/`Title` 的 LocString `_variables` 提供动态数值；给遗物的选项读 `<Relic>k__BackingField`。**已选状态**=`<WasChosen>k__BackingField`；**锁定**=`<IsLocked>k__BackingField`（或 `<OnChosen>k__BackingField==null`）。

### 3.4 NEventRoom 桥接（NRooms/NEventRoom.cs）

| 字段 | 类型 | 说明 | 来源行 |
|---|---|---|---|
| `_event` | EventModel | **本地 mutable 事件** | L120 |
| `_runState` | IRunState | 反向 run | L122 |
| `_isPreFinished` | bool | 预完成 | L124 |
| `_eventContainer` | NSceneContainer | 布局容器 | L126 |
| `_connectedOptions` | List\<EventOption> | 已接线选项 | L130 |

`NEventLayout`（NEvents/NEventLayout.cs）：`_event`(EventModel,L195)、`_optionsContainer`(VBoxContainer,L185)、`_description`(MegaRichTextLabel?,L208)、`_title`(MegaLabel?,L193)。`OptionButtons`=容器 children 里的 NEventOptionButton（计算，L218）。
`NEventOptionButton`（NEvents/NEventOptionButton.cs）：`<Event>k__BackingField`(L259)、`<Option>k__BackingField`(EventOption,L261)、`<Index>k__BackingField`(int,L263)。**按钮→选项索引**可读 `<Index>k__BackingField`。

### 3.5 事件读取链（照抄）

```text
rm    = static RunManager.<Instance>k__BackingField
state = rm.<State>k__BackingField
room  = state._currentRooms 末元素                        # 运行时类型==EventRoom
canon = room.<CanonicalEvent>k__BackingField              # canonical EventModel
eventId = canon.<Id>k__BackingField.<Entry>k__BackingField

es    = rm.<EventSynchronizer>k__BackingField
ev    = es._events._items[0]                              # 本地 mutable 事件(单人 slot0)
finished = ev._isFinished
desc  = ev.<Description>k__BackingField                   # LocString
opts  = ev._currentOptions                                # List<EventOption>? (可能 null)
foreach o in opts._items[0.._size):
  key    = o.<TextKey>k__BackingField
  title  = o.<Title>k__BackingField                       # LocString(<locTable>P/<locEntryKey>P)
  chosen = o.<WasChosen>k__BackingField
  locked = o.<IsLocked>k__BackingField
  relic  = o.<Relic>k__BackingField                       # 可能 null
  isProceed = o.<IsProceed>k__BackingField
# 事件内战斗: es._combatSynchronizer (EventCombatSynchronizer)
# UI 桥: NRun._roomContainer._currentScene(NEventRoom)._event == ev
```

### 3.6 事件 UNVERIFIED
- `_currentOptions` 在事件未开始/已清理时可能为 null 或空；`_isFinished` 与选项空的时序需活体。
- 选项"效果"无托管表示（委托），只能靠 loc 文本/关联遗物推断。
- 共享事件投票 `_playerVotes`、`_pageIndex` 多人时序需活体。

---

## 4. 商店屏

### 4.1 模型类型与桥接

- 房间：`MerchantRoom`（Rooms/MerchantRoom.cs）——**壳**，无库存字段；`RoomType`=>Shop(L21)、`ModelId`=>null(L23)。静态 `_dialogue`(MerchantDialogueSet?,L19)。
- **库存在 `rm.<MerchantSynchronizer>k__BackingField._inventories[slot]`**（MGame/MerchantSynchronizer.cs L23，List\<MerchantInventory>）。`GetLocalInventory()`(L69-72)。进商店时 `OnMerchantEntered` 为每玩家 `MerchantInventory.CreateForNormalMerchant/CreateForBlitzMerchant`(L38-54)。
- 库存模型 `MerchantInventory`（Merchant/MerchantInventory.cs）。**没有"MerchantModel"类型**；商店实体就是 MerchantInventory + 各 MerchantEntry。

### 4.2 MerchantInventory 字段（Merchant/MerchantInventory.cs）

| 字段 | 类型 | 说明 | 来源行 |
|---|---|---|---|
| `_characterCardEntries` | List\<MerchantCardEntry> | 职业卡槽(5) | L37 |
| `_colorlessCardEntries` | List\<MerchantCardEntry> | 无色卡槽(2) | L39 |
| `_relicEntries` | List\<MerchantRelicEntry> | 遗物槽(3) | L41 |
| `_potionEntries` | List\<MerchantPotionEntry> | 药水槽(3) | L43 |
| `_blitzEntries` | List\<BlitzMerchantEntry> | Blitz 模式条目 | L45 |
| `<CardRemovalEntry>k__BackingField` | MerchantCardRemovalEntry? | **移除服务** | L62 |
| `<Player>k__BackingField` | Player | 所属玩家 | L70 |
| `<BlitzChoicesRemaining>k__BackingField` | int | Blitz 剩余选择 | L68 |
| `_purchaseInFlight` | bool | 购买进行中 | L52 |
| `testEntries` | List\<MerchantEntry>（公共） | 仅测试 | L50 |

`AllEntries`/`CardEntries` 是 LINQ 计算属性（L72-87），外部直接读各 `_xxxEntries`。

### 4.3 MerchantEntry 基类与各子类

基类 `MerchantEntry`（Merchant/MerchantEntry.cs）：`_player`(Player,L17)、`_cost`(int,**基础价**,L19)、`<Id>k__BackingField`(uint?,L45)、`IsStocked`(**抽象虚属性**,L47)。
**`Cost` 是虚计算属性**（L21-32）：在商店内会过 `Hook.ModifyMerchantPrice`。**外部读 `_cost` 得基础价；最终价需重放 hook（UNVERIFIED）。** `EnoughGold`=Cost<=player.Gold（计算,L34）。

| 子类 | 货物字段 | 售罄判据(IsStocked) | 价格逻辑 | 来源 |
|---|---|---|---|---|
| MerchantCardEntry | `<CreationResult>k__BackingField`(CardCreationResult?,L30) | CreationResult!=null(L34) | 稀有度基价×0.95~1.05，促销减半 | Merchant/MerchantCardEntry.cs |
| MerchantRelicEntry | `<Model>k__BackingField`(RelicModel?,L20) | Model!=null(L22) | Model.MerchantCost×0.85~1.15 | Merchant/MerchantRelicEntry.cs L41-44 |
| MerchantPotionEntry | `<Model>k__BackingField`(PotionModel?,L23) | Model!=null(L25) | 稀有度基价×0.95~1.05 | Merchant/MerchantPotionEntry.cs L49-70 |
| MerchantCardRemovalEntry | `<Used>k__BackingField`(bool,L22) | !Used(L24) | BaseCost+PriceIncrease×已用次数 | Merchant/MerchantCardRemovalEntry.cs L36-39 |

**售罄状态**：卡/遗物/药水 = 货物字段为 null（购买后 `ClearAfterPurchase` 置 null）；移除服务 = `<Used>k__BackingField==true`。

MerchantCardEntry 补充：`_cardPool`(IEnumerable\<CardModel>,L24)、`_cardType`(CardType?,L26)、`_cardRarity`(CardRarity?,L28)、`<IsOnSale>k__BackingField`(bool,**促销**,L32)。基价 GetCost：Rare=150/Uncommon=75/其它 50，无色×1.15（L36-49）；CalcCost ×0.95~1.05，IsOnSale 再 /2（L114-125）。
MerchantCardRemovalEntry：`_isCancelable`(bool,L20)；BaseCost=75（Inflation 进阶 100，L26）、PriceIncrease=25（Inflation 50，L28）；`_cost=BaseCost+PriceIncrease*player.ExtraFields.CardShopRemovalsUsed`(L38)。`CardShopRemovalsUsed` 在 `Player.<ExtraFields>k__BackingField.<CardShopRemovalsUsed>k__BackingField`（Players/ExtraPlayerFields.cs L14）。

**CardCreationResult**（Cards/CardCreationResult.cs）：`originalCard`(CardModel,公共 readonly,L8)、`_modifiedCard`(CardModel?,L10)、`_modifyingRelics`(List\<RelicModel>,L12)。`Card`=`_modifiedCard ?? originalCard`（计算,L14）——**外部读 `_modifiedCard` 非空则用它，否则 `originalCard`**。

### 4.4 商店 UI 桥接

`NMerchantRoom`（NRooms/NMerchantRoom.cs）：`<Inventory>k__BackingField`(NMerchantInventory,L151)、`_players`(List\<Player>,L137)、`_proceedButton`(L141)。`_Ready` 里 `Inventory.Initialize(RunManager.Instance.MerchantSynchronizer.GetLocalInventory(),...)`(L169)。
`NMerchantInventory`（NShops/NMerchantInventory.cs）：`<Inventory>k__BackingField`(**MerchantInventory?**,L257)、`<IsOpen>k__BackingField`(bool,L259)。
`NStandardMerchantRoom`（NRooms/NStandardMerchantRoom.cs）：`_merchantButton`(L61)。

### 4.5 商店读取链（照抄）

```text
rm    = static RunManager.<Instance>k__BackingField
ms    = rm.<MerchantSynchronizer>k__BackingField
inv   = ms._inventories._items[0]                         # MerchantInventory(单人 slot0)
gold  = inv.<Player>k__BackingField._gold

# 卡牌槽
foreach e in inv._characterCardEntries / inv._colorlessCardEntries:
  cr   = e.<CreationResult>k__BackingField                # null=售罄
  if cr != null:
    card = cr._modifiedCard ?? cr.originalCard            # CardModel
    id   = card.<Id>k__BackingField.<Entry>k__BackingField
  price  = e._cost                                        # 基础价(最终价含 hook,UNVERIFIED)
  onSale = e.<IsOnSale>k__BackingField
  stocked = (cr != null)

# 遗物槽 / 药水槽
foreach e in inv._relicEntries:  model=e.<Model>k__BackingField; price=e._cost   # null=售罄
foreach e in inv._potionEntries: model=e.<Model>k__BackingField; price=e._cost

# 移除服务
rem = inv.<CardRemovalEntry>k__BackingField
if rem != null: used = rem.<Used>k__BackingField; price = rem._cost
```

### 4.6 商店 UNVERIFIED
- `Cost` 最终价含 `Hook.ModifyMerchantPrice`（遗物等），无缓存；`_cost` 仅基础价。
- Blitz 商店（`_blitzEntries`/BlitzMerchantEntry 各子类）未逐字段展开，非 P0 常规模式。
- 促销卡选取（Setup 里随机 SetOnSale）已生成，读 `<IsOnSale>k__BackingField` 即可。

---

## 5. 休息屏

### 5.1 模型类型与桥接

- 房间：`RestSiteRoom`（Rooms/RestSiteRoom.cs）。字段：`_synchronizer`(RestSiteSynchronizer?,L17,进入时赋值)。`Options` 计算=`_synchronizer?.GetLocalOptions()`(L23)。
- **选项在 `rm.<RestSiteSynchronizer>k__BackingField._restSites[slot].options`**（MGame/RestSiteSynchronizer.cs L43，List\<PlayerRestSite>）。
- 嵌套私有类 `PlayerRestSite`（L20-29）：`options`(List\<RestSiteOption>,L22)、`lastChosenOptionIndex`(uint?,L24)、`hoveredOptionIndex`(uint?,L26)、`completionTaskSource`(TaskCompletionSource,L28)。
- `GetLocalOptions()`=`_restSites[slot].options`(L295-309)。`BeginRestSite` 为每玩家 `RestSiteOption.Generate(player)`(L90-103)。

### 5.2 RestSiteOption 基类与子类

基类 `RestSiteOption`（RestSite/RestSiteOption.cs，抽象）：`<Owner>k__BackingField`(Player,L25)、`OptionId`(**抽象虚属性**,L23)、`IsEnabled`(**虚计算属性**,默认 true,L40)。
`Generate` 默认给 HEAL+SMITH，多人加 MEND，再经 `Hook.ModifyRestSiteOptions` 加遗物选项（L53-74）。

| 子类 | OptionId | IsEnabled 判据 | 来源 |
|---|---|---|---|
| HealRestSiteOption | "HEAL" | true(默认) | RestSite/HealRestSiteOption.cs L22 |
| SmithRestSiteOption | "SMITH" | Owner.Deck.UpgradableCardCount!=0 | RestSite/SmithRestSiteOption.cs L24,L28 |
| MendRestSiteOption | "MEND" | (多人) | RestSite/MendRestSiteOption.cs L45 |
| CookRestSiteOption | "COOK" | 可移除卡数>=2 | RestSite/CookRestSiteOption.cs L19,L36 |
| CloneRestSiteOption | "CLONE" | 牌组有 Clone 附魔卡 | RestSite/CloneRestSiteOption.cs L25,L37 |
| DigRestSiteOption | "DIG" | — | RestSite/DigRestSiteOption.cs L20 |
| LiftRestSiteOption | "LIFT" | — | RestSite/LiftRestSiteOption.cs L32 |
| KindleRestSiteOption | "KINDLE" | — | RestSite/KindleRestSiteOption.cs L19 |
| EvolveRestSiteOption | "EVOLVE" | — | RestSite/EvolveRestSiteOption.cs L23 |
| HatchRestSiteOption | "HATCH" | — | RestSite/HatchRestSiteOption.cs L18 |
| RestoreRestSiteOption | "RESTORE" | — | RestSite/RestoreRestSiteOption.cs L17 |

**OptionId 是虚属性返回常量**——外部按运行时类型映射（上表），或读子类 override。
**IsEnabled 替代读法**：SMITH=`Deck.UpgradableCardCount!=0`；`UpgradableCardCount` 是 CardPile 计算属性（Cards/CardPile.cs L32）=`_cards` 中 `IsUpgradable` 的个数；`CardModel.IsUpgradable`=`CurrentUpgradeLevel<MaxUpgradeLevel`（Models/CardModel.cs L866-876，MaxUpgradeLevel 虚默认 1,L862）。外部：数 `player.<Deck>k__BackingField._cards` 里 `_currentUpgradeLevel==0` 且可升级的卡（按 id 映射 MaxUpgradeLevel）。
HEAL 治疗量=`MaxHp*0.3`（decimal，HealRestSiteOption.cs L87-90），最终过 `Hook.ModifyRestSiteHealAmount`(L57-60)。
SmithRestSiteOption 私有 `_selection`(IEnumerable\<CardModel>?,L22,选中的卡)。

### 5.3 休息 UI 桥接

`NRestSiteRoom`（NRooms/NRestSiteRoom.cs）：`_room`(RestSiteRoom,L236)、`_runState`(L238)、`Options`=>`_room.Options`(L276)、`<Characters>k__BackingField`(List\<NRestSiteCharacter>,L278)、`characterAnims`(公共 List,L228)。
`NRestSiteButton`（NRestSite/NRestSiteButton.cs）：`_option`(RestSiteOption?,L165)、`_executingOption`(bool,L157)。`Option` 属性读写 `_option`(L171-179)。

### 5.4 休息读取链（照抄）

```text
rm    = static RunManager.<Instance>k__BackingField
rs    = rm.<RestSiteSynchronizer>k__BackingField
prs   = rs._restSites._items[0]                           # PlayerRestSite(单人 slot0)
opts  = prs.options                                     # List<RestSiteOption>
foreach o in opts._items[0.._size):
  kind = o 运行时类型 → OptionId 映射(HEAL/SMITH/...)
  owner = o.<Owner>k__BackingField
  # IsEnabled 需按类型重算: SMITH→数牌组可升级卡; COOK→可移除卡>=2 ...
chosenIdx = prs.lastChosenOptionIndex                   # uint? (hasValue@0,value@4)
hoverIdx  = prs.hoveredOptionIndex                      # uint?
# 完成判定: prs.completionTaskSource.Task.IsCompleted (Task 内部状态,建议活体)
```

### 5.5 休息 UNVERIFIED
- `IsEnabled` 各子类判据需按类型重算（无字段）；SMITH/COOK/CLONE 已给替代读法，其余子类判据未逐一展开。
- `completionTaskSource.Task.IsCompleted` 读 Task 内部状态较脆，建议活体确认偏移。
- 遗物追加选项（Hook.ModifyRestSiteOptions）结果已在 options 列表里，直接读即可。

---

## 6. 宝箱屏

### 6.1 模型类型与桥接

- 房间：`TreasureRoom`（Rooms/TreasureRoom.cs）。字段：`_runState`(IRunState?,L20)。`DoNormalRewards()`=>`RunManager.Instance.OneOffSynchronizer.DoLocalTreasureRoomRewards()`(L65-68)；`DoExtraRewardsIfNeeded()` 走 RewardsCmd(RewardsSet)(L75-97)。
- **宝箱金币**：`OneOffSynchronizer.DoTreasureRoomRewards`（MGame/OneOffSynchronizer.cs L79-98）直接 `PlayerCmd.GainGold`，金额=`player.PlayerRng.Rewards.NextInt(42,53)`(L88)，Poverty 进阶×0.75(L89-92)。**金币直接进 `Player._gold`，无独立"宝箱金币"字段。**
- **宝箱遗物**：`rm.<TreasureRoomRelicSynchronizer>k__BackingField`（MGame/TreasureRoomRelicSynchronizer.cs）。

### 6.2 TreasureRoomRelicSynchronizer 字段

| 字段 | 类型 | 说明 | 来源行 |
|---|---|---|---|
| `_currentRelics` | List\<RelicModel>? | **当前可选遗物**；null=未开始/已结束 | L66 |
| `_votes` | List\<PlayerVote> | 每玩家投票 | L68 |
| `_predictedVote` | PlayerVote? | 本地预测票 | L70 |
| `_singleplayerSkipped` | bool | 单人跳过 | L75 |
| `_rounds` | int | 总轮数(常规 1,Blitz 2) | L80 |
| `_currentRound` | int | 当前轮 | L85 |
| `_localPlayerId` | ulong | 本地玩家 | L56 |
| `_sharedGrabBag` | RelicGrabBag | 共享遗物池 | L58 |

嵌套公共类 `PlayerVote`（L32-43）：`index`(int?,L37,null=跳过)、`voteReceived`(bool,L42)。
`BeginRelicPicking`(L113-160)：进房间即调用（TreasureRoom.EnterInternal L47），为每玩家从共享池抽遗物填 `_currentRelics`。`EndRelicVoting`(L415-419)：`_currentRelics=null`。**开箱/选遗物完成判据**：`_currentRelics==null`（且曾非空）或 `_singleplayerSkipped`。

### 6.3 开箱状态（UI 侧）

`NTreasureRoom`（NRooms/NTreasureRoom.cs）：`_room`(TreasureRoom,L156)、`_runState`(L158)、`_chestButton`(NTreasureButton,L162)、`_relicCollection`(NTreasureRoomRelicCollection,L168)、`_isRelicCollectionOpen`(bool,L176)、`_proceedButtonState`(ProceedButtonState,L178)。
私有枚举 `ProceedButtonState`：None=0,Hidden=1,Skip=2,Proceed=3（L34-40）。
`OpenChest`(L289-)：点宝箱→`_room.DoNormalRewards()`(L296)→金币入账→`_proceedButtonState=Proceed`(L321)。**"已开箱"无模型字段**，UI 判据=`_chestButton` 被 Disable(L276)/`_proceedButtonState>Hidden`。

### 6.4 宝箱读取链（照抄）

```text
rm    = static RunManager.<Instance>k__BackingField
state = rm.<State>k__BackingField
room  = state._currentRooms 末元素                        # 运行时类型==TreasureRoom

# 金币(已入账,读玩家)
gold  = state._players._items[0]._gold

# 遗物选择
trs   = rm.<TreasureRoomRelicSynchronizer>k__BackingField
relics = trs._currentRelics                              # List<RelicModel>? ; null=未开始/已结束
if relics != null:
  foreach r in relics._items[0.._size): id=r.<Id>k__BackingField.<Entry>k__BackingField
votes = trs._votes._items[0]                             # PlayerVote{index,voteReceived}
skipped = trs._singleplayerSkipped
round = trs._currentRound ; rounds = trs._rounds

# 开箱 UI 状态(可选)
nroom = NRun._roomContainer._currentScene                # NTreasureRoom
opened_ui = nroom._proceedButtonState                    # >1 表示已开箱流程
```

### 6.5 宝箱 UNVERIFIED
- "已开箱"无模型级布尔字段；金币直接入 `_gold`，开箱与否需 UI(`_proceedButtonState`/`_chestButton` disabled)或 `_currentRelics` 时序推断。
- 多人遗物投票/猜拳（RelicPickingFight，TreasurePicking/）未展开，单人可忽略。
- 额外奖励（DoExtraRewardsIfNeeded）走 RewardsSet，见 §7。

---

## 7. 奖励屏（Core.Rewards 全类型）

### 7.1 RewardsSet 挂在哪

**RewardsSet 不在 RunState/房间/RunManager 直接字段上**，而在 `rm.<RewardsSetSynchronizer>k__BackingField._rewardStates[slot].rewardsStack`（**栈**，MGame/RewardsSetSynchronizer.cs L115）。战斗结束、事件、遗物都可能生成 RewardsSet 并 `Offer()`→`BeginRewardsSet` 压栈（Rewards/RewardsSet.cs L154-197）。

`RewardsSetSynchronizer` 结构：
- `_rewardStates` List\<PlayerRewardState>(L115)。
- 嵌套 `PlayerRewardState`(L59-83)：`rewardsStack`(List\<RewardsSetState>,L66)、`bufferedMessages`(L72)、`completedRewards`(Dictionary\<int,RewardSetCompleteState>,L77)、`nextId`(int,L82)。
- 嵌套 `RewardsSetState`(L88-99)：`set`(RewardsSet,L93)、`completionSource`(TaskCompletionSource,L98)。
- 枚举 `RewardSetCompleteState`：None=0,Completed=1,Skipped=2（L25-36）。
- **领取/跳过状态**：完成的 set 从 rewardsStack 移除并记入 `completedRewards[set.Id]`(CompleteRewardsSet,L371-385)。**当前正在选的 set = rewardsStack 末元素的 `.set`**。

### 7.2 RewardsSet 字段（Rewards/RewardsSet.cs）

| 字段 | 类型 | 说明 | 来源行 |
|---|---|---|---|
| `<Rewards>k__BackingField` | List\<Reward> | **奖励项列表** | L49 |
| `<Player>k__BackingField` | Player | 所属玩家 | L47 |
| `<Room>k__BackingField` | AbstractRoom? | 关联房间 | L45 |
| `<Id>k__BackingField` | int | set 序号(-1=未分配) | L60 |
| `_synchronizer` | RewardsSetSynchronizer | 同步器 | L43 |
| `_allowEmptyRewards` | bool | 允许空 | L37 |
| `_disallowSkipping` | bool | 禁止跳过 | L39 |
| `_isGenerated` | bool | 已生成 | L41 |
| `<ThrowInTestIfRewardsNotTaken>k__BackingField` | bool | 测试用 | L51 |

`AllRewardsSuccessfullySelected`=Rewards 全部 SuccessfullySelected（计算,L55）；`DisallowSkipping`=>`_disallowSkipping`(L53)。

### 7.3 Reward 基类字段（Rewards/Reward.cs）

| 字段 | 类型 | 说明 | 来源行 |
|---|---|---|---|
| `<Player>k__BackingField` | Player | 所属玩家 | L31 |
| `<SuccessfullySelected>k__BackingField` | bool | **是否已成功领取** | L51 |
| `<ParentRewardSet>k__BackingField` | LinkedRewardSet? | 父链接组 | L72 |
| `_rngOverride` | Rng? | RNG 覆盖 | L26 |
| `RewardType` | **抽象虚属性** | 按子类映射 | L33 |
| `RewardsSetIndex` | **抽象虚属性** | 显示排序 | L39 |
| `IsPopulated` | **抽象虚属性** | 是否已填充 | L46 |

**领取状态**=`<SuccessfullySelected>k__BackingField`。**跳过**：无单项"skipped"字段；整 set 跳过记在 `completedRewards[Id]=Skipped`，单项跳过调 `OnSkipped()`（无状态字段，部分子类写历史）。

### 7.4 各 Reward 子类

| 子类 | RewardType | 关键字段 | IsPopulated | SetIndex | 来源 |
|---|---|---|---|---|---|
| GoldReward | Gold(2) | `_min`(L22),`_max`(L24),`<Amount>k__BackingField`(int,L38,-1=未填),`_wasGoldStolenBack`(L20) | Amount>=0(L50) | 1(L32) | Rewards/GoldReward.cs |
| PotionReward | Potion(3) | `<Potion>k__BackingField`(PotionModel?,L30),`<ClaimedPotion>k__BackingField`(L36),`_wasTaken`(L22),`_icon`(L24) | Potion!=null(L40) | 2(L28) | Rewards/PotionReward.cs |
| RelicReward | Relic(4) | `_relic`(RelicModel?,L37),`_predeterminedRelic`(L29),`_rarity`(L22),`<ClaimedRelic>k__BackingField`(L47),`_wasTaken`(L39) | _relic!=null(L55) | 3(L43) | Rewards/RelicReward.cs |
| SpecialCardReward | SpecialCard(7) | `_card`(CardModel?,L26),`_wasTaken`(L24),`_customDescriptionEncounterSourceId`(L28) | _card!=null(L60) | 4(L36) | Rewards/SpecialCardReward.cs |
| CardReward | Card(1) | `_cards`(List\<CardCreationResult>,L40),`<OptionCount>k__BackingField`(L90),`<Options>k__BackingField`(L92),`<RerollOptions>k__BackingField`(L94),`<CanReroll>k__BackingField`(L96),`<CanSkip>k__BackingField`(L98),`_hasBeenRerolled`(L48),`_cardsWereManuallySet`(L46),`_currentlyShownScreen`(L50) | _cards.Count>0(L100) | 5(L60) | Rewards/CardReward.cs |
| CardRemovalReward | RemoveCard(5) | (无额外字段) | true(L23) | 7(L17) | Rewards/CardRemovalReward.cs |
| CardUpgradeReward | UpgradeCard(6) | (无额外字段) | true(L29) | 8(L23) | Rewards/CardUpgradeReward.cs |
| LinkedRewardSet | None(0) | `_rewards`(List\<Reward>,L12) | 子项全 populated(L26) | max(子)(L16) | Rewards/LinkedRewardSet.cs |

**CardReward 的候选卡**=`_cards` 里每个 CardCreationResult 的 `Card`（`_modifiedCard ?? originalCard`，见 §4.3）。`Cards` 属性是 LINQ(L88)，外部读 `_cards`。
**RelicReward 的遗物**=`_relic`（随机奖励 Populate 后填充；预定奖励构造即有）。`ClaimedRelic` 领取后设置。
**PotionReward 的药水**=`<Potion>k__BackingField`；`ClaimedPotion` 领取后设置。
**LinkedRewardSet**：子奖励的 `<ParentRewardSet>k__BackingField` 指回它；领一个子项会从 `_rewards` 移除（Reward.SelectUnsynchronized L128-132）。

### 7.5 奖励 UI 桥接

`NRewardsScreen`（NScreens/NRewardsScreen.cs）：`_rewardsSet`(RewardsSet,L288)、`_runState`(L260)、`_rewardButtons`(List\<Control>,L282)、`_skippedRewardButtons`(L284)、`_isTerminal`(bool,L301)、`_skipDisallowed`(bool,L306)、`<IsComplete>k__BackingField`(bool,L324)。
`NRewardButton`（NRewards/NRewardButton.cs）：`<Reward>k__BackingField`(Reward?,L170)。

### 7.6 奖励读取链（照抄）

```text
rm    = static RunManager.<Instance>k__BackingField
rss   = rm.<RewardsSetSynchronizer>k__BackingField
prs   = rss._rewardStates._items[0]                       # PlayerRewardState(单人 slot0)
stack = prs.rewardsStack                                  # List<RewardsSetState>
if stack._size > 0:
  top  = stack._items[stack._size-1]                      # RewardsSetState
  set  = top.set                                          # RewardsSet
  foreach r in set.<Rewards>k__BackingField._items[0.._size):
    taken = r.<SuccessfullySelected>k__BackingField
    kind  = r 运行时类型 → RewardType 映射
    # 按类型读货物:
    #   GoldReward   → r.<Amount>k__BackingField
    #   CardReward   → r._cards (List<CardCreationResult>) → Card
    #   RelicReward  → r._relic
    #   PotionReward → r.<Potion>k__BackingField
    #   SpecialCardReward → r._card
    #   LinkedRewardSet → r._rewards (递归)
# 已完成/跳过: prs.completedRewards (Dictionary<int,RewardSetCompleteState>)
#   值 1=Completed 2=Skipped
```

### 7.7 奖励 UNVERIFIED
- `completedRewards` Dictionary 按项目约定 key 非空判有效；RewardSetCompleteState 值需活体。
- 单项"跳过"无字段，只能整 set 的 Skipped 或历史推断。
- `completionSource.Task` 完成态读法较脆。
- CardReward 候选卡若被遗物修改，读 `_modifiedCard`；`_cards` 在 Populate 前为空。

---

## 8. 药水与遗物

### 8.1 PotionModel（Models/PotionModel.cs）

| 字段 | 类型 | 说明 | 来源行 |
|---|---|---|---|
| `_owner` | Player? | 所属玩家 | L35 |
| `_dynamicVars` | DynamicVarSet? | 动态数值 | L37 |
| `_canonicalInstance` | PotionModel | 规范版 | L39 |
| `<IsQueued>k__BackingField` | bool | 已排队使用 | L149 |
| `<HasBeenRemovedFromState>k__BackingField` | bool | 已移出背包 | L212 |
| `Rarity` | **抽象虚属性** PotionRarity | 按 id 映射 | L102 |
| `Usage` | **抽象虚属性** PotionUsage | 使用时机 | L104 |
| `TargetType` | **抽象虚属性** TargetType | 目标类型 | L106 |

`Owner` 属性读写 `_owner`(L115-131)。**没有"使用次数"字段**——药水一次性，使用即移除（`HasBeenRemovedFromState`）。`CanBeGeneratedInCombat`(虚,L158)、`PassesCustomUsabilityCheck`(虚,L169) 无字段。
**是否可投掷/目标**：`TargetType` 虚属性按 id 映射（state-map §10 TargetType 枚举）；`Usage` 决定战斗内/随时（PotionUsage 枚举）。

### 8.2 Player._potionSlots 槽位语义（Players/Player.cs）

- `_potionSlots` List\<PotionModel?>(L35)。**列表长度=容量**（初始 3，`initialMaxPotionSlotCount`=3,L29）；**元素 null=空槽**，非空=该槽药水。
- `MaxPotionCount`=`_potionSlots.Count`（计算,L43）；`PotionSlots`=>`_potionSlots`(L121)；`Potions`=非空项（LINQ,L123）；`HasOpenPotionSlots`=有 null（计算,L161）。
- `_canUseOrRemovePotions`(bool,L41)：能否使用/丢弃。
- 槽索引=`_potionSlots.IndexOf(model)`(GetPotionSlotIndex,L552)。
- **注意**：lead 活体"potionSlots0"应指**持有药水数 0**（非空项 0），而非容量 0；容量正常=3。**需活体确认 `_potionSlots._size` 是 3 还是 0**（见 §13）。

### 8.3 RelicModel（Models/RelicModel.cs）

| 字段 | 类型 | 说明 | 来源行 |
|---|---|---|---|
| `_owner` | Player? | 所属玩家 | L36 |
| `_status` | RelicStatus 枚举 | 状态 Normal/Active/Disabled | L46 |
| `<StackCount>k__BackingField` | int | **计数/层数**(默认 1) | L288 |
| `_isWax` | bool | 蜡质 | L38 |
| `_isMelted` | bool | 已融化 | L40 |
| `_dynamicVars` | DynamicVarSet? | 动态数值 | L42 |
| `_floorAddedToDeck` | int | 加入楼层 | L44 |
| `_canonicalInstance` | RelicModel? | 规范版 | L48 |
| `_resolvedBigIconPath` | string? | 图标路径缓存 | L34 |
| `<HasBeenRemovedFromState>k__BackingField` | bool | 已移除 | L427 |
| `Rarity` | **抽象虚属性** RelicRarity | 按 id 映射 | L174 |

**计数**=`<StackCount>k__BackingField`（可堆叠遗物 `IsStackable` 虚,L253）。**状态**=`_status`（RelicStatus）。`IsUsedUp`(虚,L238)、`ShowCounter`(虚,L349)、`DisplayAmount`(虚,L351) 无字段——显示计数需按子类/id 映射或读 `_dynamicVars`。

### 8.4 药水/遗物读取链（照抄）

```text
state = static RunManager.<Instance>k__BackingField.<State>k__BackingField
me    = state._players._items[0]

# 药水槽
slots = me._potionSlots                                  # List<PotionModel?> ; _size=容量
foreach s in slots._items[0.._size):
  if s == null: 空槽
  else:
    id = s.<Id>k__BackingField.<Entry>k__BackingField
    removed = s.<HasBeenRemovedFromState>k__BackingField
    queued  = s.<IsQueued>k__BackingField
    # Rarity/Usage/TargetType 虚属性 → 按 id 映射

# 遗物
relics = me._relics                                      # List<RelicModel>
foreach r in relics._items[0.._size):
  id    = r.<Id>k__BackingField.<Entry>k__BackingField
  count = r.<StackCount>k__BackingField
  status= r._status                                      # 0=Normal 1=Active 2=Disabled
  melted= r._isMelted
```

### 8.5 药水/遗物 UNVERIFIED
- Rarity/Usage/TargetType/IsStackable/DisplayAmount 等虚属性需按 id 建常量表（可从 Models/Potions/*、Models/Relics/* 子类批量提取）。
- `_potionSlots._size` 语义（容量 vs 持有数）需活体对照 lead 的"potionSlots0"。

---

## 9. run 元信息

### 9.1 种子 / RNG（Runs/RunRngSet.cs）

| 字段 | 类型 | 说明 | 来源行 |
|---|---|---|---|
| `<StringSeed>k__BackingField` | string | **原始种子字符串**(显示用) | L21 |
| `<Seed>k__BackingField` | ulong | 哈希后的数值种子 | L26 |
| `_rngs` | Dictionary\<RunRngType,Rng> | 各用途 RNG | L15 |

读法：`state.<Rng>k__BackingField.<StringSeed>k__BackingField`。
`Rng`（Random/Rng.cs）：`_counter`(int,L17)、`_random`(MegaRandom,L19)。`MegaRandom`（Random/MegaRandom.cs）：`_s0/_s1/_s2/_s3`(ulong,L57-63,xorshift 状态)。
`RunRngType` 枚举：UpFront=0,Shuffle=1,UnknownMapPoint=2,CombatCardGeneration=3,CombatPotionGeneration=4,CombatCardSelection=5,CombatEnergyCosts=6,CombatTargets=7,MonsterAi=8,Niche=9,CombatOrbs=10,TreasureRoomRelics=11（Rngs/RunRngType.cs）。
`PlayerRngSet`（Random/PlayerRngSet.cs）：`_rngs` Dictionary\<PlayerRngType,Rng>(L11)；`Player.<PlayerRng>k__BackingField`(Players/Player.cs L56)。PlayerRngType：Rewards=0,Shops=1,Transformations=2,NonCombatGeneration=3（Rngs/PlayerRngType.cs）。

### 9.2 GameMode / Ascension / 楼层

- `state.<GameMode>k__BackingField`：**GameMode 枚举 None=0,Standard=1,Daily=2,Dread=3,Blitz=4**（Runs/GameMode.cs）。
- `state.<AscensionLevel>k__BackingField`(int)。`state.<IsCustomGame>k__BackingField`(bool)。
- **幕索引**=`state._currentActIndex`；**幕模型**=`state.<Acts>k__BackingField[_currentActIndex]`（ActModel）。
- **当前幕楼层**=`state.<ActFloor>k__BackingField`（=coord.row+1，RunManager.cs L946,L967）。
- **总楼层**=`_mapPointHistory` 各内层 Count 和（RunState.cs L161）。
- ActModel（Models/ActModel.cs）：`_rooms`(RoomSet,L27)、`_canonicalInstance`(L47)、`Index`(抽象虚,L72)。幕子类在 Acts/：Overgrowth(Act1)/Hive(Act2)/Glory(Act3)/Underdocks/DeprecatedAct（ActModel.GetDefaultList 注释 L594-598）。
- RoomSet（Rooms/RoomSet.cs）：`events`(List\<EventModel>,L16)、`eventsVisited`(int,L18)、`normalEncounters`(L20)、`normalEncountersVisited`(L22)、`eliteEncounters`(L24)、`eliteEncountersVisited`(L26)、`bossEncountersVisited`(L28)、`_ancient`(AncientEventModel?,L30)、`_boss`(EncounterModel?,L32)、`<SecondBoss>k__BackingField`(L68)。

### 9.3 RunHistory（局终总结，Runs/RunHistory.cs）

`rm.<History>k__BackingField`(RunHistory?,Runs/RunManager.cs L179)。**局终才填充**（RunHistoryUtilities.CreateRunHistoryEntry，Runs/RunHistoryUtilities.cs L17-75，L73 赋给 RunManager.History）。全部 init 自动属性：

| 字段 | 类型 | 说明 | 来源行 |
|---|---|---|---|
| `<Win>k__BackingField` | bool | **胜利** | L26 |
| `<WasAbandoned>k__BackingField` | bool | **放弃** | L44 |
| `<KilledByEncounter>k__BackingField` | ModelId | 死于遭遇 | L47 |
| `<KilledByEvent>k__BackingField` | ModelId | 死于事件 | L50 |
| `<GameMode>k__BackingField` | GameMode | 模式 | L20 |
| `<Ascension>k__BackingField` | int | 进阶 | L38 |
| `<Seed>k__BackingField` | string | 种子 | L29 |
| `<StartTime>k__BackingField` | long | 开始时间 | L32 |
| `<RunTime>k__BackingField` | float | 用时 | L35 |
| `<BuildId>k__BackingField` | string | 版本 | L41 |
| `<Players>k__BackingField` | List\<RunHistoryPlayer> | 玩家总结 | L53 |
| `<Acts>k__BackingField` | List\<ModelId> | 各幕 | L56 |
| `<MapPointHistory>k__BackingField` | List\<List\<MapPointHistoryEntry>> | 逐点历史 | L62 |
| `<IsCustomGame>k__BackingField` | bool | 自定义 | L23 |
| `<PlatformType>k__BackingField` | PlatformType | 平台 | L17 |
| `<SchemaVersion>k__BackingField` | int | 存档版本 | L14 |
| `<Modifiers>k__BackingField` | List\<SerializableModifier> | 修饰 | L59 |

`RunHistoryPlayer`（Runs/RunHistoryPlayer.cs）：`<Id>k__BackingField`(ulong,L11)、`<Character>k__BackingField`(ModelId,L14)、`<Deck>k__BackingField`(L17)、`<Relics>k__BackingField`(L20)、`<Potions>k__BackingField`(L23)、`<Badges>k__BackingField`(L26)、`<MaxPotionSlotCount>k__BackingField`(L29)。

### 9.4 逐点历史（活体 run 中即可读）

`state._mapPointHistory`（List\<List\<MapPointHistoryEntry>>）。`MapPointHistoryEntry`（RunsHistory/MapPointHistoryEntry.cs）：`<MapPointType>k__BackingField`(L16)、`<Rooms>k__BackingField`(List\<MapPointRoomHistoryEntry>,L26)、`<PlayerStats>k__BackingField`(List\<PlayerMapPointHistoryEntry>,L29)。
`MapPointRoomHistoryEntry`（RunsHistory/MapPointRoomHistoryEntry.cs）：`<RoomType>k__BackingField`(L21)、`<ModelId>k__BackingField`(ModelId?,L28)、`<MonsterIds>k__BackingField`(L36)、`<TurnsTaken>k__BackingField`(L39)。
`PlayerMapPointHistoryEntry`（Runs/PlayerMapPointHistoryEntry.cs）：`<PlayerId>k__BackingField`(ulong,L20)、`<CurrentGold>k__BackingField`(L38)、`<CurrentHp>k__BackingField`(L41)、`<MaxHp>k__BackingField`(L44)、`<GoldGained>k__BackingField`(L23)、`<GoldSpent>k__BackingField`(L26)、`<DamageTaken>k__BackingField`(L47)、`<HpHealed>k__BackingField`(L50)、`<CardChoices>k__BackingField`(L68)、`<RelicChoices>k__BackingField`(L72)、`<PotionChoices>k__BackingField`(L76)、`<EventChoices>k__BackingField`(L116)、`<RestSiteChoices>k__BackingField`(List\<string>,L120)、`<UpgradedCards>k__BackingField`(L108)、`<CardsRemoved>k__BackingField`(L92) 等。

### 9.5 run 元信息读取链（照抄）

```text
rm    = static RunManager.<Instance>k__BackingField
state = rm.<State>k__BackingField
seedStr = state.<Rng>k__BackingField.<StringSeed>k__BackingField
seedNum = state.<Rng>k__BackingField.<Seed>k__BackingField
mode    = state.<GameMode>k__BackingField                 # 1=Standard 2=Daily 3=Dread 4=Blitz
asc     = state.<AscensionLevel>k__BackingField
actIdx  = state._currentActIndex
actFloor= state.<ActFloor>k__BackingField
totalFloor = sum(state._mapPointHistory 各内层._size)
act   = state.<Acts>k__BackingField._items[actIdx]        # ActModel
actId = act.<Id>k__BackingField.<Entry>k__BackingField
# 局终总结(仅局终):
hist  = rm.<History>k__BackingField                       # RunHistory?
win   = hist.<Win>k__BackingField ; abandoned = hist.<WasAbandoned>k__BackingField
```

---

## 10. 局终（game over）

### 10.1 判别字段（模型层）

| 判据 | 字段 | 来源 |
|---|---|---|
| run 已结束(进度已写) | `rm.<HasRunEnded>k__BackingField`(bool) | Runs/RunManager.cs L148 |
| 放弃 | `rm.<IsAbandoned>k__BackingField`(bool) | L141 |
| 全员死亡 | `state._players` 全部 `Creature._currentHp<=0` | RunState.cs L193-203; Creature.cs L206-208 |
| 胜利 | `CurrentRoom.IsVictoryRoom`（EventRoom 且 CanonicalEvent.Id.Entry=="THE_ARCHITECT"） | AbstractRoom.cs L37-47 |
| 胜利时刻 | `rm.<WinTime>k__BackingField`(long,>0=已胜) | RunManager.cs L230 |

**触发路径**：
- 死亡：`CreatureCmd.Kill`→全员死→`RunManager.OnEnded(isVictory:false)`→`NRun.ShowGameOverScreen(result)`（Commands/CreatureCmd.cs L678-694）。
- 胜利：`RunManager.WinRun()`→`OnEnded(isVictory:true)`→`GuaranteeKillAllPlayers()`→ShowGameOverScreen（RunManager.cs L1421-1429）。**胜利后也会杀全员做"假结局"**，故 HasRunEnded 可能先于全员死亡。
- 放弃：`AbandonInternal`→`IsAbandoned=true`→GuaranteeKillAllPlayers（RunManager.cs L1656-1679）。
- `OnEnded`(L1783-)：置 HasRunEnded、写进度、`RunHistoryUtilities.CreateRunHistoryEntry(...,isVictory,IsAbandoned,...)`(L1828)→填 RunManager.History。

### 10.2 PostRunProgressUpdateResult（Save/PostRunProgressUpdateResult.cs，record struct）

`success`(bool,L12)、`run`(SerializableRun?,L19)、`isSingleplayer`(bool,L24)、`oldMaxAscension`(int,L29)、`newMaxAscension`(int,L35)。由 OnEnded 返回，传给 NGameOverScreen。

### 10.3 NGameOverScreen（NGameOver/NGameOverScreen.cs）

| 字段 | 类型 | 说明 | 来源行 |
|---|---|---|---|
| `_runState` | RunState | 结束时的 run | L340 |
| `_result` | PostRunProgressUpdateResult | 进度结果 | L342 |
| `_history` | RunHistory | **局终总结** | L344 |
| `_localPlayer` | Player | 本地玩家 | L346 |
| `_score` | int | 分数 | L370 |

`_Ready`(L434-)：`win = _runState.CurrentRoom?.IsVictoryRoom ?? false`(L436)；`_history = RunManager.Instance.History ?? new RunHistory{Win=win}`(L437-440)。**胜利/放弃/死因最终读 `_history.<Win>/<WasAbandoned>/<KilledByEncounter>/<KilledByEvent>`。**
UI 根：NGameOverScreen 经 `NOverlayStack.Instance.Push` 挂到 overlay（Nodes/NRun.cs L242-246），不在 `_roomContainer`。

### 10.4 局终读取链（照抄）

```text
rm    = static RunManager.<Instance>k__BackingField
ended = rm.<HasRunEnded>k__BackingField
abandoned = rm.<IsAbandoned>k__BackingField
state = rm.<State>k__BackingField
allDead = state._players 全部 Creature._currentHp<=0
winTime = rm.<WinTime>k__BackingField                     # >0=胜利
# 胜利房间判别:
room  = state._currentRooms 末元素
isVictoryRoom = (room 是 EventRoom) && room.<CanonicalEvent>k__BackingField.<Id>k__BackingField.<Entry>k__BackingField=="THE_ARCHITECT"
# 总结(权威):
hist  = rm.<History>k__BackingField
win   = hist.<Win>k__BackingField
aband = hist.<WasAbandoned>k__BackingField
killedByEnc = hist.<KilledByEncounter>k__BackingField.<Entry>k__BackingField
killedByEvt = hist.<KilledByEvent>k__BackingField.<Entry>k__BackingField
```

### 10.5 局终 UNVERIFIED
- 胜利"假结局"时序：HasRunEnded/WinTime 先于全员死亡，判别胜利优先用 WinTime>0 或 IsVictoryRoom，别只用全员死亡。
- NGameOverScreen 在 overlay 栈，UI 根链与房间不同（需 NOverlayStack）。
- PostRunProgressUpdateResult struct 偏移需活体。

---

## 11. 推荐读取路径汇总（照抄用，仿 state-map §9）

```text
# ===== 公共根 =====
rm    = static RunManager.<Instance>k__BackingField
state = rm.<State>k__BackingField                          # null=不在对局
rooms = state._currentRooms                                # List<AbstractRoom>
room  = rooms._items[rooms._size-1]                        # 当前房间(可能短暂为空)
me    = state._players._items[0]                           # 单人
myNetId = static LocalContext.<NetId>k__BackingField       # 多人识别本地

# ===== 屏幕判别(按 room 运行时类型) =====
# CombatRoom→战斗(state-map §2) ; EventRoom→事件 ; MerchantRoom→商店
# RestSiteRoom→休息 ; TreasureRoom→宝箱 ; MapRoom→幕首地图

# ===== 地图 =====
map   = state.<Map>k__BackingField
grid  = map.<Grid>k__BackingField                          # MapPoint?[,]
visited = state._visitedMapCoords
curCoord = visited._items[visited._size-1]
curPoint = grid[curCoord.col*rowCount + curCoord.row]      # boss/start 特判
next  = curPoint.<Children>k__BackingField                 # HashSet(布局活体校准)
ptype = curPoint.<PointType>k__BackingField

# ===== 事件 =====
ev    = rm.<EventSynchronizer>k__BackingField._events._items[0]
opts  = ev._currentOptions                                 # List<EventOption>?
fin   = ev._isFinished
# 每项: <TextKey>/<Title>/<WasChosen>/<IsLocked>/<Relic>

# ===== 商店 =====
inv   = rm.<MerchantSynchronizer>k__BackingField._inventories._items[0]
# 卡: _characterCardEntries/_colorlessCardEntries → <CreationResult>(null=售罄) → Card
# 遗物: _relicEntries → <Model> ; 药水: _potionEntries → <Model>
# 移除: <CardRemovalEntry>.<Used> ; 价格: 各 entry._cost

# ===== 休息 =====
prs   = rm.<RestSiteSynchronizer>k__BackingField._restSites._items[0]
opts  = prs.options                                      # List<RestSiteOption>
# 类型→OptionId ; IsEnabled 按类型重算

# ===== 宝箱 =====
trs   = rm.<TreasureRoomRelicSynchronizer>k__BackingField
relics= trs._currentRelics                               # null=未开始/已结束
gold  = me._gold                                         # 开箱金币已入账

# ===== 奖励 =====
prs   = rm.<RewardsSetSynchronizer>k__BackingField._rewardStates._items[0]
stack = prs.rewardsStack
set   = stack._items[stack._size-1].set                    # 当前 RewardsSet
# 每项: <SuccessfullySelected> ; 货物按子类(GoldReward.<Amount>/CardReward._cards/RelicReward._relic/PotionReward.<Potion>)
# 完成/跳过: prs.completedRewards[set.Id] (1=Completed 2=Skipped)

# ===== 药水/遗物 =====
slots = me._potionSlots                                  # List<PotionModel?> ; null=空槽
relics= me._relics                                       # List<RelicModel> ; <StackCount>/_status

# ===== run 元信息 =====
seed  = state.<Rng>k__BackingField.<StringSeed>k__BackingField
mode  = state.<GameMode>k__BackingField
asc   = state.<AscensionLevel>k__BackingField
actIdx= state._currentActIndex ; floor = state.<ActFloor>k__BackingField

# ===== 局终 =====
ended = rm.<HasRunEnded>k__BackingField
hist  = rm.<History>k__BackingField                      # <Win>/<WasAbandoned>/<KilledBy*>
```

### 11.1 P1 实测确认（2026-11-27，GameBridge /api/run）

上面这些链里，以下已在活体测试局（IRONCLAD 单人）逐条验证并落地：

| 链路 | 结论 |
|---|---|
| 奖励栈 | `rm.<RewardsSetSynchronizer>._rewardStates[slot].rewardsStack` 末元素 `.set` 正确；`set.<Rewards>` 顺序即屏上顺序 |
| 奖励项字段 | `GoldReward.<Amount>`=18、`CardReward._cards[]`（CardCreationResult→`_modifiedCard??originalCard`）、`<CanSkip>`/`<CanReroll>`、`<SuccessfullySelected>` 全部实测可读 |
| 槽位 | 单人 `slot=0`；多人用 `state._players` 里 `NetId==LocalContext.NetId` 的下标（与 `_rewardStates` 同序） |
| 全部领取后 | `rewardsStack` 变空（set 已 pop），屏幕仍是 `rewards` → proceed 只能从 `NRewardsScreen._proceedButton` 拿 |
| 选卡屏 | `NCardRewardSelectionScreen._options`（IReadOnlyList，运行时可 List 可数组）+ `_cardRow` 子 holder，`Hitbox` 后代才是可点矩形 |
| 玩家/牌组 | `_gold`（99→117 验证入账）、`_relics`（`<StackCount>`/`_status`）、`_potionSlots`（null=空槽，容量 3）、`<Deck>._cards`（10→11 验证）|
| run 元信息 | `<Rng>.<StringSeed>`="642NHMBPKMXT"、`GameMode`=1、`_currentActIndex`=0、`<ActFloor>`=2、`<Acts>[0]`="OVERGROWTH"、`_mapPointHistory` 累加 totalFloor=2 |
| 局终字段 | `<History>.<Win>/<WasAbandoned>` 在 run 中为可读默认值（本次未走到局终，字段路径保持 IL 核实状态） |

对应实现见 `tools/GameBridge/ClrmdStateReader.Run.cs`（`ReadRewards`/`ReadCardReward`/`ReadLocalPlayer`/`ReadRunMeta`）。

---

## 12. 枚举速查（已 IL 核实）

- **MapPointType**：Unassigned=0,Unknown=1,Shop=2,Treasure=3,RestSite=4,Monster=5,Elite=6,Boss=7,Ancient=8（Map/MapPointType.cs）
- **MapPointState**：None=0,Travelable=1,Traveled=2,Untravelable=3（Map/MapPointState.cs）
- **RoomType**：Unassigned=0,Monster=1,Elite=2,Boss=3,Treasure=4,Shop=5,Event=6,RestSite=7,Map=8（Rooms/RoomType.cs）
- **GameMode**：None=0,Standard=1,Daily=2,Dread=3,Blitz=4（Runs/GameMode.cs）
- **RewardType**：None=0,Card=1,Gold=2,Potion=3,Relic=4,RemoveCard=5,UpgradeCard=6,SpecialCard=7（Rewards/RewardType.cs）
- **RewardSetCompleteState**：None=0,Completed=1,Skipped=2（MGame/RewardsSetSynchronizer.cs L25-36）
- **PurchaseStatus**：Success=0,FailureGold=1,FailureSpace=2,FailureForbidden=3,FailureOutOfStock=4（Merchant/PurchaseStatus.cs）
- **EventLayoutType**：Default=0,Combat=1,Ancient=2,Custom=3（Events/EventLayoutType.cs）
- **PotionUsage**：None=0,CombatOnly=1,AnyTime=2,Automatic=3（Potions/PotionUsage.cs）
- **PotionRarity**：None=0,Common=1,Uncommon=2,Rare=3,Event=4,Token=5（Potions/PotionRarity.cs）
- **RelicStatus**：Normal=0,Active=1,Disabled=2（Relics/RelicStatus.cs）
- **RelicRarity**：None=0,Starter=1,Common=2,Uncommon=3,Rare=4,Shop=5,Event=6,Ancient=7（Relics/RelicRarity.cs）
- **RunRngType**：UpFront=0,Shuffle=1,UnknownMapPoint=2,CombatCardGeneration=3,CombatPotionGeneration=4,CombatCardSelection=5,CombatEnergyCosts=6,CombatTargets=7,MonsterAi=8,Niche=9,CombatOrbs=10,TreasureRoomRelics=11（Rngs/RunRngType.cs）
- **PlayerRngType**：Rewards=0,Shops=1,Transformations=2,NonCombatGeneration=3（Rngs/PlayerRngType.cs）
- **NTreasureRoom.ProceedButtonState**(私有)：None=0,Hidden=1,Skip=2,Proceed=3（NRooms/NTreasureRoom.cs L34-40）
- TargetType/CardType/CardRarity 等见 state-map §10。

---

## 13. UNVERIFIED / 需活体验证清单（汇总）

1. **HashSet 内部布局**（`MapPoint.Children`/`parents`、`ActMap.startMapPoints`）：.NET 9 BCL `_buckets/_slots/_count`，有效项判据（hashCode>=0 vs value 非空）需活体校准。读地图边的前置条件。
2. **二维数组 `Grid[col,row]` 偏移**：`col*rowCount+row` 行主序公式 + ClrMD ArrayObject 读法需活体。
3. **struct 偏移数值**：MapCoord/MapLocation/RunLocation/MapVote/PostRunProgressUpdateResult/Nullable 各字段偏移按对齐推断，需活体。
4. **`Player._potionSlots._size` 语义**：lead 活体"potionSlots0"——确认是容量 0 还是持有数 0（本文判断容量应=3，持有数=0）。
5. **商店最终价 `Cost`**：含 `Hook.ModifyMerchantPrice`，`_cost` 仅基础价；折扣遗物场景需重放 hook。
6. **地图自由旅行**：`Hook.ShouldAllowFreeTravel` 无缓存，"下一步=整行"场景需重放 hook。
7. **休息 `IsEnabled`**：各子类判据需按类型重算（SMITH/COOK/CLONE 已给替代，其余未展开）；`completionTaskSource.Task.IsCompleted` 读法脆。
8. **宝箱"已开箱"**：无模型布尔字段，靠 UI `_proceedButtonState`/`_chestButton` disabled 或 `_currentRelics` 时序。
9. **奖励单项跳过**：无字段，整 set 的 `completedRewards[Id]=Skipped` 或历史推断；`completionSource.Task` 完成态读法脆。
10. **虚属性常量表**：PotionModel.Rarity/Usage/TargetType、RelicModel.Rarity/IsStackable/DisplayAmount、EventModel.LayoutType/IsShared、RestSiteOption.OptionId、CardModel.MaxUpgradeLevel 等需按 id/运行时类型建表（可从 Models/Potions/*、Models/Relics/*、ModelsEvents/*、RestSite/* 子类批量提取）。
11. **局终时序**：胜利"假结局"HasRunEnded/WinTime 先于全员死亡；判别胜利优先 WinTime>0/IsVictoryRoom。
12. **事件选项效果**：`OnChosen` 委托不可外部读，只能 loc 文本/关联遗物推断。
13. **NGameOverScreen/NRewardsScreen 在 overlay 栈**，UI 根链与 `_roomContainer` 房间不同，需 NOverlayStack（本文未展开 overlay 链）。
14. **Blitz/Dread 特殊模式**（BlitzMerchantEntry 各子类、BlitzActMap、DominionModel）未逐字段展开，非 P0 常规路径。