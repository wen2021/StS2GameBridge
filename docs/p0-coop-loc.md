# P0 — Co-op 联机语义矩阵 与 本地化文本读取方案（v0.114.0，IL 核实）

- 勘察对象：《Slay the Spire 2》v0.114.0（Godot 4.5.1 Mono / .NET 9 / x64）。游戏目录 `D:\Steam\steamapps\common\Slay the Spire 2`（只读浏览，未运行游戏、未附加进程）。`release_info.json` 确认 `version=v0.114.0, commit=a7b9a9c0`。
- 权威反编译：`docs/full-decomp/<命名空间目录>/<类型名>.cs`（0.114 全量）。根目录 `decomp/`（0.113.1）未使用。
- 字段路径约定：遵循 [state-map.md](<docs/state-map.md>) §0 —— 自动属性读 `<PropName>k__BackingField`；主构造函数捕获参数读 `<paramName>P`；静态单例读静态字段 `<Instance>k__BackingField`；List/Dictionary 按 .NET 9 标准布局（`_items`+`_size` / `_entries`+`_count`）。
- 本期范围：**co-op 感知**（用户已拍板，不管 PvPMod；游戏目录 mods/ 下确有 PvPMod，未勘察）。
- 下文所有 `L<n>` 均指对应来源文件的行号。未核实项集中在 §C。

---

## A. Co-op 语义矩阵

### A1. 模式检测：单人 / co-op / 主机 / 客机

**结论：读 `RunManager.<NetService>k__BackingField` 指向对象的运行时类型名即可判别模式；`Type` 属性是计算属性（无字段），不要找字段。**

| 判别项 | 读法 | 来源 |
|---|---|---|
| 网络模式 | `RunManager.<Instance>k__BackingField`（静态）→ `<NetService>k__BackingField`（INetGameService 引用）→ 对象 MethodTable 名：`NetSingleplayerGameService`=单人、`NetHostGameService`=主机、`NetClientGameService`=客机、`NetReplayGameService`=回放 | RunManager.cs L181；NetSingleplayerGameService.cs L25、NetHostGameService.cs L48、NetClientGameService.cs L39、NetReplayGameService.cs L20（四者 `Type => NetGameType.X` 均为表达式属性，无实例字段） |
| NetGameType 枚举 | None=0, Singleplayer=1, Host=2, Client=3, Replay=4 | NetGameType.cs L3-L10 |
| 本地玩家 NetId | 静态 `LocalContext.<NetId>k__BackingField`（`ulong?`，偏移0=bool hasValue，偏移8=ulong；单人也有值） | LocalContext.cs L19；state-map §1 |
| "我"的 Player | `RunState._players` 中 `<NetId>k__BackingField == LocalContext.NetId` 的 Player（`LocalContext.GetMe` 即此逻辑） | LocalContext.cs L26-L33；RunState.cs L390-L393 |
| 玩家槽位索引 | `GetPlayerSlotIndex(player)` = `Players.IndexOf(player)`（即 `_players` 列表下标）。**所有同步器的 per-player 列表都按此下标对齐** | RunState.cs L385-L393 |
| 是否单人语义 | `IsSingleplayerOrFakeMultiplayer` = `IsInProgress && NetService.Type == Singleplayer`（计算属性，无字段；外部按 NetService 运行时类型等价判断） | RunManager.cs L264-L274 |
| 主机已连接客机 | `NetHostGameService._connectedPeers`（List\<NetClientData\>，普通字段） | NetHostGameService.cs L32 |
| co-op 人数上限 | **4 人（含主机）**。宿主 UI 硬编码：`StartSteamHost(4)` / `StartENetHost(33771, 4)`，且 `InitializeMultiplayerAsHost(netService, 4)` → `StartRunLobby._maxPlayers=4`；加入时 `Players.Count >= _maxPlayers` 拒绝（NetError.LobbyFull） | NMultiplayerHostSubmenu.cs L283/L287/L294-L324；StartRunLobby.cs L76/L130/L279-L282/L987-L992 |

**RunSessionState**（None=0, InLobby=1, InLoadedLobby=2, Running=3，RunSessionState.cs L6-L12）**不是运行时持久字段**：只出现在加入流程（JoinResult.cs L13 `sessionState`、InitialGameInfoMessage.cs L16、JoinFlow.cs L93-L120）与三个 Lobby 的构造响应里（StartRunLobby.cs L978、LoadRunLobby.cs L379、RunLobby.cs L200）。**对局进行中判别模式不要找它**，用 NetService 运行时类型。`RunManager.<RunLobby>k__BackingField`（RunManager.cs L189）**多人非 null、单人 null**（InitializeRunLobby 内 `if (netService.Type.IsMultiplayer())` 才创建，L564-L568），可作辅助判据。

注意：**全部同步器（含 CombatStateSynchronizer、RestSiteSynchronizer）单人与多人都创建**——InitializeRunLobby 被所有 setup 路径调用（单人 SetUpNewSingleplayer L362、多人 L394 等 6 处），其中只有 RunLobby 的创建有多人守卫，两个同步器无条件创建（L569-L570，单人时传入 RunLobby=null）。其余同步器在 InitializeShared（L517-L559）创建。单人下走同一套代码但消息层是 `NetSingleplayerGameService`（本地回环语义）。

### A2. 地图选点 —— 共享投票 + 房主随机裁决（无超时、无多数决）

来源：MapSelectionSynchronizer.cs（全文件）、MapVote.cs、Rng.cs L300-L310、NMapScreen.cs L968-L980。

- **每人一票**，可反复改票。本地点击 → `OnLocalPlayerVotedFor(coord)`（L71-L87）：先写乐观预测 `_predictedVote`/`_predictedVoteSet`（L33/L38），再 `RequestEnqueue(new VoteForMapCoordAction(me, source, vote))` 进动作队列（L85-L86）。UI 入口 NMapScreen.OnMapPointSelectedLocally（NMapScreen.cs L968-L980）：已投同一格则改为发 MapPing（flavor）。
- 票经主机排序后广播回所有 peer，`PlayerVotedForMapCoord`（L89-L126）写入 `_votes[playerSlotIndex]`（L25，`List<MapVote?>`，null=未投票）。`MapVote` 是 record struct：**普通字段** `mapGenerationCount`(int) + `coord`(MapCoord)（MapVote.cs L17/L22）。
- **裁决**：`_votes.All(HasValue && mapGenerationCount==当前) && Type != Client` 时主机执行 `MoveToMapCoord()`（L121-L125、L137-L148）：`coord = _multiplayerMapPointSelection.NextItem(_votes).Value.coord`（L143）。`Rng.NextItem` = 对列表均匀随机取一项（Rng.cs L300-L310）→ **从"所有玩家的票"里随机抽一张**：2 票投 A、1 票投 B 时 A 有 2/3 概率；**平票=随机，不是房主决定，也不需要多数**。该 Rng 以 run 种子 + `"map_point_selection"` 构造（L67），仅主机滚动。
- **无超时**：文件内没有任何计时/超时逻辑，缺票就无限等（map.json 的 `TIMEOUT_OVERLAY.title` 是连接中断提示，与投票无关）。
- 地图重生成（Golden Compass 等）使 `MapGenerationCount++`（L48 自动属性 → `<MapGenerationCount>k__BackingField`；BeforeMapGenerated L169-L191），旧票作废。到达新位置后 `OnLocationChanged` 清空全部票（L156-L167）。
- 单人：同一代码路径，1 票即"全票"，主机=自己，NextItem 必然抽中自己的票 → 等价于"点哪走哪"。

**外部可读等待/投票状态**（`RunManager.<MapSelectionSynchronizer>k__BackingField`，RunManager.cs L193）：
```
_votes                     List<MapVote?>   每槽位一票; 全非null=即将移动
_predictedVote             MapVote?         本地乐观票(可能被回滚, L197-L207)
_predictedVoteSet          bool
<MapGenerationCount>k__BackingField  int
_acceptingVotesFromSource  MapLocation      当前接受投票的起点(struct: actIndex int + coord MapCoord?)
```
等待判据：本地已投票后，`_votes` 仍有 null = 还在等别人；`RunState._currentRooms`/`MapLocation` 变化 = 裁决完成。

**幕间推进（Act 切换）同属投票制**：ActChangeSynchronizer.cs —— `SetLocalPlayerReady()` → `RequestEnqueue(VoteToMoveToNextActAction)`（L38-L46）；`_readyPlayers`（List\<bool\>，L19）全 true 才 `MoveToNextAct()`（L61-L94）。外部读 `RunManager.<ActChangeSynchronizer>k__BackingField._readyPlayers`（RunManager.cs L195）。`IsWaitingForOtherPlayers()`（L48-L59）是计算属性，外部按列表重放。

### A3. 事件选项 —— 默认各选各的；9 个共享事件走投票

来源：EventSynchronizer.cs（全文件）、EventModel.cs、9 个共享事件子类。

