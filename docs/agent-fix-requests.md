# Agent 实战反馈的桥修改要求

- 来源：AIPlayStS2（agent）多人实战日志与截图，2026-11-28
- 对照桥版本：`999864b`；第 4 条按 `96e8383` 源码重建后实测
- 说明：agent 侧已对以下问题做了容错（静默等待、超时止损），但根因在桥，需要桥侧修复才能真正解决。
- 处理状态：第 1–3 条已实现（`96e8383`，第 2 条复验后再修于 `40d98e9`）；第 4 条处理为**移除后台通道、输入回到 `SendInput` 单通道**（2026-11-29）；
  第 5 条已实现（`c8e758c`）；第 6 条两次修复：锚点优先级改回 `%CenterPos`→Hitbox→原点（`%Bounds` 只进诊断），
  再用 NCreature 缓存 `global_transform` 修正缩放容器 pivot 偏移。第 7 条已实现（`NChooseACardSelectionScreen` 分支 + `card_choice_unreadable`）；
  第 8 条已实现（费用全局 hook 重放 + `CostVerified`/`PlayableReason` fail-closed + `card_unplayable` + 选牌后瞄准态探针）；
  第 9 条已实现（`CombatSnapshot.Allies` + observe 顶层 `allies`，单人/非战斗 `[]`，死亡保留 `alive=false`）。
  第 10–11 条已实现（2026-12-04：卡牌奖励 `alternatives` + `skip`/`card_alt:<i>` + 本地化文案；
  角色真实 id + `characters` 表本地化名 + 诊断拆分 `characterManagedHandles`/`characterButtonHandles`）。
  以上均需实机复验。
- 第 12 条已实现（2026-12-04：observe `targets[].data.slot` + `potion:use:*` 的 `target` 支持 `enemy:<uid>`）。
- 第 13 条已实现（2026-12-08：结束态容器读不到时按模型过滤 `Option.IsProceed` 按钮兜底 + `kind` 基类链兜底）。
- 第 14 条已实现（2026-12-07：`event.shop` 内嵌商店 + `shop:*` 复用 + proceed 坐标）。

---

## 1. 地图 boss 节点点击坐标错误（P0，功能不可用）

### 现象

- 多人局走到幕末，地图上唯一可达节点是 boss（`map:3,13`）。
- agent 反复点击后界面不动，日志持续报：
  ```
  [22:23:52] 执行 map:3,13（唯一可达节点是Boss，前进挑战）
  [22:23:56] 结果 applied_but_unverified（map did not start traveling after click）
  ```
- 人工观察：点击位置落在**游戏窗口左上角**，不在 boss 节点上。

### 定位

- [src/Reading/ClrmdStateReader.Map.cs](../src/Reading/ClrmdStateReader.Map.cs) 第 66 行：
  ```csharp
  ScreenPoint? screen = isOpen ? TryNativeCenter(nmap) : null;
  ```
- `TryNativeCenter` → `NativeUi.TryClickPoint` 读的是 `NMapPoint` **自身**矩形的中心。

### 根因分析

boss 节点（`NBossMapPoint` 一类特殊节点）自身尺寸为 0×0，与已修过的 `NGridCardHolder` 同类问题：
零尺寸矩形的中心退化为容器原点，`ToClient` 后落在窗口左上角，点击必然无效。

### 修改要求

1. 地图节点坐标改为优先从**可见子节点**（图标 / Hitbox）取可见点击点，复用已有的 `NativeUi.TryVisibleClickPoint`（手牌 holder 的做法）。
2. 矩形面积为 0，或转换后的点不在客户区内容范围内时返回 `null`，不要返回 `(0,0)` 或容器原点。
3. `observe` 中该节点若没有有效坐标，不要给出可执行选项（或标记 `enabled=false`），让调用方明确知道"这个节点点不了"。

### 验收

- 地图上点击 boss 节点能正常进入 boss 战（`status=traveling`，`screen` 从 `map` 变为 `loading/combat`）。
- 普通节点、休息点、商店、宝箱节点的点击位置不回归（与人工点击位置一致）。

---

## 2. 角色选择屏读不到角色列表，永远 loading（P0，流程卡死）

### 现象

- 单人新局，`menu:standard` 点击后进入角色选择屏。
- 屏幕上角色卡已完整渲染（截图可见"储君 75/75"等卡片），但 `observe` 连续 30 秒以上返回：
  ```
  phase=character_select, waitingReason=character_select_loading, options=[]
  ```
- 期间无任何选项可操作，agent 只能空等。

### 定位

- [src/Actions/ObserveView.cs](../src/Actions/ObserveView.cs) 第 343 行：
  `menu.Characters.Count == 0` 时直接 `Waiting(run, "character_select_loading", 250)`，没有超时或兜底。
- [src/Reading/ClrmdStateReader.Menu.cs](../src/Reading/ClrmdStateReader.Menu.cs) 第 175-238 行 `ReadCharacterSelect`：
  - 依赖 `FindInstances("MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect.NCharacterSelectButton")`（最多 16 个）
  - 依赖 `_charButtonContainer` 的**原生**子节点遍历（`NativeUi.Children`）
  - 依赖 `NativeUi.NativePtr` 把托管实例映射到原生节点

任一环节为空（类型名变体、容器字段为空、原生子节点尚未挂树、映射失败），`Characters` 就是空列表，且没有错误信息。

### 修改要求

1. 增加兜底来源，至少覆盖以下两种：
   - `_charButtonContainer` 的托管子节点（`GetChildren` / 容器自身的子节点列表）而不是只走原生遍历；
   - 用 `_selectedButton` 或屏上已存在的按钮节点反推角色列表。
2. `menu` 负载里补充诊断字段：`layerType`（实际顶层类型名）、`characterCount`、`containerNative` 是否为 0，便于线上定位。
3. 若确实读不到角色（而不是加载中），不要无限返回 `loading`：给出 `ok=true` 但 `options=[]` + 明确 `waitingReason=character_select_unreadable`（或 error 字段），让调用方能止损并上报，而不是静默死等。

### 验收

- 进入角色选择屏后 2 秒内，`observe` 返回 `phase=character_select`，`options` 含 `char:0..N`，`also` 含 `char:confirm`。
- 能完成"选角色 → 开始游戏"全流程（`char:N` → `char:confirm` → 进入地图）。

### 复验（`c8e758c`，2026-11-29 13:34，仍未修好）

