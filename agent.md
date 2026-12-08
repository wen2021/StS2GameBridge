# agent.md —— 给二次开发者/AI agent 的落地指南

本文件面向"接手的另一个 agent"：读完就能构建、运行、扩展 GameBridge，不必重新勘察。
人类向的简介见 `README.md`；接口契约见 `docs/bridge-state-api.md`；阶段与待办见 `docs/handoff-fullrun-api.md`。

> 路径约定：本仓库根 = `tools/GameBridge`。文中 `docs/` 指仓库内 `docs/`；
> `../SeqTest/`、`../NativeProbe/` 是同级的仓库外工具；反编译产物在仓库外
> `../../docs/full-decomp/`（3899 文件，未入库）。

---

## 1. 这是什么（以及边界）

GameBridge 是《Slay the Spire 2》的**外置进程桥**：读取游戏进程内存（ClrMD 读托管模型 + 原生节点坐标），
把"当前该做什么"翻译成语义 id，把"做什么"翻译成 Win32 输入（`SendInput`，要求游戏在前台；切不到前台就拒绝），并在点击后重读验证。

- **零视觉依赖**：不截图、不 OCR、不过视觉模型。语义全部来自游戏对象字段，坐标来自原生 `Control` 矩形或布局公式。
- **两层 API**：`/api/observe`（决策层：phase + 语义 option id，无坐标）/ `/api/act`（执行层：校验→定位→点击→验证）。
- **非目标**：进阶/种子的精细控制（开局流程本身已支持：主菜单 → 单人 → 标准 → 选角 → Embark）、游戏内策略 AI。

## 2. 30 秒上手

```powershell
# 构建（.NET 10 SDK）
$env:DOTNET_CLI_HOME='D:\makemod\sthes2\.dotnet_home'
$env:NUGET_PACKAGES='D:\makemod\sthes2\.nuget\packages'
dotnet build 'D:\makemod\sthes2\tools\GameBridge\GameBridge.csproj' -c Release -v q --nologo

# 单测（当前 297 断言）
dotnet run --project 'D:\makemod\sthes2\tools\SeqTest\SeqTest.csproj' -c Release

# 一次性 CLI（stdout 只有 JSON）
dotnet exec 'D:\makemod\sthes2\tools\GameBridge\bin\Release\net10.0-windows\GameBridge.dll' run
dotnet exec ...GameBridge.dll observe
dotnet exec ...GameBridge.dll act card_select:3
dotnet exec ...GameBridge.dll act potion:use:0 0      # 第二个参数 = 敌人槽位（也接受 enemy:<uid>）

# HTTP 服务（默认 5587）
dotnet exec ...GameBridge.dll serve
```

排查时打开日志（默认写 `%TEMP%`，建议显式指定）：

```powershell
$env:GAMEBRIDGE_LOG='<可写目录>\gamebridge.log'
```

日志分五类：`[cli]` `[http]` `[act]` `[seq]` `[input]`。

> **沙箱注意**：本仓库在 `D:\makemod` 下，而执行沙箱通常禁止写该目录。
> 构建/跑测试/跑 CLI 需要 `dangerouslyDisableSandbox=true`；改代码只能用 Edit/Write。

## 3. 架构分层

```
决策层   src/Actions/ObserveView.cs        快照 → phase + option id（无坐标、无 NXxx 名、无时序）
动作层   src/Actions/DecisionActions.cs    id 解析 → ScreenActions / GameActions / RunActions / MapActions
执行层   src/Actions/ScreenActions.cs      读快照→校验→点击→验声明转换→ok/applied_but_unverified
         src/Actions/ExpectedTransitions.cs 每个动作声明的预期转换（取代通用指纹 diff）
         src/Actions/GameActions.cs        战斗出牌/结束回合（uid 定位、回合纪律）
         src/Actions/MapActions.cs         地图选点
         src/Actions/RunActions.cs         奖励/跳过
读取层   src/Reading/ClrmdStateReader.*.cs ReadRun/ReadMap/ReadCombat + 各屏 payload
         src/Reading/ClrReadHelper.cs      字段读取（含 HashSet / 内联 struct）
         src/Native/NativeUi.cs + NativePositions.cs  Godot 原生节点 rect / global transform / 子节点
输入层   src/Native/InputSender.cs        输入门面：SendInput + EnsureForeground 安全阀 + 日志
服务层   src/Server/BridgeServer.cs + BridgeLog.cs  HTTP 端点 + 全链路日志
契约     src/Contracts/RunSnapshot.cs + ScreenPayloads.cs + ActionOutcome.cs
```