- 进事件时 `BeginEvent`（L98-L126）为**每个玩家克隆一个 EventModel**（`canonicalEvent.ToMutable()`，L118-L125），存入 `_events`（L28，List\<EventModel\>，按槽位对齐）。本地 UI 只显示本地玩家那份（EventModel.cs L67-L73 注释）。
- **非共享事件（绝大多数）**：`ChooseLocalOption(index)`（L230-L256）立即在本地实例执行选项，并广播 `OptionIndexChosenMessage{type=Event, optionIndex, location}`（OptionIndexChosenMessage.cs L15-L19；OptionIndexType: Event=0, RestSite=1，OptionIndexType.cs L3-L7）；其他 peer 收到后在**发送者那份**事件实例上重放同一选项（L206-L222）。**各选各的、互不等待**。
- **共享事件**：`IsShared` 是 EventModel 虚属性（EventModel.cs L82 默认 false，无字段），全游戏仅 9 个子类 override 为 true：

| 共享事件类型 | Id.Entry（events.json 键前缀，已对 JSON 核实） | 来源 |
|---|---|---|
| BattlewornDummy | BATTLEWORN_DUMMY | BattlewornDummy.cs L28 |
| DenseVegetation | DENSE_VEGETATION | DenseVegetation.cs L26 |
| FakeMerchant | FAKE_MERCHANT | FakeMerchant.cs L65 |
| MorphicGrove | MORPHIC_GROVE | MorphicGrove.cs L20 |
| JungleMazeAdventure | JUNGLE_MAZE_ADVENTURE | JungleMazeAdventure.cs L31 |
| PunchOff | PUNCH_OFF | PunchOff.cs L38 |
| TheLanternKey | THE_LANTERN_KEY | TheLanternKey.cs L20 |
| WarHistorianRepy | WAR_HISTORIAN_REPY | WarHistorianRepy.cs L16 |
| WuppyInTrouble | WUPPY_IN_TROUBLE | WuppyInTrouble.cs L30 |

  （EventModel.cs L76-L81 注释：凡会转入其他房间的事件必须共享。外部判别共享：读 `_canonicalEvent` 的运行时类型名匹配上表，或 Id.Entry 匹配。）
- 共享投票流程：本地选择 → `PlayerVotedForSharedOptionIndex`（L146-L167）写 `_playerVotes[slot]`（L38，`List<uint?>`，null=未投）+ 广播 `VotedForSharedEventOptionMessage{optionIndex, pageIndex, location}`（VotedForSharedEventOptionMessage.cs L15-L19）。**全票到齐且非客机** → 主机 `ChooseSharedEventOption()`（L171-L188）：`_multiplayerOptionSelectionRng.NextItem(_playerVotes).Value`（L178，种子+"event_synchronizer"，L77）——**与地图同制：从票里均匀随机抽，平票随机、无多数决、无超时**；广播 `SharedEventOptionChosenMessage{optionIndex, pageIndex}`（ShouldBroadcast=false，仅主机→客机，SharedEventOptionChosenMessage.cs L14-L20）；所有 peer 对**每个玩家的事件实例**执行同一选项（L259-L272），清票、`_pageIndex++`（L43，uint，普通字段；多页事件每选一次进一页）。
- 客机收到 `SharedEventOptionChosenMessage` 才执行（L191-L203）；pageIndex 不匹配直接抛异常。

**外部可读等待/投票状态**（`RunManager.<EventSynchronizer>k__BackingField`，RunManager.cs L199）：
```
_canonicalEvent            EventModel?   运行时类型/Id.Entry → 是否共享
_events                    List<EventModel>  每玩家一份; 本地那份._currentOptions(List<EventOption>)=当前选项
_playerVotes               List<uint?>   共享事件每槽位票; 全非null=主机即将裁决
_pageIndex                 uint          当前选项页
```
EventModel 侧：`_currentOptions`（EventModel.cs L39）、`_isFinished`（L41）、`<Owner>k__BackingField`（L74）、`<Description>k__BackingField`（L84）。EventOption 的 `<TextKey>k__BackingField`/`<Title>k__BackingField`/`<Description>k__BackingField` 均为自动属性（EventOption.cs L14/L16/L18）。

### A4. 战斗奖励 —— 完全各拿各的（金币也是自己的）

来源：RewardsSetSynchronizer.cs、RewardSynchronizer.cs、RewardsSet.cs、GoldReward.cs、Reward.cs、CardReward.cs、CombatRoom.cs、EncounterModel.cs。

- **每个玩家独立的奖励集**：战斗结束时 `GenerateRewardsFor(player, room)`（RewardsSet.cs L207-L247）按玩家生成：普通战斗=金币+药水roll+3 选 1 卡；精英=金币+药水+卡+遗物；Boss=金币+药水+卡。**金币不共享**：GoldReward.Populate 用**该玩家自己的** `Player.PlayerRng.Rewards` roll（GoldReward.cs L69-L73），OnSelect 只给该玩家 `PlayerCmd.GainGold`（L75-L80）。
  - `CombatRoom.<GoldProportion>k__BackingField`（CombatRoom.cs L51，默认 1f）是**房间级**乘数（逃跑惩罚：1 − 逃跑数/生成数，EncounterModel.cs L382-L385；GremlinMercNormal 特判 0.5/0，GremlinMercNormal.cs L58-L69），不是玩家间分成。
- **选择同步**：`SelectLocalReward(reward)`（RewardsSetSynchronizer.cs L207-L229）**强制 reward.Player == 本地玩家**（否则抛异常，L209-L212）；先广播 `RewardSelectedMessage{setId, rewardIndex}`（RewardSelectedMessage.cs L15-L19；**在拿到奖励之前发**，卡奖励的后续选卡是独立的 PlayerChoice 流程，见该文件 L8-L12 注释），再本地执行。其他 peer 在**发送者的**奖励集上重放选择（L249-L267）。
- **每玩家一个奖励栈**：`_rewardStates`（L115，List\<PlayerRewardState\>，按槽位对齐）。PlayerRewardState（L59-L83，私有嵌套类，普通字段）：`rewardsStack`（List\<RewardsSetState\>，遗物可能套娃出新奖励屏）、`bufferedMessages`（本地奖励屏还没生成时先缓冲远端消息——**玩家战斗速度不同步的容错**）、`completedRewards`（Dictionary\<int, RewardSetCompleteState\>：None=0/Completed=1/Skipped=2）、`nextId`（int）。RewardsSetState（L88-L99）：`set`（RewardsSet）+ `completionSource`（TaskCompletionSource）。
- **跳过语义**：`SkipLocalRewardsSet()`（L234-L244）跳过**栈顶整组**剩余奖励（对每个未选奖励调 OnSkipped，L356-L366），广播 `RewardSetSkippedMessage{setId}`（RewardSetSkippedMessage.cs L13-L15）。**离开房间时自动跳过本地全部剩余**（BeforeLeavingRoom，L412-L432）。奖励屏的 Skip 按钮入口 NRewardsScreen.cs L612；单个奖励按钮入口 NRewardButton.cs L252。
- **RewardSynchronizer 是另一回事**：注释明说"非确定性上下文的临时同步器，目前只用于商店"（RewardSynchronizer.cs L23-L26）。商店买卡/买遗物/买药水/得金/失金/删卡这类**无法确定性重放**的事件，用 `RewardObtainedMessage{rewardType, cardModel|potionModel|relicModel|goldAmount, wasSkipped}`（RewardObtainedMessage.cs L15-L27）把**结果**广播，各 peer 把结果应用到**发送者**的 Player 上（L190-L262）；`GoldLostMessage{goldLost}`（GoldLostMessage.cs L10-L12）同理（L264-L279）。战斗中收到的此类消息先缓冲到 `_bufferedMessages`（L48），战斗结束再应用（L301-L319）。`wasSkipped=true` 只记历史不发放。
- 外部可读（`RunManager.<RewardsSetSynchronizer>k__BackingField` / `<RewardSynchronizer>k__BackingField`，RunManager.cs L201-L203）：
```
_rewardStates[slot].rewardsStack      本地玩家栈顶 .set = 当前奖励屏
  set.<Rewards>k__BackingField        List<Reward>（RewardsSet.cs L49 是 get-only 自动属性）
  set.<Player>k__BackingField         归属玩家（RewardsSet.cs L47）
  set.<Id>k__BackingField             int（L60）
  每个 Reward: <SuccessfullySelected>k__BackingField bool（Reward.cs L51）; <Player>k__BackingField（L31）
_rewardStates[slot].completedRewards  Dictionary<int,int> 已完成组
CardReward._cards                     List<CardCreationResult>（CardReward.cs L40）= 3 张候选卡
GoldReward.<Amount>k__BackingField    int（GoldReward.cs L38；-1=未populate）
```

### A5. 商店 —— 库存各一份、金币各扣各的

来源：MerchantSynchronizer.cs、MerchantInventory.cs、MerchantEntry.cs 及子类、NMerchantSlot.cs。

