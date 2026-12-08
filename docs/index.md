# 项目导读（给自己看）：文档索引 · 待办 · 注意事项

> 这份是**给人看的**索引，不是给 agent 的开发指南（那份是仓库根 `agent.md`）。
> 目的：你隔几天回来，看一眼就知道该翻哪个文档、还有什么没做完、哪些坑别再踩。
> 维护规则：任务状态变化时改这里；技术细节一律不抄，只给指针。

---

## 1. 这是什么

给《Slay the Spire 2》（v0.114.0，Godot 4.5.1 Mono，.NET 9）做的**外置自动对局桥**。

- **路线**：ClrMD 只读附加活体进程读模型 + Godot 原生内存读坐标 + Win32 `SendInput` 注入（要求游戏在前台）。零游戏文件改动、不靠截图/OCR。
- **产出**：局内全流程的"手和眼"——`/api/observe` 给语义化决策（phase + option id，无坐标），`/api/act` 执行（内部完成校验→点击→轮询验证）。
- **不做的**：策略层；进阶/种子的精细控制（开局流程本身已支持：主菜单 → 单人 → 标准 → 选角 → Embark）；PvP。
- **代码位置**：`tools/GameBridge`（仓库根就是这个目录）。

---

## 2. 一分钟上手

```powershell
$env:DOTNET_CLI_HOME='D:\makemod\sthes2\.dotnet_home'
$env:NUGET_PACKAGES='D:\makemod\sthes2\.nuget\packages'
$env:GAMEBRIDGE_LOG='D:\makemod\sthes2\tools\GameBridge\gamebridge.log'   # 可选

# 构建
dotnet build 'D:\makemod\sthes2\tools\GameBridge\GameBridge.csproj' -c Release -v q --nologo
# 断言（297 条，不碰游戏）
dotnet run --project 'D:\makemod\sthes2\tools\SeqTest\SeqTest.csproj' -c Release

# 单次 CLI（必须用 dotnet exec，别用 apphost exe）
$dll = 'D:\makemod\sthes2\tools\GameBridge\bin\Release\net10.0-windows\GameBridge.dll'
dotnet exec $dll status      # 窗口 / pid / 是否前台
dotnet exec $dll observe     # 当前 phase + 可执行 id
dotnet exec $dll act "map:2,8"
dotnet exec $dll run         # 全量快照（执行层/调试视图）
```

决策循环只有三步：**读 `observe` → 挑一个 option id → `act`**。`act` 返回 `applied_but_unverified` 时**重读 observe，不要重试同一个 id**；
`not_ready` 等 `retryAfterMs` 再读；`stale_choice` 必须重读后重新选。`act` 响应自带 `state`，通常不用额外读。

---

## 3. 文档索引

### 先读这三份（80% 的问题在这里）

| 文档 | 大小 | 什么时候翻 |
| --- | --- | --- |
| `bridge-state-api.md` | 70 KB | 要调接口 / 加字段 / 看拒绝文案。**契约主文档**，§0 是速查表 |
| `handoff-fullrun-api.md` | 18 KB | 看阶段进度、任务 T1–T14、优化项 OPT-1~5、工程约定与坑（§4） |
| `agent.md`（仓库根） | 17 KB | 要改代码：分层架构、代码地图、**新增一屏的 8 步流程**、20 条已知坑、测试写法 |

### 勘察类（写代码前查字段/判别逻辑，别猜）

| 文档 | 大小 | 内容 |
| --- | --- | --- |
| `p0-screen-machine.md` | 65 KB | 屏幕状态机判别决策树（哪个屏优先、怎么判） |
| `p0-room-graphs.md` | 68 KB | 各屏托管对象图与字段路径（IL 核实） |
| `p0-node-tree.md` | 20 KB | Godot 原生节点树、同名兄弟改名规律、通用节点定位 |
| `p0-coop-loc.md` | 59 KB | co-op 语义矩阵 + **本地化 PCK v3 解包配方（§B）**——做 T13 前必读 |
| `state-map.md` | 53 KB | 对象图地图；§0 读取约定、§9 可直接抄的字段路径、§8 卡牌变化机制 |
| `native-coords.md` | 11 KB | Godot 4.5.1 原生偏移表 + 十字标记验证证据（换版本就作废） |

