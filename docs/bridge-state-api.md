# GameBridge 状态读取与批量出牌 API 契约（v2 设计）

目标：去掉对模型视觉的依赖。桥进程用 ClrMD **只读**附加游戏托管堆，直接读出战斗状态；
出牌仍走已验证的输入链路（数字键选牌 → 点敌人 / Down）。游戏进程零注入、零修改，联机校验不受影响。

技术前提（由 clrmd-poc / scout 两个侦察任务确认）：
- ClrMD 4.x 活体附加 .NET 9 自包含进程可行，DAC 用游戏自带 mscordaccore.dll。
- 对象图访问路径见 `state-map.md`（scout 产出）。

## 0. 接口速查

**端点**

| 端点 | 用途 | 层 |
| --- | --- | --- |
| `GET /api/state` | 全量战斗快照（含敌人坐标/意图/牌堆计数） | 执行/调试 |
| `GET /api/piles` | 三个牌堆的逐张内容（仅战斗内） | 执行/调试 |
| `GET /api/enemies` | 敌人定位便捷子集 | 执行/调试 |
| `GET /api/run` | 全流程快照（按屏附带专用 payload） | 执行/调试 |
| `GET /api/map` | 整层有向图 | 执行/调试 |
| `GET /api/observe` | **决策视图**：phase + 语义 option id，无坐标 | 决策 |
| `POST /api/act` | **语义动作** `{"id":...}` | 决策 |
| `POST /api/action/play-sequence` | 批量顺序出牌 | 执行 |
| `POST /api/action/*` | 旧版单步动作（pick-reward / skip-rewards / ...） | 执行 |
| `GET /api/card-text` | 按需查卡牌 title/description（含变量替换） | 辅助 |
| `GET /api/text` | 按需按 loc key 查任意表文本（遗物/药水/能力/事件/角色/奖励按钮/卡牌） | 辅助 |

**屏 → 契约**

| `screen` | `/api/run` 负载 | `observe.phase` | 动作 id |
| --- | --- | --- | --- |
| `combat` | `combat` | `combat` | `play:<uid>` / `endturn` / `potion:use:<slot> [target]` / `potion:discard:<slot>` |
| `combat`（选择态） | `handSelect` | `hand_select` | `select:<uid>` / `select:slot:<N>` / `select:confirm` / `select:cancel` |
| `map` | `map` | `map_choice` | `map:<col>,<row>` |
| `rewards` | `rewards` | `reward_choice` | `reward:<type>:<i>` / `skip` |
| `card_reward` | `cardReward` | `card_choice` | `card:<i>` / `card_alt:<i>` / `skip` |
| `card_select` | `cardSelect`（网格 / bundles） | `card_choice` | `card_select:<i>` / `confirm` / `cancel` / `skip` |
| `relic_select` | `relicSelect` | `relic_choice` | `relic:<i>` / `relic:skip` |
| `event` / `event_combat` | `event` | `event_choice` | `event:<i>`（FakeMerchant 另有 `shop:open` / `shop:<i>`） |
| `shop` | `shop` | `shop` | `shop:open` / `shop:<i>` / `shop:leave` |
| `rest` | `rest` | `rest` | `rest:<OptionId>` / `rest:skip` |
| `treasure` | `treasure` | `treasure` | `treasure:open` / `relic:<i>`→`treasure:relic:<i>` / `treasure:skip` / `treasure:proceed` |
| `game_over` | `gameOver` + `end` | `game_over` | `game_over:continue` / `view_run` / `main_menu` |
| 其余（deck_view / card_pile / 菜单） | — | `waiting` / `menu` | 仅识别 |

**通用字段**：`run.potionSlots`（顶栏药水槽，常驻）、`run.targeting`（是否在瞄准态）、`run.end`（局终信息）。

## 1. GET /api/state — 全量战斗快照

```json
{
  "ok": true,
  "attached": true,
  "inCombat": true,
  "turn": 3,
  "playerTurn": true,
  "player": { "hp": 79, "maxHp": 80, "block": 0, "energy": 2, "maxEnergy": 3,
              "powers": [ { "id": "shrink", "amount": 2 } ] },
  "allies": [                    // 多人局队友（不含本地玩家与宠物）；单人/非战斗为 []，字段始终存在
    { "netId": 1002, "combatId": 2, "character": "IRONCLAD", "hp": 42, "maxHp": 75,
      "block": 6, "alive": true, "powers": [ { "id": "strength", "amount": 2 } ] }
  ],
  "hand": [
    {
      "slot": 0,                  // 当前手牌序号 = 数字键 1..9,0 的映射（slot0→键1）
      "uid": 140234567890,        // 托管对象地址，作为跨回合/跨抽牌的稳定实例 id
      "id": "STRIKE_IRONCLAD",    // 卡牌模型 id（ModelId.Entry）
      "name": "STRIKE_IRONCLAD",  // 暂等于 id；中文名/描述走 GET /api/card-text（§23）
      "cost": 1,                  // 基础费用
      "currentCost": 1,           // 当前生效费用（本地修正 + 全局费用 hook；读不全时见 costVerified）
      "costVerified": true,       // false=费用没能完整重放（如 _energyCost 缺失/Tangled 阈值读不到），此时勿信 currentCost
      "target": "enemy",          // enemy | none | all（是否需要指定目标）
      "damage": 6,                // 当前生效伤害（含 Shrink 等修正），无则 0
      "block": 0,
      "upgraded": false,
      "keywords": ["exhaust"],    // 消耗/虚无/保留等
      "playable": true,           // costVerified && currentCost<=energy && 无禁止打出 && phase==3
      "playableReason": null      // unplayable_keyword | cost_unverified | not_enough_energy | turn_phase
    }
  ],
  "enemies": [
    {
      "slot": 0,
      "uid": 140234560000,
      "id": "shrinker_beetle",
      "name": "缩小甲虫",
      "hp": 20, "maxHp": 40, "block": 0, "alive": true,
      "intent": { "type": "attack", "value": 7, "hits": 1 },
      "powers": [ { "id": "doom", "amount": 8 } ],
      "screen": { "x": 1040, "y": 450 },  // 客户区坐标，可直接用于点击
      "screenSource": "centerpos",        // centerpos|hitbox|origin|native|null（bounds 只进诊断）
      "nodeMapped": true,                 // false=NCreature 节点没找到（坐标必为 null）
      "positionError": null               // creature_node_missing|position_outside_client|no_anchor…
    }
  ],
  "piles": { "draw": 2, "discard": 5, "exhaust": 0 },
  "targeting": false,            // 是否在瞄准态（指向牌/药水等待目标）
  "targetingKnown": true         // false=瞄准态读取链断，勿用 targeting 判断
}
```

- 不在战斗时 `inCombat:false`，hand/enemies/allies 为空数组，其余字段尽力而为。
- `allies` 是**队友**（多人局 `_allies` 中排除本地 Creature 与宠物）：顺序 = `_allies` 顺序，
  死亡队友仍保留（`alive:false`，与 enemies 一致）；`playerCount` 语义不变（仍是 `_allies` 数量）。
- `intent.value` / `intent.hits` 为 **null 表示未知**（伤害/次数来自动态委托闭包，读不到时不再给 0/1）。
- `screen` 坐标来源优先级（2026-11-29 修正）：`NCreature.<Visuals>` → `<VfxSpawnPosition>`（%CenterPos，身体中心）
  → 子树 Hitbox 中心 → NCreature 原点；老算法 `TryGetCenter` 仅作最后兜底。
  NCreature→屏幕的变换优先用 NCreature 自身缓存的 `global_transform`（渲染真值，含容器 pivot/相机缩放；
  4 怪战斗的 parent 链累加会整体偏左上 ~150/90 虚拟像素），读不到才退回链累加。
  **`%Bounds` 不参与点击**：它是布局包围盒（NCombatRoom 按 Size 排敌人），中心与身体中心可差上百像素，
  只在 `diagnose` 里作为候选输出。
  来源写进 `screenSource`；解不出时 `screen=null` + `positionError`，禁止瞎猜坐标。
  排查用 `GET /api/diagnose`（或 CLI `diagnose`）：输出每个敌人的 node/native、visuals/bounds/centerpos 指针、
  `frame=cached|chain` 与 global/chain 对比、各候选锚点坐标（centerpos/hitbox/bounds/origin）与失败原因。
- 读取失败（附加断开、字段缺失）时 `ok:false` + `error`，不要返回半真半假的数据。
- 一致性：快照内手牌数与容器计数不符时重读一次；仍不符则报错。

## 2. GET /api/enemies — 敌人定位（便捷子集）

返回 `{ ok, enemies:[...] }`，结构同 state.enemies。给「只想点敌人」的调用方用。

## 2.1 GET /api/piles — 牌堆完整内容

`state.piles` 只有计数；本接口给三个牌堆里**具体有哪些牌**（LLM/策略层做抽牌概率、弃牌回收判断用）。

```json
{
  "ok": true,
  "error": null,
  "draw":    [ { "id": "STRIKE_IRONCLAD", "upgraded": false, "cost": 1, "type": "attack" } ],
  "discard": [ { "id": "DEFEND_IRONCLAD", "upgraded": true,  "cost": 1, "type": "skill" } ],
  "exhaust": []
}
```

- 仅战斗中可用；不在战斗时 `ok:false, error:"not in combat: ..."`。
- 顺序为牌堆内部顺序（抽牌堆第 0 项 = 下一张会抽到的牌）。
- 不进高频快照：`/api/state`、`/api/run` 不含逐张内容，避免每次轮询多读几十张卡。

## 3. POST /api/action/play-sequence — 批量顺序出牌

请求：
```json
{
  "steps": [
    { "card": "strike", "target": 0 },
    { "uid": 140234567890, "target": "lowest-hp" },
    { "slot": 2, "target": "none" },
    { "endTurn": true }
  ],
  "stepDelayMs": 450,
  "stopOnFail": true,
  "dryRun": false
}
```

步骤解析规则（每步**执行前重新读 /api/state 同一份快照逻辑**）：
1. 选卡优先级：`uid`（实例地址精确匹配）> `card`（id 匹配手牌中第一张）> `slot`（当前序号）。
   抽牌/弃牌/变形会移动序号，所以禁止调用方缓存 slot 跨步使用；桥内部每步重解析。
2. 目标解析：`target` 为整数=敌人 slot；`"lowest-hp"`/`"highest-hp"`/`"first"` 按当前快照选；
   `"none"` 或卡牌 target==none → 选牌后按 Down。