- **库存不共享**：进商店时 `OnMerchantEntered`（MerchantSynchronizer.cs L38-L54）为**每个玩家**生成一份 `MerchantInventory.CreateForNormalMerchant(player)`（Blitz 模式另制），存 `_inventories`（L23，List\<MerchantInventory\>，按槽位对齐）。玩家 A 买走某物**不影响** B 的库存（远端购买消息只在发送者的库存上执行，L113-L125）。
- **购买流程**：`PurchaseLocalEntry(entry)`（L84-L111）：`inventory.TryBeginPurchase()` 保证**同一商店同时只有一笔购买在进行**（MerchantInventory.cs L52 `_purchaseInFlight`、L94-L107）；广播 `MerchantEntryPurchasedMessage{id=entry.Id}`（MerchantEntryPurchasedMessage.cs L15，uint；注释 L8-L12：收到消息≠购买完成，删卡服务还可能取消）；本地立即执行。各 peer 对**发送者的库存**按 id 重放 `TryPurchaseEntryWithIdUnsynchronized`（L120-L125）。
- **金币扣购买者自己的**：各 entry 的 OnTryPurchaseInternal 调 `PlayerCmd.LoseGold(Cost, _player, GoldLossType.Spent)`（MerchantCardEntry.cs L136、MerchantRelicEntry.cs L58、MerchantPotionEntry.cs L86）。价格含玩家个人 RNG 抖动：卡 ×0.95~1.05（MerchantCardEntry.cs L120）、遗物 ×0.85~1.15（MerchantRelicEntry.cs L43）——用 `Player.PlayerRng.Shops`，所以**不同玩家看到的价格可能不同**。删卡服务基础 75（Inflation 进阶 100），本 run 每用一次 +25/+50（MerchantCardRemovalEntry.cs L26-L28/L38）。
- 外部可读（`RunManager.<MerchantSynchronizer>k__BackingField`，RunManager.cs L207）：
```
_inventories[slot]                 本地玩家库存
  _characterCardEntries / _colorlessCardEntries  List<MerchantCardEntry>
  _relicEntries                    List<MerchantRelicEntry>
  _potionEntries                   List<MerchantPotionEntry>
  _blitzEntries                    List<BlitzMerchantEntry>
  <CardRemovalEntry>k__BackingField  MerchantCardRemovalEntry?（MerchantInventory.cs L62）
  _purchaseInFlight                bool（进行中=不可再买）
  <Player>k__BackingField          归属（L70）
  entry: <Id>k__BackingField uint?（MerchantEntry.cs L45，购买消息用）; _cost 基类字段(int, L19)；Cost 是计算属性（含 Hook.ModifyMerchantPrice 全局修正，无缓存，L21-L32）; EnoughGold=Cost<=_player.Gold 计算属性（L34）; IsStocked 抽象属性（L47，按子类读，如删卡 entry 的 <Used>k__BackingField）
```
UI 入口：NMerchantSlot.cs L402。

### A6. 休息处 —— 各选各的；离开房间要等所有人

来源：RestSiteSynchronizer.cs（全文件）、RestSiteOption.cs、NRestSiteButton.cs。

- `BeginRestSite`（L90-L103）为每玩家生成选项列表 `RestSiteOption.Generate(player)`，存 `_restSites`（L43，List\<PlayerRestSite\>）。PlayerRestSite（L20-L29，私有嵌套类，普通字段）：`options`（List\<RestSiteOption\>）、`lastChosenOptionIndex`（uint?）、`hoveredOptionIndex`（uint?）、`completionTaskSource`（TaskCompletionSource）。
- **各选各的、可多选**：`ChooseLocalOption(index)`（L164-L175）广播 `OptionIndexChosenMessage{type=RestSite}` 并本地执行；成功选一项后**从列表移除该项**（L212），除非 hook 禁用剩余选项（L204-L208）；选项清空 → 该玩家完成（L214-L218）。远端消息在发送者的列表上重放（L105-L117）。
- **跳过**：本地离开休息处时若还有剩余选项，自动清空+完成并发 `RestSiteSkippedMessage`（BeforeLocalRestSiteExited，L227-L242；消息只有 Location，RestSiteSkippedMessage.cs L14-L24）。收到远端 skip 同样清空其列表（L126-L137）。
- **房间退出等待所有人**：`AfterAllRestSitesCompleted()`（L249-L255）await 每个玩家的 completionTaskSource，之后才做退出校验和。**玩家掉线时自动替其完成**（OnPeerDisconnected，L144-L162），避免永久卡死。
- **悬停是 flavor**：`RestSiteOptionHoveredMessage{optionIndex uint?}`（RestSiteOptionHoveredMessage.cs L10，Unreliable 通道），50ms 节流（L31 `minHoverMessageMsec=50`），只用于显示别人在看哪个选项，不影响语义。
- 外部可读（`RunManager.<RestSiteSynchronizer>k__BackingField`，RunManager.cs L205；单人也存在，但 `_runLobby=null` 无掉线处理）：
```
_restSites[slot].options                 剩余选项（空=该玩家完成）
_restSites[slot].lastChosenOptionIndex   uint?
_restSites[slot].hoveredOptionIndex      uint?（别人悬停）
_restSites[slot].completionTaskSource    TaskCompletionSource（.Task.IsCompleted 可判完成，读 Task 对象状态）
```
RestSiteOption：`OptionId` 是抽象属性（子类常量：COOK/CLONE/DIG/EVOLVE/HATCH/HEAL/KINDLE/LIFT/MEND/RESTORE/SMITH，各子类文件 L17-L45 区间），外部按运行时类型名映射；Title/Description 键见 §B4。UI 入口 NRestSiteButton.cs L264。

### A7. 宝箱 —— 金币各开各的；遗物共享投票 + 猜拳裁决

来源：TreasureRoomRelicSynchronizer.cs（全文件）、OneOffSynchronizer.cs、TreasureRoom.cs、TreasureChestOpenedMessage.cs。

- **开箱/金币是个人动作**：本地开箱 → `OneOffSynchronizer.DoLocalTreasureRoomRewards()`（OneOffSynchronizer.cs L59-L67）广播 `TreasureChestOpenedMessage`（只有 Location，TreasureChestOpenedMessage.cs L11-L26），各 peer 给**发送者**发金币：42~53（`player.PlayerRng.Rewards.NextInt(42,53)`，Poverty 进阶 ×0.75，L79-L98）。**每人一份金币**。
- **遗物是共享投票**（TreasureRoomRelicSynchronizer.cs L22-L29 注释）：进房间即 `BeginRelicPicking()`（TreasureRoom.cs L47；同步器 L113-L160）——**按玩家数生成遗物**（每玩家一个，Hook.ShouldGenerateTreasure 过滤，从共享 grab bag `_sharedGrabBag` 抽取），Blitz 模式 2 轮（L136-L149）。
- 投票：`PickRelicLocally(index?)`（L198-L220）写乐观票 `_predictedVote`（L70）+ `RequestEnqueue(new PickRelicAction(me, index, _currentRound))`；null=跳过。`OnPicked`（L229-L299）记录 `_votes[slot]`（L68，List\<PlayerVote\>；PlayerVote 普通字段 `index` int? + `voteReceived` bool，L32-L43），未来轮次的票先缓冲（`_bufferedVotes`，L90）。
- **全票到齐 → AwardRelics()**（L320-L401），规则：
  1. 某遗物**只有 1 人投** → 该玩家直接获得（OnlyOnePlayerVoted，L347-L356）；
  2. **多人投同一遗物** → 猜拳（rock-paper-scissors）定赢家（`RelicPickingResult.GenerateRelicFight(..., () => _rng.NextItem(possibleMoves))`，L357-L361）；
  3. **没人投的遗物** → 安慰奖随机发给未获得遗物且未跳过的玩家（ConsolationPrize，L363-L384）；最后一轮仍无人要则作废（Skipped，L385-L394）。
  裁决用 `_rng`（run 种子 TreasureRoomRelics，构造 L100-L107），**所有 peer 确定性重放**（不走主机消息，走动作队列）。
- 轮次：`_rounds`（L80）/`_currentRound`（L85）；普通 1 轮、Blitz 2 轮。结束后 `_currentRelics=null`（EndRelicVoting，L415-L419）。单人跳过特殊处理 `_singleplayerSkipped`（L75、L264-L268、L407-L413）。
- 外部可读（`RunManager.<TreasureRoomRelicSynchronizer>k__BackingField`，RunManager.cs L211）：
```
_currentRelics       List<RelicModel>?（null=不在选遗物）
_votes[slot]         PlayerVote{index,voteReceived}；全 voteReceived=即将裁决
_predictedVote       PlayerVote?（本地乐观票）
_currentRound/_rounds  int
```
UI 入口：NTreasureRoomRelicCollection.cs L386（投票）、NTreasureRoom.cs L256（跳过）。

### A8. 动作队列与玩家选择 —— 主机权威排序 + 每玩家独立队列

