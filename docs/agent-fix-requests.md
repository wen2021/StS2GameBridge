# Agent 实战反馈的桥修改要求

- 来源：AIPlayStS2（agent）多人实战日志与截图，2026-11-28
- 对照桥版本：`999864b`
- 说明：agent 侧已对以下问题做了容错（静默等待、超时止损），但根因在桥，需要桥侧修复才能真正解决。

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

## 附：agent 侧已有的容错（供参考，不替代桥修复）

- 同一动作连续 2 次 `applied_but_unverified` → 本屏内屏蔽该动作 + 静默 8 秒（期间只读状态、不调模型）。
- 桥长时间停在 `*_loading` / `unknown` / `menu`：60 秒打印警告，超过 5 分钟自动停止运行。
- 因此 1、2 两个问题不会让 agent 无限空转，但功能仍然不可用，需要桥侧修复。