3. 可行性检查：`playable==false`（费用不够等）→ 该步记 `skipped:原因`，stopOnFail=true 时中止。
4. 执行：数字键选牌 → 有目标点敌人 `screen` 坐标 / 无目标按 Down → 等 stepDelayMs。
5. 验证：重读快照，确认该 uid 已离开手牌（或能量减少/敌人掉血）。验证失败记 `failed`，
   先按一次 Escape 清理可能的悬停选牌状态，再按 stopOnFail 决定中止或继续。
6. `endTurn:true` 步：按 E，等待回合切换（快照 playerTurn 变化或超时 3s）。

响应：
```json
{ "ok": true,
  "results": [ { "step": 0, "status": "played", "uid": ..., "card": "strike",
                 "energyBefore": 3, "energyAfter": 2 } ],
  "finalState": { ...同 /api/state... } }
```

特殊机制的处理原则：**不预测、只重读**。Shrink 改伤害、临时改费、回合中变形/抽牌，
全部通过每步重读快照自然消化；uid 消失（被变形/消耗）时该步报 `gone`，不盲打。

## 4. CLI 对应

```
GameBridge state                 # GET /api/state
GameBridge enemies               # GET /api/enemies
GameBridge seq <json文件|内联json>  # POST play-sequence
GameBridge run                   # GET /api/run
GameBridge pick-reward <index>   # POST /api/action/pick-reward
GameBridge skip-rewards          # POST /api/action/skip-rewards
GameBridge pick-card-reward <i>  # POST /api/action/pick-card-reward
```

## 5. 实现约束

- StateReader 独立成 `StateReader.cs`：附加一次、缓存 ClrType/字段句柄；游戏重启后按 pid 重附加。
- 只读：不调用任何写入/注入 API；ClrMD 附加用 suspend:false（或瞬时挂起 <100ms）。
- 读堆走静态字段路径（快），不要全堆扫描；全堆扫描只用于 PoC/兜底找根。
- 所有新端点在 BridgeServer.Dispatch 里注册，错误统一 `{ok:false,error}`。
- 输入安全阀沿用 InputSender：切不到前台就拒绝发送。

## 6. GET /api/run — 全流程快照（P1 已落地）

超集：顶层 `screen` 判别 + run 元信息 + 各屏负载；战斗屏时 `combat` 字段等同 `/api/state`。
判别树照抄 `p0-screen-machine.md §9.3`（modal → capstone → map → overlay 栈顶 → 房间节点）。

```jsonc
{
  "ok": true, "error": null, "attached": true,
  "screen": "map",                    // §9.4 枚举
  "screenDetail": null,               // 栈顶/房间节点运行时类型名等细化信息
  "rootType": "NRun",                 // NRun | NMainMenu | NLogoAnimation | ""
  "flags": {
    "transition": false,              // rm.IsChangingRooms（换房过渡权威标志）
    "roomMismatch": false,            // _currentRooms 空 或 房间模型/节点类型不对应
    "combatMismatch": false,          // 单向异常：CombatManager 在打但无战斗场景
    "rewardsComplete": false,         // NRewardsScreen.IsComplete
    "mapTraveling": false, "combatPaused": false, "runPaused": false,
    "gameOverModel": false            // 模型侧全员死亡（胜利假结局也为 true）
  },
  "run": { "seed": "642NHMBPKMXT", "gameMode": 1, "gameModeName": "standard",
           "ascension": 0, "actIndex": 0, "actFloor": 2, "totalFloor": 2,
           "actId": "OVERGROWTH", "netMode": "singleplayer",
           "playerCount": 1, "localNetId": 1 },
  "player": { "netId": 1, "character": "IRONCLAD", "hp": 68, "maxHp": 80, "block": 0,
              "gold": 117, "maxPotionSlots": 3,
              "relics": [ { "id": "BURNING_BLOOD", "stack": 1, "status": 0 } ],
              "potions": [ { "slot": 0, "id": "FIRE_POTION", "queued": false } ],
              "deckCount": 11, "deck": [ { "id": "STRIKE_IRONCLAD", "upgraded": false } ] },
  "room": { "modelType": "CombatRoom", "nodeType": "NCombatRoom", "id": 0, "modelId": "" },
  "ui": { "proceed": { "x": 1217, "y": 579 } },     // 当前屏可点锚点（奖励屏 proceed）
  "rewards": null,
  "cardReward": null,
  "combat": null,                                   // screen=combat/combat_post/event_combat 时同 /api/state
  "menu": null,                                     // screen=menu* 时给出（层/按钮/角色，见 §22）
  "end": { "hasRunEnded": false, "isAbandoned": false, "winTime": 0, "win": null }
}
```

主菜单族（`rootType:"NMainMenu"`）的 `screen` 取值：`menu`（主菜单本体）/
`menu.submenu`（子菜单，`screenDetail` 给栈顶类型）/`menu.character_select`（角色选择）/
`menu.patch_notes`（补丁说明覆盖）/`menu.modal`（确认弹窗覆盖），负载见 §22。
`menu.unknown` 表示子菜单栈读不到（此时**不会**假装在主菜单本体，不给任何按钮）。

奖励屏（`screen:"rewards"`）负载：

```jsonc
"rewards": {
  "setId": 3, "disallowSkipping": false, "roomType": "CombatRoom",
  "buttonsLeft": 2,                                  // NRewardsScreen._rewardButtons 剩余数
  "proceedScreen": { "x": 1217, "y": 579 },
  "items": [
    { "index": 0, "type": "gold", "taken": false, "clickable": true,
      "screen": { "x": 680, "y": 439 }, "gold": 18 },
    { "index": 1, "type": "card", "taken": false, "clickable": true,
      "screen": { "x": 680, "y": 528 }, "canSkip": true, "canReroll": false,
      "cards": [ { "id": "BLUDGEON", "upgraded": false }, { "id": "TREMBLE", "upgraded": false } ] }
  ]
}
```

选卡屏（`screen:"card_reward"`）：`cardReward.options[]` 带 `screen`（卡 holder 的 Hitbox 中心）。
非卡牌选项（跳过/重掷/献祭…）在 `cardReward.alternatives[]`：`index` + 游戏 `optionId` + `screen`
（`_rewardAlternativesContainer` 第 index 个子节点的客户区中心；读不到为 `null`）。`alternativeCount = alternatives.length`（旧字段保留）。

实现要点（活体验证得出，别改回按序号对齐）：

- **奖励项与按钮按对象地址对齐**：`NRewardsScreen._rewardButtons[i]` 的 `<Reward>k__BackingField`（linked 用 `<LinkedRewardSet>`）
  与 `set.<Rewards>` 里的对象地址精确匹配。领取后按钮被移除、模型项仍留着（`<SuccessfullySelected>=true`），
  按序号对齐会在第一次领取后错位。
- **奖励全领完时栈已空**（set 已 pop），但屏幕仍是 `rewards` 等 proceed →
  proceed 坐标取 `NRewardsScreen._proceedButton`（顶层 `ui.proceed`），不要依赖 `rewards` 负载非空。
- **零尺寸锚点**：`NCardRewardSelectionScreen._cardRow`、`NGridCardHolder` 自身 size=0×0，
  可点矩形在 `Hitbox` 后代（卡 300×422）。`NativeUi.TryClickPoint` 顺序：自身矩形 → Hitbox 后代 → 最大可见后代。
- `netMode` 按 NetService 运行时类型短名映射：`NetSingleplayerGameService` / `NetHostGameService` /
  `NetClientGameService` / `NetReplayGameService`（不是 `NetSingleplayer`）。
- `combatMismatch` 是**单向**异常检测（在打但没有战斗场景）；NCombatRoom 里战斗已结束 = combat_post，属正常。

## 7. POST /api/action/* — 奖励屏语义动作（P1 已落地）

| 端点 | 请求 | 行为 |
|---|---|---|
| `/api/action/pick-reward` | `{"index":0}` | 点 `rewards.items[index].screen`；重读验证 `taken`/项数/屏幕变化 |
| `/api/action/skip-rewards` | 无 | 点 `ui.proceed`（非终局=Skip；已领完也用它退出）；验证屏幕变化 |
| `/api/action/pick-card-reward` | `{"index":1}` | 点 `cardReward.options[index].screen`；验证屏幕/状态变化 |

响应统一：`{ "ok": bool, "status": "selected|skipped|unverified", "screenBefore", "screenAfter", "reason" }`。
执行前重读定位、执行后轮询重读 ≤2.5s，验证不到就 `ok:false + unverified`，不重试乱点。

---

# 决策层（P1 收尾补的语义层）

目的：**决策代码只做选择，不关心游戏页面**。坐标、按钮、滚动、动画时序全部留在执行层。
`/api/run` 仍是“地面真值/调试视图”（带坐标），`/api/observe` + `/api/act` 是决策视图。

## 8. GET /api/observe — 决策视图

同一份快照（零额外读取）翻译而成，不含坐标、按钮、`NXxx` 类型名、UI 时序。

```jsonc
{
  "ok": true,
  "phase": "reward_choice",   // 见下表
  "interactive": true,        // ★ 现在能不能操作（唯一判据，见下）
  "waiting": false,           // true = 动画/过渡/不是我的回合，唯一正确反应是等 retryAfterMs 再读
  "waitingReason": null,
  "retryAfterMs": null,
  "supported": true,          // false = 只识别、动作未实现（P2~P4）
  "note": null,
  "options": [
    { "id": "reward:gold:0", "kind": "reward", "label": "gold", "enabled": true, "data": { "type": "gold", "gold": 18 } },
    { "id": "reward:card:1", "kind": "reward", "label": "card", "enabled": true,
      "data": { "type": "card", "cards": ["BLUDGEON", "TREMBLE"] } }
  ],
  "also":    [ { "id": "skip", "kind": "skip", "label": "skipOrProceed" } ],
  "targets": [],
  "allies": [],               // 多人队友（单人/非战斗为 []）；任何 phase 都稳定存在（含 waiting）
  "player": { "character": "IRONCLAD", "hp": 68, "maxHp": 80, "gold": 117,
              "relics": [ { "id": "BURNING_BLOOD", "stack": 1 } ], "potions": [],
              "deckCount": 11, "deck": [ { "id": "STRIKE_IRONCLAD", "upgraded": false } ] },
  "run": { "seed": "642NHMBPKMXT", "actIndex": 0, "actFloor": 2, "netMode": "singleplayer" },
  "stateVersion": "0x8f3a1c0d5e7b9a2",   // ★ 字符串；act 时原样带回，世界变了直接 stale_choice（§9.4）
  "stateVersionNumber": -3831471501453552756,  // 过渡期冗余，下一轮删
  "code": null,               // 失败码（§9.5）；ok=true 时为 null
  "screen": "rewards"         // 调试用，决策层忽略
}
```