**数据源原则（重要）**

1. 语义优先读**游戏模型**（`RunManager` 各 Synchronizer、`CardModel`、`PotionModel` …）。
2. 只有"点击坐标"和"UI 自身状态"（popup 是否打开、`_targetMode`）读原生节点。
3. 坐标优先**布局公式**（如选卡网格），实在不行才读节点矩形；**不要遍历全部卡牌/按钮节点**。
4. 新增读取字段前，先在 `../../docs/full-decomp/` 里核对字段名与类型，再写代码（不要猜偏移）。

## 4. 代码地图

| 文件 | 职责 |
| --- | --- |
| `src/Program.cs` | CLI 命令分发（serve/run/observe/act/seq/run/click/key/...） |
| `src/Server/BridgeServer.cs` | HTTP 端点（`/api/state|enemies|run|map|observe|act|card-text|text|action/*`） |
| `src/Server/BridgeLog.cs` | 全链路日志（`[cli]/[http]/[act]/[seq]/[input]`，路径可用 `GAMEBRIDGE_LOG` 覆盖） |
| `src/Reading/ClrmdStateReader.cs` | 战斗读取 + 原生坐标 + `BuildCreatureNodeMap` |
| `src/Reading/ClrmdStateReader.Run.cs` | `ReadRun`（判屏、玩家、奖励、事件挂载、坐标工具 `TryNativeCenter`） |
| `src/Reading/ClrmdStateReader.Screens.cs` | 商店/休息/宝箱/事件/选卡/药水槽/遗物/终局 payload |
| `src/Reading/ClrmdStateReader.Map.cs` | 地图图结构（`_mapPointDictionary` + 原生矩形/可见点击点 + 多人投票汇总） |
| `src/Reading/ClrmdStateReader.Loc.cs` | 活体语言码（`LocManager.Language`）+ 卡牌实例 `_dynamicVars` 变量 |
| `src/Loc/PckArchive.cs` | Godot 4 PCK v3 只读目录解析（`abs = file_base + offset`，无视 flags） |
| `src/Loc/LocStore.cs` | 语言表懒加载 + 进程内缓存 + 当前语言→eng 回退 + 卡牌文本组装 |
| `src/Loc/LocFormat.cs` | SmartFormat 子集（`diff`/`show`/`energyIcons`/`starIcons`）+ BBCode 剥除 |
| `src/Loc/CardTextService.cs` | `/api/card-text` 与 CLI `cardtext` 的查询编排（vars 优先级/语言探测） |
| `src/Loc/LocTextService.cs` | `/api/text`：按 loc key 跨表查（cards/relics/potions/powers/events） |
| `src/Reading/ClrReadHelper.cs` | ClrMD 读取原语（`ReadAddr/ReadInt/ReadBool/ReadListAddrs/ReadHashSetRefValues/ReadStructInt`） |
| `src/Native/NativeUi.cs` / `NativePositions.cs` | 原生节点 rect、global transform、children、`ToClient` 换算、`TryVisibleClickPoint`（按虚拟屏裁剪） |
| `src/Native/InputSender.cs` | 输入门面：`PressKey/HoldKey/MoveMouse/Click/Hover/Wheel`；发送前 `EnsureForeground`，切不到前台抛 `InputRejectedException`（`Wheel` 向下=负 `mouseData`） |
| `src/Actions/ObserveView.cs` | 快照 → 决策视图（phase 表、options/also、waiting 优先级） |
| `src/Actions/DecisionActions.cs` | 语义 id 路由 + 解析（`card_select:` / `potion:` / `relic:` / `game_over:` …） |
| `src/Actions/ScreenActions.cs` | 各屏动作实现（五重校验 + 轮询验证 + 指纹） |
| `src/Actions/GameActions.cs` / `SequencePlayer.cs` | 战斗动作与批量序列（回合纪律在这里） |
| `src/Contracts/RunSnapshot.cs` / `ScreenPayloads.cs` / `ActionOutcome.cs` | 输出契约（改字段要同步文档） |
| `../SeqTest/Program.cs` | 假读器 + HTTP 断言（255 条） |