### 实现报告 / 参考数据（想知道"当初怎么做的"再翻）

| 文档 | 内容 |
| --- | --- |
| `state-reader.md` | ClrmdStateReader 附加/重读策略的实现报告 |
| `clrmd-poc.md` | ClrMD 只读附加可行性验证（DAC 自动解析等） |
| `batch-play.md` | 批量顺序出牌 `play-sequence` 的交付记录 |
| `card-catalog.md` | 726 张卡属性目录的生成方法与自检 |
| `state-sample.json` | 一份实测快照样例（对照字段很方便） |
| `types-0.114*.txt` | 反编译类型清单（s = 全量 234 KB，查类型/字段用，别整篇读） |

### 仓库外的东西（不在 git 里，别删）

| 路径 | 用途 |
| --- | --- |
| `tools/SeqTest/` | 297 条断言（假读器 + 真 HTTP 路径 + observe 就绪守卫） |
| `tools/NativeProbe/` | 原生节点树勘察探针 |
| `tools/CardCatalogCheck/` | 卡目录编译自检 |
| `sthes2/docs/full-decomp/`、`docs/dc/` | 反编译参考（3899 文件；根目录 `decomp/` 是过期 0.113.1，别用） |

---

## 4. 当前状态（2026-12-04）

- 能力：战斗、地图、奖励、选卡（网格 + 整组）、事件（ancient/default）、商店、休息、宝箱、药水（含瞄准）——**读 + 语义动作都已活体验证**。
- 只有代码没活体验证：`relic_select`（遗物三选一）、`game_over`（局终）——没遇到真屏。
- 只识别不输出内容：`deck_view` / `card_pile` / `simple_cards_view`。主菜单 / 角色选择 / 暂停 / 确认弹窗已支持语义动作（§22）。
- 卡牌文本：`GET /api/card-text` / CLI `cardtext` 已活体验证（zhs/eng 两语言、uid 实例变量、show 升级分支）。
  快照不带文本（高频轮询不背大段字符串），需要时按需查。
- 通用文本：`GET /api/text` 已活体验证（cards/relics/potions/powers/events 跨表、变量缺失如实标注）；
  新增 `characters` / `card_reward_ui` 两张表（键名已按 PCK 实表核对，待随第 10–11 条实机复验）。
- 手牌选择态（`hand_select`）：改为按 uid 点 holder 命中区 + `_selectedCards` 回读校验，补了事件房内嵌战斗入口与
  `select:cancel`。**holder 点击与取消入口尚未实机跑过滤型选牌**（需要一张能触发从手牌选牌的牌）。
- 测试：**297 断言全绿**；构建 0 错误（2 条既有可空性警告）。
- 输入通道：只有 `SendInput` 一条，发送前 `EnsureForeground`（切不到前台就拒绝，细节见 `bridge-state-api.md §25`）。
  2026-11-29 实机证明游戏窗口非前台时 Godot 忽略 `PostMessage` 投递的键盘消息，后台通道与自动回退已整体移除，
  `--input` / `inputprobe` 参数不存在。手牌 holder 几何中心落在虚拟屏下沿之外、导致 `hand_select` 点空的问题
  仍然保留修复（改取"矩形 ∩ 虚拟屏"交集中心）。
- 实战反馈修复（`docs/agent-fix-requests.md`，2026-11-28）：① 地图 boss 点坐标（局部坐标误杀 → 点到窗口左上角）；
  ② 角色选择屏读不到角色：后缀类型扫描兜底 + 四项诊断字段 + `character_select_unreadable` 明确等待原因；
  `characterButtonHandles==0` 时按原生子节点直接生成 `char:0..N`（**2026-12-04 已改为真实 id + 本地化名，见下**），可确认时至少给 `char:confirm`；
  ③ 多人宝箱/地图投票：本地已选未全员就绪时返回 `waiting_other_players`（地图 `votes` 汇总也进了 payload）。
  **这三项都只做了代码与单测，需实机复验**。