**`interactive` 契约（L1）**：这是"此刻能不能操作"的**唯一判据**，调用方不需要自己推断动画、抽牌、敌回合。

- `true`：`options` / `also` 里的动作可立即执行，执行后能看到可观测变化。
- `false`：游戏处于过渡态，**任何动作都不要发**，等 `retryAfterMs` 后重读。
- 判定规则：`ok && !waiting && supported && (options 或 also 里至少一个 enabled)`。
- fail-closed：判据读不到时（如主菜单层未知）一律 `interactive=false` 且不给选项，**绝不用默认值假装正常**。
- 特例：战斗内的判据是游戏自己的回合状态机 `combat.phase`（`PlayerTurnPhase`），只有 `phase=3`(Play) 才 `interactive=true`；
  `1`=Start（抽牌中）、`2`=AutoPrePlay、`4`=AutoPostPlay、`5`=End 一律 false，`waitingReason` 对应 `turn_start` / `auto_pre_play` 等。
- 实测（v0.114.0 单场小怪）：新回合 `phase=1` 时手牌**可能已经 5 张**，所以不要用「手牌非空」当就绪条件；
  `phase=1→3` 过渡约 1.4s，敌人回合约 4.8s。
- 旧版本 `endturn` 只等轮次递增就返回 `ended`，调用方拿到 ok=true 时其实还不能操作，这是「连续空过回合」的根因。

| phase | 含义 | 选项 id 形态 | 状态 |
|---|---|---|---|
| `combat` | 我的回合，可出牌 | `play:<uid>`（+ `targets: enemy:<uid>`）、`also: endturn` | ✅ |
| `reward_choice` | 奖励屏 | `reward:<type>:<index>`、`also: skip` | ✅ |
| `card_choice` | 选卡屏（`card_reward` 走 `card:<i>` + `card_alt:<i>`/`skip`；`card_select` 走 `card_select:*`） | `card:<i>` / `card_alt:<i>` / `skip` / `card_select:<i>`、`also: confirm/cancel/skip` | ✅ P1/P4 |
| `waiting` | 过渡/敌回合/combat_post/加载 | 无 | ✅ 再读即可 |
| `map_choice` | 地图 | `map:<col>,<row>` | ✅ |
| `event_choice` | 事件选项（对白态→`waiting:event_dialogue`） | `event:<index>` | ✅ P3 |
| `shop` | 商店货架 | `shop:open`（未开架）/ `shop:<index>`、`also: shop:leave` | ✅ P3 |
| `rest` | 休息处 | `rest:<OptionId>`、`also: rest:skip` | ✅ P3 |
| `treasure` | 宝箱/遗物选择 | `treasure:open` / `treasure:relic:<i>`、`also: treasure:skip｜proceed` | ✅ P3 |
| `relic_choice` | 独立三选一遗物 | `relic:<i>`、`also: relic:skip` | ✅ P4 |
| `game_over` | 局终（结局看 `run.end.win`） | `game_over:continue|view_run|main_menu` | ✅ P4 |
| `menu` | 主菜单族（主菜单/子菜单/补丁说明/确认弹窗），层看 `menu.layer` | `menu:<button>` | ✅ P5 |
| `character_select` | 角色选择屏（开局前的角色/难度） | `char:<index>`（`data.id`=真实角色 id、`label/data.name`=中文名；随机按钮 `random=true`）、`also: char:confirm｜char:back` | ✅ P5 |
| `unknown` | 异常 | 无 | 仅识别 |

`waiting` 优先级最高（`flags.transition` 为真时任何屏幕结论都不可信）。

**战斗相位附带的数值块**（`phase=="combat"` 时出现，无坐标）：

```jsonc
"combat": {
  "turn": 3, "energy": 2, "maxEnergy": 3,
  "piles": { "draw": 10, "discard": 4, "exhaust": 1 },
  "powers": [ { "id": "strength", "amount": 2 } ]
}
```

- `targets[].data` 另含 `slot/hp/maxHp/block/powers/intent/intentValue/intentHits/intentTotal`；
  `slot` 是敌人槽位（`potion:use:<slot>` 的 target 即取它）；`intentValue/intentHits/intentTotal` 为 **null 表示未知**，不要当 0 用。
- 顶层 `allies` 在 `combat` 与 `waiting`（`not_my_turn` / `waiting_other_players` / `player_dead`）下都输出，
  字段与 `/api/state` 的 `allies` 同源；单人局/非战斗为 `[]`（字段不省略）。
- 逐张牌堆内容不在 observe 里，用 `GET /api/piles`（只在需要算抽牌概率时调）。

## 9. POST /api/act — 语义动作

```
POST /api/act {"id":"reward:gold:0"}
POST /api/act {"id":"skip"}
POST /api/act {"id":"card:1"}
POST /api/act {"id":"play":<cardUid>, "target":"enemy:<uid>"}   // target 省略=first，或 "none"
POST /api/act {"id":"endturn"}
```

执行层负责：校验相位/选项仍然有效 → 定位（必要时滚动）→ 点击 → **验证该动作声明的转换** → 返回结果。
响应：`{ ok, error, status, reason, screenBefore, screenAfter, clickedAt, rewardsAfter, retryAfterMs, state }`。

### 9.1 status 语义（循环只需处理三种反应）

| status | 含义 | 是否发过输入 | 循环应该做什么 |
|---|---|---|---|
| `applied`（具体值如 `selected` / `played` / `clicked`） | 点击生效，且**声明的转换**被观测到 | 是 | 用响应里的 `state` 继续 |
| `applied_but_unverified` | 输入已发出，但超时没观测到声明转换 | 是 | **重读**，绝不盲目重点 |
| `not_ready` | 游戏过渡中 / 按钮未启用 / 动画未完成 | 否 | `wait(retryAfterMs)` 后重读，选择仍有效 |
| `stale_choice` | id 指向的实体消失，或世界已变（version 落后） | 否 | 丢弃该选择，重读后重选 |
| `failed` | 真错误（id 非法 / 参数错 / 附加断开） | 否 | 报错或重读 |

`applied` 那一行里的 `clicked` / `selected` / `played` / `confirmed` / `opened` 等**都是 `applied` 的具体动词**
（同一语义、只是更具体），循环只需判断 `ok=true`，不必枚举动词。

### 9.2 声明的转换（不再用"任何变化都算成功"）

每个动作都声明一个可观测的 postcondition（`src/Actions/ExpectedTransitions.cs`），点完只认它：

- `menu:singleplayer` → `menu.layer == singleplayer`（**不是**"菜单有任何变化"——那会把误点"每日挑战"判成成功）
- `menu:standard` → `screen == menu.character_select`
- `endturn` → `turn+1 且 phase==3`
- `play:<uid>` → uid 离开手牌 / 能量下降 / 敌人掉血 / 离开战斗
- `game_over:main_menu` → 真的回到 `menu*`
- 奖励/商店/休息/宝箱/选卡/地图同理，见文件内表

### 9.3 就绪与阻塞（不发输入就不算失败）

- 终局屏按钮在淡入动画期间是 `Disable()` 的：payload 带 `continueEnabled/viewRunEnabled/mainMenuEnabled`，
  未启用时 `act` 直接 `not_ready`，`observe` 也不把这些按钮列进选项。
- 主菜单层的默认值是 `unknown`（fail-closed）：读不到子菜单栈就**不给任何按钮**，绝不退化成"看起来在主菜单"。
- 可见性现状：Godot `Control.Visible` 在原生侧，托管字段读不到（`_isEnabled` 能读）。
  因此可见性一律用**游戏自己的逻辑**判定（如主菜单 `continue/abandon/singleplayer` 由 `HasRunSave` 决定、
  `dread` 与 `enabled` 同源），判不出来就不给该选项——**不靠猜**。原生 visible 位尚未标定，未标定前不做任何推断。

### 9.4 stateVersion（防"拿着旧选择乱点"）

`/api/observe` 返回 `stateVersion`（屏幕/房间/轮次/奖励集/菜单层/选中角色/手牌 slot+uid/敌人与队友 HP 的 FNV 摘要，截到 53 位，
保证在 JS 安全整数范围内）。它**不单调**，只做相等比较。

- **对外是字符串**（形如 `"0xbaa680afa8d7f"`）：53 位值用 JSON number 输出会被 JS 丢精度，回传后必然误判 stale。
- 过渡期同时给 `stateVersionNumber`（同值 number），下一轮移除；新代码请只用字符串。
- `act` 可带上它：`{"id":"...","version":"0xbaa680afa8d7f"}`（十进制也接受），版本不符直接 `stale_choice`
  并附最新 `state`，不点空一次；版本串解析不了 → `code:"bad_version"`。
- `act` 成功/未验证/过期时都会把最新决策视图放在 `state` 里，循环可以直接用它做下一轮，不必额外读。

校验点（防调用方拿过期 id 乱点）：
- `reward:<type>:<index>` 会核对当前项的类型与 `clickable`，不匹配直接 `stale_choice`；
- `play:<uid>` 会核对 uid 仍在手牌、目标敌人仍存活；
- 相位不符（如奖励屏发 `card:0`）直接 `stale_choice`，不猜。

### 9.5 失败码 `code`（程序分支用，`reason` 给人看）

`/api/act` 与 `/api/observe` 都带 `code`（成功时为 `null`）。当前字典：

| code | 适用 | 循环应该做什么 |
|---|---|---|
| `game_process_missing` | 找不到游戏进程/窗口（游戏没开或已退出） | 等待，不重试动作 |
| `window_focus_failed` | 窗口在后台且抢不到前台，输入被安全阀拒绝 | 等待（别的窗口占着前台） |
| `not_on_screen` | 当前不在该动作要求的屏（含 `hand_select` 已结束） | 重读，丢弃该选择 |
| `target_not_found` | target 敌人/卡牌/选项不存在、已死、无坐标 | 重读后重选 |
| `verify_failed` | 输入已发出但没观测到声明的转换（`applied_but_unverified`） | **重读**，绝不重点 |
| `selection_full` | 选择数量已达上限 | 改选 confirm 或取消 |
| `already_selected` | 这张牌已在已选集合里 | 丢弃该选择 |
| `bad_version` | 调用方给的 `version` 解析不了 | 用最新 `stateVersion` 重发 |
| `state_read_failed` | 已附加到进程但读取报错 | 重读；持续失败按附加断开处理 |
| `preview_confirm_unavailable` | 选卡预览态确认按钮读不到有效坐标 | 不要重点；上报/等下一帧，或 `card_select:cancel` |
| `preview_cancel_unavailable` | 选卡预览态取消按钮读不到有效坐标 | 不要重点；上报/等下一帧 |
| `card_unplayable` | 这张牌此刻打不出（`cost_unverified` / 费用不足 / 被费用 hook 禁打；选牌后未进入瞄准态） | 换牌或结束回合；不要重试同一张 |