来源：ActionQueueSynchronizer.cs、ActionQueueSet.cs、PlayerChoiceSynchronizer.cs、HookPlayerChoiceContext.cs、BlockingPlayerChoiceContext.cs、PlayerChoiceContext.cs、CardSelectCmd.cs、GameActionType.cs、ActionSynchronizerCombatState.cs。

**队列同步（所有 GameAction 的必经之路）**：
- `RequestEnqueue(action)`（ActionQueueSynchronizer.cs L162-L188）：**客机**只发 `RequestEnqueueActionMessage{action.ToNetAction(), location}` 给主机，**不入本地队**；**主机/单人**直接 `EnqueueAction`。主机入队时广播 `ActionEnqueuedMessage{playerId, action, location}`（L258-L273；ActionEnqueuedMessage.cs L19-L25，注释 L12-L18 强调可靠+有序），客机收到后才入队（L343-L352）。→ **全 peer 的动作执行顺序由主机唯一确定**。
- `ActionQueueSet`（RunManager.<ActionQueueSet>k__BackingField，RunManager.cs L219）**每玩家一条队列**（ActionQueueSet.cs L13-L19 注释、L90-L101）：ActionQueue（L22-L37，私有嵌套类，普通字段）`actions`(List\<GameAction\>)、`ownerId`(ulong)、`isPaused`(bool)、`actionCancellingPlayCardActions`、`isCancellingPlayerDrivenCombatActions`、`isCancellingCombatActions`。**一条队列卡住不影响其他玩家**（这正是 co-op 各打各的牌的基础）。
- 战斗相位门控：`ActionQueueSynchronizer.<CombatState>k__BackingField`（L49，ActionSynchronizerCombatState：NotInCombat=0, PreCombatSetup=1, PlayPhase=2, EndTurnPhaseOne=3, NotPlayPhase=4）。`CombatPlayPhaseOnly` 动作（出牌/喝药，GameActionType.cs L17）在 NotPlayPhase 时暂存 `_requestedActionsWaitingForPlayerTurn`（L37），PlayPhase 一到就补发（L136-L144）；`NonCombat` 动作在战斗中暂存 `_nonCombatActionsWaitingForCombatEnd`（L39、L279-L292）；EndTurnPhaseOne 取消所有玩家手动战斗动作（L145-L148、ActionQueueSet.cs L355-L373）。
- **选择后恢复也要主机排序**：`RequestResumeActionAfterPlayerChoice`（L236-L256）客机→主机→广播 `ResumeActionAfterPlayerChoiceMessage{actionId}`。

**战斗中的玩家选择（Survivor 弃牌、Discovery 选卡等）**：
- 所有 peer 在确定性上下文里 `ReserveChoiceId(player)`（PlayerChoiceSynchronizer.cs L69-L80，`_choiceIds` List\<uint\> 按槽位递增，L36）。**只有归属玩家弹选择 UI**；选完 `SyncLocalChoice(player, choiceId, result)` 广播 `PlayerChoiceMessage{choiceId, result:NetPlayerChoiceResult}`（L90-L104；PlayerChoiceMessage.cs L13-L15）；其他 peer `WaitForRemoteChoice`（L114-L147，`_receivedChoices` L38 缓冲早到消息）。CardSelectCmd 的每个选择 API 都是这个模式（CardSelectCmd.cs L88/L101/L111/L116 等 30 余处）。
- NetPlayerChoiceResult（NetPlayerChoiceResult.cs L15-L29，struct 普通字段）：`type`(PlayerChoiceType：None=0, CanonicalCard=1, CombatCard=2, DeckCard=3, MutableCard=4, Player=5, Index=6，PlayerChoiceType.cs L3-L34) + `canonicalCards`/`combatCards`(List\<NetCombatCard\>)/`deckCards`/`mutableCards`/`indexes`(List\<int\>)/`playerId` 等。
- **队列暂停边界**：`HookPlayerChoiceContext.SignalPlayerChoiceBegun`（HookPlayerChoiceContext.cs L202-L241）生成 `GenericHookGameAction` 并 `RequestEnqueueHookAction`（hook 动作同样主机排序，ActionQueueSynchronizer.cs L206-L227），然后 `ActionQueueSet.PauseActionForPlayerChoice`（ActionQueueSet.cs L285-L317）**只暂停选择者自己的队列**（可选 `CancelPlayCardActions` 标志取消该玩家排队中的出牌，PlayerChoiceOptions.cs L6-L10：None=0, CancelPlayCardActions=1）。选完 `SignalPlayerChoiceEnded` → RequestResume（L243-L250）。
- `BlockingPlayerChoiceContext`（BlockingPlayerChoiceContext.cs L19-L33）：Signal 全是 no-op，**不暂停任何队列、只阻塞当前 task**——用于敌方回合中的罕见选择（Centennial Puzzle 等，L7-L17 注释）与遗物 AfterObtained。此时**整个敌方回合等待该玩家**，其他玩家队列虽独立但战斗相位不推进。

**外置 SendInput 的选择如何进入同步队列**：桥的 SendInput 模拟的是**本地 UI 点击**，UI 处理器调用的全是 `*Local*` 入口，之后由游戏自己完成同步：

| 动作 | UI 入口（SendInput 实际触发点） | 进入的同步路径 |
|---|---|---|
| 出牌 | NPlayerHand.StartCardPlay → CardModel.TryManualPlay（state-map §7） | ActionQueueSynchronizer.RequestEnqueue(PlayCardAction) |
| 地图投票 | NMapScreen.OnMapPointSelectedLocally（NMapScreen.cs L968） | RequestEnqueue(VoteForMapCoordAction) |
| 事件选项 | NEventRoom.cs L317 | EventSynchronizer.ChooseLocalOption（共享→投票消息；非共享→OptionIndexChosenMessage） |
| 休息选项 | NRestSiteButton.cs L264 | RestSiteSynchronizer.ChooseLocalOption |
| 奖励选择/跳过 | NRewardButton.cs L252 / NRewardsScreen.cs L612 | RewardsSetSynchronizer.SelectLocalReward / SkipLocalRewardsSet |
| 商店购买 | NMerchantSlot.cs L402 | MerchantSynchronizer.PurchaseLocalEntry |
| 宝箱遗物投票/跳过 | NTreasureRoomRelicCollection.cs L386 / NTreasureRoom.cs L256 | RequestEnqueue(PickRelicAction) |
| 战斗内选卡 | CardSelectCmd 弹出的选择 UI | PlayerChoiceSynchronizer.SyncLocalChoice + RequestResume |

**"替本地玩家做选择"的边界**：
1. **只能替本地玩家**（LocalContext.NetId）：SelectLocalReward 对非本地玩家直接抛异常（RewardsSetSynchronizer.cs L209-L212）；PurchaseLocalEntry/ChooseLocalOption 等内部用 LocalContext.GetMe/LocalPlayer，替别人点会产生错误归属。
2. **必须等别人的点**：地图移动（等全票+主机裁决）、共享事件选项执行（等全票+主机裁决+SharedEventOptionChosenMessage）、宝箱遗物归属（等全票+猜拳）、休息处/奖励屏的**房间退出**（等所有人完成或跳过）、幕间推进（等全员 ready）、战斗回合切换（等全员 SetReadyToEndTurn，state-map §7）。
3. **不必等别人的点**：非共享事件选项、休息选项本身、奖励选择本身、商店购买、出牌/喝药（自己队列）、战斗内选卡（只暂停自己队列）。
4. 乐观预测（地图 `_predictedVote`、遗物 `_predictedVote`）在主机裁决前**可能被回滚**（MapSelectionSynchronizer.cs L197-L207、TreasureRoomRelicSynchronizer.cs L277-L285），桥不要把预测票当成已确认状态。

### A9. 屏幕同步（ScreenStateTracker + NetScreenType）—— 可借用判别本地屏幕

来源：ScreenStateTracker.cs、PeerInputSynchronizer.cs、NetScreenType.cs、NRun.cs。