## 5. 核心约定

- **语义 id 命名**：`<域>:<索引或动作>`。域与屏对应：`event` `shop` `rest` `treasure` `card` `card_select`
  `relic` `potion` `map` `reward` `play` `endturn` `game_over` `skip`。
- **动作返回**：`{ok, error, status, reason, screenBefore, screenAfter, clickedAt, retryAfterMs, state}`；
  `status` 五态：`applied`（具体动词）/ `applied_but_unverified`（发了输入但没观测到声明转换）/
  `not_ready`（没发输入：禁用/过渡，可等） / `stale_choice`（id 已失效，必须重读重选） / `failed`（真错误）。
  响应里的 `state` 就是下一次循环该看到的东西，不必再读一次。
- **校验优先**：相位、索引、坐标、约束（选卡 MaxSelect、药水槽空、金币）全部先校验，不匹配直接拒绝。
- **验证方式**：点击后轮询重读（`ChangeTimeoutMs`），以该动作**声明的转换**为成功标准
  （见 `src/Actions/ExpectedTransitions.cs`），而不是"任何变化"或"点了就当成功"。
- **坐标**：客户区像素；虚拟 1920×1080 → 客户区按比例换算；重读节点矩形可自适应窗口缩放。
- **决策层不接触坐标**：`observe` 的输出里没有坐标；坐标只在 `run`/payload 与执行层内部出现。

## 6. 已支持屏幕（速查，详见 bridge-state-api §0）

`combat`（出牌/结束回合/药水含瞄准）、`map`、`rewards`、`card_reward`（含 `skip` / `card_alt:<i>` 替代项）、`card_select`（网格 + 整组 bundle）、
`relic_select`、`event`（ancient + default）、`shop`、`rest`、`treasure`、`game_over`。

只识别不输出内容：`deck_view` / `card_pile` / `simple_cards_view`。
主菜单 / 角色选择（真实角色 id + `characters` 表中文名）/ 暂停 / 确认弹窗已完整支持（语义 button id，见 `docs/bridge-state-api.md` §22）。

## 7. 新增一屏的标准流程

1. **反编译**：在 `../../docs/full-decomp/<命名空间>/NXxx.cs` 找到屏节点类，确认：
   - 数据源字段（`_relics` / `_cards` / `_bundles` …）与模型类型
   - 按钮字段名（`%UseButton` / `"SkipButton"` …）
   - 交互回调（`OnCardClicked` / `SelectHolder` …）与状态字段（`_selectedBundle` / `_relicSelected`）
2. **读 payload**：在 `ClrmdStateReader.Screens.cs` 加 `ReadXxxPayload`，只读模型 + 必要坐标。
3. **挂载**：`ClrmdStateReader.Run.cs` 在 `screen == "xxx"` 时 `with { Xxx = ... }`；`RunSnapshot.cs` 加字段。
4. **决策视图**：`ObserveView.cs` 加 `BuildXxx` 与 phase 映射（options/also）。
5. **动作**：`DecisionActions.cs` 加 id 路由；`ScreenActions.cs` 加实现（读→校验→点击→轮询→ok/status）。
6. **单测**：`../SeqTest/Program.cs` 用 `FakeRunReader().Snapshot with { ... }` 造快照，断言
   observe 选项、越界/无坐标/相位不符的拒绝文案。