未归类的失败 `code` 为 `null`，此时按 `status` 分支即可。

**回合纪律**：`play:*` / `endturn` 只在 `playerTurn=true` 时发输入；`endturn` 以
“轮次 `RoundNumber` 前进 **且进入 `Play` 阶段（`phase=3`）**”为成功标准（不是 `PlayerTurn` 翻转），
非玩家回合直接 `skipped` 并给原因，绝不会把握手当自己回合。
判据用游戏自己的 `PlayerTurnPhase` 状态机，不猜动画时长、也不看手牌张数（实测 `phase=1` 时手牌可能已满）。
超时（默认 10s，实测一场小怪约 6.2s）返回 `failed`，reason 区分“轮次没前进”与“没等到 Play 阶段”。
调用方也可先用 `/api/observe` 的 `interactive` 判据确认可操作再发动作。

---

# 地图（P2）：整张有向图一次返回

## 10. GET /api/map

一份 ClrMD 快照出全图（内部一致，不存在跨调用漂移）。`/api/run` 在 `screen==map` 时也附带同样的 `map` 负载。

```jsonc
{
  "ok": true,
  "isOpen": true, "isTraveling": false,
  "actIndex": 0, "actFloor": 2,
  "current": "0,1",
  "visited": ["3,0", "0,1"],
  "start": "3,0", "boss": "3,16",
  "nodes": [
    { "id": "0,1", "col": 0, "row": 1, "type": "Monster", "state": "Traveled", "visited": true,
      "reachable": false, "screen": { "x": 323, "y": 486 },
      "children": ["0,2", "1,2"], "parents": ["3,0"] }
  ],
  "edges": [ { "from": "0,1", "to": "0,2" } ],
  "reachable": ["0,2", "1,2"],
  "votes": { "playerCount": 2, "votedCount": 1, "localVoted": true, "pending": true,
             "votes": [ { "player": "1001", "id": "3,16" } ] },   // 仅多人局地图打开时非空
  "flags": { "graphMismatch": false, "reachMismatch": false, "dictCountMismatch": false }
}
```

| 字段 | 说明 |
|---|---|
| `nodes[].id` | `"col,row"`（MapCoord 唯一） |
| `nodes[].type` | `Monster｜Elite｜Boss｜Shop｜Treasure｜RestSite｜Unknown｜Ancient｜Unassigned`（MapPointType） |
| `nodes[].state` | `None｜Travelable｜Traveled｜Untravelable`（NMapPoint._state，UI 权威） |
| `nodes[].reachable` | `state==Travelable`，即当前可走 |
| `nodes[].screen` | 客户区可点中心；不可见/读不到原生矩形时为 `null`（`observe` 里该节点 `enabled=false`） |
| `votes` | 多人投票：`playerCount`/`votedCount`/`localVoted`/`pending`（本地已投且未全员就绪）+ 每人投给哪个点 |
| `children`/`parents`/`edges` | 有向边（只往上走），`edges` 为扁平表便于直接建图 |
| `current` | `RunState._visitedMapCoords` 末元素；幕首未选点为 `null` |
| `flags` | 自检：`graphMismatch`=a.children∋b 但 b.parents∌a；`reachMismatch`=UI 可走集≠current.children；`dictCountMismatch`=字典有效 entry 数不符 |

实测（Act1 测试局）：70 节点 / 85 边，三个 flags 全 false；`current=0,1`，`reachable` 恰为 `0,1` 的两个子节点。

数据来源（绕开未验证的二维数组）：
- `NMapScreen._mapPointDictionary`（`Dictionary<MapCoord,NMapPoint>`）→ 坐标↔节点
- `NMapPoint.<Point>` → `MapPoint.<PointType>`/`<Children>`/`parents`（HashSet 读引用，双向互证）
- `NMapPoint._state` + `TryMapPointCenter`：先取"矩形 ∩ 虚拟屏"的可见中心（手牌 holder 同款），
  0×0 的特殊节点（`NBossMapPoint`，其视觉在 `%SpriteContainer` 的 Node2D 下，父链读不到 Control rect）
  退化到**节点自身全局原点**；两者都越界就返回 `null`，绝不返回 `(0,0)`/容器原点。
  （实测故障：boss 点 y=-1980 的局部坐标被 `SanePoint` 误杀 → 退到 Node2D 子节点 → 点到了窗口左上角。）

## 11. 选点：`POST /api/act {"id":"map:<col>,<row>"}`

内部：读图 → 校验 `isOpen`/`!isTraveling`/节点存在/`reachable`/`screen!=null` → 点击 → 轮询地图 ≤3s。
成功判据（任一）：`isTraveling==true`（status=`traveling`）、地图关闭或 `visited` 含该点（status=`traveled`）。
拒绝（不盲点）：`not travelable` / `no screen position` / `no map node` / `bad map id` / `map is already traveling`。

`observe` 在 `phase=="map_choice"` 时给 `graph`（无坐标）+ `options: [{ "id": "map:0,2", "data": { type, row, col } }]`。
`screen==null` 的节点仍列在 `options` 里但 `enabled=false`（点不了就不再装成能点）。
多人局本地已投票、还有队友没投时，`observe` 返回 `waiting=true / waitingReason="waiting_other_players" / retryAfterMs=500`
（仍带 `graph` 便于看票），`interactive=false`——此时再点任何节点只会改票，不会推进。

---

# 事件 / 商店 / 休息 / 宝箱（P3）

`/api/run` 在对应 `screen` 时附带同名小写负载；其余屏为 `null`。四屏都遵循同一纪律：
**模型给语义，原生矩形给坐标；只读、零写入；执行前重读校验、执行后轮询重读验证。**

## 12. 事件（`screen:"event" | "event_combat"`）

```jsonc
"event": {
  "kind": "default",        // default | combat | ancient | custom（布局节点运行时类型）
  "modelId": "BIG_FISH",
  "isFinished": false,
  "options": [
    { "index": 0, "textKey": "BIG_FISH.pages.INITIAL.options.FISH",
      "titleKey": "BIG_FISH.pages.INITIAL.options.FISH.title",
      "locked": false, "proceed": false, "chosen": false, "relic": null,
      "screen": { "x": 700, "y": 500 } }
  ],
  "shop": null            // 事件内嵌商店（问号房 FakeMerchant）：同 §13 的 shop 负载 + embedded=true
}
```

- 选项来源 `EventModel._currentOptions`（`List<EventOption>`）；`isFinished==true` 时游戏把列表换成
  一个合成的 Proceed 选项（`textKey="PROCEED"`），负载也同步给 index=0 的 proceed 项。
- 坐标来源 `NEventLayout._optionsContainer` 的原生子节点（`AddOptions` 按索引创建，顺序一致）；
  `kind=="custom"` 无标准容器时退回一次堆枚举（`NEventOptionButton._event` 过滤）。
  结束态（proceed）容器坐标读不到时，再按 `_event` 过滤取 `Option.IsProceed=true` 的按钮中心，
  仍读不到保持 `screen=null`（fail-closed，不猜坐标）。
- 对白态（选项未生成）：`!isFinished && options.length==0` → `observe` 返回 `waiting:event_dialogue`（等文本/动画）。
- `event_combat` 且 `combat.inCombat` → `observe` 走普通 `combat` 决策（事件内嵌战斗）。
- **自定义商店事件 FakeMerchant（问号房）**：`kind="custom"`、`modelId="FAKE_MERCHANT"`、`isFinished` 恒 true；
  跳过堆扫描，改输出 `event.shop`（`embedded=true`，商品来自 `FakeMerchant._inventory._relicEntries`，
  坐标取 `NFakeMerchant.%Inventory` 的 `_relicContainer` 子节点）；合成 proceed 的 `screen` 取
  `NFakeMerchant._proceedButton`（返回地图）。货架展开期间该按钮被游戏禁用，`observe` 给 `event:0`
  `enabled=false` + `data.reason="inventory_open"`。

动作：`POST /api/act {"id":"event:0"}`。校验：屏幕、index 存在、`!locked`、`screen!=null`；
FakeMerchant 货架展开时额外拒绝（`inventory is open; close it first`）。
点后轮询 ≤3s 验证屏幕/选项/`isFinished`/玩家数值变化，否则 `unverified`。
拒绝：`not on event screen` / `out of range` / `is locked` / `no clickable coordinate`。

## 13. 商店（`screen:"shop"`）

```jsonc
"shop": {
  "isOpen": true, "gold": 117,
  "isBlitz": false, "choicesRemaining": null, // 快速模式（Blitz）商店：条目来自 _blitzEntries
  "embedded": false,                         // true=事件内嵌商店（§12 FakeMerchant），动作 id 不变
  "backScreen": { "x": 200, "y": 900 },      // 关闭货架（NMerchantInventory._backButton）
  "proceedScreen": { "x": 1217, "y": 579 },  // 离开商店（NMerchantRoom._proceedButton）
  "entries": [
    { "index": 0, "category": "card", "localIndex": 0, "item": "STRIKE_IRONCLAD",
      "cost": 50, "enoughGold": true, "stocked": true, "screen": { "x": 600, "y": 500 } },
    { "index": 4, "category": "removal", "localIndex": 0, "item": "remove_card",
      "cost": 75, "enoughGold": true, "stocked": true, "screen": { "x": 1100, "y": 500 } }
  ]
}
```

- 语义来源 `MerchantInventory`：`_characterCardEntries` / `_colorlessCardEntries` / `_relicEntries` /
  `_potionEntries` / `CardRemovalEntry`；`index` 按 card → colorless → relic → potion → removal 全局编号（稳定）。
- 坐标：各分类容器（`_characterCardContainer` 等）的原生子节点顺序 == `Initialize()` 填充顺序；
  可点中心取槽内 **`Hitbox` 子节点**（槽自身 rect 从原点铺到 300×422，与 Hitbox 中心有偏移，点 rect 中心会落空）；
  删卡服务取 `_cardRemovalNode` 的 `Hitbox`。`cost` 读 `MerchantEntry._cost`（不含 hook 修正，仅决策参考）。
- `stocked`：卡= `CreationResult!=null`；遗物/药水= `Model!=null`；删卡= `!Used`。
- **货架未展开**（`isOpen=false`，刚进店）时条目坐标为空/屏外，`observe` 只给 `shop:open`；
  购买也会被拒绝。`shop:open` 点 `NMerchantRoom._merchantButton`，轮询 `isOpen=true` 后再等 350ms 稳定。
