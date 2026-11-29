# 交接文档：StS2 外置桥 → 全流程对局 API

> 新会话开局先读这份，再按"必读清单"补细节。工作目录 `D:\makemod\sthes2`。
> **2026-11-27 更新：P0 勘察已完成并验收，P1（/api/run + 奖励屏）已完成并实机验收，下一步 P2（地图）。**

## 0. 使命与硬约束（不可违背）

- 给《Slay the Spire 2》(v0.114.0, Godot 4.5.1 Mono, .NET 9) 做**外置自动对局**工具。
- **外置只读**：ClrMD 只读附加活体进程 + Godot 原生内存读坐标 + Win32 `SendInput` 注入（要求游戏在前台）。**零游戏文件/进程改动**，联机 MOD 校验完全无感。这是用户否掉内置 MOD 路线后定的方向，别走回头路。
- **不依赖模型视觉**：状态/坐标全部从内存读，不靠截图识别。
- 游戏目录 `D:\Steam\steamapps\common\Slay the Spire 2\` 视为**只读**；动游戏文件夹、重启游戏、替用户选奖励前**必须先问**。（例外：用户已拍板测试局"随便造"，见 §3 拍板记录。）
- 子代理优先用便宜模型（见 §6，当前授权有问题）。

## 1. 已完成（战斗桥 GameBridge，实战验证过）

位置 `tools/GameBridge/`（net10.0-windows, WinForms, ClrMD 4.2.751201）。三个核心能力，零视觉：

| 能力 | 端点 / CLI | 关键事实 |
| --- | --- | --- |
| 全量战斗快照 | `GET /api/state` / `state` | ClrMD 附加 2–4ms，热态快照 ~1ms；每卡费用(基础+当前)/伤害/目标/关键词/升级/变形 + 敌人血量意图 buff + 能量牌堆 |
| 敌人定位 | `GET /api/enemies` / `enemies` | Godot 原生内存读坐标，十字标记闭环验证 |
| 批量顺序出牌 | `POST /api/action/play-sequence` / `seq <json>` | 每步重读、uid(对象地址)追踪；减费/变形/抽牌漂移都处理；63 单测全过 |

实战：活体联机局自动两回合击杀 NIBBIT，72/80 收工，`inCombat=false` 自动感知。

**核心设计纪律："不预测、只重读"**——每个动作执行前后都重读真实快照验证，失败返回明确状态。全流程 API 必须沿用。

## 2. 必读清单（按序）

> 路径约定：文档已统一迁入本仓库 `docs/`；下文历史文档里写的 `docs/x.md` 均指本目录下的 `x.md`，
> `tools/GameBridge/...`、`tools/SeqTest`、`tools/NativeProbe` 指本仓库根与仓外同级目录，
> 反编译产物 `docs/full-decomp/`、`docs/dc/` 仍在仓外（`../../../docs/`）。

1. `README.md` — v2 总览、端点、快照 schema、释放机制表、特殊机制表、局限。
2. `state-map.md` — IL 验证对象图，§9 可抄字段路径，§8 卡牌变化机制，**§12 P0 全流程增补（新，先读）**。
3. **P0 勘察四文档（本期核心参考）**：`p0-screen-machine.md`（屏幕判别决策树）、`p0-room-graphs.md`（各屏对象图 983 行）、`p0-node-tree.md`（节点树/通用定位）、`p0-coop-loc.md`（co-op 语义+本地化）。
4. `bridge-state-api.md` — API 契约。
5. `native-coords.md` — Godot 4.5.1 原生偏移表 + 证据。
6. `card-catalog.md` + `src/Reading/CardCatalog.cs` — 726 卡目录。
7. `clrmd-poc.md`、`state-reader.md`、`batch-play.md` — 读取/批量细节。
8. 反编译参考（**仓库外**）：`../../../docs/dc/`（按类型）、`../../../docs/full-decomp/`（3899 文件，0.114，按命名空间分目录）。**根目录 `decomp/` 是过期的 0.113.1，别用。**
9. 仓库外同级工具：`../SeqTest`（断言）、`../NativeProbe`（原生勘察）、`../CardCatalogCheck`。

## 3. 本期任务：全流程对局 API（策略层不在本期）

把战斗桥扩成整局流程桥：地图/奖励/事件/商店/休息/宝箱/药水/局终态全部可读可操作。本期交付全流程的"手和眼"。

### 用户已拍板（2026-11-27）
1. **范围**：局内全流程（地图→局终），开局(选人/进阶/种子/主菜单)**不做**。
2. **联机**：**实现 co-op 感知**（语义矩阵已在 p0-coop-loc.md 勘察清楚）；**不管 PvPMod**。
3. **测试**：**另开一局随便造**——当前活体局就是测试局，破坏性动作（选奖励/买卡/选路/事件选项）可自由做，不必逐步问。
4. 游戏由用户启动/维护；重启游戏仍要先问。

### 要新增
- **统一快照 `GET /api/run`**：顶层 `screen` 判别字段，每屏挂自己的负载；run 元信息(HP/金/层/幕/进阶/遗物/牌组/药水/种子)从 RunManager/RunState 读。战斗端点保留，`/api/run` 是超集。
- **每屏语义动作**（沿用重读验证）：choose-map-node / pick-card-reward / skip / choose-event-option / shop-buy / shop-remove / rest / upgrade-card / take-relic / use-potion / discard / dismiss-game-over。
- **通用 UI 定位**：NativePositions 泛化成"按节点名/路径找任意 Godot Control"。P0 已验证机制可行（见 §4 新坑）。
- **文本读取**：离线 PCK 提取本地化表为主（配方在 p0-coop-loc.md §B2），ClrMD 读语言设置校正。

### 分期（每期独立可验证）
| 期 | 内容 | 验收 | 状态 |
| --- | --- | --- | --- |
| P0 | 勘察：屏幕状态机 + 对象图 + 节点树 dump + co-op/本地化 | state-map §12 + 四专题文档 | ✅ 完成并验收（lead 抽查 4 条 IL 结论全过） |
| P1 | `/api/run` 判别 + 奖励屏读/选/跳过 | 眼前奖励屏实测 | ✅ 完成并实测（event→map→combat→rewards 全链路；见 screens §13、bridge-api §6/§7） |
| P2 | 地图读图 + 选节点 | 走完一层 | ✅ 完成（70 节点/85 边；活体 `act map:0,2` → 3s 后 combat floor 3） |
| P3 | 事件/商店/休息/宝箱 | 各屏读+动作闭环 | ✅ 完成并活体验证（event/ancient=开局房 DARV、event/default=INFESTED_AUTOMATON、shop、rest、treasure；124 断言） |
| P4 | 药水/局外牌组操作/game_over | 整局无死角 | 🔨 代码完成：`card_select`（网格 + bundle）、药水 use/discard（含瞄准目标）、`relic_select`、`game_over` 全部实现（143 断言）；剩活体验证 relic_select / game_over |
| P5 | 全流程冒烟：奖励屏一路打到下一场战斗 | 跨屏状态机不丢 | |

### 待优化（OPT，不阻塞当前阶段，按需再排）

| # | 项 | 现状 | 优化后 |
| --- | --- | --- | --- |
| OPT-1 | `pick-rewards {"indices":[0,1]}` 批量领取 | 每项 1 读 + 1 点 + 1 验（3 原子操作 / 1 调用） | 共享 1 份快照连点：N 项 = 1 读 + N 点 + 1 验 |
| OPT-2 | 卡奖励合并（开卡屏 + 选第 N 张一个动作） | 需多 1 次 `run` 读卡候选 + 多 1 次调用 | 省 1 读 1 调用 |
| OPT-3 | `accept-rewards` 一键收奖励（自动挑金/卡/遗物，卡屏自动选最优） | 一次战斗奖励 ≈ 14 个原子操作 / 6 次调用 | ≈ 4~5 个原子操作 / 1 次调用（P5 冒烟提速关键） |
| OPT-4 | 请求流水日志（method/path/状态/耗时）+ 动作结果流水 + 读取断点 | 只有启动/异常/dry-run 三类日志 | 排查不再只看返回 JSON（见 `BridgeLog.cs`） |
| OPT-5 | 后台输入通道（PostMessage 直投窗口） | 必须游戏在前台，切前台失败就拒绝输入 | ❌ 已实现后移除：实机证明窗口非前台时 Godot 忽略投递的键盘消息（`play:` 选牌全失效），输入回到 `SendInput` 单通道（见 `bridge-state-api.md §25` 与 `agent-fix-requests.md` 第 4 条） |

### 待办（TODO，2026-11-27 立项，按优先级）

| # | 待办 | 说明 / 验收 |
| --- | --- | --- |
| T1 | **P5 全流程冒烟** | 奖励屏一口气打到下一场战斗；连续动作下跨屏状态机不丢（`observe` 每次都能给出可执行选项） |
| T2 | `relic_select` 活体验证 | 遇事件/宝箱三选一：`observe` 列 `relic:<i>` → `act relic:0` → 屏关闭、遗物入账 |
| T3 | `game_over` 活体验证 | 需主动结束一局（**须用户同意**）：读 `end.win/killedBy*` → `game_over:continue` / `main_menu` |
| T4 | 指向药水端到端复验 | `potion:use:<slot> <target>` 一次动作完成 Use→瞄准→点敌→腰带减少（当前只在火焰药水上手动补点验证过） |
| T5 | 只读视图补全 | `deck_view` / `card_pile` / `simple_cards_view` 输出牌列表（"无死角"要求能看） |
| T6 | OPT-3 `accept-rewards` | 一键收奖励（自动挑金/卡/遗物，卡屏选最优），P5 提速关键 |
| T7 | 稳定性回归 | 游戏重启/进程重连、多敌战斗、长时间轮询、不同角色/不同 Act 的屏差异 |
| T8 | 性能/健壮性 | 事件 custom 布局的全堆扫描（`NEventOptionButton`）、休息屏 `NRestSiteButton` 堆枚举（几百 ms） |
| T9 | 文档同步纪律 | 每加一屏同步 `bridge-state-api.md`（速查表 + 分节 + 拒绝文案）、`README.md`、本文件阶段表与 `agent.md` |
| T10 | ~~observe 战斗信息补全~~ | ✅ 2026-11-28：`combat{turn,energy,maxEnergy,piles,powers}` + `targets[].data` 加 powers/intentHits/intentTotal |
| T11 | ~~牌堆内容~~ | ✅ 2026-11-28：`GET /api/piles` 逐张输出（仅战斗内；活体验证待下一场战斗） |
| T12 | ~~intent 未知语义~~ | ✅ 2026-11-28：`intent.value/hits` 读不到给 null，不再兜底 0/1 |
| T13 | **本地化文本（#1）** | PCK v3 解包（p0-coop-loc §B 配方）→ 缓存 eng/zhs 两套 → card/relic/potion/power/event 选项补 `title/description`；SmartFormat 占位符先做变量替换子集，未解析标 `textPartial` |
| T14 | **多人局玩家列表（#6）** | `run.players[]`：netId/角色/hp/maxHp/金币/遗物数/药水数/牌组数；战斗内其他玩家 creature 再补 |


**已落地（原设计缺口，P1 收尾补）**：决策层与执行层分离——`GET /api/observe`（phase + 语义 option id，无坐标）
+ `POST /api/act {"id":...}`；`/api/run` 降级为执行层/调试视图。决策代码不再接触坐标、按钮、`NXxx` 类型名与 UI 时序。
后续 P2~P4 各屏只需往 `ObserveView` 加 phase 映射 + 往 `DecisionActions` 加 id 分支，契约不再变。

**P2 已落地（读图部分）**：`GET /api/map` 一次返回整张有向图（`src/Reading/ClrmdStateReader.Map.cs` / `src/Contracts/MapSnapshot.cs`），
读 `_mapPointDictionary` + `MapPoint.Children/parents` + `NMapPoint._state` + 原生矩形，绕开未验证的 `Grid` 二维数组。
实测 70 节点/85 边、三个自检 flag 全 false；`observe` 给 `phase=map_choice` + `graph`（无坐标）+ 可走节点选项；
`act {"id":"map:c,r"}` 只点可走且有坐标的节点；活体验证 `traveling → combat(floor 3)` 通过。

**P3 已落地（四屏读+动作）**：`src/Reading/ClrmdStateReader.Screens.cs` + `src/Contracts/ScreenPayloads.cs` + `src/Actions/ScreenActions.cs`。
`/api/run` 按屏挂 `event/shop/rest/treasure`；`observe` 给 `event_choice|shop|rest|treasure` phase
（事件对白态→`waiting:event_dialogue`）；`act` 新增 `event:<i>`、`shop:<i>`、`shop:leave`、
`rest:<OptionId>`、`rest:skip`、`treasure:open|relic:<i>|skip|proceed`。SeqTest 121 断言全绿。
**待办：活体逐屏验证（需消耗测试局：打完当前战斗 → 走节点到事件/商店/休息/宝箱）。**

**回合纪律修复（2026-11-27）**：`SequencePlayer.DoEndTurn` 旧判定只比较 `PlayerTurn` 前后不同，
把“怪物回合结束→玩家回合开始”的翻转误判成结束回合成功。现改为：非玩家回合直接 `skipped`
不发输入；成功必须“回到玩家回合且 `RoundNumber` 前进”；超时区分“E 无反应”和“进了怪物回合但下轮没来”。
`DoPlayStep` 同样拒绝在怪物回合出牌。
**日志**：`BridgeLog` 记录 `[cli]`/`[http]`/`[act]`/`[seq]`/`[input]` 五类；CLI 非 serve 不回显
（stdout 只留 JSON）；路径可用 `GAMEBRIDGE_LOG` 覆盖。详见 README「运行日志」。

### P0 关键结论速览（详见 state-map §12 与四文档）
- **屏幕判别无缓存**：重放 `ActiveScreenContext.GetCurrentScreen()` 决策树（modal→主菜单→capstone→map.IsOpen→overlay 栈顶→房间节点）。game_over/奖励屏都是 overlay（NOverlayStack._overlays）；暂停=capstone Type==PauseMenu(4)。
- **房间模型是壳**：每玩家可变状态在 RunManager 各 Synchronizer（单人槽位 0）：事件 `_events[0]`、奖励 `_rewardStates[0].rewardsStack`、商店/休息/宝箱同理。
- **地图**：RunState.Map（ActMap.Grid 二维数组 + MapPoint.Children/parents 边 + _visitedMapCoords）。
- **过渡态**：`RunManager.IsChangingRooms` 是权威标志；模型栈与节点场景异步变化；战后 0.5~2s 才出奖励 overlay。
- **co-op**：NetService 运行时类型判模式；地图/共享事件/宝箱遗物=全票到齐后主机**随机抽票**（非多数决、无超时）；经济完全个人化；SendInput 只驱动本地 UI。
- **局终**：HasRunEnded/IsAbandoned/WinTime + History.Win；⚠️ 胜利=EventRoom "THE_ARCHITECT" 假结局，别用全员死亡判胜利。
- **待活体验证清单**：screens §11（12 项）、graphs §13（14 项）、coop-loc（6 项）、node-tree 遗留——P1 起逐项消化，优先 HashSet 布局/Grid 偏移/Stack 布局这几个读取前置。

## 4. 工程约定与坑

- **构建/运行环境**（每个 pwsh 会话先设）：
  ```powershell
  $env:DOTNET_CLI_HOME="D:\makemod\sthes2\.dotnet_home"
  $env:NUGET_PACKAGES="D:\makemod\sthes2\.nuget\packages"
  ```
  运行用 `dotnet exec tools\GameBridge\bin\Release\net10.0-windows\GameBridge.dll <cmd>`。
- **沙箱 Low IL 坑**：workspace 生成的 apphost exe 跑在 Low IL → `OpenProcess(VM_READ)` err 5。解法：`<UseAppHost>false</UseAppHost>` + `dotnet run`/`dotnet exec`。
- **ClrMD 4.x API**：`ClrType.Fields`（无 InstanceFields）；`Read<T>(interior)` 必需；静态字段用 AppDomain 读。DAC 在游戏目录自动找到。
- **.NET 9 Dictionary 坑**：Entry.hashCode 是未掩码 uint，用 key 指针非空判有效。
- **释放机制**（鼠标模式）：AnyEnemy=点敌人；Self/None/AllEnemies=移到出牌区点左键(虚拟 Y≈910)；Down 鼠标模式无效；**取消=右键**（Escape 会开暂停菜单）；鼠标移动强制切回鼠标模式。
- **Godot 原生偏移仅对 4.5.1 有效**；虚拟→客户区：`client=(vx×1361/1920, vy×764/1080)`（以实际窗口尺寸为准）。
- **并行子代理构建**会撞 MSB3027/MSB3021 文件锁 → 按文件所有权分工，csproj 由 lead 统一改，只留一条构建线。
- `seq` 在 ok=false 时退出码 1 是预期语义。反编译工具：`.tools\ilspycmd.cmd`。
- **P0 新增坑（活体验证过）**：
  - **Godot 同名兄弟去重改名**：多个同名按钮只有第一个保留场景名，其余变 `@Control@N`（序号逐实例变）。**定位容器再枚举 children（顺序即选项序），别按名字找全**。
  - **矩形中心公式**：TryGlobalTransform 的全局原点已含自身 local pos，Control 中心=`origin+scale×size/2`，再加 local pos 就双重计数（探针已修，GameBridge 泛化时注意）。
  - **NativeProbe 已泛化**：`screen`（run 元信息+房间栈，任意屏幕可用）、`tree [room|ngame|run] [depth] [childCap]`、`name <子串|/路径>`（全局坐标+客户区换算）。战斗专用 scan/verify/mark 保留（mark 会切前台截屏，勘察时禁用）。用法见 docs/p0-node-tree.md。
  - 全局 UI（TopBar/Map/Deck/Pause 按钮）挂在 `Run/GlobalUi` 下，**不在房间子树**，root=room 找不到。

## 5. 当前游戏状态（会过期，新会话重新探测）

- 上次已知（2026-11-27 12:40 实测）：**pid 38960**，窗口客户区 1361×764 @ 屏幕(531,42)。
- **用户新开的测试局**（"随便造"授权）：停在**第一幕 Neow 事件屏**（Ancient 事件，3 个选项按钮已定位，客户区中心 x≈680.5, y≈565.9/633.8/701.7）。
- 角色 IRONCLAD 80/80 HP、99 金、1 遗物、10 张牌组、0 药水（持有数），actIndex=0，ascension=0，gameMode=1，单人 netId=1。
- 探测命令：`GameBridge status` + `NativeProbe <pid> <gameDir> screen`。游戏没跑就先问用户，别擅自启动。

## 6. 子代理策略

- **授权现状（2026-11-27）**：`list_subagent_models` 仍只有 `qwen/qwen4-max`；`qwen-token-plan-cn`（deepseek-v4.1-flash / qwen3.8-flash）报 "not allowed for this Session"——设置没保存或会话不是全新的，已提醒用户。
- 用户拍板：**本会话用 qwen4-max 子代理干**（P0 四路并行即此模式，效果良好）。新会话若修好授权，勘察/读取/单测改回便宜模型。
- 拆解模式：lead 规划 + 拥有 csproj/集成/活体验证；子代理按文件所有权分工。勘察任务给足上下文（state-map §0 读取约定、full-decomp 路径、IL 验证标准、"未核实标 UNVERIFIED"纪律）。P0 四份 prompt 结构可复用（见各 p0-*.md 的交付格式）。

## 7. 同类项目（调研结论，可借鉴）

- [Gennadiyev/STS2MCP](https://github.com/Gennadiyev/STS2MCP)：内置 MOD+REST+MCP（用户否掉的路线），可借鉴 MCP 封装思路。
- [ptrlrd/spire-codex](https://github.com/ptrlrd/spire-codex)：静态数据库，112 种怪物出招状态机——策略层可拿来预测意图。
- [wuhao21/sts2-cli](https://github.com/wuhao21/sts2-cli)：无头引擎，策略层离线训练场。
- 外置只读+联机无感路线目前无公开同类项目。
- ⚠️ `yessinefaires/slay-the-spire-2-trainer` 是假 trainer 投毒套路，别碰。
- **游戏自带 AutoSlay 框架**（full-decomp `MegaCrit.Sts2.Core.AutoSlay.*`）：官方自动游玩语义参考，P0 已提炼进判别决策树。

## 8. 下一步（P2 入口：地图读图 + 选节点）

P1 已交付（`src/Reading/ClrmdStateReader.Run.cs` + `src/Contracts/RunSnapshot.cs` + `src/Native/NativeUi.cs` + `src/Actions/RunActions.cs`，
端点 `/api/run`、`/api/action/pick-reward|skip-rewards|pick-card-reward`，契约见 bridge-state-api §6/§7）。

1. 地图读取照 `p0-room-graphs.md §2.6`：`state.<Map>k__BackingField.<Grid>k__BackingField`（二维数组偏移 UNVERIFIED）
   + `MapPoint.<Children>`（HashSet 布局 UNVERIFIED）+ `_visitedMapCoords` 末元素 = 当前坐标。
2. 选点：`NMapScreen` 的 `NMapPoint` 节点中心（可用 `NativeUi` 的容器枚举/Hitbox 兜底），点后按 `transition`/`map.IsTraveling` 双采样验证。
3. 验收：走完一整层（含精英/休息/商店任一分支），全程 `screen` 不出错、`roomMismatch` 不误报。
4. 沿用纪律：动作前重读定位、动作后重读验证；事件选项仍须"容器枚举 children"（同名兄弟被改名，见 §4）。
5. P1 遗留：事件屏**对白态**（screens §13.2 P1-5）需在 P3 加 `event_dialogue` 子态。