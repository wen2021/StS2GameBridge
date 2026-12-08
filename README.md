# GameBridge —— 把游戏操作变成接口调用（完全外置，零视觉依赖）

一个独立进程，不写 `mods` 目录、不改游戏文件、不注入游戏进程：

- **读状态**：用 ClrMD（微软官方诊断库）**只读附加**游戏托管堆，直接读出能量、手牌每张卡的完整内容、敌人血量/意图/buff、牌堆计数——不需要截图识别，不依赖模型视觉；
- **定位敌人**：沿 Godot 节点引用读原生内存，给出每个敌人**可直接点击的客户区坐标**；
- **操作游戏**：把「选牌 / 出牌 / 结束回合」翻译成游戏自带键位 + 鼠标，经 `SendInput` 注入
  （要求游戏窗口在前台；切不到前台就拒绝发送，绝不把按键打进别的窗口）；
- **批量出牌**：`play-sequence` 按顺序打出一串牌，每步执行前重读状态、执行后验证，卡牌被变形/消耗/抽牌漂移都能正确处理；
- 对外暴露本地 HTTP JSON 接口与 CLI，任何脚本/程序都可以调用。

因为游戏根本不知道它存在，**联机握手的模组列表、Model ID hash 都不会变**，对方不需要装任何东西。

> 背景：之前试过 `DOTNET_STARTUP_HOOKS` 外置挂载，实测不行——Godot 用 hostfxr「取函数指针」方式托管 .NET，
> CoreCLR 不走托管 Main，startup hook 永远不会被调用。状态读取最终走 ClrMD 活体附加（只读、不挂起、不注入）。

## 能力一览（全部活体验证）

| 能力 | 状态 | 方式 |
| --- | --- | --- |
| 全量战斗快照 | ✅ | `GET /api/state` / CLI `state`：手牌 id/费用/当前费用/伤害/目标类型/关键词、敌人血量/意图/buff、能量、牌堆 |
| 敌人定位 | ✅ | `GET /api/enemies`：客户区坐标，锚点来源 `screenSource=bounds/centerpos/hitbox/origin`（多来源兜底 + `/api/diagnose`） |
| 批量顺序出牌 | ✅ | `POST /api/action/play-sequence` / CLI `seq`：uid>id>slot 解析、目标策略、每步重读+验证 |
| 全流程快照 | ✅ | `GET /api/run` / CLI `run`：屏幕判别（combat/rewards/map/event/card_reward/…）+ run 元信息 + 各屏负载 |
| 奖励屏读/选/跳过 | ✅ | `pick-reward` / `skip-rewards` / `pick-card-reward`：按钮坐标按对象地址对齐，点后重读验证；卡牌奖励替代项 `skip` / `card_alt:<i>`（重掷/献祭，含本地化文案） |
| 决策视图 + 语义动作 | ✅ | `GET /api/observe`（phase + 选项 id，无坐标）/ `POST /api/act {"id":...}`：决策代码不碰页面细节 |
| 地图有向图 + 选点 | ✅ | `GET /api/map`（70 节点/85 边，一份快照出全图）/ `act {"id":"map:3,6"}`（只点可走节点） |
| 单步操作 | ✅ | select / play-at / endturn / confirm / cancel / map / keys |
| 卡牌文本 | ✅ | `GET /api/card-text` / CLI `cardtext`：中文名 + 描述，离线读 PCK，变量按实例替换（已活体验证 zhs/eng） |
| 任意文本 | ✅ | `GET /api/text`：按 loc key 跨表查遗物/药水/能力/事件/角色/奖励按钮文本；变量没凑齐如实标 `textPartial` |
| 输入注入（SendInput） | ✅ | 键鼠一律 `SendInput`；发送前 `EnsureForeground`，切不到前台就拒绝（不会盲点） |
| 找窗口 / 切前台 / 截屏 | ✅ | status / focus / capture |
| 安全保护 | ✅ | 发送输入前切不到前台就**拒绝发送**；快照读失败拒绝执行；验证失败右键清理（不按 Escape，避免误开暂停菜单） |
| 完整自动战斗 | ✅ | 两局活体联机局实测击杀（见下） |

### 实测战报 2（v0.114.0，批量出牌，NIBBIT 46 血）