7. **活体验证**：真机跑到该屏，跑 `observe` → `act` → `run` 校验状态变化。
8. **文档**：`docs/bridge-state-api.md`（§0 速查表 + 分节 + 拒绝文案）、`README.md`、
   `docs/handoff-fullrun-api.md`、本文件。

## 8. 测试

- `SeqTest` 启动假 `BridgeServer` + `FakeRunReader`，通过真实 HTTP 路径断言；
  新增断言用 `Check("描述", 条件)` 累加，最后打印总数（当前 297）。
- 单测不碰游戏，不验证真实坐标/UI；**UI 相关必须活体验证**。
- 活体验证建议顺序：`observe` 看 phase → `act` → `run` 读状态 → 日志看 `[input]` 点击坐标。

## 9. 已知坑（踩过的）

1. **滚轮方向**：Win32 `WHEEL_DOWN` = 负 `mouseData`；写反会导致"网格滚不动"。
2. **回合纪律**：`endturn` 必须满足"回到玩家回合且 `RoundNumber` 前进"；否则会把怪物回合翻面误判为成功。
3. **`HashSet<T>` / 内联 struct**：`_selectedCards` 用 `ReadHashSetRefValues` 按对象地址比对；
   `CardSelectorPrefs` 是内联 struct，用 `StructAddress` + `ReadStructInt/ReadStructBool`（`interior: true`）。
4. **选卡网格**：`NCardGrid._cards` 顺序即显示序；位置公式 `cardSize=300×422×0.8`、`CardPadding=40`、
   `columns=(scrollW+pad)/(cardW+pad)`；可视区取 `NCardGrid` 自身矩形（滚动容器是内容层）。
5. **事件 custom 布局**：无 `_optionsContainer` 时会退化成全堆枚举 `NEventOptionButton`（慢、慎用）。
6. **休息屏可点性**：`NRestSiteButton._isUnclickable`，需堆枚举（几百 ms），不要放进高频轮询。
7. **药水瞄准判定**：`NPotionHolder._potionTargeting` 不可靠；用"popup 关闭"或 `NTargetManager._targetMode != 0`。
8. **`ToClient` 会返回 null**：虚拟坐标 ≈ 超出 [-200,1300] 时；网格滚动需要 `visible/direction` 而不是直接判 null。
9. **输入只有 `SendInput`，必须前台**：每次发送前 `EnsureForeground`，窗口找不到/切不到前台就抛
   `InputRejectedException`（`game_process_missing` / `window_focus_failed`），动作层原样上报，不会盲点。
10. **改结构体契约要同步**：`RunSnapshot`/`ScreenPayloads` 是 JSON 契约，改字段名会破坏调用方与文档。
11. **手牌 holder 的几何中心在虚拟屏外**（中心 y≈1130 > 1080）：点击点必须用 `TryHandHolderCenter`
    （"矩形 ∩ 虚拟屏"交集中心），直接用 `TryControlCenter` 会点到窗口外。
12. **局部坐标 vs 全局坐标**：`NativePositions.TryGlobalTransform` 的入参校验是宽松的 `SaneLocal`（±20000），
    因为可滚动容器里的子节点局部坐标可以很大（地图 boss 点 `y=-1980`）；最终全局点才用 `SanePoint` 挡。
    地图点击一律走 `ClrmdStateReader.TryMapPointCenter`（可见中心 → 节点原点兜底），别直接用 `TryNativeCenter`：
    否则 boss 点会被判无效，退化到 `%SpriteContainer`（Node2D）子树后全局塌成 (0,0)，点成窗口左上角。