- **事件内嵌商店**（`embedded=true`，问号房 FakeMerchant）：条目只有 `category="relic"`，来自
  `FakeMerchant._inventory._relicEntries`（`stocked = Model!=null`，`cost = _cost`，事件房不触发商人调价 hook）；
  坐标取 `NFakeMerchant.%Inventory` 的 `_relicContainer` 子节点（收起时容器整体在 y=-1000，坐标返回 null）；
  `openScreen = NFakeMerchant.MerchantButton`、`backScreen = NMerchantInventory._backButton`（左侧红色返回箭头）、
  `proceedScreen = NFakeMerchant._proceedButton`（返回地图，展开期间读不到）。observe 相位仍是 `event_choice`，
  选项为 `event:0` + `shop:open`（收起）/`shop:<i>`（展开，`data.embedded=true`），`also=[shop:leave]`。

动作：
- `{"id":"shop:open"}` 打开货架。拒绝：`already open` / `merchant button coordinate unavailable`。
- `{"id":"shop:0"}` 购买。校验 `isOpen` / `stocked` / `enoughGold` / `screen!=null`，点后 ≤3s 验证。
  拒绝：`shop inventory is closed` / `out of stock` / `not enough gold` / `out of range` / `no clickable coordinate`。
- `{"id":"shop:leave"}` 离开。货架展开时先点 `backScreen` 并轮询 `isOpen==false`（≤2.5s），再点 `proceedScreen`；
  关不掉或坐标缺失直接 `rejected`（`shop back button coordinate unavailable`）。
  事件内嵌商店（`embedded=true`）只关货架（返回箭头），离开事件用 `event:0`；已关闭时给 `event inventory is already closed`。
- 买删卡服务（`removal`）后进入 `NDeckCardSelectScreen`（`screen=card_select`），选牌见 §17。
- **快速模式（Blitz）商店**：`isBlitz=true`、`choicesRemaining` 为剩余选择次数；条目 `category="blitz"`，
  `item` = `BlitzMerchantEntryType` 名（`CardUpgrade` / `CardReward` / `Relic` / `CardRemoval` …），`cost=0`，
  `stocked` = 条目 `Status==Available`，坐标取 `%BlitzSlots` 的 3 列槽位。`choicesRemaining<=0` 时 observe 全部禁用
  （`reason=blitz_choices_exhausted`）。部分条目购买会弹子屏（选牌/升级/移除），此时 `shop:buy` 返回
  `applied_but_unverified` 属预期，随后 `observe` 新屏即可。

## 14. 休息处（`screen:"rest"`）

```jsonc
"rest": {
  "proceedScreen": { "x": 1217, "y": 579 },   // 选项清空后出现
  "options": [
    { "index": 0, "optionId": "HEAL", "enabled": true,  "screen": { "x": 760, "y": 520 } },
    { "index": 1, "optionId": "SMITH", "enabled": false, "screen": { "x": 1160, "y": 520 } }
  ]
}
```

- 语义来源 `RestSiteSynchronizer._restSites[本地槽位].options`（`List<RestSiteOption>`）。
- `optionId` 由运行时子类名映射（`HealRestSiteOption→HEAL`、`Smith→SMITH`、`Mend→MEND`、
  `Restore→RESTORE`、`Lift→LIFT`、`Kindle→KINDLE`、`Hatch→HATCH`、`Evolve→EVOLVE`、`Dig→DIG`、
  `Cook→COOK`、`Clone→CLONE`）——`OptionId` 是返回常量的重写属性，内存里没有可读字段。
- `enabled` 取 `NRestSiteButton._isUnclickable`（`IsEnabled` 是计算属性、无背衬字段）；
  该屏读取含一次堆枚举（`FindInstances("...NRestSiteButton")`，约几百 ms），只在 `screen=="rest"` 时发生。
- 坐标取 `NRestSiteRoom._choicesContainer` 原生子节点顺序（`UpdateRestSiteOptions` 按序创建）。

动作：`{"id":"rest:HEAL"}`（OptionId 大小写不敏感）；`{"id":"rest:skip"}` 仅在选项清空后可用。
拒绝：`is disabled` / `not available` / `options still available` / `no clickable coordinate`。

## 15. 宝箱（`screen:"treasure"`）

```jsonc
"treasure": {
  "relicCollectionOpen": false,          // 开箱后为 true（遗物选择界面）
  "proceedState": 1,                     // 0=None 1=Hidden 2=Skip 3=Proceed
  "proceedIsSkip": false,                // ProceedButton 当前文案是否 Skip
  "chestScreen": { "x": 960, "y": 540 }, // 开箱按钮
  "proceedScreen": null,                 // 离开/跳过；状态 <2 时为 null
  "relics": [ { "index": 0, "id": "ANCHOR", "screen": { "x": 820, "y": 500 } } ],
  "playerCount": 2, "votesReceived": 1,    // 多人：TreasureRoomRelicSynchronizer._votes
  "localVoted": true, "localVoteIndex": 0, // 本地已投（index=null 表示跳过）
  "waitingForOthers": true                 // 本地已选、队友还没选完
}
```

- 阶段来源 `NTreasureRoom._isRelicCollectionOpen` / `_proceedButtonState` / `_proceedButton.IsSkip`。
- 遗物来源 `TreasureRoomRelicSynchronizer._currentRelics`；坐标取 `_relicCollection._holdersInUse`
  （`InitializeRelics` 同序，holder 的 `Index` 与列表索引一致）。
- 投票来源 `TreasureRoomRelicSynchronizer._votes`（每人一条 `PlayerVote`：`voteReceived` / `index`）。
  **本地已投且未全员就绪时 `observe` 返回 `waiting_other_players`（retryAfterMs=500），不给可执行选项**；
  单人局 `playerCount=1`，`waitingForOthers` 恒为 false。

动作：
- `{"id":"treasure:open"}` 点箱子，轮询 ≤4s 等 `relicCollectionOpen==true`（或 `proceedState>=2`）。
- `{"id":"treasure:relic:0"}` 选遗物（要求 `relicCollectionOpen`）。
- `{"id":"treasure:skip"}` / `{"id":"treasure:proceed"}`：`proceedState>=2`；`skip` 还要求 `proceedIsSkip==true`
  （单人局开箱后延迟 2.5s 才把按钮文案切成 Skip）。
- 拒绝：`chest is already open` / `relic selection is not open` / `proceed button not ready` /
  `skip button is not available yet` / `out of range` / `no clickable coordinate`。

## 16. P3 实测（已完成）

四屏读取字段均来自反编译精确核对（见仓库外 `../../../docs/full-decomp/`），并已活体验证：

- 事件：`ancient`（开局房 DARV，选项 680,566/634/702）+ `default`（INFESTED_AUTOMATON，937,457/531）；
  选选项 → 效果结算 → 合成 Proceed → 回 map 全链路通过。
- 商店：`shop:open` / `shop:0`（BULLY 280→242 金）/ 删卡服务（75 金，牌组 25→24）。
- 休息：`rest:HEAL`（HP 15→39）/ `rest:skip` → map。
- 宝箱：`treasure:open` / `treasure:relic:0`（LANTERN）/ `treasure:proceed`。
- SeqTest 全绿（P4 后 130 断言）。

## 17. 选卡屏（`screen:"card_select"`，P4 已落地）

```jsonc
"cardSelect": {
  "kind": "NDeckCardSelectScreen",   // 屏节点运行时类型短名
  "minSelect": 1, "maxSelect": 1, "prefsRead": true,
  "cancelable": true,
  "selectedCount": 1,
  "previewActive": true,             // NDeck* 家族选满 MaxSelect 自动进预览层
  "confirmEnabled": false,           // 主确认可点：MinSelect != MaxSelect 且已选 >= MinSelect
  "cards": [
    { "index": 19, "id": "CORRUPTION", "upgraded": true, "selected": true,
      "visible": true, "direction": "", "screen": { "x": 1060, "y": 752 } }
  ],
  "confirmScreen": { "x": 1446, "y": 552 },
  "previewConfirmScreen": { "x": 1318, "y": 552 },
  "previewCancelScreen": { "x": 600, "y": 552 },
  "cancelScreen": { "x": 43, "y": 552 },
  "gridTopY": 57, "gridBottomY": 764, "gridCenter": { "x": 680, "y": 410 }
}
```

- **语义全部来自数据，不读屏**：候选牌 = `NCardGrid._cards`（`List<CardModel>`，顺序即显示序）；
  已选 = `NDeckCardSelectScreen._selectedCards`（`HashSet<CardModel>`，按对象地址比对）；
  约束 = `_prefs`（`CardSelectorPrefs` 内联 struct 的 `MinSelect`/`MaxSelect`/`Cancelable`）。
- **坐标不遍历卡牌节点**：按 `NCardGrid.UpdateGridPositions` 公式计算——
  `cardSize = NCard.defaultSize(300,422) × NCardHolder.smallScale(0.8)`、`CardPadding=40`、`_topMargin=80`、
  `columns = (scrollContainer.Size.X + 40) / (cardW + 40)`；每张卡中心 = 滚动容器 global transform + 行列偏移。
- `visible`/`direction`：用 `NCardGrid` 自身矩形当可视区（滚动容器是内容层，`Position.Y` 即滚动量），
  不可见时给 `above|below` 供执行层滚轮滚动。
- `previewActive`：`NDeck*` 屏且 `selectedCount >= maxSelect`（`OnCardClicked` 自动弹预览）。
- 预览按钮按屏型多来源读取：`NDeckUpgradeSelectScreen` / `NDeckEnchantSelectScreen` 用
  `_singlePreview{Confirm,Cancel}Button`（`maxSelect==1`）或 `_multiPreview{Confirm,Cancel}Button`，
  其它 NDeck* 用 `_preview{Confirm,Cancel}Button`，再兜底扫预览容器里名为 `Confirm`/`Cancel` 的原生子节点。
  预览态下 `%Close` 被禁用（实测坐标会跑到窗口外 x=-85），取消必须点 `previewCancelScreen`。
- 所有按钮坐标统一做客户区范围校验：落在窗口外一律给 `null`（不再输出窗口外坐标）。
- 按钮坐标（`%Confirm` / `%PreviewConfirm` / `%PreviewCancel` / `%Close`）只在执行层点击时读取，不进决策视图。
- 非网格类选卡屏（`NChooseACardSelectionScreen` / `NChooseABundleSelectionScreen`）没有 `_grid`，
  payload 只给 `kind`，`observe` 走 unsupported。