- 实战反馈第 5 条（`df89112` 实机，休息处升级）：预览态确认/取消坐标改为多来源读取
  （单/多张预览的 `_single|_multiPreview{Confirm,Cancel}Button` → 容器子节点 → 主确认），
  按钮坐标统一做客户区校验，预览取消改点 `previewCancelScreen` 并以 `previewActive=false` 验证；
  `observe` 对无坐标的 confirm/cancel 标 `enabled=false` + `data.reason`。**需实机复验**。
- 实战反馈第 2 条复验（`c8e758c` 实机，"失败后重开"路径仍读不到角色）：`characterButtonHandles==0` 时
  改按 `_charButtonContainer` 的原生子节点生成 `char:0..N`（选中态用 `_selectedButton` 原生指针对比），
  `canConfirm=true` 时即使 `options=[]` 也给出 `char:confirm`。**需实机复验**。
  （**2026-12-04 已被第 10–11 条取代：id 改为真实模型 id + 本地化名，仍待实机复验**）
- 实战反馈第 10–11 条（2026-12-04）：卡牌奖励屏输出 `skip` / `card_alt:<index>`（本地化文案，坐标读不到不输出）；
  角色选择不再用 `char<i>` 当 id——托管按钮可达时读 `_character`，不可达时按 `ModelDb.AllCharacters` 顺序补真实 id，
  选中 id 从 `_selectedButton._character` 直读；observe `label`/`data.name` 用 `characters` 表本地化名；
  `/api/text` 新增 `table=characters` / `card_reward_ui`；诊断拆成 `characterManagedHandles` + `characterButtonHandles`。
  **需实机复验（含双人/失败重开路径）**。
- 实战反馈第 12 条（2026-12-04）：observe `targets[].data` 新增 `slot`；`potion:use:*` 的 `target`
  支持 `enemy:<uid>`（桥内按快照解析成槽位，找不到给 `target_not_found`，非法字符串给 `bad potion target`，
  不再静默退化成"第一个存活敌人"）。**需实机复验多敌人指向药水**。
- 实战反馈第 13 条（2026-12-08，事件结束态前进）：0.114.0 普通布局的 PROCEED 是 `_optionsContainer` 里的
  普通选项按钮（无独立字段），容器坐标读不到时按 `_event` 过滤 `Option.IsProceed=true` 按钮兜底；
  `kind` 判定加基类链兜底。**普通事件结束态待实机复验**（FakeMerchant 已由第 14 条覆盖）。
- 实战反馈第 14 条（2026-12-07，问号房 FakeMerchant）：`event.shop` 输出内嵌商店（`embedded=true`）——
  商品/价格来自 `FakeMerchant._inventory._relicEntries`，坐标取 `NFakeMerchant.%Inventory._relicContainer`，
  `openScreen=MerchantButton`、`backScreen=_backButton`、`proceedScreen=_proceedButton`；相位仍 `event_choice`，
  选项 `event:0` + `shop:open`/`shop:<i>`，`also=[shop:leave]`；动作复用 `shop:*`，购买验证用 `event_shop:buy:<i>`。
  实机已验开关货架与坐标恢复；**购买路径（扣金/入包/售罄）待复验**。
- 定位层重构 + 快速模式商店（2026-11-29）：敌人锚点改为托管字段优先（`Bounds`→`%CenterPos`→子树 `Hitbox`→原点），
  多敌/螃蟹 boss 不再依赖 `child[0]`/直接子节点假设；敌人 payload 增 `screenSource/nodeMapped/positionError`，
  新增 `GET /api/diagnose`。Blitz 商店读 `_blitzEntries` + `%BlitzSlots`，暴露 `isBlitz/choicesRemaining`。