| 回合 | 接口调用 | 结果 |
| --- | --- | --- |
| 1 | `seq [荒疫打击→first, 天灾罚→first, 防御→none]` | 8 伤害 + 灾厄 13 + 5 格挡，能量 3→0 |
| 1 | `seq [endTurn]` | 敌攻 12，格挡吃 5，玩家 79→72 |
| 2 | `seq [痛击→first, 打击→lowest-hp, endTurn]` | 痛击 8 + 易伤，打击 6×1.5=9，敌 38→21 |
| — | 敌方回合 | 灾厄结算，敌人死亡，`inCombat=false` 自动感知 |
| — | 结算 | 玩家 72/80，12 金币 + 卡牌奖励（没替你选） |

易伤增伤（6→9）、灾厄斩杀、格挡跨回合清零——这些特殊机制都在实战里自然生效，
因为**每步都重读真实状态，不做任何预测**。

## 跑起来

```powershell
# 构建（需要 .NET 10 SDK）
dotnet build tools\GameBridge\GameBridge.csproj -c Release

# 启动接口服务（默认 5587）
dotnet tools\GameBridge\bin\Release\net10.0-windows\GameBridge.dll serve --port 5587

# CLI
dotnet ...GameBridge.dll state                 # 全量战斗快照 JSON
dotnet ...GameBridge.dll enemies               # 敌人 + 屏幕坐标
dotnet ...GameBridge.dll diagnose              # 每个敌人的锚点来源/指针/失败原因
dotnet ...GameBridge.dll run                   # 全流程快照 JSON
dotnet ...GameBridge.dll observe               # 决策视图（phase + 选项 id）
dotnet ...GameBridge.dll act reward:gold:0     # 语义动作（act skip / act card:1 / act play:<uid> enemy:<uid>）
dotnet ...GameBridge.dll cardtext BASH --lang zhs        # 卡牌中文名 + 描述（描述里变量保留占位符）
dotnet ...GameBridge.dll cardtext --uid 0x20131a5d290    # 从手牌实例读变量，得到当前生效文本
dotnet ...GameBridge.dll pick-reward 0         # 领第 0 项奖励（重读定位+验证）
dotnet ...GameBridge.dll skip-rewards          # 跳过整套奖励 / 点 proceed 退出
dotnet ...GameBridge.dll pick-card-reward 1    # 选卡屏选第 1 张
dotnet ...GameBridge.dll seq '{\"steps\":[{\"card\":\"STRIKE_IRONCLAD\",\"target\":\"first\"},{\"endTurn\":true}]}'
dotnet ...GameBridge.dll seq plan.json         # 也接受 json 文件
dotnet ...GameBridge.dll capture --out captures\now.png --focus
dotnet ...GameBridge.dll key M
```

输入只有一条通道：`SendInput`。所有键鼠发送前都会 `EnsureForeground`——游戏窗口找不到或切不到前台就抛
`game_process_missing` / `window_focus_failed`，动作层原样上报，不会把输入打进别的窗口。
（曾试过 `PostMessage` 后台通道，实机证明窗口非前台时 Godot 忽略投递的键盘消息，已整体移除。）

> 注意：在某些沙箱环境里工作区编译出的 exe 会被降完整性级别导致 `OpenProcess` 被拒，
> 此时用 `dotnet exec GameBridge.dll`（或 `dotnet run`）代替直接跑 exe。普通机器无此问题。

## HTTP 接口

全部返回 JSON；出错 `{"ok":false,"error":"..."}`。

### 状态（只读，ClrMD）

```
GET /api/state      全量快照（结构见下）
GET /api/enemies    敌人子集（含 screen 坐标）
GET /api/piles      三个牌堆的逐张内容（仅战斗内）
```

`/api/state` 快照要点：