动作：
- `{"id":"card_select:19"}` 选中/取消第 19 张（已选则取消）。拒绝：`not on card selection screen` /
  `preview state` / `out of range` / `selection is already full` / `no clickable coordinate (scrolling failed)`。
  不可见时自动滚轮滚动（Win32 向下=负值），每次滚动后重读快照，最多 12 次。
- `{"id":"card_select:confirm"}`：预览态点 `%PreviewConfirm` 并轮询离开该屏；
  非预览态点 `%Confirm`（要求 `confirmEnabled`）并轮询 `previewActive==true`。
- `{"id":"card_select:cancel"}`：预览态点 `previewCancelScreen`（退回网格，`status=preview_cancelled`，
  以 `previewActive` 变 false 为成功）；非预览态点 `%Close`（要求 `cancelable`）。预览按钮读不到坐标时
  返回 `preview_confirm_unavailable` / `preview_cancel_unavailable`，`observe` 对应选项 `enabled=false` 并带 `data.reason`。
- 实测：商店删卡 → 25 张牌 → `card_select:19` 选中 CORRUPTION+（自动滚动到第 4 行）
  → `card_select:confirm` → 回商店，牌组 25→24、金币 238→163。

### 17.1 整组选牌（`NChooseABundleSelectionScreen`，如 Neow 卷轴箱）

`cardSelect.bundles[]`：`{ index, cardIds[], screen }`，读 `_bundles`（嵌套 `List<List<CardModel>>`）。
组坐标优先取 `_bundleRow` 原生子节点（`NCardBundle` 命中区，顺序与 `_bundles` 一致），
子节点读不到时退回公式：`_bundleRow` 中心 + 400×index 偏移。

- `previewActive` = `_selectedBundle != null`；选中一组后弹预览，`%Confirm` 确认、`%Cancel` 取消。
- `card_select:<i>` 点第 i 组 → 等 `previewActive`；`card_select:confirm` 点 `%Confirm`；
  `card_select:cancel` 点 `%Cancel`；`card_select:skip` 点 `%SkipButton`（需 `_canSkip`）。
- 实测（Neow SCROLL_BOXES）：两组 → 选 `HEADBUTT+IRON_WAVE+RAMPAGE` → 确认 → 牌组 10→13、
  遗物 SCROLL_BOXES、回事件 → Proceed → map。

### 17.2 战斗内手牌选择模式（`screen:"hand_select"`，实测 v0.114）

触发来源：`CardSelectCmd.FromHand`（如 `PHOTON_CUT`「选择一张手牌放到抽牌堆顶」）。
它**没有 overlay、没有网格**，而是 `NCombatRoom.Ui.Hand`（`NPlayerHand`）进入选择态；
旧逻辑会把这种界面当成普通 `combat`，上层于是反复 `play:`，点击只会选中/取消手牌。

读取路径：当前房间节点 → `<Ui>k__BackingField` → `<Hand>k__BackingField`。
房间既可能是 `NCombatRoom`，也可能是**事件房内嵌战斗**（`NEventRoom._eventContainer._currentScene`
→`NCombatEventLayout.<EmbeddedCombatRoom>k__BackingField`），两种情况 `roomKind` 会区分：

```jsonc
"handSelect": {
  "mode": "simple_select",        // simple_select | upgrade_select（_currentMode 2/3）
  "modeCode": 2,
  "minSelect": 1,
  "maxSelect": 1,
  "prefsRead": true,              // false 时下面两个约束字段不可信
  "requireManualConfirmation": false,
  "cancelable": false,
  "selectedCount": 0,
  "selectedUids": [],
  "confirmEnabled": false,        // NConfirmButton._isEnabled，选够 minSelect 才为 true
  "confirmScreen": null,          // 按钮中心（客户区），未滑出时为 null
  "cancelScreen": null,           // 仅 cancelable 时给（backstop 中心）
  "roomKind": "combat",           // combat | event
  "layoutExact": true,            // holder 容器子节点数 == 手牌 - 已选，坐标可信
  "cards": [
    { "index": 0, "slot": 0, "uid": 2388551780488, "id": "DEFEND_REGENT", "upgraded": false,
      "selected": false, "screen": { "x": 700, "y": 902 }, "visible": null }
  ]
}
```

- 候选顺序 = `NPlayerHand.CardHolderContainer` 的**原生子节点顺序**（= 牌堆顺序去掉已被选走的 holder）；
  `slot` 与 `/api/state` 的 `hand[].slot` 同源，`uid` 是卡牌实例地址，`index` 是它在 `cards[]` 里的位置。
- `screen` 是 holder 命中区（`%Hitbox`）中心。`layoutExact=false` 时一律 `null`——**不猜坐标**；
  此时该选项 `enabled=false`（`interactive=false`），动作返回 `not_ready`，等下一轮重读即可。
- `visible` 目前**恒为 `null`**：原生 `CanvasItem.visible` 位尚未标定（见 `unified-state-recommendations.md` D3）。
  `null` ≠ 可选，过滤型选牌请按 `uid` 选并依赖服务端的 uid 级校验。
- 观察视图：`phase:"hand_select"`，选项 `select:<uid>`（`data` 带 `index/slot/uid/upgraded/selected/min/max`），
  `confirmEnabled` 时 `also` 里出现 `select:confirm`，`cancelable` 时出现 `select:cancel`。
- 动作：
  - `{"id":"select:<uid>"}` 点该手牌 holder；`{"id":"select:slot:<N>"}`（旧格式 `select:<N>`，N≤9）
    按 hand 槽位选，内部解析成 uid 后走同一条点击路径。
  - **不用数字键**：数字键取的是 `ActiveHolders`（= 可见 holder），带过滤的选牌会让下标左移，静默选错牌
    （v0.114 `NPlayerHand._UnhandledInput` L1443-1491）。点 holder 命中区没有这个偏移问题。
  - 点击后**必须回读 `_selectedCards`**：新增项 == 目标 uid → `selected`；新增项不是它 →
    `failed`（`code:verify_failed`，`reason` 里给 `expected uid X / actual uid Y`）；一条都没新增 →
    `applied_but_unverified`。**绝不因为"点了就报成功"**。
  - 选满 `maxSelect` 自动点确认 → `selected_and_confirmed`。
  - `{"id":"select:confirm"}` 单独确认；`{"id":"select:cancel"}` 右键点 backstop 退出（仅 `cancelable` 时给）。
- 实测（PHOTON_CUT，min=max=1，改造前用数字键）：`select:1` → `selected_and_confirmed`，screen 回 `combat`。
- **待实机复核**：holder 点击路径（改造后）与 `select:cancel` 的取消入口都还没在真实过滤型选牌界面里跑过。

## 18. 药水（P4 已落地）

`/api/run` 常驻附带 `potionSlots`（读 `run.<GlobalUi>` → `TopBar.<PotionContainer>` → `_holders`）：

```jsonc
"potionSlots": [
  { "index": 0, "id": "SWIFT_POTION", "screen": { "x": 374, "y": 28 },
    "popupUseScreen": { "x": 373, "y": 136 }, "popupDiscardScreen": { "x": 418, "y": 202 } }
]
```

- 语义来自模型：`_holders[i].<Potion>k__BackingField` → `NPotion._model`（槽位与 `player.potions.slot` 对齐）。
- `popupUseScreen`/`popupDiscardScreen` 只在 `holder._popup != null`（popup 已打开）时出现，
  分别取 `NPotionPopup._useButton` / `_discardButton`（`%UseButton` / `%DiscardButton`）中心。
- 动作：
  - `{"id":"potion:discard:1"}` 点槽位 → 等 popup → 点 Discard → 轮询药水数减少。
  - `{"id":"potion:use:0"}` 同上但点 Use；需要目标的药水（`AnyEnemy`/`TargetedNoCreature`/可投掷友方）
    会进入瞄准态，随后自动点目标：`{"id":"potion:use:0","target":"0"}` 指定敌人槽位，
    `target` 也可直接给 `enemy:<uid>`（桥内按当前快照解析成槽位，映射依据是 observe `targets[].data.slot`），
    缺省取第一个有坐标的存活敌人。
  - 瞄准判定：`popup 关闭` 或 `NTargetManager._targetMode != 0`（`run.targeting`）；`Self` / 无目标药水直接结算。
  - 拒绝：`potion slot N is empty or not found` / `no clickable coordinate` / `potion popup did not open` /
    `potion is targeting but no enemy coordinate is available` / `bad potion verb` /
    `bad potion target` / `target enemy <uid> not alive`（code=`target_not_found`）。
- 实测（战斗内）：`potion:discard:1` 丢 EXPLOSIVE_AMPOULE → `potion:use:0` 喝 SWIFT_POTION
  （腰带清空、手牌 3、抽牌堆 20→17）；`potion:use:1 0` 火焰药水 → 目标 BYGONE_EFFIGY 127→107（20 伤害）。

## 19. 三选一遗物（`screen:"relic_select"`，P4）

`/api/run` 附带 `relicSelect`：

```jsonc
"relicSelect": {
  "relics": [ { "index": 0, "id": "ANCHOR", "screen": { "x": 680, "y": 470 } } ],
  "skipScreen": { "x": 680, "y": 640 },
  "selected": false
}
```

- 数据：`NChooseARelicSelection._relics`（`IReadOnlyList<RelicModel>`）；坐标取 `_relicRow` 原生子节点
  （`NRelicBasicHolder`，顺序与 `_relics` 一致）；跳过按钮为 `"SkipButton"`。
- `observe`：`phase="relic_choice"`，`options=[relic:<i>]`，`also=[relic:skip]`。
- 动作：`{"id":"relic:0"}` 点 holder（等该屏关闭）；`{"id":"relic:skip"}`。
- 拒绝：`not on relic selection screen` / `relic N out of range` / `no clickable coordinate` / `skip button coordinate unavailable`。

## 20. 终局（`screen:"game_over"`，P4）

`/api/run` 附带 `gameOver`（按钮坐标）与既有 `end`（`win/killedByEncounter/killedByEvent`）：

```jsonc
"gameOver": { "continueScreen": {...}, "viewRunScreen": {...}, "mainMenuScreen": {...}, "win": true }
```

- 按钮：`%ContinueButton`（打开结算摘要）/ `%ViewRunButton` / `%MainMenuButton`（回主菜单）。
- `observe`：`phase="game_over"`，`options=[game_over:continue (data.win), game_over:main_menu]`。
- 动作：`game_over:continue` / `game_over:view_run` / `game_over:main_menu`；
  点击后等屏或指纹变化，`main_menu` 期望离开 `game_over`。
- 拒绝：`not on game over screen` / `game_over verb 'X' is not available` / `bad game_over verb`。

