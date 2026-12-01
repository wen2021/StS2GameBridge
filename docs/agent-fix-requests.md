# Agent 实战反馈的桥修改要求

- 来源：AIPlayStS2（agent）多人实战日志与截图，2026-11-28
- 对照桥版本：`999864b`；第 4 条按 `96e8383` 源码重建后实测
- 说明：agent 侧已对以下问题做了容错（静默等待、超时止损），但根因在桥，需要桥侧修复才能真正解决。
- 处理状态：第 1–3 条已实现（`96e8383`，第 2 条复验后再修于 `40d98e9`）；第 4 条处理为**移除后台通道、输入回到 `SendInput` 单通道**（2026-11-29）；
  第 5 条已实现（`c8e758c`）；第 6 条两次修复：锚点优先级改回 `%CenterPos`→Hitbox→原点（`%Bounds` 只进诊断），
  再用 NCreature 缓存 `global_transform` 修正缩放容器 pivot 偏移。第 7 条已实现（`NChooseACardSelectionScreen` 分支 + `card_choice_unreadable`）；
  第 8 条已实现（费用全局 hook 重放 + `CostVerified`/`PlayableReason` fail-closed + `card_unplayable` + 选牌后瞄准态探针）。
  均需实机复验。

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

## 附：agent 侧已有的容错（供参考，不替代桥修复）

- 同一动作连续 2 次 `applied_but_unverified` → 本屏内屏蔽该动作 + 静默 8 秒（期间只读状态、不调模型）。
- 同一动作连续 2 次 `failed` → 本轮内屏蔽该 id。
- 桥长时间停在 `*_loading` / `unknown` / `menu`：60 秒打印警告，超过 5 分钟自动停止运行。
- 桥返回了相位但既无任何选项、也无 `waitingReason`（如第 7 条的空 `card_choice`）：
  60 秒打印"桥可能未适配该界面"警告，超过 3 分钟自动停止运行。
- 战斗内本回合 `play` 失败累计 ≥3 次：判定费用/可打出状态不可信，直接结束回合收敛（避免无限换牌空转）。
- 因此 1、2、7、8 几个问题不会让 agent 无限空转，但功能仍然不可用，需要桥侧修复。