```jsonc
{
  "ok": true, "attached": true, "inCombat": true,
  "turn": 2, "playerTurn": true, "phase": 3,        // phase 3=可出牌
  "player": { "hp": 72, "maxHp": 80, "block": 0, "energy": 3, "maxEnergy": 3, "powers": [] },
  "hand": [ {
    "slot": 0,                  // 数字键 slot+1
    "uid": 1679772685152,       // 托管对象地址=稳定实例 id（跨抽牌/变形追踪用）
    "id": "BASH", "name": "BASH",
    "cost": 2,                  // 印刷费用
    "currentCost": 2,           // 当前生效费用（本地修正+全局 hook；X 卡=当前能量；读不全时 costVerified=false）
    "costVerified": true,       // false=费用没能完整重放，勿信 currentCost
    "target": "enemy",          // enemy|self|none|all|ally
    "type": "attack",
    "damage": 8,                // 当前显示值（含力量/易伤等 hook 的最近预览）
    "damageBase": 8,            // 基础值
    "block": 0, "upgraded": false, "keywords": [], "playable": true,
    "playableReason": null,     // unplayable_keyword|cost_unverified|not_enough_energy|turn_phase
    "transformsInto": null      // 打出后变形目标
  } ],
  "enemies": [ {
    "slot": 0, "uid": 0, "id": "NIBBIT",
    "hp": 21, "maxHp": 46, "block": 0, "alive": true,
    "intent": { "type": "attack", "value": 6, "hits": 1 },
    "powers": [ { "id": "DOOM_POWER", "amount": 13 } ],
    "screen": { "x": 1021, "y": 473 },   // 客户区像素，可直接点
    "screenSource": "bounds", "nodeMapped": true, "positionError": null, "combatId": 1
  } ],
  "piles": { "draw": 7, "discard": 0, "exhaust": 0 }
}
```

### 批量出牌

```
POST /api/action/play-sequence
{
  "steps": [
    { "card": "BASH", "target": "first" },        // 按 id（手牌中第一张）
    { "uid": 1679772685152, "target": 0 },        // 按实例 id（最稳）
    { "slot": 2, "target": "none" },              // 按当前序号
    { "endTurn": true }
  ],
  "stepDelayMs": 450,
  "stopOnFail": true,
  "dryRun": false        // true=只解析不执行，零输入
}
```

- 目标：整数=敌人 slot；`"first"`/`"lowest-hp"`/`"highest-hp"`；`"none"`=无目标释放；enemy 牌缺省取第一个活敌人。
- 每步**执行前重读快照**解析卡牌（抽牌/弃牌导致的序号漂移不影响 uid/id 命中），
  检查 `playable`（费用不够记 `skipped`），执行后重读验证（uid 离手/能量下降/目标掉血）。
- 卡牌实例消失（变形/消耗）记 `gone`，**不盲打**；验证失败先右键清理再按 `stopOnFail` 决定中止/继续。
- 响应：`{ok, results:[{step,status,uid,card,energyBefore,energyAfter,reason}], finalState}`。
  status: `played | skipped | failed | gone | dry-run | ended`。

### 单步操作（沿用）

```
GET  /api/status            窗口/进程状态
POST /api/focus             切前台
POST /api/capture           {"path":"...png","focus":true}
POST /api/input/key         {"key":"E","times":1,"holdMs":35}
POST /api/input/hold        {"key":"Space","ms":800}
POST /api/input/click       {"x":100,"y":200,"button":"left"}
POST /api/input/move        {"x":100,"y":200}
POST /api/action/select     {"index":0}
POST /api/action/play-at    {"index":0,"x":1021,"y":473}   选牌→点目标
POST /api/action/endturn | confirm | cancel | map
POST /api/action/keys       {"keys":["1","Down"],"gapMs":120}
```

### 全流程 / 奖励屏（P1）

```
GET  /api/run                          屏幕判别 + run 元信息 + 各屏负载（结构见 docs/bridge-state-api.md §6）
POST /api/action/pick-reward           {"index":0}
POST /api/action/skip-rewards          {}
POST /api/action/pick-card-reward      {"index":1}
```

```jsonc
{
  "screen": "rewards",                 // boot/logo/menu/map/combat/combat_post/event/rewards/card_reward/…
  "flags": { "transition": false, "roomMismatch": false, "combatMismatch": false, "rewardsComplete": false },
  "run": { "seed": "642NHMBPKMXT", "actIndex": 0, "actFloor": 2, "netMode": "singleplayer" },
  "player": { "hp": 68, "maxHp": 80, "gold": 117, "relics": [...], "potions": [...], "deck": [...] },
  "ui": { "proceed": { "x": 1217, "y": 579 } },
  "rewards": {
    "setId": 3, "buttonsLeft": 2,
    "items": [ { "index": 0, "type": "gold", "gold": 18, "taken": false, "clickable": true,
                 "screen": { "x": 680, "y": 439 } } ]
  }
}
```

- 奖励项与 UI 按钮**按 Reward 对象地址对齐**（领取后按钮移除、模型项保留 `taken=true`，序号会错位）。
- 奖励全领完时奖励栈已空，但屏幕仍是 `rewards` → `skip-rewards` 用 `ui.proceed`（`_proceedButton`）退出。
- 选卡屏 `cardReward.options[i].screen` 取 holder 的 `Hitbox` 后代（holder 自身 0×0）。