> 注：本节两项为**实现 + 单测完成，活体验证待遇到**（遗物三选一出现在特定事件/宝箱，
> 终局需要一局结束）。当前局尚未遇到这两屏。

## 21. 通用返回语义与错误约定

**动作返回**（`/api/act`、`/api/action/*`）：

```jsonc
{ "ok": true, "error": null, "status": "selected", "reason": null,
  "screenBefore": "shop", "screenAfter": "shop",
  "clickedAt": { "x": 891, "y": 585 }, "rewardsAfter": null }
```

| 字段 | 语义 |
| --- | --- |
| `ok` | 动作被接受**且**声明的转换被观测到 |
| `error` | 拒绝原因（`ok=false` 且没发输入时）：阶段不符 / 索引越界 / 无坐标 / 按钮未启用 |
| `status` | 见 §9.1：`applied`（具体值） / `applied_but_unverified` / `not_ready` / `stale_choice` / `failed` |
| `reason` | `applied_but_unverified` / `not_ready` / `stale_choice` 的诊断说明（含声明转换名） |
| `retryAfterMs` | `not_ready` / `applied_but_unverified` 时的建议重读间隔 |
| `state` | 动作后的决策视图（= `/api/observe` 的结构），循环可直接用作下一轮 |
| `clickedAt` | 实际点击的客户区坐标（排查用） |
| `screenBefore/After` | 点击前后 `screen` |
| `rewardsAfter` | 奖励屏动作后的奖励摘要（仅部分动作） |