- 失败后回到角色选择屏，`observe` 持续返回（agent 日志刷了 10 次 `等待 2000ms（character_select_unreadable）`）：
  ```
  phase=waiting, interactive=false, waitingReason=character_select_unreadable, options=[]
  ```
- 同一时刻 `/api/run.menu` 诊断字段：
  ```
  layerType=NCharacterSelectScreen, characterContainerNative=true,
  characterButtonHandles=0, characterContainerChildren=7, charactersUnreadable=true,
  buttons=[confirm@1318,552, back@46,554], canConfirm=true
  ```
- 结论：诊断生效了（不再死等 loading），但**角色列表仍为空**——原生容器有 7 个子节点，
  托管按钮实例扫描为 0，兜底没有把原生子节点转成角色项。
- 人工点击 (1318,552) 确认（默认已选铁甲战士）可正常开局，说明屏上确实有选中角色。

修改要求补充：

1. `characterButtonHandles==0` 时直接从 `_charButtonContainer` 的原生子节点生成 `char:0..N`
   （不必依赖托管实例映射），角色名/血量可从子节点矩形位置或按钮实例字段补齐。
2. `canConfirm=true` 时至少给出 `char:confirm`，哪怕角色列表读不到，也别让整屏不可交互。
3. 复验标准同前，必须在真实"失败后重开"路径上验证（这次就是该路径）。

---

## 3. 多人宝箱 / 地图投票缺少"等待队友"语义（P1，导致重复决策）

### 现象

- 多人局宝箱选择、地图选路时，其他玩家尚未操作，桥仍返回 `interactive=true` 且带完整选项。
- agent 只能按"可操作"处理，模型反复输出同一条决策、反复点击同一个目标；直到队友操作完成才恢复。

### 定位

- 宝箱：奖励栈读取未区分"本地已选/等待其他玩家"。
- 地图：多人局是投票（`NMultiplayerVoteContainer`），投票期间 `IsTraveling=false`，桥仍把节点当作可选。

### 修改要求

1. 宝箱界面：本地玩家已选完但还有队友未选时，返回 `waiting=true`、`waitingReason=waiting_other_players`、`retryAfterMs≈500`，不给可执行选项。
2. 地图投票：投票已提交但尚未全员就绪时，同样返回 `waiting_other_players`（或 `vote_pending`），`interactive=false`。
3. 若能读到票数，建议在 `data` 里补 `votes`（人数/已投数），便于上层判断。

### 验收

- 多人宝箱：本地选完后 `observe.interactive=false` 且 reason 为 `waiting_other_players`；队友选完后恢复 `interactive=true`。
- 多人地图：投票后 `interactive=false`；全员就绪、开始移动时恢复为 `map_traveling`。

---

## 4. 默认 PostMessage 通道下键盘选牌全部失效（P0，战斗不可用）

- 发现版本：按 `96e8383` 源码重建的 `bin/Debug/net10.0-windows/GameBridge.exe`（2026-11-29 实机）

### 现象

- 单人局战斗内，所有 `play:<uid>` 都返回：
  ```
  {"ok":false,"status":"failed","reason":"verify failed: card still in hand, energy unchanged, target hp unchanged"}
  ```
- 与模型决策无关：直接调接口打一张**不需要目标**的牌也一样失败：
  ```
  POST /api/act {"id":"play:2399922418920"}   # DEFEND_REGENT，target=self
  → failed / card still in hand
  ```
- 日志可见「键盘走 post、点击已降级到 sendinput」的混合状态：
  ```
  [input] post Key key 2 vk=0x32 hold=35ms
  [input] post Button click left down at 1021,475
  [seq] status=failed card=STRIKE_REGENT energy=3->3 reason=verify failed: card still in hand ...
  [input] 后台通道对 Button 连续 2 次未验证，该类操作回退到 SendInput（会抢前台并移动光标）
  [input] sendinput Button click left down at 1021,475
  [seq] status=failed ...  # 卡没被选中，点敌人自然无效
  ```
- `/api/status` 同时刻为：
  ```
  inputMode=auto, inputChannel=sendinput, inputFallbacks=1, inputForcedOps=["Button"], foreground=false
  ```
- 对照：22:20 之前（`a3448ca` 之前）的构建全部走 `SendInput`（日志带 `screen=...`），`play:` 正常。

### 根因分析

- `FallbackPolicy` 按「操作类」累计未验证次数，而一次 `play` 的实际顺序是 `Key`（选牌）→ `Button`（点目标）。
  验证失败只记到了 `Button` 上，`Key` 永远停留在 `PostMessage`。
- 这游戏（Godot）在窗口非前台时收不到投递的 `WM_KEYDOWN`（`foreground=false` 时复现），
  于是卡永远选不中；`Button` 即使降级到 `SendInput`，选不中牌时点击敌人也不会有任何状态变化。
- README/文档里"游戏真在后台时 post 是否仍生效未验证"这一条，实测结论是**键盘不生效**。

### 修改要求

1. **按 act 而不是按操作类降级**：一次 `act` 验证失败时，把它用到的所有通道类（含 `Key`）都记一次未验证；
   同一 act 连续 2 次未验证后，整条 act（按键 + 点击）改用 `SendInput` 重放。
2. 或退一步：`Key` 类也纳入 `FallbackPolicy` 计数，连续 2 次未验证即降级。
3. `SendInput` 重放前要 `EnsureForeground` 成功才发（现有逻辑保留），并允许 `--input sendinput` 直接规避。
4. 建议 `/api/status` 或 act 日志里输出"本次 act 各步骤实际走的通道"，便于一眼定位这类混合通道问题。

### 验收

- 游戏在后台、`--input auto` 下：连续 2 次 `play:` 失败后，第 3 次能成功出牌（整条 act 降级到 `SendInput`）。
- `--input sendinput` 下 `play:` 稳定成功（回归旧行为）。
- 游戏在前台时，`post` 通道若确实可用，不受影响、不误降级。

---

## 5. 休息处升级选卡（NDeckUpgradeSelectScreen）预览态确认/取消无坐标（P0，流程卡死）

- 发现版本：`df89112`（2026-11-29 实机，单人局 `rest:SMITH`）

### 现象

- 休息处点 `rest:SMITH` 进入选卡屏，选中一张牌后进入**升级预览层**（牌面对比 + 右侧绿色确认按钮）。
- 之后所有动作都无效，agent 只能反复 wait：
  ```
  执行 card_select:0 → selected
  执行 card_select:confirm → failed（preview confirm button coordinate unavailable）
  执行 card_select:cancel  → applied_but_unverified（declared transition 'card_select:closed' not observed）
  ```