### 事件 / 商店 / 休息 / 宝箱（P3）

`/api/run` 在对应 screen 时附带 `event` / `shop` / `rest` / `treasure` 负载（结构见
`docs/bridge-state-api.md §12~§15`），语义全部来自模型字段，坐标来自原生矩形：

| 屏 | 语义来源 | 坐标来源 |
|---|---|---|
| event | `EventModel._currentOptions`（`EventOption`） | `NEventLayout._optionsContainer` 原生子节点（custom 布局退回堆枚举；结束态读不到再按 `Option.IsProceed` 兜底） |
| event（FakeMerchant 问号房） | `FakeMerchant._inventory._relicEntries` → `event.shop`（`embedded=true`） | `NFakeMerchant.%Inventory._relicContainer` 子节点；proceed 取 `_proceedButton` |
| shop | `MerchantInventory` 五类条目列表；快速模式（Blitz）走 `_blitzEntries` + `%BlitzSlots`（未开架只给 `shop:open`） | 各分类容器原生子节点的 `Hitbox` 子节点中心 |
| rest | `RestSiteSynchronizer._restSites[local].options` | `NRestSiteRoom._choicesContainer` 原生子节点 |
| treasure | `NTreasureRoom` 阶段字段 + `TreasureRoomRelicSynchronizer.CurrentRelics` | `_chestButton` / `_holdersInUse` / `_proceedButton` |

注意：休息处的 `enabled` 取自 `NRestSiteButton._isUnclickable`（`IsEnabled` 是计算属性无背衬字段），
该屏读取含一次堆枚举（几百 ms）；其余三屏不扫描。

### 选卡屏 card_select（P4）

`screen=card_select` 时 `/api/run` 附带 `cardSelect`（结构见 `docs/bridge-state-api.md §17`）。
**刻意不读屏**：候选牌 = `NCardGrid._cards`（`List<CardModel>`，顺序即显示序）、
已选 = `NDeckCardSelectScreen._selectedCards`（`HashSet<CardModel>`）、
约束 = `_prefs`（`CardSelectorPrefs` 内联 struct 的 Min/Max/Cancelable）。

点击坐标不遍历卡牌节点，按 `NCardGrid.UpdateGridPositions` 公式算：
`cardSize = 300×422 × smallScale(0.8)`、`CardPadding=40`、`columns=(scrollW+40)/(cardW+40)`；
可视区取 `NCardGrid` 自身矩形，不可见时 `direction=above|below` → `act` 内部滚轮滚动后重读。
选满 `maxSelect` 时 `NDeck*` 家族自动进预览层（`previewActive=true`），确认点预览确认按钮、
取消点预览取消按钮（升级/附魔屏是 `_single|_multiPreview{Confirm,Cancel}Button`，此时 `%Close` 被禁用）。

整组选牌屏（`NChooseABundleSelectionScreen`，Neow 卷轴箱）：`cardSelect.bundles` 给每组卡的 id 列表与中心，
`card_select:<i>` 选组、`card_select:confirm` 确认；组坐标优先取 `_bundleRow` 的原生子节点。

### 药水 potion（P4）

`/api/run` 常驻 `potionSlots`（槽位 id + 坐标；popup 打开时附带 Use/Discard 按钮坐标）。
动作 `potion:use:<slot>` / `potion:discard:<slot>`：点槽位 → 等 popup → 点按钮 → 轮询药水数减少。
需要瞄准的药水（`AnyEnemy`/`TargetedNoCreature`/可投掷友方）会自动进入瞄准并点目标：
`{"id":"potion:use:0","target":"0"}` 指定敌人槽位（也接受 `enemy:<uid>`，桥内解析成槽位），
缺省取第一个有坐标的存活敌人；`run.targeting` 暴露瞄准态，observe 的 `targets[].data.slot` 与槽位同源。

### 三选一遗物 / 终局（P4）

- `screen=relic_select`：`relicSelect.relics[]`（`_relics` + `_relicRow` 子节点坐标）、`skipScreen`；
  动作为 `relic:<i>` / `relic:skip`。
- `screen=game_over`：`gameOver` 给 `%ContinueButton`/`%ViewRunButton`/`%MainMenuButton` 坐标，结局看 `end.win`；
  动作为 `game_over:continue|view_run|main_menu`。