- 实战反馈第 6 条（`847628a` 回归，实机点击偏移 ~100/65px）：**`%Bounds` 是布局包围盒，中心≠身体中心，
  不能当点击锚点**；锚点优先级改为 `%CenterPos` → 子树 Hitbox → NCreature 原点，bounds 只进 `diagnose` 候选。
- 第 6 条复验（`6f46d3a` 实机，仍偏 ~110/60）：根因是 **NCreature→屏幕的变换用了 parent 链累加，忽略
  Control pivot**——多怪时相机/敌人容器整体缩放（pivot 在屏幕中心），链累加统一偏左上（实测 ~150/90 虚拟像素）。
  改为优先读 NCreature 自身缓存的 `global_transform`（`0x3e8`，渲染真值，含 pivot），链累加只兜底；
  `diagnose` 打印 `frame=cached|chain`、global/chain 对比与各候选。**需实机复验四怪、Kaiser Crab、Blitz 商店**。
- 实战反馈第 7 条（遗物/事件选牌屏，2026-12-01）：`NChooseACardSelectionScreen` 不是网格屏，候选走 `_cards`、
  坐标取 `_cardRow` 原生子节点、跳过走 `_canSkip`/`_skipButton`；`observe` 完全读不到候选时给
  `supported=false + waitingReason=card_choice_unreadable`。**需实机复验"铅制镇纸"选牌与跳过**。
- 实战反馈第 8 条（费用/可打出状态，2026-12-01）：新增 `ClrmdStateReader.Cost.cs`，按游戏
  `Hook.ModifyEnergyCostInCombat` 两轮遍历重放 12 个真实 override（Tangled/BrilliantScarf/Free*/Corruption 等）；
  `CardSnapshot` 新增 `costVerified` / `playableReason`（`unplayable_keyword|cost_unverified|not_enough_energy|turn_phase`），
  `Playable` 改为 fail-closed；`CombatSnapshot` 新增 `targeting/targetingKnown`；`play` 选牌后未进瞄准态即返回
  `card_unplayable` 且不再空点敌人。**需实机复验 Tangled 加费局面与"牌面费用=桥费用"**。
- 已知弱点：事件 custom 布局退化成全堆扫描（慢）；休息屏可点性判定要枚举（几百 ms，别进高频轮询）。
- Git：HEAD = `2192598`（第 12 条已提交并推送）；工作区含第 13/14 条未提交改动。

---

## 5. 待办事项

### 5.1 优先做（按建议顺序）

| 编号 | 任务 | 说明 |
| --- | --- | --- |
| T15 | 实战反馈三项复验 | 幕末点 boss（应 `traveling`）、单人开局选角色（2s 内出真实角色 id + 中文名）、多人宝箱/地图投票等待语义 |
| T16 | 第 10–11 条复验 | 卡牌奖励 `skip` / `card_alt:<index>`（REROLL 原地刷新）实际生效；角色屏真实 id + 中文名（含"失败后重开"路径、`characterManagedHandles` 诊断） |
| T17 | 第 12 条复验 | 多敌人战斗用指向性药水指定第二个敌人：`targets[].data.slot` 与 `potion:use` 槽位一致，效果落在指定敌人；`enemy:<uid>` target 可选路径 |
| T18 | 第 14 条购买复验 | 问号房 FakeMerchant 买一件遗物：金币下降、遗物入包、该条变售罄、`observe` 商品列表同步；开关货架与前进坐标已实机验证 |
| T19 | 第 13 条复验 | 普通事件（非 FakeMerchant）选项选完后：`event:0` 带坐标，点击返回 `applied`；`event_combat`/远古事件结束态同样可前进 |
| T11 | 牌堆内容活体验证 | `/api/piles` 已实现，等下一场战斗核对逐张内容 |
| T5 | 只读视图补全 | `deck_view` / `card_pile` / `simple_cards_view` 输出牌列表 + 关闭动作 |
| T13 | 本地化文本 | ✅ **卡牌已落地**：`GET /api/card-text` + CLI `cardtext`（PCK 离线提表 + 实例变量替换 + 进程内缓存）。✅ **通用 key 查询已落地**：`GET /api/text`（任意表任意 key，含遗物/药水/能力/事件/角色 `characters`/奖励按钮 `card_reward_ui`）。剩余：给遗物/药水补"实例数值变量"（目前查得到模板，数值型描述会 `textPartial=true`） |
| T14 | 多人局玩家列表 | `run.players[]`：netId/角色/hp/金币/遗物数/药水数/牌组数；战斗内补其他玩家 creature |
| T1 | P5 全流程冒烟 | 从奖励屏一口气打到下一场战斗，验证跨屏状态机不丢 |
| T2 | `relic_select` 活体验证 | 遇三选一：`observe` 列 `relic:<i>` → `act relic:0` → 屏关、遗物入账 |
| T6 | `accept-rewards` 一键收奖励（OPT-3） | 自动挑金/卡/遗物，是 P5 提速关键 |

