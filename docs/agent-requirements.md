# Agent 对接需求：GameBridge 待改造项

面向对象：GameBridge 维护者。  
来源：AIPlayStS2 自动对局 agent 实战 + 反编译核对（2026-12-04 更新）。  
上一版列的单人局 6 项（holder 定位校验、`/api/text`、`RunCardInfo.Uid`、`stateVersion` 字符串、
`ActionOutcome.Code`、`hand_select` 事件房/取消、`clicked` 动词）**均已在代码中落地**，本文只保留仍缺的部分。
当前唯一的大缺口是**多人（co-op）**：语义矩阵已在 `p0-coop-loc.md` §A 勘察完，但接口尚未实现。

优先级：P0=多人局根本走不动；P1=能跑但会误判；P2=可观测性/兼容性。

---

## P0-C1 大厅与房间屏语义化

**现状**
- `menu:multiplayer` 能点（`ScreenActions.cs:936`），但点完进入 `NMultiplayerSubmenu` 后
  `MapCapstone` 落到 `default → "capstone"`，`ObserveView` 只返回 `Waiting`，agent 永远等下去。
- 房间创建/加入、角色选择、就绪、开始这几屏没有任何可执行 id。

**需求**
- 新增屏幕映射：`mp_menu`（`NMultiplayerSubmenu`）、`mp_room`（`NMultiplayerHostSubmenu` / 加入后的房间）、
  `mp_character_select`、`mp_load`（`NMultiplayerLoadGameScreen`）。
- 语义动作：
  - `mp:host` / `mp:join` / `mp:load` / `mp:back`
  - `mp:character:<i>`、`mp:ascension:<n>`、`mp:ready`、`mp:start`、`mp:leave`
- `observe` 负载：`mp { isHost, localNetId, players[{netId, name, character, ready, isLocal}], canStart, mode }`。
- 未实现的子屏必须 `supported:false` + `note`，不要伪装成 `menu`。

**验收**
- 两端各自 `observe` 都能看到 2 名玩家、角色与 ready 状态；
- host 端 `mp:start` 后两端 screen 进入 `map`。

**涉及文件**：`src/Reading/ClrmdStateReader.Menu.cs`、`src/Reading/ClrmdStateReader.Run.cs`、
`src/Contracts/ScreenPayloads.cs`、`src/Actions/ObserveView.cs`、`src/Actions/ScreenActions.cs`。

---

## P0-C2 `run.players[]`（T14）

**现状**
- 只有 `run.playerCount / netMode / localNetId`；没有玩家明细。
- agent 无法知道队友角色、血量、金币，无法做任何协同判断。

**需求**
- `RunSnapshot.Players`：`netId / isLocal / character / hp / maxHp / gold / relicCount / potionCount / deckCount / alive`。
- `observe.run.players` 同步输出；单人局返回长度 1 的列表，保持兼容。

**验收**
- co-op 局 `observe.run.players` 长度与 `playerCount` 一致，数值与游戏 UI 一致；
- 队友掉血后下一次 `observe` 能反映。

**涉及文件**：`src/Contracts/RunSnapshot.cs`、`src/Reading/ClrmdStateReader.Run.cs`、`src/Actions/ObserveView.cs`。

---

## P0-C3 战斗内队友与队友目标

**现状**（2026-12-04 更新）
- ✅ `combat.allies[]` 已落地（`docs/agent-fix-requests.md` 第 9 条）：
  `netId / combatId / character / hp / maxHp / block / powers / alive`（死亡保留 `alive=false`，无单独 `downed`）。
  observe 顶层 `allies` 全相位输出，单人/非战斗为 `[]`。
- ❌ `targets` 仍只产出 `enemy:<uid>`；给队友格挡/增益的牌与药水没有合法 target。

**需求**
- `targets` 增加 `player:<netId>`（仅当当前动作允许指向队友时给出，别让 agent 乱试）。
- `interactive` 仍以本地 `PlayerTurnPhase==3` 为准，但要把"等待其他玩家/同步中"识别成
  `waitingReason=waiting_other_players`，避免 agent 在自己回合外空点。

**验收**
- ✅ 队友受击后 `observe.allies` 数值变化（已由单测覆盖，待双人局实机复验）；
- ❌ `play:<uid> target=player:<netId>` 能成功施加格挡/增益；非法目标返回 `target_not_found`。

**涉及文件**：`src/Contracts/CombatSnapshot.cs`、`src/Reading/ClrmdStateReader.Combat.cs`、`src/Actions/ObserveView.cs`。

---

## P0-C4 投票屏（地图 / 共享事件 / 宝箱遗物）

**现状**
- `map:<col>,<row>` 是单人"直接走"的语义；co-op 地图是共享投票（`p0-coop-loc.md` §A2），
  事件/宝箱遗物也有投票（§A3/§A7）。目前没有票数、没有 `vote:*` 动作，直接点节点行为未验证。

**需求**
- 读取 `NMultiplayerVoteContainer`：候选列表、每个玩家的票、房主裁决结果。
- 屏幕映射 `mp_vote`（或在地图/事件负载里加 `vote` 字段），动作 `vote:<candidateId>`。
- 明确 co-op 下 `map:*` 的行为：是投票还是移动；若只能投票，禁止再返回 `map:*`。

**验收**
- 两人地图各投不同节点，`observe` 能显示票数；
- 房主裁决后两端进入同一房间；`vote:*` 失败返回可判别 `code`。

**涉及文件**：`src/Reading/ClrmdStateReader.Map.cs`、`src/Contracts/ScreenPayloads.cs`、
`src/Actions/MapActions.cs`、`src/Actions/ObserveView.cs`。

---

## P1-C1 多人状态浮层识别

`NMultiplayerTimeoutOverlay`、`NMultiplayerWarningPopup`、`NMultiplayerPlayerState`、
`NMultiplayerNetworkProblemIndicator` 目前都落到 `overlay_other`/`capstone`。
需求：识别为 `mp_overlay`（带 kind），agent 一律等待，不做任何点击；断线/超时给出 `waitingReason`。

**验收**：拔网线/超时提示出现时，`observe.interactive=false`，`waitingReason` 能区分 `mp_timeout` / `mp_disconnected`。

---

## P1-C2 各屏玩家槽位统一按 localNetId 取

**现状**
- 奖励栈已按本地玩家槽位读（`ClrmdStateReader.Run.cs:733` `LocalPlayerSlot`）。
- 商店 / 休息 / 事件 / 宝箱 / 选牌是否也按槽位读需逐一确认；若有写死 `_states[0]` /
  `_events[0]` 的地方，co-op 客机会读到别人的内容或空。

**需求**
- 所有 `RunManager` 同步器（Rewards/Shop/Rest/Event/Treasure）统一用 `LocalPlayerSlot(state)`；
  禁止硬编码索引 0。

**验收**
- client 端（netId=2）在商店/休息/事件/宝箱看到的内容与自己 UI 一致，非空且可操作。

---

## P2-C1 手牌过滤可见性（可选）

`HandSelectCardInfo.Visible` 目前恒为 `null`：`holder.Screen` 可算、但"是否被过滤器隐藏"读不到。
需求：标定 `CanvasItem.visible` 原生偏移（跨游戏版本会失效，需版本表），
或在 holder 容器同步失败时用 `Screen=null` 的 fail-closed 策略（现已如此）。
不影响当前流程，列为可选。

---

## 验收总目标

两人 co-op（host + client 各一个桥进程）从大厅进房、选角色、开始、走完第一幕：
每屏 `observe` 都能给出语义选项，所有动作 id 有效，无"只能等待"的死屏。