### 决策层（决策代码只碰语义）

```
GET  /api/map                          整张地图有向图（nodes/edges/current/reachable/flags，节点带屏幕坐标）
GET  /api/observe                      phase + options(id) + waiting，不含坐标
POST /api/act                          {"id":"map:0,2"} / {"id":"reward:gold:0"} / {"id":"skip"} / {"id":"card:1"}
                                       {"id":"event:0"} / {"id":"shop:open"} / {"id":"shop:2"} / {"id":"shop:leave"}
                                       {"id":"rest:HEAL"} / {"id":"rest:skip"}
                                       {"id":"treasure:open"} / {"id":"treasure:relic:0"}
                                       {"id":"treasure:skip"} / {"id":"treasure:proceed"}
                                       {"id":"card_select:3"} / {"id":"card_select:confirm"} / {"id":"card_select:cancel"} / {"id":"card_select:skip"}
                                       {"id":"potion:use:0"} / {"id":"potion:discard:1"}
                                       {"id":"relic:0"} / {"id":"relic:skip"}
                                       {"id":"game_over:continue"} / {"id":"game_over:main_menu"}
                                       {"id":"play":<cardUid>,"target":"enemy:<uid>"} / {"id":"endturn"}
GET  /api/card-text?id=BASH             按需查卡牌中文名/描述（离线读 PCK，进程内缓存表）
GET  /api/card-text?uid=<cardUid>       从手牌实例读 Damage/Block 等变量后替换，得到当前生效文本
GET  /api/text?key=<locKey>&table=all   按 loc key 查任意表文本（cards/relics/potions/powers/events/characters/card_reward_ui）
```

```jsonc
// observe
{ "phase": "reward_choice", "waiting": false, "supported": true,
  "options": [ { "id": "reward:gold:0", "kind": "reward", "data": { "gold": 18 } } ],
  "also":    [ { "id": "skip" } ],
  "player":  { "hp": 68, "gold": 117, "deck": [...] }, "run": { "actFloor": 2 } }
```

决策循环就一行：`o = observe(); act(o.options[best].id)`。
`waiting:true`（过渡/敌回合/combat_post）唯一正确反应是隔 `retryAfterMs` 再读。
相位表与 id 规则见 `docs/bridge-state-api.md §8/§9`。

## 出牌释放的真实机制（反编译 + 活体验证）

游戏按「最近输入设备」切换两种出牌 UI：

| 模式 | 触发 | AnyEnemy 牌 | Self/None/AllEnemies 牌 |
| --- | --- | --- | --- |
| 鼠标（NMouseCardPlay） | 动过鼠标 | 点敌人 | **鼠标移到出牌区（虚拟 Y<910）按左键** |
| 键盘（NControllerCardPlay） | 只用键盘 | 方向键+Space | Space 确认 |

`Down`（mega_release_card）在鼠标模式下**无效**。批量出牌统一先动鼠标强制鼠标模式，
无目标牌把鼠标移到画面中上安全点再点一下。清理悬停选牌用**右键**（鼠标模式的取消），
不用 Escape——无选牌时 Escape 会打开暂停菜单吞掉后续输入（实测踩过）。

## 特殊机制怎么处理（不预测、只重读）

| 机制 | 游戏侧事实 | 桥的处理 |
| --- | --- | --- |
| 抽牌/弃牌 | 手牌 List 增删，序号漂移 | 每步重读，uid/id 优先解析 |
| 变形 | 整个 CardModel 对象替换 | 旧 uid 消失记 `gone` |
| 临时减费 | `_localModifiers` 列表 | 重放修正算 currentCost |
| 升级 | `_baseValue`/`_base` 改变 | 直接读当前值 |
| Shrink/力量/易伤 | hook 现算，预览写 `_previewValue` | damage 读预览值；实战验证易伤 6→9 |
| 消耗/虚无/保留 | 关键词集合 | 读 `_keywords`±外部增删 |
| X 费卡 | 花费=当前能量 | currentCost=energy |

## 架构与文档