### 5.2 需要你点头才能做

| 编号 | 任务 | 为什么要你同意 |
| --- | --- | --- |
| T3 | `game_over` 活体验证 | 要主动结束一整局（当前测试局的进度会没） |
| T4 | 指向药水端到端复验 | 需要打到一场有指向药水的战斗，可能要消耗药水/生命 |

### 5.3 收尾/非功能

| 编号 | 任务 | 说明 |
| --- | --- | --- |
| T7 | 稳定性回归 | 游戏重启/进程重连、多敌战斗、长时间轮询、不同角色/Act |
| T8 | 性能 | 事件 custom 布局全堆扫描、休息屏可点性枚举 |
| T9 | 文档同步纪律 | 每加一屏：`bridge-state-api.md` + `README.md` + `handoff-fullrun-api.md` + `agent.md` |

### 5.4 优化项（可延后）

- OPT-1 批量领奖 `pick-rewards {"indices":[0,1]}`（共享 1 次快照连点）
- OPT-2 卡奖励合并（开卡屏 + 选第 N 张一个动作）
- OPT-3 同 T6
- OPT-4 请求流水日志（已随 `BridgeLog` 落地，可继续补断点记录）
- OPT-5 ❌ 后台输入通道：实现过 `PostMessage` 直投 + 逐类回退，实机证明后台键盘不生效，已整体移除（`bridge-state-api.md §25`）

---

## 6. 注意事项

### 6.1 红线（做之前先问）