- `NRun.<ScreenStateTracker>k__BackingField`（NRun.cs L181/L195）监听三类 UI 变化：capstone 容器（整屏切换）、overlay 栈（奖励/卡选/牌堆等覆盖屏）、地图可见性；外加宝箱共享选遗屏手动标记（ScreenStateTracker.cs L31-L84）。优先级：capstone > Map > 未完成 Rewards > 其他 overlay > SharedRelicPicking > Room（GetCurrentScreen，L86-L112）。
- 变化时 `PeerInputSynchronizer.SyncLocalScreen(screen)`（PeerInputSynchronizer.cs L197-L211）：**先写本地自己的 PeerInputState.netScreenType**，再经 `PeerInputMessage`（50ms 节流，L51/L256-L307）发给所有 peer；远端状态写入 `_inputStates`（L55，List\<PeerInputState\>，L354-L394）。
- **NetScreenType 枚举**（NetScreenType.cs L6-L65）：None=0, Room=1, Map=2, Settings=3, Compendium=4, DeckView=5, CardPile=6, SimpleCardsView=7, CardSelection=8, GameOver=9, PauseMenu=10, Rewards=11, Feedback=12, SharedRelicPicking=13, RemotePlayerExpandedState=14。
- **外部读法**（本地+远端都可用）：
```
RunManager.<InputSynchronizer>k__BackingField      (RunManager.cs L215)
  ._inputStates[i]                                  PeerInputState(私有嵌套类, 普通字段):
     playerId          ulong                        与 LocalContext.NetId 比对找"我"
     netScreenType     NetScreenType                该玩家当前屏幕
     netMousePosition  Vector2(2×float)             归一化到 1920×1080 参考分辨率
     isMouseDown       bool
     isTargeting       bool                         战斗中拉瞄准箭头
     hoveredModelData  HoveredModelData(struct)     悬停的卡/遗物/药水
     isUsingController bool / controllerFocusPosition Vector2
```
- **两个重要限制**：
  1. **单人下 netScreenType 恒为 None**：ScreenStateTracker 的两个 UI 回调都包在 `if (!RunManager.Instance.IsSingleplayerOrFakeMultiplayer)` 里（L41/L50）。单人屏幕判别仍须走 state-map §6 的 UI 树字段链。co-op 下此路径可用作**本地屏幕的轻量判据**（比遍历 UI 树便宜），但它是事件驱动的快照，切屏瞬间可能滞后。
  2. 该机制是**视觉同步（flavor）**，不是权威游戏状态：判别"能否行动"仍应以同步器/队列状态为准（§A2-A8），netScreenType 只适合做粗粒度屏幕分类与"别人在干什么"的展示。
- 附带能力：读远端玩家的 `hoveredModelData`（HoveredModelData.cs L16-L26：type + hoveredCombatCard/hoveredRelicIndex/hoveredPotionIndex/hoveredModelId）可知道队友正在看哪张卡/哪个遗物——对 co-op 辅助提示有用。

### A10. Co-op 语义矩阵总表

"等待状态字段"均从 `RunManager.<Instance>k__BackingField` 出发，属性按 §0 换算 BackingField。

| 屏幕/动作 | 单人语义 | co-op 语义 | 同步器（来源） | 外部可读等待/投票状态 | 桥的动作策略 |
|---|---|---|---|---|---|
| 模式判别 | NetService=NetSingleplayerGameService | Host/Client 类型判别；≤4 人 | RunManager.cs L181/L264；NMultiplayerHostSubmenu.cs L283-L324 | `<NetService>k__BackingField` 运行时类型；`_players._size` | 每次快照先判模式；co-op 下所有策略按本表切换 |
| 地图选点 | 点哪走哪 | **共享投票**：每人 1 票可改；全票后主机从票中均匀随机抽（平票随机）；**无超时** | MapSelectionSynchronizer.cs L71-L148 | `<MapSelectionSynchronizer>k__BackingField._votes`(List\<MapVote?\>)、`_predictedVote`、`<MapGenerationCount>k__BackingField` | 点击=投票；等 `_votes` 全非 null 且位置变化；读队友票做提示；勿把预测票当确认 |
| 幕间推进 | ready 即走 | **全员 ready** 才进下一幕 | ActChangeSynchronizer.cs L38-L94 | `<ActChangeSynchronizer>k__BackingField._readyPlayers`(List\<bool\>) | 本地 ready 后等全 true |
| 事件（非共享） | 选即执行 | **各选各的**；每玩家独立 EventModel；选择广播重放 | EventSynchronizer.cs L206-L256；EventModel.cs L67-L82 | `_events[slot]._currentOptions`、`_isFinished` | 直接替本地玩家选；无需等别人 |
| 事件（9 个共享） | 同单人 | **共享投票**：全票后主机随机抽票，对所有人执行同一选项；pageIndex 翻页 | EventSynchronizer.cs L146-L272；共享清单见 §A3 | `_playerVotes`(List\<uint?\>)、`_pageIndex`(uint)、`_canonicalEvent` 类型 | 投票后等裁决；选项标签用 §B4 events 键 |
| 战斗奖励（金/卡/遗物/药水） | 自己拿 | **各拿各的**（金币也是自己的，PlayerRng roll）；选择广播在发送者状态重放；跳过=整组；离房自动跳过 | RewardsSetSynchronizer.cs L115-L432；RewardsSet.cs L207-L247；GoldReward.cs L69-L80 | `_rewardStates[slot].rewardsStack`、`completedRewards`、Reward.`<SuccessfullySelected>k__BackingField` | 只操作本地玩家的栈顶组；离房前可不手动 skip（游戏自动） |
| 商店非确定性收益/删卡 | 本地执行 | 结果广播（RewardObtainedMessage/GoldLostMessage/CardRemovedMessage），应用到发送者 | RewardSynchronizer.cs L23-L26/L72-L319 | `_bufferedMessages`（战斗中缓冲） | 购买后等 `_purchaseInFlight=false` 再买下一件 |
| 商店购买 | 自己买 | **库存每玩家一份**（互不影响）；金币扣购买者；价格含个人 RNG 抖动；同时一笔 | MerchantSynchronizer.cs L38-L125；MerchantInventory.cs L52/L94-L107 | `_inventories[slot]` 各 entry 列表、`_purchaseInFlight`、entry.`<Id>k__BackingField` | 读本地库存即可；无需等别人 |
| 休息处 | 自选至选项耗尽 | **各选各的**；选一项移除一项；**房间退出等全员完成/skip**；掉线自动完成 | RestSiteSynchronizer.cs L90-L255 | `_restSites[slot].options`(空=完成)、`lastChosenOptionIndex`、`hoveredOptionIndex` | 选完本地选项即可；离房时机由游戏等全员 |
| 宝箱金币 | 开箱得金 | **各开各的**（42-53，个人 RNG） | OneOffSynchronizer.cs L59-L98 | （无投票状态；TreasureChestOpenedMessage 仅通知） | 本地开箱即可 |
| 宝箱遗物 | 自选/跳过 | **共享投票**：每人投 1 遗物或跳过；独票得、多票猜拳、无人票安慰奖；Blitz 2 轮 | TreasureRoomRelicSynchronizer.cs L113-L401 | `_currentRelics`、`_votes[slot].{index,voteReceived}`、`_currentRound`/`_rounds`、`_predictedVote` | 投票后等全 voteReceived；归属结果读 RelicsAwarded 后的玩家遗物 |
| 战斗出牌/喝药 | 自己队列 | **主机权威排序**（客机请求→主机确认广播）；**每玩家独立队列互不阻塞**；相位门控 | ActionQueueSynchronizer.cs L162-L330；ActionQueueSet.cs L22-L101 | `<ActionQueueSynchronizer>k__BackingField.<CombatState>k__BackingField`；`<ActionQueueSet>k__BackingField._actionQueues[slot].{isPaused,actions}` | PlayPhase 才出牌；队列暂停时等待；不替别人出牌 |
| 战斗内选卡 | UI 选择 | 选择者队列暂停（hook 动作），**别人不受影响**；结果 PlayerChoiceMessage 广播；恢复经主机排序 | PlayerChoiceSynchronizer.cs L69-L147；HookPlayerChoiceContext.cs L202-L250；BlockingPlayerChoiceContext.cs L19-L33 | `_choiceIds`(List\<uint\>)、`_receivedChoices`；CardSelectorStack（RunManager.cs L225） | 只替本地玩家完成选择 UI；敌方回合的 Blocking 选择会卡全场，尽快完成 |
| 结束回合 | 自己就绪 | **全员就绪**才进敌方回合（state-map §7） | CombatManager.SetReadyToEndTurn；CombatTurnState.`<PlayersReadyToEndTurn>k__BackingField` | HashSet\<Player\> 就绪集 | 本地结束后等回合推进 |
| 屏幕判别 | UI 树（§6） | **可借用 netScreenType**（本地+远端）；单人恒 None | ScreenStateTracker.cs L39-L112；PeerInputSynchronizer.cs L19-L55/L197-L211 | `<InputSynchronizer>k__BackingField._inputStates[i].netScreenType`（playerId 匹配） | co-op 粗判屏幕/队友状态；权威行动判据仍用同步器 |

---

## B. 本地化文本读取方案

### B1. LocManager 单例结构（IL 核实）

来源：LocManager.cs、LocTable.cs、LocString.cs。