13. **后台键盘不可用**：`PostMessage` 投递的 `WM_KEYDOWN` 在 Godot 窗口非前台时会被忽略（2026-11-29 实机），
    所以后台通道与回退策略已整体移除；别再加回去，`--input` 参数也已不存在。
14. **预览态按钮字段按屏型不同**：`NDeckUpgradeSelectScreen` / `NDeckEnchantSelectScreen` 用
    `_single|_multiPreview{Confirm,Cancel}Button`（没有 `_previewConfirmButton`），预览时 `%Close` 会被禁用且坐标跑到窗口外。
    一律走 `ClrmdStateReader.ReadPreviewButtons`（字段链 → 容器子节点 `Confirm`/`Cancel` → 主确认兜底），
    坐标出口统一做客户区范围校验；取消预览用 `previewCancelScreen`，不要点 `%Close`。
15. **敌人坐标优先用托管字段，不要按节点名/child[0]猜**：`NCreature.<Visuals>` → `<VfxSpawnPosition>`（`%CenterPos`）
    → 子树 `Hitbox` → NCreature 原点。**`%Bounds` 只是布局包围盒，中心≠身体中心（实测偏 100+px），不能当点击锚点**。
    四怪/螃蟹 boss 曾因 `%CenterPos`/`%Hitbox` 层级深于直接子节点而解不出坐标；排查用 `GET /api/diagnose`，
    看 `screenSource` / `positionError` 与各候选锚点坐标。快速模式商店走 `_blitzEntries` + `%BlitzSlots`，
    别只读四个标准分类容器。
16. **全局坐标要取 NCreature 自身缓存的 `global_transform`（`0x3e8`），不要只用 parent 链累加**：
    多怪时游戏会整体缩放相机/敌人容器（pivot 在屏幕中心），链累加忽略 pivot 会统一偏左上（实测 ~150/90 虚拟像素）。
    NCreature 自身的缓存是渲染真值；只有"定位后才挂树"的子节点缓存会滞后。
17. **手牌费用必须重放全局 hook，不能只看 `_base`+`_localModifiers`**：`CardEnergyCost.GetWithModifiers(All)`
    之后还有 `Hook.ModifyEnergyCostInCombat`（两轮：全部 non-late → 全部 late），listener 顺序 =
    `ICombatState.IterateHookListeners()`（先 `_allies` 后 `_enemies` 的 `_powers`，再各玩家 `_relics`（跳过 `_isMelted`））。
    实机曾出现"牌面显示 2、桥报 1"（TangledPower + `Entangled` affliction 加费），导致连续 `play` verify failed。
    桥实现在 `src/Reading/ClrmdStateReader.Cost.cs`（12 个真实 override）；读不到 owner/Cards 阈值/VoidForm 计数，
    或 `ChoLimbs`/`Coda`（依赖 MelodyCmd 历史）时 `CostVerified=false`、`Playable=false`（fail-closed）。
    新增改费模型时同步 `IsCostListener`/`IsLateCostListener` 与 `ApplyCostHooks`。
18. **`NChooseACardSelectionScreen` 不是网格选牌屏**：遗物/事件触发的"选择一张牌"没有 `_grid`/`_prefs`/`_selectedCards`，
    候选在 `_cards`（IReadOnlyList<CardModel>），坐标取 `_cardRow` 的原生子节点（顺序=卡序），
    点 holder 即选中并立刻关屏；跳过走 `_canSkip`/`_skipButton`。原来的 `_grid==0` 早退会返回空 payload。
19. **`_allies` ≠ 队友**：`_allies` 含本地玩家与宠物/召唤物；队友 = `<Player>k__BackingField != null`
    且 ≠ 本地 Creature（宠物 `<Player>==null` 必须排除）。单人局 `allies=[]` 也要输出、不要省略字段；
    死亡队友保留 `alive=false`（与 enemies 一致）；`playerCount` 语义未改（仍是 `_allies` 数量）。
    observe 的 `allies` 放**顶层**，`not_my_turn` / `waiting_other_players` 等 waiting 相位也要能看到。