- 游戏目录 `D:\Steam\steamapps\common\Slay the Spire 2\` **只读**：不动文件、不启动/重启游戏。
- 破坏性操作：当前测试局有"随便造"授权，但**结束一局**、**替你选奖励**这类要单独确认。
- **别走内置 MOD 路线**（已被否），也别引入截图/OCR 做识别——数据一律从内存读。
- 仓库根是 `tools/GameBridge`，不是 `sthes2/`；远程是 `wen2021/StS2GameBridge`。

### 6.2 开发纪律

1. 改任何 payload 字段 → 立刻同步 `docs/bridge-state-api.md` + `README.md` + 断言，否则调用方和文档一起烂。
2. 每次改动后必须跑：构建 + `SeqTest` 297 断言，全绿才算完成。
3. 单测覆盖不到 UI/坐标，**涉及坐标的改动必须活体验证**（`observe` → `act` → `run` → 看日志 `[input]` 的真实点击坐标）。
4. 新增一屏严格按 `agent.md §7` 的八步走，别自创流程。
5. 先重读、不预测：每个动作前后都以真实快照为准，成功标准是"观测到状态变化"，不是"点了就当成功"。

### 6.3 环境坑

- **沙箱**：`D:\makemod` 下的构建/运行默认被拦，需要 `dangerouslyDisableSandbox=true`；改文件只能用编辑工具。
- **每个新 pwsh 会话都要重设** `DOTNET_CLI_HOME` 与 `NUGET_PACKAGES`。
- **apphost Low IL**：直接跑 `bin\...\GameBridge.exe` 会 `OpenProcess` 报 err 5，一律 `dotnet exec <dll>`。
- **前台要求**：输入只有 `SendInput`，每次发送前都要游戏窗口在前台（`EnsureForeground` 失败会拒绝而不是盲点），
  所以自动化前必须把游戏切前台，期间不能同时操作别的窗口。
- **日志**：默认写 dll 同目录 `gamebridge.log`，用 `GAMEBRIDGE_LOG` 指到可写目录；前缀 `[cli]/[http]/[act]/[seq]/[input]`。

### 6.4 最容易踩的技术坑（详情见 `agent.md §9`）

1. 滚轮向下 = **负** `mouseData`（写反就是"滚不动"）。
2. `endturn` 的成功标准是"回到玩家回合 **且** `RoundNumber` 前进"，只看 `PlayerTurn` 翻转会误判、跳过回合。
3. 药水瞄准别信 `NPotionHolder._potionTargeting`，用"popup 已关"或 `NTargetManager._targetMode != 0`。
4. 同名兄弟节点会被 Godot 改名（第二个起变 `@Control@N`），**定位容器再按顺序枚举**，别按名字全局找。
5. `ToClient` 可能返回 null（虚拟坐标越界），网格滚动看 `visible/direction`，别直接判 null 就放弃。
6. 选卡网格坐标用公式算（`cardSize=300×422×0.8`、`CardPadding=40`），别遍历卡牌节点。
7. **手牌 holder 的几何中心在虚拟屏外**（实测中心 y≈1130 > 1080，客户区 y=799 > 高度 764）：直接点中心会点空，
   必须取"矩形 ∩ 虚拟屏"的交集中心（`NativeUi.TryVisibleClickPoint` + `TryHandHolderCenter`），别用 `TryControlCenter`。
8. **可滚动容器里的局部坐标可以很大**（地图 boss 点 `y=-1980`）：`TryGlobalTransform` 的入参校验只能是宽松的
   `SaneLocal`（±20000），最终全局点仍按 `SanePoint` 挡。以前用 `SanePoint` 卡局部坐标 → boss 点被判无效 →
   退到 `%SpriteContainer`(Node2D) 子树 → 全局塌成 (0,0) → 点到窗口左上角。地图点击一律走 `TryMapPointCenter`。

### 6.5 版本敏感（换游戏版本就得重做）

- Godot 原生偏移只对 **4.5.1 mono x86_64** 有效。
- `CardCatalog`、各屏字段路径基于 **v0.114.0** 反编译。

### 6.6 Git

- `bin/`、`obj/`、`captures/`、`*.log` 已进 `.gitignore`，**别再提交**（本地文件仍可用）。
- `tools/SeqTest`、`tools/NativeProbe`、`tools/CardCatalogCheck` 在仓库外，它们的 csproj 改动不受版本控制，换机器要一起带走。

---

## 7. 想加东西时的最短路径

| 你想做的事 | 从哪开始 |
| --- | --- |
| 加一个新屏的读写 | `agent.md §7` 八步 + `p0-screen-machine.md` 查判别 + `p0-room-graphs.md` 查字段 |
| 改接口返回结构 | `docs/bridge-state-api.md` §0 速查 → 改 `RunSnapshot`/`ScreenPayloads` → 同步断言 |
| 换游戏版本 | `native-coords.md` 重新标定 + `card-catalog.md` 重新生成 + 全屏活体验证 |
| 上策略层 | 只消费 `observe`（phase + option id），永不读坐标；先做 T6 减少动作次数 |
| 找某个字段从哪来 | `state-map.md §9` / `p0-room-graphs.md`，确认不了就查 `types-0.114*.txt` |