```
LocManager.<Instance>k__BackingField            (静态, LocManager; L130 静态自动属性)
  ├─ _tables                Dictionary<string, LocTable>   (L40, 普通字段)
  │     key = 表名 = JSON 文件名去扩展名（如 "cards"/"events"/"merchant_room"）
  │     value = LocTable:
  │        _name          string                      (LocTable.cs L8)
  │        _translations  Dictionary<string, string>  (L10) ← 键→原始模板文本
  │        _fallback      LocTable?                   (L12) ← 非英语时指向 eng 表（缺键回退）
  ├─ _engTables             Dictionary<string, LocTable>?  (L42,  metrics 英语覆盖缓存)
  ├─ <Language>k__BackingField        string   (L146) 三字母语言码（eng/zhs/zht/jpn/...）
  ├─ <CultureInfo>k__BackingField     CultureInfo (L155)
  ├─ <OverridesActive>k__BackingField bool     (L138) 是否有 user 覆盖文件生效
  ├─ <ValidationErrors>k__BackingField IReadOnlyList<LocValidationError> (L144)
  └─ _smartFormatter        SmartFormatter (静态字段, L46)  ← 格式化器单例
```

- 语言切换：`SetLanguage(language)`（L362-L366）→ `LoadTablesFromPath`（L436-L508）**整体重建 _tables**：先加载 eng 作 fallback（L439-L442），再加载目标语言目录全部 `*.json`（L468-L506），叠加 user 覆盖（L480-L494）与 mod 表（L495-L504，`ModManager.GetModdedLocTables` → `res://<modid>/localization/<lang>/<file>`，ModManager.cs L970-L976）。**外部读语言只需读 `<Language>k__BackingField`；切换语言后 _tables 引用整体换新**。
- 支持 17 语言（L101-L120）：eng, ara, zhs, zht, deu, esp, fra, ind, ita, jpn, kor, pol, ptb, rus, spa, tha, tur（ara 隐藏，L126）。
- 表查询：`GetTable(name)`（L510-L517）；`LocTable.GetRawText(key)` 先查 `_translations` 再查 `_fallback`（LocTable.cs L44-L55）；`IsLocalKey`（L70-L73）决定格式化用本地 culture 还是英语 culture（LocManager.cs L289）。

### B2. 文本数据来源 —— 实际文件在 SlayTheSpire2.pck 内（已只读解包核实）

**游戏目录没有散落的 localization 文件夹**：`data_sts2_windows_x86_64/` 只有 DLL（含 `SmartFormat.dll`、`SmartFormat.ZString.dll`）。本地化 JSON 全部打包在：

```
D:\Steam\steamapps\common\Slay the Spire 2\SlayTheSpire2.pck   (2,156,859,618 字节)
  res://localization/<lang>/<table>.json     （LocManager.cs L132 LocalizationAssetDir）
  res://localization/completion.json         （L267，各语言键数统计）
```