20. **角色按钮托管实例可能整堆扫不到，`ModelDb.AllCharacters` 也读不到**：`AllCharacters` 是计算属性（ClrMD 不能调用），
    `_contentById` 只能给角色集合、给不出顺序。托管按钮可达时 id 从 `NCharacterSelectButton._character` 读；
    不可达时按 `_charButtonContainer` 原生子节点顺序补 id（前 6 个镜像 `AllCharacters` 固定顺序，
    `_randomCharacterButton` 对应节点标 `random=true`）；选中 id 一律从 `_selectedButton._character` 直读。
    排查看 `characterManagedHandles`（堆扫描命中）vs `characterButtonHandles`（NativePtr 映射成功）。
    卡牌奖励替代按钮同理：`_extraOptions[i]` ↔ `_rewardAlternativesContainer` 第 i 个子节点，
    坐标读不到就**不输出**该动作（fail-closed）；REROLL 原地刷新要靠"选项 id 换批"判定成功。
21. **药水 target 不能只认整数槽位**：`potion:use:<slot>` 旧实现把 `int.TryParse` 失败的 target 静默变成 null，
    结果 `enemy:<uid>` 永远命中第一个存活敌人。现在 target 接受整数槽位或 `enemy:<uid>`（桥内按当前快照解析），
    映射依据是 observe `targets[].data.slot`；非法字符串直接 `bad potion target`，不再静默退化。
22. **`_isFinished=true` ≠ 事件没有内容**：问号房 `FakeMerchant`（桩商人）是自定义布局，`_isFinished` 恒 true、
    没有 `_optionsContainer`/`NEventOptionButton`，商品在 `FakeMerchant._inventory`，UI 在 `NFakeMerchant.%Inventory`
    （`NMerchantInventory`，收起时 `_slotsContainer` 在 y=-1000）。proceed 坐标取 `NFakeMerchant._proceedButton`，
    货架展开期间该按钮被禁用；`event:0` 的坐标不能靠容器子节点兜底。
23. **事件结束态没有独立的「前进」按钮字段**：v0.114.0 `NEventRoom.SetOptions()` 在 `IsFinished` 时把 PROCEED
    做成普通 `EventOption` 塞进 `_optionsContainer`（按钮 `IsProceed=true`）。桥优先读容器子节点，读不到时按
    `_event` 过滤 `Option.IsProceed` 的按钮兜底，仍读不到保持 `null`（fail-closed），不要加固定坐标兜底。

## 10. 文档索引

| 文档 | 内容 |
| --- | --- |
| `docs/bridge-state-api.md` | **接口契约主文档**：端点、速查表、各屏 payload、动作、拒绝文案、通用语义 |
| `docs/handoff-fullrun-api.md` | 阶段 P0–P5、OPT 优化项、TODO（T1–T9）、关键结论 |
| `docs/state-map.md` | 屏幕状态机（判屏优先级）与对象图 |
| `docs/state-reader.md` | ClrMD 读取细节（类型/字段/偏移） |
| `docs/native-coords.md` | Godot 原生坐标体系与换算 |
| `docs/p0-*.md` | 勘察记录：节点树、房间对象图、co-op/本地化 |
| `../../docs/full-decomp/`、`../../docs/dc/` | 全量/按类型反编译源码（字段名唯一事实来源，**仓库外、未入库**） |

## 11. 二次开发建议方向

1. **策略层**：只消费 `/api/observe`（phase + option id），写决策循环；永不读坐标。
2. **批量动作**：`accept-rewards`（OPT-3）、`card_select` 一次选多张，减少原子调用。
3. **只读视图**：`deck_view`/`card_pile` 输出牌列表，补齐"无死角"。
4. **稳定性**：进程重启重连、长时间轮询、多敌战斗回归（见 TODO T7/T8）。