- 桥日志里 cancel 的点击坐标在窗口外：
  ```
  [input] click left x1 client=-85,552 screen=440,609
  ```

### 实测数据

- `/api/run` 的 `cardSelect`：
  ```
  kind=NDeckUpgradeSelectScreen, minSelect=1, maxSelect=1, selectedCount=1, previewActive=true
  confirmScreen=null, previewConfirmScreen=null, cancelScreen={x:-85,y:552}
  ```
- 截图（`/api/capture`）确认：预览层右侧确实有绿色确认按钮，人工用 `POST /api/input/click {"x":1322,"y":559}`
  点击后升级立即生效（`STRIKE_IRONCLAD upgraded=true`，screen 回到 `rest`）。
  即坐标可点，只是桥没读出来。

### 定位

- [src/Reading/ClrmdStateReader.Screens.cs](../src/Reading/ClrmdStateReader.Screens.cs#L794-L796) 用固定字段名读按钮：
  ```csharp
  ConfirmScreen = TryNativeCenter(h.ReadAddr(screen, "_confirmButton")),
  PreviewConfirmScreen = TryNativeCenter(h.ReadAddr(screen, "_previewConfirmButton")),
  CancelScreen = TryNativeCenter(h.ReadAddr(screen, "_closeButton")),
  ```
  `NDeckUpgradeSelectScreen` 上这三个字段至少有两个读不到/位置失真（`_closeButton` 给出窗口外 x=-85）。
- [src/Actions/ScreenActions.cs](../src/Actions/ScreenActions.cs#L359-L378) 预览态只认 payload 里的两个坐标，
  都为空就直接 `Fail("preview confirm button coordinate unavailable")`，没有兜底。
- `observe` 仍把 `card_select:confirm` / `card_select:cancel` 标为 `enabled=true`，agent 会一直重试。

### 修改要求

1. 按钮坐标改为**多来源兜底**：固定字段 → 预览层的原生子节点按类型名/位置扫描（右侧居中、绿色确认样式）→
   与 `TryMapPointCenter` 同样的"矩形∩虚拟屏中心 + 原点兜底"策略；读不到就返回 `null` 而不是窗口外坐标。
2. 所有按钮坐标出口统一做客户区范围校验（x/y 落在 `Window.ClientRect` 内），越界即视为不可用。
3. `observe` 里坐标不可用的 `card_select:confirm` / `card_select:cancel` 标 `enabled=false` 并给原因，
   避免 agent 反复点。
4. 若预览态确实无法确认，给专用错误码（如 `preview_confirm_unavailable`），让上层能止损而不是无限 wait。

### 验收

- 休息处升级：选牌 → 预览 → `card_select:confirm` 一次成功，牌变为 `upgraded=true`，screen 回到 `rest`。
- 预览态 `card_select:cancel` 能真正退回选卡屏（或明确 `enabled=false` + 原因）。
- 其它使用 `NDeck*` 选卡屏的场景（事件/商店删牌等）不回归。

---

## 6. 敌人点击坐标偏移，导致出牌全部验证失败（`847628a` 引入）

### 现象

`c8e758c` 之后（`847628a` 敌人定位改为托管字段锚点）所有 `play:<uid>` 都返回：

```
verify failed: card still in hand, energy unchanged, target hp unchanged
```

桥日志（`POST /api/act` body `{"id":"play:...","target":"enemy:..."}`）：

```
[input] move client=680,305 screen=1185,354
[input] key 1 vk=0x31 hold=35ms
[input] click left x1 client=618,336 screen=1123,385
[input] click right x1 client=680,305          ← 验证失败后的清理
[seq] step=0 status=failed card=STRIKE_IRONCLAD energy=3->3
```

### 定位结论：点击坐标本身偏了

同一战斗、同一敌人（`screenSource=bounds`）：

| | client 坐标 |
|---|---|
| `/api/run` 给的第 1 个敌人 `screen` | **618, 336** |
| 截图实测敌人体中心（1361×764 客户区） | **约 730, 400** |

手工验证（游戏在前台）：

1. `POST /api/input/key {"key":"1"}` → `/api/run` 的 `targeting=true`（键盘选牌正常，游戏收到了按键）
2. `POST /api/input/click {"x":618,"y":336}` → `targeting` 变 false，手牌 5 张、敌人 29/29 不变（点空了，取消瞄准）
3. `POST /api/input/click {"x":730,"y":400}` → 手牌 5→4、敌人 29→23（打击命中）、`targeting=false`（正常出牌）

即：**键盘选牌、鼠标点击、验证逻辑都正常，唯一错的是 `/api/run`、`observe` 里敌人 `screen` 坐标，
实际点击落点比敌人偏左约 100~110px、偏上约 60~70px**，点击落在空白处会取消瞄准；`observe` 仍把
`targets` 标为可用，agent 会一直重试。

### 建议排查方向

- `847628a` 把敌人坐标改成托管字段锚点后，锚点取的是哪个矩形/字段？是否用了
  `_bounds` 的左上角或父容器局部坐标，而不是 `Bounds.Center` 的屏幕坐标？
- 4 个敌人偏移量近似一致（都约 +100/+65），更像统一锚点/容器偏移，而不是单个敌人的读取误差。
- 出牌流程建议加一道兜底：`SelectCard` 后若 `targeting==false`，别继续点击，直接返回
  `not_ready`（现在会点空、然后被验证为 failed，白白消耗一次机会）。

### 验收

- 同一战斗 `observe` 的 `targets[].screen` 与截图上敌人身体中心误差 ≤ 20px。
- `play:<uid>` 对需要目标的牌一次成功（`status=played`，能量与敌人 HP 同步变化）。

### 复验（`6f46d3a` centerpos 之后，2026-11-29 22:56，**仍未修复**）

新桥 `/api/run` 已是 `screenSource=centerpos`，但坐标基本没变，点击仍落空：

| 敌人 | 桥报 client | 实际可命中 client | 偏差 |
|---|---|---|---|
| slot 0 | 618, 342 | 约 730, 400 | +112, +58 |
| slot 2 | 965, 355 | 约 1070, 440 | +105, +85 |

复验方法（游戏已在前台，排除了切前台干扰）：

1. `POST /api/input/key {"key":"1"}` → `targeting=true`
2. 点桥报坐标 (618,342) → `targeting` 变 false，手牌/能量/敌人血量全不变（点空、取消瞄准），
   与 `play:` 返回的 `verify failed` 一致
3. 点 (730,400) → 牌打出（打击被 `SKITTISH` 的 6 格挡吃满，所以敌人不掉血，但手牌 4→3）
4. 点 (1070,440) → 熔融之拳命中 slot 2：28→20，手牌 3→2

结论：`%CenterPos` 读到的值与画面实际位置仍差约 (+110, +60~85)，不是"瞬时读取时序"问题，
每次都在同一位置失败、同一位置成功。建议检查 `%CenterPos` 是否取自 `NEnemy` 父节点局部坐标
或未叠加某个容器/画布偏移（4 个敌人偏差方向一致，更像统一的容器偏移而不是单点误差）。

### 已修复（`779a460`，2026-11-29 23:05 复验通过）

`779a460 fix: 敌人坐标改用 NCreature 缓存 global_transform（修正缩放容器 pivot 偏移）` 之后：

```
slot 0: 720,399   slot 1: 886,421   slot 2: 1067,413   slot 3: 1248,406
```

与实测位置一致（此前为 618,342 / 784,363 / 965,355 / 1145,349）。语义出牌复验：

```
POST /api/act {"id":"play:...","target":"enemy:..."} → {"ok":true,"status":"played"}
手牌 5→4，敌人 HP 29→23
```

本条关闭。

处理（2026-11-29）：判断正确，就是**统一的容器偏移**。旧实现用原生 parent 链累加位置，
丢掉了 Control 缩放时的 `pivot_offset`——多怪时游戏把相机/敌人容器整体缩小（pivot 在屏幕中心 (960,540)），
漏掉 `pivot*(1-scale)` 就会统一偏左上，量级正好是观测到的 ~(150,90) 虚拟像素（scale≈0.84）。
现改为优先读 **NCreature 自身缓存的 `global_transform`（`0x3e8`）** 作为变换（渲染真值，含 pivot），
链累加只兜底；`diagnose` 会打印 `frame=cached|chain`、global/chain 对比。**需实机复验。**

---

## 7. 遗物/事件触发的选牌屏不返回任何选项，observe 永久不可交互（P0，流程卡死）

- 发现版本：2026-12-01 实机（单人铁甲战士，事件拾取遗物"铅制镇纸"）

### 现象

事件里选 `event:0`（拾取"铅制镇纸"）→ 结果 `selected`，随后弹出该遗物触发的选牌屏
（截图：标题"选择一张牌"，2 张无色牌，底部"跳过"）。此时 `observe` 持续返回：

```
phase=card_choice, interactive=false, options=[], also=[], waitingReason=null, retryAfterMs=null
```

agent 侧只能打 `等待 500ms（card_choice）`，无限空转（本次连刷 30 秒以上），无法选牌也无法跳过。

### 定位

- [src/Reading/ClrmdStateReader.Run.cs](../src/Reading/ClrmdStateReader.Run.cs#L185-L186)：
  仅当 `screen == "card_reward"` 时读 `ReadCardReward(overlayTop)`。
- [src/Reading/ClrmdStateReader.Run.cs](../src/Reading/ClrmdStateReader.Run.cs#L686-L716) `ReadCardReward`
  只读 `NCardRewardSelectionScreen._options` 与 `_cardRow` 原生子节点。
  遗物/事件触发的选牌复用了同一屏类型，但选项来源不是 `_options`，于是 `Options=[]`。
- [src/Actions/ObserveView.cs](../src/Actions/ObserveView.cs#L996-L1030) `BuildCardChoice`：
  payload 为空时仍返回 `phase=card_choice` + 空 options，没有 `Waiting`/`WaitingReason`。
  `ObserveView.Build` 因此算出 `interactive=false`，调用方却无法区分"等待"与"读不到"。

### 修改要求

1. 增加遗物/事件选牌的选项来源：`_options` 为空时，从 `_cardRow` 的原生子节点枚举选项
   （数量即选项数，坐标沿用现有 holder 中心逻辑），或从遗物/事件的卡牌奖励字段反推卡 id。
2. 至少给出可执行的 `card:0..N` 与 `skip`（跳过按钮），保证能推进流程。
3. 完全读不到选项时不要返回空 options 的 card_choice：给 `supported=false` +
   `waitingReason=card_choice_unreadable`（或 ok=false + 明确 code），让调用方能止损并上报。

### 验收

- 触发"铅制镇纸"选牌后 2 秒内，`observe` 返回 `card:0`、`card:1` 与 `skip`，且 `interactive=true`。
- 选一张或点跳过都能离开该屏，流程继续。

---

## 8. 手牌运行时费用/可打出状态未反映实际值，play 连续 verify failed（P0，战斗空转）

- 发现版本：2026-12-01 实机（两局共两次，均在战斗内）

### 现象

模型按 `observe` 返回的 `cost` 与 `enabled` 规划出牌，实际连续失败：

```
play:<uid> → failed（verify failed: card still in hand, energy unchanged, target hp unchanged）
```

- 14:43 一回合内 5 连失败（模型换牌继续试：耸肩、防御、打击、痛击全部打不出）；
- 14:58 又一次 5 连失败（打击×2、剑柄打击），只能等 agent 屏蔽后结束回合。
- 同屏截图（客户区 1361×764）：能量 2/3，手牌"防御"牌面显示费用 **2**、"打击"显示 1，
  与桥给出的 `cost=1`、`enabled=true` 不一致——说明运行时费用修正没有被读到。

### 定位

- [src/Reading/ClrmdStateReader.cs](../src/Reading/ClrmdStateReader.cs#L494-L540)：`currentCost`
  由 `_base` + `_localModifiers` 重放；第 533 行注释自己写明"全局 hook 无缓存字段，略（见报告）"。
  因此全局 hook / 外部效果产生的费用修正（加费、减费、禁打）不会进入 `CurrentCost`。
- [src/Reading/ClrmdStateReader.cs](../src/Reading/ClrmdStateReader.cs#L597)：
  `playable = currentCost <= energy && ...` 基于错误费用推导，给出 `Enabled=true` 的假象。
- [src/Actions/SequencePlayer.cs](../src/Actions/SequencePlayer.cs#L286-L288)：同样按 `card.Playable`
  判定，失败时只回通用 verify 文案，上层无法得知"费用不足/被禁打"。

### 修改要求

1. 读取当回合实际生效费用（卡牌上已结算的费用字段）；若只能重放，需把全局 hook 产生的修正算进去。
2. 读不到实际费用时 `Playable` 宁可按 fail-closed 处理（false/null 并给 reason），不要给 true。
3. act 失败时返回可判别错误码，如 `card_unplayable`（附 currentCost/energy）替代统一 verify 文案。

### 验收

- 费用被修改的局面下，`observe` 的 `cost` 与实际牌面一致；打不出的牌 `enabled=false`。
- agent 不再出现"连续多张牌 invalid play → 5 次失败"的空转。

---

## 9. 多人局队友状态（HP/格挡/buff）完全未输出（P1，影响决策）

### 现象

- 多人局中 `observe.combat` 只有本地玩家的 `player` 和 `enemies`；`/api/run` 的 `combat` 另有 `playerCount`，
  但两边都没有队友（`_allies`）的 HP、格挡、powers、意图字段。
- agent 无法判断队友是否残血、身上有无力量/虚弱/易伤，也就无法做"集火 / 保人 / 等队友补刀"这类决策。
  系统提示词只能让模型"不要假设队友会替你承担成本"，但数据上根本看不到队友。

### 定位

- [src/Contracts/CombatSnapshot.cs](../src/Contracts/CombatSnapshot.cs#L21-L26)：只有
  `PlayersReadyToEndTurn`、`PlayerCount`、`Player`、`Enemies`，没有 allies 列表。
- [src/Reading/ClrmdStateReader.cs](../src/Reading/ClrmdStateReader.cs#L322-L376)：战斗读取只
  `ResolveLocalPlayer`（本地玩家）+ 遍历 `_enemies`；`_allies` 仅用于人数与 hook 迭代，没有逐人快照。
- [src/Actions/ObserveView.cs](../src/Actions/ObserveView.cs#L584-L604)：`targets` 只由 `combat.Enemies` 生成。

### 修改要求

1. `CombatSnapshot` 增加 `Allies`（队友列表，元素至少含：`combatId`、`character`、`hp`、`maxHp`、
   `block`、`powers`（id + amount）、`alive`）。本地玩家仍保留在 `Player`，不要改现有字段语义。
2. `/api/run` 与 `observe` 输出该列表（`combat.allies`；`observe` 可放顶层 `allies` 或 `combat.allies`，
   二选一即可，需在响应里稳定存在）。
3. 单人局返回空数组 `[]`，不要省略字段；`playerCount` 保留。
4. 队友的 powers 数量与顺序应与游戏内一致（与敌人 `powers` 同样的读取方式）。

### 验收

- 多人局 `observe` 返回 `allies`，每名队友的 HP/格挡/powers 与游戏画面一致；
- 单人局 `allies=[]`，现有调用不回归；
- 队友死亡后列表项仍可识别（`alive=false` 或从列表移除，行为需固定并写进文档）。

---

## 10. 卡牌奖励三选一缺少「跳过/替代选项」（P1，影响卡组质量，已实现）

### 现象

- 战斗后打开卡牌奖励三选一（`phase=card_choice`），`observe` 只有 `card:0..2`，没有任何跳过入口：

  ```
  阶段: card_choice
  选项:
  - card:0 [card] BLUDGEON ...
  - card:1 [card] PILLAGE ...
  - card:2 [card] CINDER ...
  ```

- 游戏画面该屏有「跳过」按钮（`CardReward.CanSkip=true` 时），有重掷/牺牲类遗物时还会多出对应按钮；
  agent 看不到也点不到，只能强行拿一张牌，污染卡组。
- `/api/run` 的 `cardReward.alternativeCount` 有值，但 observe 不暴露可执行选项，也没有按钮坐标。

### 定位

- `src/Actions/ObserveView.cs` `BuildCardChoice`：只把 `payload.Options` 映射成 `card:<i>`，完全没有 alternatives。
- `src/Reading/ClrmdStateReader.Run.cs` `ReadCardReward`：`_extraOptions` 只读了数量（`AlternativeCount`），
  没读 `OptionId`，也没读 `_rewardAlternativesContainer` 的原生子节点坐标。
- 游戏侧（full-decomp）：
  - `NCardRewardSelectionScreen._extraOptions`（`IReadOnlyList<CardRewardAlternative>`）+ `_rewardAlternativesContainer`
    （按钮容器，子节点顺序 = `_extraOptions` 顺序）；`OnAlternateRewardSelected(index)` 即点击第 index 个替代按钮。
  - `CardRewardAlternative.Generate`：`CanSkip` 时插入 `Skip`，`CanReroll` 时插入 `REROLL`，
    遗物（如 Pael's Wing）还会追加 `SACRIFICE` 等。
  - 文案：`new LocString("card_reward_ui", "OPTION_" + OptionId.ToUpperInvariant() + ".name")`。
  - 该屏没有返回/后退按钮：`UseSharedBackstop=true` 只是遮罩层，不是可点按钮。

### 修改要求

1. `CardRewardPayload` 增加 `Alternatives`：每项含 `index`、`optionId`（SKIP / REROLL / SACRIFICE …）、
   `screen`（`_rewardAlternativesContainer` 第 index 个原生子节点中心）。
2. observe `BuildCardChoice` 输出：
   - `optionId=SKIP` → `skip`（`kind=skip`，label 用 `card_reward_ui/OPTION_SKIP.name` 的本地化文案）；
   - 其他 → `card_alt:<index>`（`data.optionId` + 本地化标题）；
   - 按钮坐标读不到时**不输出**该项（fail-closed，别给点不到的动作）。
3. `/api/act` 支持 `skip`（= 跳过本次卡牌奖励）与 `card_alt:<index>`；成功判据沿用"离开该屏/屏幕变化"。
4. 不要输出 `back`：该屏游戏内确实没有返回按钮。

### 验收

- 有 Skip 的卡牌奖励屏：`observe` 出现 `skip`，点击后离开该屏且卡组数量不变；
- 有 REROLL / SACRIFICE 时同样可见可点，标题是游戏内中文文案；
- 没有 alternatives 时不回归（只有 `card:0..N`）。
- 其余相位已覆盖跳过/返回的保持现状：`reward_choice(skip)`、`card_select(confirm/cancel/skip)`、
  `relic_choice(relic:skip)`、`rest(rest:skip)`、`treasure(treasure:skip)`、`shop(shop:leave)`、
  `event(proceed)`、`character_select(char:back)`、`menu/pause/modal` 的按钮。

### 实现说明（2026-12-04）

- `CardRewardPayload.alternatives[]`（`index` / `optionId` / `screen`）由 `ReadCardReward` 读
  `_extraOptions[i].<OptionId>k__BackingField` 与 `_rewardAlternativesContainer` 第 i 个子节点中心得到；
  `alternativeCount` 保留为 `alternatives.length`。
- observe 的 label 通过 `LocTextService.Lookup("card_reward_ui", "OPTION_<大写>.name")` 在桥内解析
  （`ObserveView.Build(run, localize)`）；无 PCK 时回落 `optionId`。坐标 `null` 的替代项不输出。
- `DecisionActions` 的 `skip` 按当前屏幕分流：`card_reward` → `RunActions.SkipCardReward()`（点 SKIP），
  其余屏幕仍走 `SkipRewards()`；`card_alt:<i>` → `PickCardAlternative(i)`。
- `Expected.CardRewardTaken` 增加"选项 id 换批"判据，REROLL 原地刷新（数量不变）也能判定成功。

---

## 11. 角色选择没有角色名称（P1，无法按目标选角色，已实现）

### 现象

- 角色选择屏 `observe` 的 7 个选项全是 `char<i>`，没有任何角色 id/名称：

  ```
  阶段: character_select
  菜单: 层 character_select | 有存档 否 | 已选角色 char0 | 可开始 是 | 进阶 0
  选项:
  - char:0 [character] char0 id=char0 locked=false selected=true random=false
  ...
  - char:6 [character] char6 id=char6 locked=false selected=false random=false
  ```

- agent 只能按序号盲选；用户注入的"玩铁甲战士"这类目标无法执行，也无法在日志里复盘选了谁。

### 定位

- `src/Reading/ClrmdStateReader.Menu.cs` `ReadCharacterSelect`：托管按钮映射 `byNative` 为空
  （诊断字段 `characterButtonHandles=0`）时走兜底二，直接用 `_charButtonContainer` 原生子节点 +
  `NativeCharacterLabel(节点名)`；节点名是 `CharacterSelectButton`，被规则退化成 `char<i>`。
- 现有诊断只有 `characterButtonHandles`（= `byNative.Count`），分不清是"没扫到托管实例"
  还是"扫到了但 `NativePtr` 映射失败"。
- 游戏侧（full-decomp）：
  - `NCharacterSelectButton._character`（`CharacterModel`）→ `ReadModelEntry` 即真实 id（如 `IRONCLAD`）；
    `IsRandom` / `IsLocked` / `IsSelected` 都是托管字段。
  - 容器顺序 = `ModelDb.AllCharacters`（IRONCLAD / SILENT / REGENT / NECROBINDER / DEFECT / FOOL）+ 末尾随机按钮；
    随机按钮是 `NCharacterSelectScreen._randomCharacterButton`（直接读该字段判定，不要靠数量猜）。
  - 名称/描述：pck 的 `characters` 表，key = `<ID>.title` / `<ID>.description`
    （与游戏 `CharacterModel.CharacterSelectTitle/Desc` 一致）。

### 修改要求

1. 诊断拆分：分别输出 `managedHandles`（`FindInstances` 数量）与 `nativeMapped`（`NativePtr` 非 0 数量），
   定位映射断点。
2. 托管实例可达时：`id = _character → ReadModelEntry`，`isRandom/isLocked/isSelected` 照旧。
3. 托管实例不可达时的兜底：`_charButtonContainer` 原生子节点按 `ModelDb.AllCharacters` 顺序补 id
   （角色模型可从 `ModelDb._contentById` 静态字典筛 `CharacterModel` 得到），
   `_randomCharacterButton` 对应的子节点标 `random=true`；不要在桥里硬编码中文名。
4. `/api/text` 增加 `table=characters`；observe 选项输出：`label` = 本地化名称（如「铁甲战士」），
   `data.id` = 真实 id（如 `IRONCLAD`），`data.name` = 本地化名称；`menu.selectedCharacter` 同步为真实 id。
5. 不再把 `char<i>` 当角色 id（可以保留 `data.index`）。

### 验收

- 角色选择屏每个角色选项都带真实 id 与中文名，随机按钮 `random=true`；
- 选中项与画面高亮一致，`menu.selectedCharacter=IRONCLAD`（以实际选中角色为准）；
- `char:N` 选角 → `char:confirm` 开局全流程正常，含"失败后重开"路径。

### 实现说明（2026-12-04）

- 诊断字段：新增 `characterManagedHandles`（堆扫描/后缀扫描命中数）；
  `characterButtonHandles` 保留原语义 = NativePtr 映射成功数（即需求里的 nativeMapped）。
- `ModelDb.AllCharacters` 是**计算属性**（ClrMD 不能调用方法），`ModelDb._contentById` 只能给角色集合、
  给不出顺序，因此兜底二在桥内镜像 `AllCharacters` 的固定 6 个模型 id（`IRONCLAD`/`SILENT`/`REGENT`/
  `NECROBINDER`/`DEFECT`/`FOOL`），再配合 `_randomCharacterButton._character` 得到随机 id。
- 选中 id 一律从屏字段 `_selectedButton._character` 直读（不依赖堆扫描）；observe 的 label/data.name
  用 `/api/text` 同源的 `characters` 表 `<ID>.title` 解析，`data.id` 为真实模型 id，`data.index` 保留位置。

---

## 12. observe 的敌人目标缺槽位，指向性药水无法指定目标（P2，已实现）

### 现象

- agent 使用指向性药水（如火焰药水）时按约定传 `target="enemy:<uid>"`，但桥的 `ActPotion`
  只把 target 当**整数敌人槽位**解析（`int.TryParse`），字符串解析失败变成 null，
  最终固定命中"第一个存活敌人"；多敌人时会打错目标。
- observe 的 `targets[].data` 目前没有 `slot`，agent 无法把 `enemy:<uid>` 映射成药水需要的槽位。

### 定位

- `src/Actions/DecisionActions.cs` `ActPotion`：`int? targetSlot = int.TryParse(target, out int t) ? t : null;`
- `src/Actions/ObserveView.cs` `BuildCombat`：targets 只输出 hp/maxHp/block/powers/intent 等，无 slot。
- `src/Actions/ScreenActions.cs` `PickPotionTarget` 依赖 `EnemySnapshot.Slot`。

### 修改要求

1. observe 的每个 target `data` 增加 `slot`（`EnemySnapshot.Slot`，整数）。
2. `/api/act` 的 `potion:use:<slot>` 继续接受整数 target；可选支持 `enemy:<uid>` 字符串
   （桥内解析成对应敌人槽位），便于 agent 直接用目标 id。
3. 可选（非必须）：observe 把腰带药水直接输出为 `potion:use:<slot>` / `potion:discard:<slot>`
   选项；agent 侧已做去重兼容，不会重复添加。

### 验收

- 多敌人战斗：指定第二个敌人使用指向性药水，效果确实落在该敌人上；
- targets 里每个敌人都有 `slot`，且与 `potion:use` 的 target 槽位一致。

### 实现说明（2026-12-04）

- observe `targets[].data` 新增 `slot`（`EnemySnapshot.Slot`），与 `/api/state` 的 `enemies[].slot` 同源。
- `potion:use:<slot>` 的 `target` 仍接受整数槽位；新增 `enemy:<uid>` 解析——从当前战斗快照按 uid
  找存活敌人再取其 `slot`，找不到返回 `target_not_found`，状态读失败返回 `state_read_failed`；
  其他字符串返回 `bad potion target`（不再静默退化成"第一个存活敌人"）。
- 该项为可选实现（agent 侧已有 `potionTarget()` 用 `targets[].data.slot` 自行换算），两者可同时工作。
  修改要求第 3 条（observe 直接输出 `potion:use` 选项）**决定不做**：agent 侧已合成并去重，
  桥侧再输出会造成重复选项，非缺陷，无需再改。
- 待办：仍缺"多敌人用指向药水命中指定目标"的实机复验。

---

## 13. 事件结束后「前进」按钮读不到坐标，event:0 无法点击（P0，已实现）

### 现象（2026-12-07 实机，游戏 v0.114.0）

- observe 返回 `phase=event_choice`、`options=[event:0]`（`kind=proceed`、`data.proceed=true`），`interactive=true`；
- 游戏画面是事件结束态，右下角显示「前进」按钮；
- 执行 `event:0` 返回 `failed: event option 0 has no clickable coordinate`，可稳定复现；
- agent 只能反复等待，最终触发卡相位止损。

### 定位

- `ClrmdStateReader.Screens.cs:ReadEventPayload()` 的 `finished` 分支固定用
  `ReadChildrenCenters(ReadAddr(layout, "_optionsContainer"), 1)` 取第一个子节点中心；
- 实际事件结束态的「前进」按钮不在 `_optionsContainer` 子节点里（或该布局下 `_currentScene`/`_optionsContainer` 读取失败），
  导致 `screens` 为空、`EventOptionInfo.Screen=null`；
- `ScreenActions.ChooseEventOption()` 对 `option.Screen is null` 直接 fail，没有兜底。

### 要求

1. `finished` 分支不要只依赖 `_optionsContainer`：优先读取 `NEventLayout` 的 proceed / continue 按钮
   （字段名按 v0.114.0 实际节点确认），读不到再退回容器子节点。
2. 兜底：在事件布局子树内扫描 `NEventOptionButton`（`FindInstances` 限定 `_event` 模型），
   取 `IsProceed=true` 的按钮中心；仍读不到才返回 null。
3. 保持 fail-closed，不得用固定坐标或容器中心猜测。
4. 若 0.114.0 调整了事件布局类型名（`NEventLayout`/`NAncientEventLayout`/`NCombatEventLayout` 判定失效），
   需同步修正 `kind`，避免误走 `custom` 分支。

### 验收

- 事件结束画面下 observe 的 `event:0` 带 `data.proceed=true`，动作返回 `applied`/`clicked`；
- 普通事件多选项的坐标与点击不受影响；
- 事件战斗（`event_combat`）与远古事件布局均可正常选择并前进。

### 实现说明（2026-12-08）

- 要求 1 的字段不存在：v0.114.0 `NEventLayout` 没有独立的 proceed/continue 按钮字段——
  `NEventRoom.SetOptions()` 在 `IsFinished` 时构造 `new EventOption(model, Proceed, "PROCEED", isProceed:true)`
  并 `Layout.AddOptions()`，按钮仍是 `_optionsContainer` 里的普通 `NEventOptionButton`。
  因此保留"优先读容器子节点"；`ClrReadHelper.Field()` 本就沿继承链查字段，`NAncientEventLayout`/
  `NCombatEventLayout` 读基类 `_optionsContainer` 不受影响。
- 要求 2：新增 `FindProceedButtonScreen()` 兜底——`FindInstances(NEventOptionButton, "_event"==模型)` →
  `<Option>k__BackingField` → `Option.<IsProceed>k__BackingField==true` → `TryNativeCenter(button)`；
  仅在容器坐标读不到时执行（避免普通读取每帧堆扫描）。FakeMerchant 不走此路径（用 `_proceedButton`）。
- 要求 3：兜底同样 fail-closed，扫不到保持 `screen=null`，`event:0` 继续明确拒绝，不猜坐标。
- 要求 4：`kind` 判定增加基类链兜底（运行时类型名未命中时，按基类 `NCombatEventLayout`/`NAncientEventLayout`/
  `NEventLayout` 归一），避免布局子类改名/新增时误走 custom 分支。
- 验证：构建 0 错误（2 条既有可空性警告）；SeqTest 297 断言全绿（读取层兜底无法用假读器覆盖）。
- 待实机复验：普通事件结束态（当前存档是 FakeMerchant，其 proceed 由第 14 条单独覆盖，不经过本兜底）。

---

## 14. 问号房特殊商店（商人事件）被当成 event_choice，商品未输出（P0，已实现）

### 现象（2026-12-07 实机，v0.114.0，第 1 幕第 4 层）

- 画面是问号房触发的特殊商店：巨大手掌悬浮若干遗物/药水，标价 53/47/46/45/44/46，金币 226，
  左侧有红色返回箭头；
- observe 返回 `phase=event_choice`、`screen=event`、`options=[event:0]`（`PROCEED`），
  `interactive=true`，`gold=226`，`note=custom`；没有 `shop` payload，也没有任何商品条目；
- 同一个 `event:0` 点击返回 `no clickable coordinate`（见第 13 条）；
- 结果：agent 既不知道有哪些商品，也无法购买，只能空转。

### 定位建议

- `ClrmdStateReader.Screens.cs:ReadEventPayload()` 在该事件里读到 `_isFinished=true`，
  于是只合成一个 `PROCEED` 选项；商品是在事件结束后才展示的，不属于 `EventOption` 列表；
- 商品节点可能来自该事件模型持有的商人库存，或 `NMerchantInventory` 的悬浮商品布局，
  与普通商店 `_entries`/分类容器不同；
- `note=custom` 说明 `_currentScene` 的类型名未命中 `NEventLayout`/`NAncientEventLayout`/`NCombatEventLayout`
  任一判定，桥走了 custom 分支；该分支用 `FindOptionButtonScreens` 扫描 `NEventOptionButton`
  也扫不到实例，因此坐标为空。需要确认 0.114.0 该商店/事件的实际布局类型名与选项按钮类型名；
- 需要按 v0.114.0 实际节点确认商品来源、价格字段与 `NEventOptionButton`/按钮绑定关系。

### 要求

1. 识别该类事件为可购买界面：输出商品 `id`、`price`、`affordable`、可点击坐标；
   可复用 `shop` payload 并增加 `embedded=true`，或新增 `event_shop` 数组。
2. 动作 id 复用 `shop:<i>` 或新增 `event_shop:<i>`；购买后必须回读金币/背包验证，
   未验证不得报成功。
3. `event:0` 保留为离开（返回地图）选项，并给出可点击坐标。
4. fail-closed：商品读取失败时仍要输出离开选项，不能让 agent 只能等待。

### 验收

- 该界面 observe 输出商品、价格与是否买得起；金币足够时购买成功、金币减少、遗物/药水入包；
- 不购买时可以点离开返回地图；
- 普通事件（非商店）输出不受影响。

### 实现说明（2026-12-07）

- 识别：`NEventRoom._eventContainer._currentScene` 运行时类型为 `NFakeMerchant` 时，`event.shop` 输出内嵌商店
  （`embedded=true`），相位仍是 `event_choice`；普通事件 `shop=null`，走原逻辑（含 custom 堆扫描）。
- 商品/价格：`FakeMerchant._inventory._relicEntries` 的 `<Model>k__BackingField` 与 `_cost`
  （`stocked = Model!=null`；事件房不是 MerchantRoom，不触发 `Hook.ModifyMerchantPrice`）。
- 坐标：`NFakeMerchant.%Inventory`（`NMerchantInventory`）的 `_relicContainer` 子节点（取槽内 `Hitbox`）；
  `openScreen = NFakeMerchant.MerchantButton`、`backScreen = NMerchantInventory._backButton`（左侧红色返回箭头）、
  `proceedScreen = NFakeMerchant._proceedButton`（返回地图）。货架收起时 `_slotsContainer` 在 y=-1000，
  条目坐标输出 null（fail-closed，不猜）。
- `event:0`（PROCEED）的坐标改为读 `_proceedButton`（自定义布局没有 `_optionsContainer`），
  货架展开期间游戏会禁用该按钮 → `observe` 给 `enabled=false`、`data.reason=inventory_open`，
  动作直接拒绝（`event inventory is open; close it first`），避免点空。
- 动作复用 `shop:open` / `shop:<i>` / `shop:leave`（无需新 id）。`shop:leave` 在事件内嵌商店只关货架；
  离开事件用 `event:0`。购买验证用声明式转换 `event_shop:buy:<i>`（金币下降 / 该条售罄 / 离开事件屏），
  未观测到即 `applied_but_unverified`，不报成功。
- 实机（2026-12-07，v0.114.0，存档 FAKE_MERCHANT，金币 226）：开货架 → 6 件商品坐标有效（如 (601,148)/(761,189)…）、
  返回箭头 (35,456)；关货架 → `isOpen=false`、前进坐标恢复 (1003,478)、金币不变。
- 待复验：实际购买一件（扣金/入包/售罄三条件）；第 13 条（普通事件结束态前进坐标）本次未做。

---

## 15. observe 的 card_select 缺少屏幕提示语，agent 只能靠触发动作猜选牌目的（P2）

- 发现版本：v0.114.0（2026-12-08，单人局事件选牌）

### 现象

- 选卡屏顶部有明确提示（例："选择 1 张牌加入你的手牌。"），但 `observe` 的 `card_choice` 只给
  `card_select:<i>` 候选与约束，没有任何"这次选牌要做什么"的字段。
- agent 无法区分 升级 / 删除 / 变化 / 加入手牌 / 复制 等目的，曾把"加入手牌"误判成"删牌"，
  选出最差的牌。

### 建议

- `observe` 增加 `cardSelect.prompt`（或 `purpose`）：优先读屏幕上的提示文本原样输出；
  读不到文本时退化为枚举 `upgrade | remove | transform | add_to_hand | duplicate | unknown`，
  两者都拿不到时给 `null`，不要猜。
- 屏节点类型（`NDeckCardSelectScreen` 等）已在 `/api/run` 的 `cardSelect.kind` 提供，
  `observe` 也可一并透出，便于按屏区分语义。
- 不要求把提示文本本地化：原样返回当前语言文本即可，agent 侧直接展示。

### 验收

- 进入"选择 1 张牌加入你的手牌"的选卡屏时，`observe.cardSelect.prompt` 返回该提示文本（或 `purpose=add_to_hand`）。
- 升级/删牌/变化选卡屏分别返回对应文本或枚举。
- 读不到时返回 `null`，不得用固定文案兜底。

---

## 附：agent 侧已有的容错（供参考，不替代桥修复）

- 同一动作连续 2 次 `applied_but_unverified` → 本屏内屏蔽该动作 + 静默 8 秒（期间只读状态、不调模型）。
- 同一动作连续 2 次 `failed` → 本轮内屏蔽该 id。
- 桥长时间停在 `*_loading` / `unknown` / `menu`：60 秒打印警告，超过 5 分钟自动停止运行。
- 桥返回了相位但既无任何选项、也无 `waitingReason`（如第 7 条的空 `card_choice`）：
  60 秒打印"桥可能未适配该界面"警告，超过 3 分钟自动停止运行。
- 战斗内本回合 `play` 失败累计 ≥3 次：判定费用/可打出状态不可信，直接结束回合收敛（避免无限换牌空转）。
- 因此 1、2、7、8 几个问题不会让 agent 无限空转，但功能仍然不可用，需要桥侧修复。