**PCK 格式（本次实测核实，Godot 4.5.1 pack format v3）**：
- 头部：`0x00` magic `0x43504447`("GDPC")；`0x04` packVer=3(u32)；`0x08/0x0C/0x10` Godot 版本 4/5/1(u32×3)；`0x14` packFlags=2(u32)；`0x18` file_base=112(u64)；**`0x20` dir_offset(u64)=2155182086**（目录在文件尾部）；`0x28..0x6F` 保留零。
- 目录（位于 dir_offset）：`file_count`(u32)=17392，随后每项：`path_len`(u32) + path(UTF8，**无 res:// 前缀**) + `offset`(u64) + `size`(u64) + md5(16B) + flags(u32)。
- **陷阱 1：path_len 含尾部 NUL 填充**（路径按 4 字节对齐补 0x00，如 `localization/eng/cards.json` 27 字符 + 1 NUL = 28）。解析后必须 `TrimEnd('\0')` 再做后缀/相等判断（PowerShell 的 `-eq` 是文化敏感比较会忽略尾部 NUL，但 `.EndsWith()` 不会——本次勘察实测踩过）。
- **陷阱 2：文件数据绝对位置 = file_base(112) + entry.offset，无条件加，与 flags 无关**。
  落地 `src/Loc/PckArchive.cs` 时重新逐字节实测（v0.114.0）：本机全部条目 `flags=0`，仍必须加 file_base；
  直接按 entry.offset 读会读到上一文件尾部 + 零填充。原结论"flags=2 才相对 file_base"不成立（已校正）。
  文件数据 16 字节对齐、零填充。
- localization/ 下共 **914 个条目 = 17 语言 × 46 张 JSON 表（782）+ completion.json + 131 个 patch_notes/*.md（eng 130 + zhs 1，非 loc 表）**。每语言表集合完全同构（逐语言计数核实）。
- **额外发现：PCK 内附带完整游戏源码** `src/`（3847 个文件，其中 src/Core 3769 个，目录结构与反编译命名空间一一对应，如 `src/Core/Multiplayer/Game/MapSelectionSynchronizer.cs`、`src/Core/Localization/LocManager.cs`），另有 src/GameInfo（14）与 src/gdscript（64）。可作为反编译结论的**原始源码交叉验证**资源（含注释与原始字段名，比 IL 反编译更易读）。

**46 张表清单**（eng 目录实测，各语言同构）：achievements, acts, afflictions, ancients, ascension, badges, bestiary, card_keywords, card_library, card_reward_ui, card_selection, cards, characters, combat_messages, credits, enchantments, encounters, epochs, eras, events, extensions, ftues, game_modes, game_over_screen, gameplay_ui, inspect_relic_screen, intents, main_menu_ui, map, merchant_room, modifiers, monsters, orbs, potion_lab, potions, powers, relic_collection, relics, rest_site_ui, rich_presence, run_history, settings_ui, static_hover_tips, stats_screen, timeline, vfx。

**格式样例**（均为 `Dictionary<string,string>` 扁平 JSON，值是 SmartFormat 模板 + BBCode 富文本标签；实测提取）：

`localization/eng/cards.json`：
```json
{
  "ACROBATICS.description": "Draw {Cards:diff()} cards.\nDiscard 1 card.",
  "ACROBATICS.title": "Acrobatics",
  "ADRENALINE.description": "Gain {Energy:energyIcons()}.\nDraw 2 cards."
}
```
`localization/zhs/cards.json`：
```json
{
  "ACROBATICS.description": "抽{Cards:diff()}张牌。\n丢弃1张牌。",
  "ACROBATICS.title": "杂技"
}
```
`localization/eng/events.json`（事件键结构）：
```json
{
  "ABYSSAL_BATHS.loss": "{character} died in the [gold]{event}[/gold].",
  "ABYSSAL_BATHS.pages.INITIAL.description": "You discover a secluded chamber....",
  "ABYSSAL_BATHS.pages.INITIAL.options.ABSTAIN.description": "Heal [green]{Heal}[/green] HP.",
  "ABYSSAL_BATHS.pages.ALL.options.LINGER.title": "Linger"
}
```
`localization/eng/rest_site_ui.json`：
```json
{
  "OPTION_HEAL.description": "Heal for 30% of your Max HP ({Heal}).{ExtraText}",
  "OPTION_HEAL.name": "Rest",
  "OPTION_SMITH.description": "[gold]Upgrade[/gold] a card in your [gold]Deck[/gold].",
  "OPTION_SMITH.descriptionDisabled": "[red]You have no cards to upgrade.[/red]"
}
```
`localization/eng/merchant_room.json`：
```json
{
  "MERCHANT.cardRemovalService.title": "Card Removal Service",
  "MERCHANT.cardRemovalService.description": "Remove a card from your deck. The cost of this service increases by [blue]{Amount}[/blue] for the rest of this run.",
  "MERCHANT.blitz.card_upgrade_entry.title": "Card Upgrade Service"
}
```
`localization/eng/map.json`：
```json
{
  "LEGEND_REST.title": "Rest",
  "LEGEND_REST.hoverTip.description": "Stop by these rooms to [green]Heal[/green] some HP or [gold]Upgrade[/gold] a card.",
  "LEGEND_MERCHANT.title": "Merchant"
}
```
`localization/eng/gameplay_ui.json`：
```json
{
  "COMBAT_REWARD_GOLD": "{gold} Gold",
  "COMBAT_REWARD_CARD_REMOVAL.selectionScreenPrompt": "Choose a card to remove from your deck.",
  "END_TURN_BUTTON": "End Turn"
}
```
（END_TURN_BUTTON 键的存在由 NEndTurnButton.cs L298 引用核实；样例值未逐字提取，键名权威。）

**覆盖与 mod**：
- user 覆盖目录：`user://localization_override` = `%AppData%/SlayTheSpire2/localization_override/`（LocManager.cs L91-L97/L454-L494；支持扁平 `<lang>/<file>` 与 Weblate 嵌套 `slaythespire2/<table>/<weblateCode>/<file>` 两种）。本机该目录**存在但为空**。
- mod 表：`res://<modid>/localization/<lang>/<file>`（ModManager.cs L970-L976），合并进基础表（MergeWith，LocTable.cs L23-L29）。本机 mods/ 有 AutoPlayMod、BaseLib、BaseLibCompatibilityHelper、PvPMod、QymMod；**它们是否携带 loc 表未勘察**（§C）。
- 非英语缺键回退 eng（LocTable._fallback）；**离线方案必须自己实现同样的回退**。

### B3. LocString 解析链 与 读取方案对比

**解析链**（LocString.cs、LocManager.cs）：
```
LocString(string locTable, string locEntryKey)     主构造函数 (LocString.cs L13)
  → 字段 <locTable>P / <locEntryKey>P (string)      （state-map §0.2 已核实）
  → _variables Dictionary<string,object> (L16)    Add/AddObj 填充 (L112-L151; 键中空格替换为'-')
GetRawText()  (L83-L86) = LocManager.GetTable(<locTable>P).GetRawText(<locEntryKey>P)   ← 原始模板
GetFormattedText() (L72-L75) = LocManager.SmartFormat(this, _variables) (LocManager.cs L285-L309)
  = SmartFormatter.Format(culture, rawText, variables)   ← SmartFormat.NET 3.3.0（sts2.deps.json 核实）
```
- 注册的标准扩展（LocManager.cs L258-L262）：ListFormatter, DictionarySource, ValueTupleSource, ReflectionSource, DefaultSource, PluralLocalizationFormatter(`plural`), ConditionalFormatter(`cond`), ChooseFormatter(`choose`), SubStringFormatter, IsMatchFormatter, LocaleNumberFormatter, DefaultFormatter, AbsoluteValueFormatter(`abs`)。
- **游戏自定义 formatter**（MegaCrit.Sts2.Core.Localization.Formatters/，9 个；名称为各文件 `Name` 属性返回值，已逐一核实）：
  | 名称 | 语义 | 来源 |
  |---|---|---|
  | `diff` | DynamicVar.ToHighlightedString：显示 PreviewValue 截断整数，与基础值比较染绿/红（WasJustUpgraded 强制绿） | HighlightDifferencesFormatter.cs L13/L23-L31；DynamicVar.cs L177-L181 |
  | `inverseDiff` | 同上反向比较 | HighlightDifferencesInverseFormatter.cs L13 |
  | `energyIcons` | 数值→能量图标 BBCode（{Energy:energyIcons()}、{energyPrefix:energyIcons(1)}） | EnergyIconsFormatter.cs L20/L30-L60 |
  | `starIcons` | 星能图标 | StarIconsFormatter.cs L18 |
  | `percentMore`/`percentLess` | 百分比增减 | PercentMoreFormatter.cs L14 / PercentLessFormatter.cs L14 |
  | `show` | 升级时显示（ShowIfUpgradedFormatter） | ShowIfUpgradedFormatter.cs L15 |
  | `abs` | 绝对值 | AbsoluteValueFormatter.cs L13 |
  | `n` | 本地数字格式（LocaleNumberFormatter） | LocaleNumberFormatter.cs L17 |
- 富文本是 BBCode（`[gold]…[/gold]`、`[sine]`、`[jitter]` 等），外部展示需剥标签或转译。
- 另有 `LocString.KeyPathToLocString("table/key")`（L153-L157）与 `GetRandomWithPrefix`（L186-L194，随机 flavor 文本）。

**方案对比**：

| 维度 | (a) 离线读 PCK 内 loc JSON | (b) ClrMD 读活体 LocManager._tables |
|---|---|---|
| 依赖 | 只需游戏文件（只读），可预提取缓存 | 需附加活体进程 |
| 数据一致性 | 基础表+eng 回退需要自己实现；**不含 mod 合并/user 覆盖** | 与游戏当前完全一致（含 mod/覆盖/回退） |
| 语言 | 需另读语言设置（活体读 `<Language>k__BackingField` 一次，或读 settings 存档） | 直接读 `<Language>k__BackingField` |
| 变量替换 | 需自实现 SmartFormat 子集 | 同样需要（GetFormattedText 是方法，只读桥不能调用）；但变量对象（DynamicVar 等）就在堆里可配套读 |
| 撕裂风险 | 无（静态文件） | 语言切换瞬间 _tables 整体换引用，需重读 |
| 实现成本 | PCK v3 解析（本次已给出完整配方）+ SmartFormat.NET 3.3.0（NuGet 同名库）+ 9 个自定义 formatter 的近似实现 | Dictionary 遍历（state-map §0.5）即可拿全表；formatter 同样要实现 |

**推荐：(a) 为主、(b) 为辅的混合方案。**
1. **静态标签走 (a)**：事件选项标题/描述、商店服务名、地图图例、休息选项、UI 按钮、卡/遗物/药水/power 的标题与描述模板——这些键值在 run 中不变，首次运行时按 §B2 配方从 PCK 提取 eng+当前语言两套表缓存到桥自己的数据目录（**不写游戏目录**），离线可用、无撕裂、可 diff 版本。
2. **语言与覆盖状态走 (b) 的轻量读**：每次会话读一次 `LocManager.<Instance>k__BackingField.<Language>k__BackingField` 与 `<OverridesActive>k__BackingField`；语言变了换缓存表；OverridesActive=true 或有 mod loc 表时，用 (b) 遍历 `_tables` 对应表做增量校正（只读受影响表）。
3. **动态数值走活体状态 + 自实现格式化**：变量值从游戏对象读（卡伤害/格挡 = DynamicVarSet，state-map §4.4；金币 = Player._gold；治疗量等 = 对应模型字段），喂给桥内 SmartFormat.NET 3.3.0。`diff` 用 `_baseValue` vs `_previewValue` 比较近似（DynamicVar.cs L177-L181 的规则）；`energyIcons`/`starIcons` 可降级为纯数字或自绘图标；未知 formatter 兜底输出原值（游戏自身出错时也回退 rawText，LocManager.cs L294-L308）。
4. 理由：桥本来就是 ClrMD 只读架构，(b) 的"读表"成本极低，但**把全部文本押在活体读上**会让离线场景（复盘、未启动游戏时的 UI 预览）不可用，且每次快照遍历大 Dictionary（eng 全表合计 7774 键，completion.json 实测）代价高；(a) 缓存 + (b) 校正兼得一致性与性能。**不推荐**纯 (b) 逐键查询（每键一次 Dictionary 查找的 P/Invoke 往返在高频 UI 刷新下太贵）。

### B4. 键规则盘点（表名 + 键构造，全部 IL 核实）

cards/monsters 见 state-map §4.2/§5.1（CardModel.cs L130/L149：`cards` + `Id.Entry + ".title"/".description"`；MonsterModel.cs L54：`monsters` + `Id.Entry + ".name"`）。补充：

| 内容 | 表名 | 键规则 | 来源 |
|---|---|---|---|
| 事件标题 | events | `<Id.Entry>.title` | EventModel.cs L63 |
| 事件初始描述 | events | `<Id.Entry>.pages.INITIAL.description` | EventModel.cs L65 |
| 事件页描述 | events | `<Id.Entry>.pages.<PAGE>.description` | events.json 实测（ABYSSAL_BATHS.pages.IMMERSE.description 等） |
| 事件选项 | events | `<Id.Entry>.pages.<PAGE>.options.<OPTION>.title` / `.description`；textKey 即去掉后缀部分 | EventModel.cs L223-L230/L682；EventOption.cs L81-L82 |
| 事件死亡 flavor | events | `<Id.Entry>.loss` | events.json 实测 |
| 遗物 | relics | `<Id.Entry>.title` / `.description` / `.flavor` / `.eventDescription` / `.selectionScreenPrompt` | RelicModel.cs L54/L69/L65/L75；eventDescription 见 relics.json 实测（ALCHEMICAL_COFFER.eventDescription） |
| power | powers | `<Id.Entry>.title` / `.description` / `.smartDescription`（运行时带 Amount 等变量）；子类可换 SmartDescriptionLocKey/RemoteDescriptionLocKey | PowerModel.cs L48/L50/L64/L78；powers.json 实测 |
| 药水 | potions | `<Id.Entry>.title` / `.description` / `.selectionScreenPrompt` | PotionModel.cs L41/L43/L45 |
| 充能球 | orbs | `<Id.Entry>.title` / `.description` / `.smartDescription`；空槽 `EMPTY_SLOT.title/.description` | OrbModel.cs L49/L51/L69/L85 |
| affliction | afflictions | `<Id.Entry>.title` / `.description` / `.extraCardText` | AfflictionModel.cs L30/L32/L34 |
| 附魔 | enchantments | `<Id.Entry>.title` / `.description` / `.extraCardText` | EnchantmentModel.cs L37/L39/L41 |
| 商店服务（删卡） | merchant_room | `MERCHANT.cardRemovalService.title` / `.description`（变量 Amount=涨价额） | NMerchantCardRemoval.cs L98/L100 |
| 商店 Blitz 条目 | merchant_room | `MERCHANT.blitz.<snake_case(MerchantEntryType)>_entry.title` / `.description` | BlitzMerchantEntry.cs L57/L59 |
| 商店卡/遗物/药水商品 | cards/relics/potions | 直接用对应模型的 Title/Description（商品本身是模型）；价格无 loc 键（数字） | MerchantCardEntry/MerchantRelicEntry/MerchantPotionEntry（无独立 Title，见 §A5） |
| 商店对话 flavor | merchant_room | `MERCHANT.talk.<场景>.line<N>` | merchant_room.json 实测 |
| 休息选项 | rest_site_ui | `OPTION_<OptionId>.name` / `.description` / `.descriptionDisabled`（禁用态）；OptionId ∈ COOK/CLONE/DIG/EVOLVE/HATCH/HEAL/KINDLE/LIFT/MEND/RESTORE/SMITH | RestSiteOption.cs L23/L27/L29；各子类 OptionId |
| 地图节点标签 | map | `LEGEND_<KIND>.title`（+ `.hoverTip.title/.description`）；KIND=ENEMY/ELITE/BOSS/REST/MERCHANT/TREASURE/EVENT/ANCIENT/UNKNOWN/MAP；MapPointType→KIND 映射：Monster→ENEMY, Shop→MERCHANT, RestSite→REST, Treasure→TREASURE, Elite→ELITE, Boss→BOSS, Ancient→ANCIENT, Unknown→UNKNOWN | NMapLegendItem.cs L129-L134；NBlitzTopBarMapPoint.cs L225-L232；map.json 实测 |
| 战斗奖励 UI | gameplay_ui | `COMBAT_REWARD_GOLD`（变量 gold）/ `COMBAT_REWARD_GOLD_STOLEN` / `COMBAT_REWARD_ADD_CARD` / `COMBAT_REWARD_ADD_SPECIAL_CARD`（变量 Card）/ `COMBAT_REWARD_CARD_REMOVAL` / `COMBAT_REWARD_CARD_UPGRADE` / `COMBAT_REWARD_HEADER_LOOT` 等 | GoldReward.cs L44；gameplay_ui.json 实测 |
| 删卡/升级选卡提示 | gameplay_ui | `COMBAT_REWARD_CARD_REMOVAL.selectionScreenPrompt` / `COMBAT_REWARD_CARD_UPGRADE.selectionScreenPrompt` | RewardSynchronizer.cs L328；gameplay_ui.json 实测 |
| 结束回合按钮 | gameplay_ui | `END_TURN_BUTTON` / `UNDO_END_TURN_BUTTON` | NEndTurnButton.cs L298/L466 |
| 卡奖励屏选项 | card_reward_ui | `OPTION_SKIP.name` / `OPTION_REROLL.name` / `OPTION_SACRIFICE.name` | card_reward_ui.json 实测（全表仅 3 键） |
| 选卡屏通用 | card_selection / gameplay_ui | `CHOOSE_CARD_HEADER` / `CHOOSE_CARD_SKIP_BUTTON` / `CHOOSE_RELIC_HEADER` / `CHOOSE_SHARED_RELIC_HEADER`（宝箱共享选遗屏标题）等 | gameplay_ui.json 实测 |
| 稀有度/卡类型 | gameplay_ui | `CARD_RARITY.<RARITY>` / `CARD_TYPE.<TYPE>` | gameplay_ui.json 实测 |
| 联机等待提示 | map / gameplay_ui | map.json `TIMEOUT_OVERLAY.title`、等待主机响应（thinky_dots）；gameplay_ui `CONFIRM_LOAD_SAVE.*`（缺人重连确认） | map.json / gameplay_ui.json 实测 |

**外部拿"人类可读标签"的推荐路径**：模型对象 → `<Id>k__BackingField.<Entry>k__BackingField`（ModelId，state-map §4.2）→ 按上表拼键 → 查缓存 loc 表（当前语言，缺键回退 eng）→ 需要数值时从活体对象读变量 → SmartFormat 子集格式化 → 剥 BBCode。事件选项直接读 EventOption.`<Title>k__BackingField`/`<Description>k__BackingField`（LocString 对象）的 `<locTable>P`/`<locEntryKey>P` 更省事（§B3）。

---

## C. UNVERIFIED 清单（未核实 / 需活体验证）

1. **ENet 传输层 maxClients=4 的精确语义**（是否含主机 peer）未对照 ENet 库核实；派对上限 4 人以 StartRunLobby._maxPlayers=4 为准（已 IL 核实）。
2. **PCK v3 头部语义是经验性核实**：dir_offset 位于 0x20、flags=2 表示"offset 相对 file_base"由内容比对确认（多文件 JSON 完整匹配），未对照 Godot 4.5.1 源码（file_access_pack.cpp）。版本更新后需重验。
3. **投票裁决的活体时序**：地图/共享事件/遗物的"全票→主机裁决→广播"往返延迟、`_predictedVote` 回滚的实际触发频率，需活体 co-op 局验证（静态代码已确认逻辑）。
4. **奖励缓冲的跨速度行为**：RewardsSetSynchronizer.bufferedMessages 与 RewardSynchronizer._bufferedMessages 在玩家战斗进度差异大时的实际表现，需活体验证。
5. **休息处掉线自动完成**（RestSiteSynchronizer.cs L144-L162）与**客机重连**（PlayerRejoinedMessage 等 Lobby 消息）对同步器状态的影响未勘察。
6. **ScreenStateTracker 在单人的 netScreenType 恒 None** 由代码守卫确认（L41/L50），未活体验证；co-op 下本地屏幕快照的滞后幅度未测。
7. **mod loc 表**：本机 5 个 mod 是否携带 `localization/` 未检查；PvPMod 对同步器的改造完全未勘察（本期范围外）。
8. **客机侧连接列表**：INetClientGameService/NetClientGameService 的 peer 信息字段未细读（主机侧 `_connectedPeers` 已核实）。
9. **END_TURN_BUTTON 的 JSON 值**未逐字提取（键名由 NEndTurnButton.cs L298 权威引用）。
10. **SmartFormat 自定义 formatter 的完整行为**（energyIcons 的图标 BBCode 细节、percentMore/Less 的舍入）只读了部分实现；桥内近似实现需以活体文本对照校准。
11. **ChecksumTracker / StateDivergenceException**（状态分歧检测）只确认存在（RunManager.cs L183、Checksums 消息目录），分歧时的游戏行为（断言/踢人/重同步）未勘察——桥的只读操作理论上不触发，但 SendInput 时序错误可能间接导致。
12. **RunSessionState 无运行时持久字段**：在勘察范围内（RunManager/RunState/LocalContext/同步器）未发现存储字段，仅加入流程使用；不排除 Lobby 内部有缓存（StartRunLobby/RunLobby 未全文勘察）。

---

## 附录：关键消息字段速查（struct/class 普通字段，非自动属性）

| 消息 | 字段 | 来源 |
|---|---|---|
| VotedForSharedEventOptionMessage | optionIndex:uint, pageIndex:uint, location:RunLocation | VotedForSharedEventOptionMessage.cs L15-L19 |
| SharedEventOptionChosenMessage | optionIndex:uint, pageIndex:uint, location（仅主机→客机） | SharedEventOptionChosenMessage.cs L14-L20 |
| OptionIndexChosenMessage | type:OptionIndexType(Event=0/RestSite=1), optionIndex:uint, location | OptionIndexChosenMessage.cs L15-L19 |
| RewardSelectedMessage | location, setId:int, rewardIndex:int | RewardSelectedMessage.cs L15-L19 |
| RewardSetSkippedMessage | location, setId:int | RewardSetSkippedMessage.cs L13-L15 |
| RewardObtainedMessage | rewardType:RewardType, location, cardModel/potionModel/relicModel/goldAmount?, wasSkipped:bool | RewardObtainedMessage.cs L15-L27 |
| GoldLostMessage | goldLost:int, location | GoldLostMessage.cs L10-L12 |
| MerchantEntryPurchasedMessage | id:uint, Location | MerchantEntryPurchasedMessage.cs L15/L25 |
| RestSiteSkippedMessage | Location（无其他载荷） | RestSiteSkippedMessage.cs L14-L24 |
| RestSiteOptionHoveredMessage | optionIndex:uint?（Unreliable） | RestSiteOptionHoveredMessage.cs L10/L14 |
| TreasureChestOpenedMessage | Location（无其他载荷） | TreasureChestOpenedMessage.cs L11-L26 |
| PlayerChoiceMessage | choiceId:uint, result:NetPlayerChoiceResult | PlayerChoiceMessage.cs L13-L15 |
| ActionEnqueuedMessage | playerId:ulong, location, action:INetAction（主机→客机，可靠有序） | ActionEnqueuedMessage.cs L19-L25 |
| RequestEnqueueActionMessage | action:INetAction, location（客机→主机） | ActionQueueSynchronizer.cs L175-L180 |

结构体布局：RunLocation = `mapLocation`(MapLocation) + `roomId`(int?，偏移0 bool+偏移4 int)（RunLocation.cs L20-L26）；MapLocation = `actIndex`(int) + `coord`(MapCoord?，bool+2×int)（MapLocation.cs L18-L24）；MapCoord = `col`(int) + `row`(int)（MapCoord.cs L14-L17）；MapVote = `mapGenerationCount`(int) + `coord`(MapCoord)（MapVote.cs L17/L22）。