**执行模型**：每个动作 = 读快照 → 校验（相位/选项/坐标/**enabled**）→ 点击 → 轮询重读直到
**该动作声明的转换**成立 → 返回 `applied`；超时 = `applied_but_unverified`（已发输入，别重点）。
**绝不盲点、不重试、不用 sleep 赌动画时长**。

**常见拒绝文案**（按屏）：

| 屏 | 文案 |
| --- | --- |
| 通用 | `not on <screen> screen (screen=...)`、`<thing> out of range (count=N)`、`no clickable coordinate` |
| combat | `not your turn`、`card <uid> not in hand`、`target enemy is dead` |
| 事件/商店/休息/宝箱 | `option is locked`、`item is sold out`、`not enough gold`、`shop is closed (send shop:open)`、`event inventory is open; close it first`、`event inventory is already closed` |
| 选卡 | `preview state`、`selection is already full (max=N)`、`bundle N out of range` |
| 药水 | `potion slot N is empty or not found`、`potion popup did not open`、`potion is targeting but no enemy coordinate is available`、`bad potion target`、`target enemy <uid> not alive` |
| 遗物/终局 | `relic N out of range`、`skip button coordinate unavailable`、`game_over verb 'X' is not available` |

**坐标与输入**：坐标一律为**窗口客户区**像素（虚拟 1920×1080 按客户区比例换算）；
`InputSender` 走 Win32 `SendInput`，**要求游戏在前台**（自动 `SetForegroundWindow`，失败即拒绝）；
滚轮向下 = `mouseData` 负值（Win32 约定）。游戏窗口尺寸/缩放变化后无需改代码（每次重读原生矩形）。

---

## 22. 主菜单与角色选择（P5 已落地）

`/api/run` 在根场景为 `NMainMenu` 时给出 `menu` 负载，`/api/observe` 对应 `phase="menu" | "character_select"`。
调用方只看语义 id，不需要知道按钮在屏幕哪里、也不需要用名字找节点。

```jsonc
// GET /api/observe —— 主菜单
{
  "phase": "menu",
  "interactive": true,
  "options": [
    { "id": "menu:continue",     "kind": "menu", "label": "continue",     "enabled": true },  // 有存档时
    { "id": "menu:abandon",      "kind": "menu", "label": "abandon",      "enabled": true },
    { "id": "menu:singleplayer", "kind": "menu", "label": "singleplayer", "enabled": true },  // 无存档时（与上两颗互斥）
    { "id": "menu:multiplayer",  "kind": "menu", "label": "multiplayer",  "enabled": true },
    { "id": "menu:settings",     "kind": "menu", "label": "settings",     "enabled": true }
  ],
  "menu": { "layer": "main", "hasSavedRun": true, "selectedCharacter": null, "canConfirm": false, "ascension": 0 },
  "screen": "menu"
}
```

```jsonc
// GET /api/observe —— 角色选择屏（menu:singleplayer → menu:standard 之后）
// label/data.name = characters 表 <ID>.title 的本地化名；data.id = 真实模型 id（随机按钮 = RANDOM_CHARACTER）
{
  "phase": "character_select",
  "interactive": true,
  "options": [
    { "id": "char:0", "kind": "character", "label": "铁甲战士",
      "enabled": true, "data": { "index": 0, "id": "IRONCLAD", "name": "铁甲战士",
                                 "locked": false, "selected": true, "random": false } },
    { "id": "char:5", "kind": "character", "label": "愚者",
      "enabled": true, "data": { "index": 5, "id": "FOOL", "name": "愚者",
                                 "locked": true,  "selected": false, "random": false } },
    { "id": "char:6", "kind": "character", "label": "随机",
      "enabled": true, "data": { "index": 6, "id": "RANDOM_CHARACTER", "name": "随机",
                                 "locked": false, "selected": false, "random": true } }
  ],
  "also": [ { "id": "char:confirm", "kind": "confirm", "label": "embark", "enabled": true },
            { "id": "char:back",    "kind": "back",    "label": "back" } ],
  "menu": { "layer": "character_select", "hasSavedRun": false,
            "selectedCharacter": "IRONCLAD", "canConfirm": true, "ascension": 0 },
  "screen": "menu.character_select"
}
```

**层（`menu.layer`）与可用按钮**

| layer | 触发 | 按钮 id（`menu:<id>`） |
|---|---|---|
| `main` | 子菜单栈为空 | `continue` / `abandon`（存在存档）、`singleplayer`（无存档）、`multiplayer`、`settings` |
| `singleplayer` | 栈顶 `NSingleplayerSubmenu` | `standard` / `daily` / `dread` / `blitz` / `custom`、`back` |
| `character_select` | 栈顶 `NCharacterSelectScreen` | 角色走 `char:<i>`；`char:confirm`（Embark）、`char:back` |
| `patch_notes` | `NMainMenu.<PatchNotesScreen>.IsOpen` | `menu:patch_notes_back` |
| `modal` | `NModalContainer.<OpenModal>` 非空 | `menu:modal_yes` / `menu:modal_no`（通用确认弹窗，如放弃存档） |
| `other` | 其它子菜单（设置/多人/图鉴/时间线…） | 仅 `back` |

- 开局最短路径：`menu:singleplayer` → `menu:standard` → `char:<i>` → `char:confirm`。
- `menu:abandon` 会弹出确认弹窗 → `menu:modal_yes` 真正放弃（`modal_no` 取消）。这是破坏性操作，由调用方决定。
- `menu:continue` 载入存档，成功后 `screen` 离开 `menu*`（验证超时 15s）。
- 按钮可见性不是猜的：`continue/abandon/singleplayer` 按 `NMainMenu._readRunSaveResult != null`（= `SaveManager.HasRunSave`）互斥切换，
  这是游戏 `RefreshButtons` 自己用的判据；`dread` 的可见性与启用同源。
  `timeline` / `compendium` 的可见性由 Epoch 解锁进度决定，且与开局无关，**故意不暴露**。
- 角色按钮顺序 = `NCharacterSelectScreen._charButtonContainer` 子节点顺序（= `ModelDb.AllCharacters` 顺序 + 末尾随机按钮）。
  托管实例可达时，角色 id / 锁定 / 选中 / 随机从 `NCharacterSelectButton` 字段读，不靠顺序硬编码；
  选中 id 另从屏字段 `_selectedButton._character` 直读（随机按钮同样适用，id=`RANDOM_CHARACTER`）。
  堆里按精确类型名匹配不到按钮时退回**类型名后缀扫描**；原生容器读不到（未挂树）时按按钮屏幕位置排序兜底。
- 托管实例一个都搜不到（`characterManagedHandles==0`）时**不再依赖托管映射**：按 `_charButtonContainer`
  原生子节点顺序补 id——前 N 个 = `ModelDb.AllCharacters` 固定顺序（`IRONCLAD`/`SILENT`/`REGENT`/`NECROBINDER`/`DEFECT`/`FOOL`，
  该属性是计算属性、ClrMD 读不到，桥内镜像该顺序），`_randomCharacterButton` 对应节点标 `random=true`。
  选中态用 `_selectedButton` 原生指针对比；**不再把 `char<i>` 当角色 id**（`data.index` 仍是位置）。
- 角色选项 `label` / `data.name` = `characters` 表 `<ID>.title` 的本地化名称（如「铁甲战士」），`data.id` = 真实模型 id；
  本地化数据不可用时 `label` 回落成模型 id。随机按钮的 id 是 `RANDOM_CHARACTER`、`label` 是它的本地化名（「随机」）。
- 角色列表读不到但 `canConfirm=true` 且 Embark 坐标可读时：`observe` 仍返回 `phase=character_select`，
  `options=[]`、`also` 至少含 `char:confirm`（当前已选角色可直接开局），不再整屏 `waiting`。
- 读不到角色的两种情况必须区分（否则调用方只会静默死等）：
  `waitingReason="character_select_loading"`（容器还没子节点，真的在加载）
  vs `waitingReason="character_select_unreadable"`（容器已有子节点却一个角色都没解析出来，`retryAfterMs=2000`，应止损上报）。
  诊断字段在 `run.menu`：`characterContainerNative`（容器原生指针是否读到）、
  `characterManagedHandles`（`FindInstances`/后缀扫描命中的托管实例数）、
  `characterButtonHandles`（其中 NativePtr 映射成功数；旧字段名保留）、
  `characterContainerChildren`（容器原生子节点数）、`charactersUnreadable`。
  `managedHandles>0 && buttonHandles==0` = 扫到了实例但 NativePtr 映射失败；两者都是 0 = 整堆没找到按钮。
- 子菜单开合有滑入动画：动作成功判定只认"层转换已发生"（`Expected.MenuLayerIs` 等声明式转换），
  不等固定毫秒；未观察到目标层时返回 `applied_but_unverified` + `retryAfterMs`。

**拒绝文案**：`not on a main menu screen (screen=...)`、`menu button 'X' is not available on layer 'Y'`、
`menu button 'X' is hidden/disabled`、`not on character select screen`、`embark is disabled (selected=none)`。

## 23. GET /api/card-text — 卡牌 title / description（按需查）

文本不在快照里带（`/api/observe` 是循环每轮都调的，不能让每张手牌背上几十到上百字的描述）。
需要文本时按需查这一个端点；桥进程内缓存整张本地化表，同一张表只解析一次。

### 23.1 请求

```
GET /api/card-text?id=BASH
GET /api/card-text?ids=STRIKE_IRONCLAD,DEFEND_IRONCLAD&lang=eng
GET /api/card-text?uid=2204151181880                       # 从手牌实例读变量（推荐）
GET /api/card-text?uid=0x20131a5d290&vars=Block:99         # 十六进制地址 + 手工覆盖
GET /api/card-text?id=BASH&raw=1                           # 保留 BBCode、不降级图标
```

| 参数 | 说明 |
|---|---|
| `id` / `ids` | 卡牌模型 id（`ModelId.Entry`，如 `STRIKE_IRONCLAD`）；`ids` 用逗号分隔，也可重复传 `id`。大小写不敏感 |
| `uid` | 卡牌实例的托管地址（十进制或 `0x` 十六进制），可重复；从实例读 `_dynamicVars` 得到当前生效数值 |
| `lang` | 覆盖语言（`eng`/`zhs`/...，必须在 PCK 内，否则报错）；不传则用活体 `LocManager.Language` |
| `upgraded` | `1`/`true` 时按升级态取 `{IfUpgraded:show:升级值\|未升级值}` 分支 |
| `raw` | `1`/`true` 时不剥 BBCode、不做图标降级，返回接近原文的文本 |
| `vars` | 手工变量，`Damage:12,Block=5`（`:` 与 `=` 都支持）；**优先级高于实例读到值** |

`id` 与 `uid` 可同时传；返回的 `texts` 顺序 = 先 `id`（按请求顺序）再 `uid`（按请求顺序），一一对应。

### 23.2 响应

```jsonc
{
  "ok": true,
  "error": null,
  "lang": "zhs",
  "langSource": "process",        // process=活体 LocManager | param=请求指定 | default=读不到，回落默认
  "upgraded": false,
  "source": "pck",                // pck=离线 PCK 提取 | none=文本数据不可用
  "texts": [
    {
      "id": "BASH",
      "found": true,
      "title": "痛击",
      "titleKey": "BASH.title",
      "descriptionKey": "BASH.description",
      "descriptionTemplate": "造成{Damage:diff()}点伤害。\n给予{VulnerablePower:diff()}层[gold]易伤[/gold]。",
      "description": "造成12点伤害。\n给予3层易伤。",
      "variables": { "Damage": "12", "VulnerablePower": "3" },
      "missing": [],
      "textPartial": false
    }
  ]
}
```

| 字段 | 含义 |
|---|---|
| `title` | 本地化标题（`cards` 表 + `<ID>.title`） |
| `descriptionTemplate` | 原始模板：变量未替换、BBCode 未剥。出问题时用它自证 |
| `description` | 可读文本：变量已替换；默认剥 BBCode 并把图标降级成文字 |
| `variables` | 本次实际用于替换的变量（实例变量 + 手工 vars + 内置） |
| `missing` | 未能解析的占位符原文（如 `Damage:diff()`）。非空即 `textPartial=true` |
| `textPartial` | 文本不完整（有 missing，或缺 title/description）。**调用方不要把它当完整卡面** |

**变量来源优先级**：`vars`（请求显式） > 卡牌实例 `_dynamicVars._vars`（取 `_previewValue`，即含 buff 修正的当前生效值；为 0 时回落到 `_baseValue`） > 游戏内置常量。

**内置常量**：`IfUpgraded`（由 `upgraded` 决定）、`singleStarIcon`=`★`、`singleEnergyIcon`=`⚡`。

**formatter 降级表**（游戏侧是 SmartFormat.NET + 9 个自定义 formatter，桥内自实现子集）：

| 模板写法 | 桥内输出 |
|---|---|
| `{Damage:diff()}` / `{Var:inverseDiff()}` / `{Var:n}` | 数值本身（染色随 BBCode 一起丢弃） |
| `{Energy:energyIcons()}` | `N点能量`（游戏是能量图标，这里是可读降级） |
| `{Stars:starIcons()}` | `N点星能` |
| `{IfUpgraded:show:升级值\|未升级值}` | 按 `upgraded` 选一支；可只给一支（另一支为空）；分支内可嵌套占位符并递归展开 |
| `{Var:abs}` | 绝对值 |
| 未知 formatter | 有值给值；无值保留原占位符并记 `missing` |
| `[gold]…[/gold]`、`[sine]` 等 | 剥除标签保留正文；`[lb]`/`[rb]` 还原成 `[`/`]`；`raw=1` 时全部保留 |

### 23.3 失败与边界

- **本地化数据不可用**（PCK 缺失/版本不符/自校验失败）：`ok=false` + `error`，`source="none"`，`texts` 为空。绝不返回空白文本冒充成功。
- **id 不存在**：单条 `found=false`，整体仍 `ok=true`（"这张牌没有文本"是正常答案，不是接口失败）。
- **uid 无效**（地址失效或不是卡牌对象）：该条 `found=false`，`error` 说明具体 uid；整体仍 `ok=true`。
- **语言不在 PCK 内**：`ok=false` + 可用语种清单。
- **缺 `id` 与 `uid`**：`ok=false` + `missing id or uid`。
- 文本数据只读 PCK，**不写游戏目录**；语言码读活体 `LocManager.<Language>k__BackingField`（5 秒 TTL 缓存，避免每请求附加进程）。

### 23.4 CLI

```powershell
dotnet exec GameBridge.dll cardtext BASH STRIKE_IRONCLAD --lang zhs
dotnet exec GameBridge.dll cardtext BASH --upgraded --vars Damage:12,VulnerablePower:3
dotnet exec GameBridge.dll cardtext --uid 0x20131a5d290
dotnet exec GameBridge.dll cardtext BASH --pck "D:\Steam\steamapps\common\Slay the Spire 2\SlayTheSpire2.pck"
```

PCK 定位顺序：`--pck` → 运行中游戏的 exe 同目录 → 本机默认 Steam 路径。找不到即 `source=none`，不猜。

## 24. GET /api/text — 任意表的 loc key 文本（按需查）

卡牌以外的文本（遗物/药水/能力/事件选项）没有"模型 id → 文本"的通用入口，但都可以用 **loc key 直接查**。
`/api/text` 就是这条通用通道：与 §23 共用同一份 PCK/LocStore 缓存（表级缓存，变量替换每次实时算）。

事件选项 key 形态：`<EventId>.pages.<PageId>.options.<OptionId>.title` / `.description`（如
`BIG_FISH.pages.INITIAL.options.FISH.title`）；遗物/药水/能力是 `<ModelId>.title` / `.description`。
角色在 `characters` 表：`<ID>.title` / `<ID>.description`（如 `IRONCLAD.title` = 铁甲战士；
随机按钮 id 是 `RANDOM_CHARACTER`）。卡牌奖励替代按钮在 `card_reward_ui` 表：
`OPTION_<OPTIONID大写>.name`（如 `OPTION_SKIP.name` = 跳过、`OPTION_REROLL.name` = 重掷）。

### 24.1 请求

| 参数 | 说明 |
|---|---|
| `key` / `keys` | 必填，loc key；逗号分隔，两者可混用（同名参数保留全部值） |
| `table` | `cards` / `relics` / `potions` / `powers` / `events` / `characters` / `card_reward_ui` / `all`（默认 `all`，按此顺序先命中先返回） |
| `lang` | 显式语言（`zhs`/`eng`…）；缺省用活体 `LocManager` 的当前语言 |
| `raw` | `1`/`true` 保留 BBCode 标签与原始占位符 |
| `vars` | 变量覆盖，格式同 §23（`Damage:12,Block=5`）。遗物/药水的数值型描述要它才 `found=true` |

```
GET /api/text?key=DIVINE_RIGHT.description&vars=Stars:1
GET /api/text?keys=A,B&table=powers&lang=zhs
```

### 24.2 响应

```jsonc
{
  "ok": true, "error": null,
  "lang": "zhs", "langSource": "process",   // process | param | default
  "source": "pck",
  "texts": [
    { "key": "DIVINE_RIGHT.description", "found": true, "table": "relics",
      "text": "在每场战斗开始时，获得1点星能。", "missing": [], "textPartial": false }
  ]
}
```

- `found` = **key 存在且变量全部解析**；key 不存在时 `text=""`、`missing=[]`。
- 变量没凑齐：`found=false`、`textPartial=true`、`text` 是模板（保留 `{X:formatter}` 原文）、`missing` 列出变量名。
  **绝不编造数值**。
- key 大小写不敏感兜底（精确命中优先；未命中时线性扫表），返回的 `key` 是表里的真实键名。
- 未知 `table` → `ok=false` + 可用值清单（不静默退化成 `all`）。
- 本地化不可用 / 语言不在 PCK 内 → `ok=false` + `error`（同 §23.3）。

### 24.3 CLI

```powershell

```

## 25. 输入注入：SendInput（要求游戏在前台）

执行层只有一条输入通道：`SendInput` 全局注入。所有按键 / 移动 / 点击 / 滚轮发送前都会调用
`EnsureForeground`：

- 找不到游戏窗口 → 抛 `InputRejectedException`，code=`game_process_missing`；
- 窗口不在前台且切不到前台 → code=`window_focus_failed`；
- 动作层把失败原样上报，**绝不把输入打进别的窗口**（宁可失败，不盲点）。

### 25.1 为什么没有后台通道

2026-11-28 曾实现 `PostMessage` 直投（不抢前台/不动光标）与"某类操作连续 2 次未验证就回退 `SendInput`"。
2026-11-29 实机战斗证明：**游戏窗口不在前台时 Godot 会忽略投递的 `WM_KEYDOWN`**，`play:` 的选牌全部失效；
而回退只记账到点击、键盘永远停在 `PostMessage`，整场战斗不可用。

因此后台通道、自动回退策略与 `inputprobe` 已整体移除，`--input` 参数不再存在。

### 25.2 对自动化的要求

- 启动桥前把游戏切到前台；每次输入前桥会重新确认（失焦时尝试 `Focus()`，失败则拒绝该动作）。
- 自动化运行期间不要同时用鼠标/键盘操作别的窗口（光标会被移动、前台会被抢）。
- `/api/status` 的 `foreground` 字段可用于先判一次前台状态。

### 25.3 已知边界

- **手牌卡片底部会被窗口裁掉**：holder 几何中心常在虚拟屏下沿之外（实测 y≈1130 > 1080），
  直接点中心等于点空。手牌点击点改取"矩形 ∩ 虚拟屏"的交集中心（`NativeUi.TryVisibleClickPoint`）。