```
GameBridge/
  GameBridge.csproj        可执行工程（net10.0-windows，唯一 csproj）
  src/Program.cs           CLI 命令分发（serve/run/observe/act/seq/state/enemies/...）
  src/Contracts/           对外契约（改字段要同步 docs/bridge-state-api.md 与断言）
    RunSnapshot.cs         全流程快照契约 + IRunStateReader
    ScreenPayloads.cs      各屏负载契约（Event/Shop/Rest/Treasure/CardSelect/Potion/RelicSelect/GameOver）
    CombatSnapshot.cs      战斗快照契约记录 + IStateReader
    MapSnapshot.cs         地图有向图契约
    ActionOutcome.cs       动作结果契约（ok/status/reason + 调试坐标）
  src/Reading/             ClrMD 只读读取
    ClrmdStateReader.cs    ClrMD 只读快照（懒附加/重附加、字段缓存、撕裂重读）
    ClrmdStateReader.Run.cs      /api/run：D1~D10 屏幕判别 + run 元信息/玩家/房间/奖励/选卡/局终负载
    ClrmdStateReader.Screens.cs  事件/商店/休息/宝箱四屏读取（P3）
    ClrmdStateReader.Map.cs      /api/map：整张有向图
    ClrmdStateReader.Loc.cs      活体语言码 + 卡牌实例动态变量（供 /api/card-text）
    ClrReadHelper.cs       底层读取助手（List/Dictionary/decimal/Nullable…）
    CardCatalog.cs         726 张卡属性目录（v0.114.0 反编译生成）
  src/Loc/                 本地化文本（离线 PCK，按需查 + 进程内缓存）
    PckArchive.cs          Godot 4 PCK v3 只读目录解析与单文件提取
    LocStore.cs            语言表懒加载缓存（当前语言 → eng 回退）+ 卡牌文本组装 + 跨表 key 查询
    LocFormat.cs           SmartFormat 子集（diff/show/energyIcons/starIcons）+ BBCode 剥除
    CardTextService.cs     /api/card-text 与 CLI cardtext 的查询编排
    LocTextService.cs      /api/text：按 loc key 跨表查任意文本
  src/Actions/             决策视图与各屏动作
    ObserveView.cs         /api/observe：快照 → 决策视图（phase + 语义 option id，剥掉坐标）
    DecisionActions.cs     /api/act：语义 id → 执行层（校验相位/选项后调对应 Actions）
    ScreenActions.cs       各屏语义动作（事件/商店/休息/宝箱/选卡/药水/遗物/终局；重读定位+重读验证）
    RunActions.cs          奖励屏选/跳过、选卡屏选卡（重读定位+重读验证）
    MapActions.cs          地图选点（节点可走才点，点后轮询校验，不盲点）
    GameActions.cs         游戏操作 → 具体输入（键位来自游戏 settings.save）
    SequencePlayer.cs      批量出牌（每步重读+验证）+ 生产执行适配器
  src/Native/              原生互操作（Win32 / Godot 节点坐标）
    Native.cs              user32/gdi32 P/Invoke 声明
    NativePositions.cs     Godot 4.5.1 原生坐标（parent 链累加 + CenterPos/Hitbox）
    NativeUi.cs            托管节点→NativePtr→矩形中心（Hitbox 后代兜底）
    GameWindow.cs          窗口查找/客户区/AttachThreadInput 切前台
    ScreenCapture.cs       客户区截屏（D3D12 窗口同样有效）
    InputSender.cs         输入门面：SendInput + EnsureForeground 安全阀 + 日志
  src/Server/              HTTP 与日志
    BridgeServer.cs        手写 HTTP/1.1（127.0.0.1，免 URL ACL）
    BridgeLog.cs           全链路日志（cli/http/act/seq/input）
  scripts/demo.ps1         最小 HTTP 客户端示例
  docs/                    技术报告与接口契约
```

- **源码结构：根目录只留工程文件与文档，源码全在 `src/`**（Contracts 契约 / Reading 读取 / Actions 动作 / Native 原生互操作 / Server HTTP 与日志）
- 对象图地图：[docs/state-map.md](docs/state-map.md)（字段名全部 IL 核实）
- ClrMD 附加验证：[docs/clrmd-poc.md](docs/clrmd-poc.md)
- 原生坐标标定：[docs/native-coords.md](docs/native-coords.md)（Godot 4.5.1 偏移表 + 验证截图）
- 卡牌目录报告：[docs/card-catalog.md](docs/card-catalog.md)
- API 契约：[docs/bridge-state-api.md](docs/bridge-state-api.md)
- 阶段与待办：[docs/handoff-fullrun-api.md](docs/handoff-fullrun-api.md)
- **二次开发指南：[agent.md](agent.md)**（架构、代码地图、新增一屏步骤、已知坑）
- 测试：`tools/SeqTest`（297 断言）、`tools/StateTest`、`tools/NativeProbe`、`tools/CardCatalogCheck`

## 运行日志

所有操作落 `gamebridge.log`（默认与 dll 同目录；可用环境变量 `GAMEBRIDGE_LOG` 改路径）：

| 前缀 | 内容 |
|---|---|
| `[cli]` | 每条 CLI 命令与参数 |
| `[http]` | 每个 HTTP 请求：method/path/body（截断）/状态码/耗时 |
| `[act]` | 每个语义动作：id/target → ok/status/屏幕迁移/点击坐标/原因 |
| `[seq]` | 批量出牌每一步：status/卡/uid/能量变化/原因 |
| `[input]` | 每次真实输入：键(vk/按住时长)、点击(客户区+屏幕坐标)、移动 |

CLI 非 `serve` 命令只写文件、不回显，保证 stdout 只有结果 JSON。

**结束回合纪律**：`endturn` 只在 `playerTurn=true` 时按 E；成功判定必须是“回到玩家回合且
`RoundNumber` 前进”。旧实现只比较 `PlayerTurn` 前后不同，会把“怪物回合结束→玩家回合开始”
误判成结束回合成功（怪物回合当自己回合），并可能整回合空过。

## 已知限制

1. **输入要求游戏在前台**：只有 `SendInput` 一条通道，每次发送前都会尝试切前台；切不过来就拒绝该动作并报错，
   绝不乱按键。因此自动化期间不能同时用电脑操作别的窗口（光标会被移动、前台会被抢）。
2. **截屏是桌面抓图**：被遮挡时截到遮挡物（状态读取不受影响，走内存）。
3. **原生偏移绑定 Godot 4.5.1**：游戏更新引擎后需重新标定（`tools/NativeProbe` 可复现）。
4. **全局费用 hook 已重放**：currentCost = `_base`→`_localModifiers`→`Hook.ModifyEnergyCostInCombat`（12 个真实 override），
   读不到必需状态时 `costVerified=false` 且 `playable=false`；damage 仍是最近预览值而非结算值（实战误差极小）。
5. **意图伤害读闭包基础值**：动态委托的怪读不到数值时给 0（类型仍准确）。
6. **快照里的卡牌名仍是 id**：高频快照不背本地化文本；中文名/描述按需查 `GET /api/card-text`（离线读 PCK，
   变量按实例替换，`docs/bridge-state-api.md` §23）。遗物/药水/能力/事件选项的文本尚未接（TODO T13 剩余部分）。
7. 多人局里读的是**本地玩家**视角（LocalContext.NetId 匹配）。
8. **只读视图未输出内容**：`deck_view` / `card_pile` / `simple_cards_view` 只判别，不给牌列表（TODO T5）。
9. **两屏待活体验证**：`relic_select`、`game_over` 已实现并单测，但当前局还没遇到真屏（TODO T2/T3）。
10. **个别读取偏慢**：事件 custom 布局退化为全堆扫描 `NEventOptionButton`；休息屏可点性需枚举
    `NRestSiteButton`（几百 ms）。不要放进高频轮询。
11. **P5 未做**：跨屏连续动作（奖励屏一口气打到下一场战斗）尚未整体冒烟（TODO T1）。
12. **实战反馈待实机复验**：幕末 boss 点点击（已改用"矩形∩虚拟屏"中心 + 节点原点兜底）、
    单人开局角色选择屏读取（后缀类型扫描兜底 + `characterManagedHandles`/`characterButtonHandles` 诊断拆分 +
    托管实例不可达时按 `ModelDb.AllCharacters` 顺序补真实 id + 读不到也给 `char:confirm`）、
    多人宝箱/地图投票的 `waiting_other_players` 语义、卡牌奖励替代选项（`skip` / `card_alt:<i>` + 本地化文案）。
    代码与单测已就绪，活体验证见 `docs/agent-fix-requests.md`。

## 下一步

见 [docs/handoff-fullrun-api.md](docs/handoff-fullrun-api.md) 的「待办 TODO（T1–T9）」：P5 全流程冒烟、
`relic_select`/`game_over` 活体验证、指向药水端到端复验、只读视图、`accept-rewards`（OPT-3）、稳定性回归。
二次开发从 [agent.md](agent.md) 开始。
