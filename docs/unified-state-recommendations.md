# GameBridge「统一状态 + 统一选择」设计评审 —— 改进建议

> 本文是对 `GameBridge-unified-state-review.md` 的回应。结论基于对仓库源码的实际核对
> （`src/Reading/*`、`src/Actions/*`、`src/Native/*`、`src/Contracts/*` 与 `docs/bridge-state-api.md`），
> 不是凭空设计。每条建议都尽量落到具体文件与行号。

---

## 0. 总体结论（先说判断）

**这套东西的方向是对的，而且已经实现了大约八成。不要推倒重做。**

评审文档把现状描述得比实际更"原始"。核对源码后，事实是：

- 提议的 `GET /api/state` 返回 `state + choices` 原子快照 —— **已经存在**，就是 `GET /api/observe`。
  [ObserveView.Build](../src/Actions/ObserveView.cs#L131-L140) 明确写着"零额外读取"：
  choices 与 state 来自**同一份** `RunSnapshot`，天然原子，不存在两次读漂移。
- 提议的 `ready` 单一判据 —— **已经存在**，就是 `ObserveSnapshot.Interactive`
  （[ObserveView.cs:137](../src/Actions/ObserveView.cs#L137)）：`ok && !waiting && supported && 至少一个 enabled 选项`。
  战斗内用游戏自己的 `phase==3` 判定（[ObserveView.cs:406](../src/Actions/ObserveView.cs#L406)），不靠手牌张数、不靠 sleep。
- 提议的"稳定语义 id + 过期校验" —— **部分存在**：`play:<uid>` / `enemy:<uid>` / `map:<col>,<row>` /
  `rest:<OptionId>` 是稳定 id；`reward:<type>:<index>` 在 act 时核对 type，不匹配报 "stale id?"
  （[DecisionActions.cs:293](../src/Actions/DecisionActions.cs#L293-L294)）。
- 提议的 L0–L4 分层 —— **已经存在**，见 §3 的逐层映射。

所以真正要做的不是"换一套接口范式"，而是**修掉三个具体的坏味道**，它们正是案例 A/B 的根因：

| # | 坏味道 | 现状（代码证据） | 后果 |
|---|---|---|---|
| **D1** | 验证用"通用指纹 diff"，不是"声明的预期转换" | [ScreenActions.HasChanged/Fingerprint](../src/Actions/ScreenActions.cs#L876-L903)：只要屏幕或负载摘要**变了任何一点**就算成功 | 案例 A：点进"每日挑战"也会让 menu 指纹变化 → 误判成功 |
| **D2** | 用 `Thread.Sleep` 做"稳定化" | [QuitToMainMenu:640](../src/Actions/ScreenActions.cs#L640) `Sleep(1200)`、[MenuAction:689](../src/Actions/ScreenActions.cs#L689) `Sleep(250)`、[OpenShop:75](../src/Actions/ScreenActions.cs#L75) `Sleep(350)`、[PauseAction:561](../src/Actions/ScreenActions.cs#L561) `Sleep(200)` | 案例 B：game_over 淡入 1.2s 不够，点击被禁用态吞掉 |
| **D3** | 读不到就退化成"看起来正常"的默认值 + 缺通用 visible | [ObserveMenu.Layer 默认 "main"](../src/Actions/ObserveView.cs#L121)；[NativePositions](../src/Native/NativePositions.cs#L26-L35) 标定了 rect/scale/parent，**没有 visible 偏移** | 案例 A：layer 恒为 main → 按主菜单坐标打进子菜单 |

**一句话建议：保留 `/api/observe` + `/api/act` 这套已经同构的接口，把 D1/D2/D3 修掉，
"任何屏都是状态、任何可点件都是选择、失败只有 wait" 的目标就达成了。** 下面逐题展开。

---

## 1. 接口粒度：合并，不要拆（问题 1）

**建议：单一原子接口，`state` 与 `choices` 一起返回，`ready` 是唯一成功判据。**

- 用户循环里的"状态成功 && 选择成功"应当**坍缩成一个 `ok && ready`**，而不是两个独立成功条件。
  理由：choices 是从 state 派生的（同一份快照），把它们拆成两个接口等于人为制造"两次读之间漂移"，
  正好是评审担心的问题。现状 [ObserveView.Build](../src/Actions/ObserveView.cs#L131) 已经做对了——不要退回去。
- 命名注意：提议的 `GET /api/state` 与**现有战斗快照** `/api/state` 撞名
  （见 [bridge-state-api.md §1](bridge-state-api.md)）。建议：
  - 决策统一接口沿用 **`/api/observe`**（它本来就是 state+choices），或新增 `/api/v2/state` 并明确弃用旧战斗 `/api/state`；
  - `/api/run` 保留为**执行层/调试超集**（带坐标），符合项目硬约束"P1 接口不删除"。
- `ready=false` 时仍返回 `state`（让调用方知道在哪个屏、卡在什么原因），但 `choices=[]`，
  附 `waitingReason` + `retryAfterMs`。循环的唯一反应是 `wait → 重读`。

**契约微调建议**（在现有 `ObserveSnapshot` 上增量改，不新建）：

```jsonc
{
  "ok": true,
  "ready": true,                 // = 现 interactive，改名或保留皆可
  "waitingReason": null,
  "retryAfterMs": null,
  "stateVersion": 42,            // 新增：单调 staleness token，见 §2/§7
  "state": { "screen": "combat", "layer": null, "data": { /* 现 player/combat/graph/menu… */ } },
  "choices": [ /* 现 options + also + targets 合并，见 §2 */ ]
}
```

> 把 `options` / `also` / `targets` 三个数组合并成一个 `choices[]`，用 `kind` 区分
> （`play_card` / `target` / `end_turn` / `confirm` / `skip` …）。现状分三个数组是历史包袱，
> 对循环而言它们都是"一个可执行 id"，没有本质区别。`targets` 之所以单列，是因为旧 play 需要 `target` 参数——
> 按 §4 把目标建模成独立 choice 后，这个特殊性就消失了。

---

## 2. choice id 稳定性：稳定语义 id + 显式 `stale_choice`（问题 2）

**建议：用稳定 id，不用"每次重读重新编号的 index"；过期要表达成独立结果 `stale_choice`，让循环"重读"而非"重试同一 id"。**

现状盘点（[DecisionActions.ActCore](../src/Actions/DecisionActions.cs#L45-L129)）：

| 屏 | 现 id | 稳定性 | 建议 |
|---|---|---|---|
| 战斗手牌 | `play:<uid>`（对象地址） | ✅ 稳定 | 保留 |
| 敌人 | `enemy:<uid>` | ✅ 稳定 | 保留 |
| 地图 | `map:<col>,<row>` | ✅ 稳定 | 保留 |
| 休息 | `rest:<OptionId>` | ✅ 语义稳定 | 保留 |
| 奖励 | `reward:<type>:<index>` | ⚠️ index 会因领取错位，但 act 核对 type | 保留 type 守卫；index 仅作定位 |
| 选卡奖励 | `card:<i>` | ❌ 纯 index | 改 `card:<modelId>`（同 id 多张时加序号消歧） |
| 选卡屏 | `card_select:<i>` | ❌ 纯 index | 候选来自 `NCardGrid._cards`，用 `CardModel` 地址做 uid |
| 遗物三选一 | `relic:<i>` | ❌ 纯 index | 用 `RelicModel.Id`（`relic:<ID>`） |
| 角色 | `char:<i>` | ❌ 纯 index | 用角色 id（`char:IRONCLAD`），随机按钮 `char:random` |
| 事件 | `event:<i>` | ⚠️ index | 用 `textKey` 做语义守卫（act 时核对） |
| 商店 | `shop:<i>` | ⚠️ 全局编号稳定，但售罄会变 | 保留 index + act 核对 `stocked/item` |

**核心原则：id 应当指向"语义实体"，不是"屏幕上的第几个位置"。** 凡是模型里有内在身份
（卡牌 uid / 遗物 id / 角色 id / 地图坐标）就用它；只有 index 可用的，act 时必须**重读并核对内容**
（像 `reward` 核对 type 那样），内容不符 → `stale_choice`。

**过期怎么表达**（关键）：act 内部流程应为

```
重读快照 → 解析 id 指向的实体 →
  实体不存在 / 内容已变 / 屏幕已变  → 返回 stale_choice（附最新 state）
  实体存在但 disabled / 游戏过渡中  → 返回 not_ready（附 retryAfterMs）
  实体存在且可点                  → 点 → 验证声明转换（§5）
```

`stale_choice` 与 `not_ready` 必须**分开**：前者告诉循环"你手里的选择作废了，重读后重新选"，
后者告诉循环"选择还有效，只是现在不能出手，等一会儿"。现状两者都被塞进 `rejected`
（[ActionOutcome.Fail](../src/Contracts/ActionOutcome.cs#L18)），循环无法区分，这正是"重试同一 id 乱点"的土壤。

**`stateVersion` 的作用**：给每次快照一个单调 token（由 `RoundNumber` / screen / roomId / rewardSetId /
menuLayer 等权威计数派生，见 §7）。循环 act 时带上它读到的 version；桥发现 version 已落后 →
直接 `stale_choice`，不必等点击落空。这是"两次读之间世界变了"的无歧义信号。

---

## 3. 就绪判定：分层合取，最硬的信号优先（问题 3）

**建议：`ready` 定义为分层合取，按"权威且免费 → 需要标定"排序，绝不引入 sleep。**

```
ready = ok
      && !flags.transition                 // 游戏权威过渡标志（IsChangingRooms），免费
      && gameStateAllows(screen)           // 各屏自己的状态机，免费、最硬
      && ∃ choice: enabled && visible && positionStable
```

各层信号来源：

1. **游戏自身状态机（最硬，已有）**
   - 战斗：`PlayerCombatState._phase==3`（[ObserveView.cs:406](../src/Actions/ObserveView.cs#L406)）。
   - 地图：`!isTraveling && isOpen`；商店：`isOpen`；宝箱：`proceedState`；事件：`isFinished || options.Count>0`。
   - 这些是游戏**自己**用来决定"能不能操作"的字段，比任何外部推断都准。继续用，不要换成时间。

2. **`_isEnabled`（托管字段，可读，已有）** + **派生 visible（游戏逻辑，已有但特例化）**
   - 主菜单 `continue/abandon/singleplayer` 的可见性 = `_readRunSaveResult != null`，这是游戏 `RefreshButtons`
     自己的判据（[bridge-state-api.md §22](bridge-state-api.md)），**不是猜**，可以保留。
   - 但这类"按屏反推 visible"是特例，通用解见第 4 层。

3. **位置稳定（两次采样一致，无 sleep）**
   - 做法：在**同一次快照读取过程内**，对目标锚点的原生 global rect 读两次（读操作本身耗时 ~ms 级），
     两次相等（容差 ε≈0.5px）→ 稳定；不等 → 正在动画 → 该 choice `stable=false`。
   - **关键：不要为了"等稳定"而 sleep。** 要么这次读到稳定就 ready，要么读到不稳定就 `ready=false` 让循环下一轮再来。
     采样成本是"多一次原生 rect 读"，不是"多等几百毫秒"。
   - **只对即将被 act 的那个 choice 做稳定采样**，不必每轮对所有 choice 采样，避免拖慢高频 observe。
     observe 给"粗 ready"（状态机+enabled），act 内部对目标 choice 补一次"精 ready"（visible+stable）。

4. **通用原生 `CanvasItem.visible`（需一次性标定，见 §6 / D3）**
   - 标定后所有屏统一读 visible，取代第 2 层的按屏特例。

**有没有更硬的判据？** 有——就是第 1 层的游戏状态机。`phase==3` 这类字段是游戏内部决策的直接输入，
比"位置稳定"更权威（位置稳定只是动画的间接代理）。所以优先级是：**状态机 > enabled/visible > 位置稳定**。
位置稳定用来兜住"状态机说可以、但 UI 还在滑入"的窗口（案例 B 的 game_over 正是这种：模型已 game_over，
但按钮还在淡入禁用态）。

---

## 4. 多步交互：拆成原子 choice，让循环多走几圈（问题 4）

**建议：拆成"一次点击 + 一个声明转换"的原子 choice，由循环串起来；不要把多步藏进一个复合动作。**

现状的复合动作（缺陷 6.4 的实体）：

- [PotionCore](../src/Actions/ScreenActions.cs#L745-L788)：点槽位 → 等 popup → 点 Use → 等瞄准 → 点敌人，**一个 act 内连点 3~4 次**。
- [QuitToMainMenu](../src/Actions/ScreenActions.cs#L590-L653)：ESC → give_up → modal:yes → game_over → main_menu，**4 步复合**。
- [LeaveShop](../src/Actions/ScreenActions.cs#L120-L151)：关货架 → 点 Proceed，**2 步复合**。

问题：循环看不到中间态，任何一步失败都被打包成一个 `unverified`，无法定位、无法恢复。

**推荐建模：把"中间态"暴露成状态，把"下一步"暴露成 choice。**

- **指向性出牌**：`play:<uid>`（需要目标的牌）点击后，游戏进入瞄准态。下一轮 observe 应返回
  `state.screen=combat, state.data.targeting=true`，`choices=[enemy:<uid>…, cancel]`。
  于是"选牌→选目标"= **两轮循环**，每轮一个语义 choice，每轮独立验证。
  这正好取代现状 `play` 的 `target` 参数（[DecisionActions.ResolveTarget](../src/Actions/DecisionActions.cs#L326)）——
  目标不再是 act 的隐藏参数，而是下一轮的显式 choice。
- **药水**：`potion:use:<slot>` 只负责"点槽位开 popup"；popup 打开后 observe 给
  `choices=[potion:confirm, potion:discard]`（或进入瞄准态给 `enemy:<uid>`）。
- **地图节点→确认**：若游戏有确认弹窗，弹窗本身就是 `modal` 屏，`choices=[modal:yes, modal:no]`，天然原子。

**为什么这样更不容易变成"复合动作补丁"？**

1. 每个 choice 只对应**一次点击 + 一个可观测转换**，验证简单、失败可定位。
2. 循环看见中间态，可以在任何一步取消 / 恢复（瞄准态给 `cancel`，popup 给 `discard`）。
3. 新增多步交互 = 新增几个原子 choice + 几个中间状态，**不需要写新的复合流程代码**。
4. 符合硬约束"循环只有读和选两个原语"——任何多步序列都必须能表达成"单 choice 的序列 + 可观测中间态"。

**复合动作可以保留，但只能是" convenience 宏"**：建立在原子 choice 之上、明确标注、内部仍逐步验证。
`quit:main_menu` 这种"一句调用走完"可以作为宏存在，但它的每一步必须复用原子 choice 的验证逻辑，
而不是自己再写一套 sleep+盲点。**原语层必须只有原子 choice。**

---

## 5. act 返回语义：5 个状态，坍缩成 3 种循环行为（问题 5）

**建议：区分 `applied / not_ready / stale_choice / failed / applied_but_unverified`，分类不多余——它决定循环走 wait 还是重读。**

循环只有 `wait` 与 `重来` 两个出口，但"重来"有两种：**等一会儿再试同一选择** vs **重读后换一个新选择**。
不分类就无法区分这两种，于是退化成"重试同一 id"（危险）。映射表：

| act 结果 | 含义 | 循环行为 | 是否发过输入 |
|---|---|---|---|
| `applied` | 点击 + **声明转换验证通过** | 用返回的新 state 继续 | 是 |
| `not_ready` | 游戏过渡中 / 目标 disabled | `wait(retryAfterMs)` → 重读，**选择仍有效** | 否 |
| `stale_choice` | id 失效 / 世界已变（version 落后） | **重读 → 重新选**，绝不重试同一 id | 否 |
| `applied_but_unverified` | 发了输入，但超时未观测到声明转换 | **重读** discovering 实际状态，按新状态决策 | 是 |
| `failed` | 真错误（bad id / 无坐标 / 附加断开） | 报错 / 重读 | 否 |

坍缩后其实是 3 种行为：**继续（applied）/ 等（not_ready）/ 重读（stale、unverified、failed）**。
分类的价值在于：

- `not_ready` 明确"别发输入、等"，避免对禁用态点击（案例 B）。
- `stale_choice` 明确"换选择"，避免对过期 id 乱点（案例 A 的后续）。
- `applied_but_unverified` 明确"已经点过了，别盲目再点一次，先重读看实际怎样"——这是防重复点击的关键。

**现状差距**：[ActionOutcome](../src/Contracts/ActionOutcome.cs) 只有 `ok / status / reason`，
`status` 把 `rejected`（没发输入）和 `unverified`（发了没验证到）分开，但 `rejected` 内部
**混装了 not_ready + stale + failed**（看 [ScreenActions](../src/Actions/ScreenActions.cs) 里所有 `Fail(...)` 调用）。
建议把 `rejected` 拆成 `not_ready / stale_choice / failed` 三个明确 status。

**act 返回新 state**：提议的"act 返回执行后新状态，循环不用再读一次"是对的，采纳。
进一步：`stale_choice` 和 `applied_but_unverified` 也**应当附带最新 state**，让循环一次拿到"世界现在什么样"，
省一次往返。`applied` 附带的 state 必须是**验证转换时读到的那份**，保证 state 与结果一致。

---

## 6. "点击被吞"：前置校验 + 声明转换后置校验 + 暴露阻塞态（问题 6）

**没有输入回执是硬约束，不要追求"通用点击回执"。可靠信号来自三处：**

**(a) 前置校验（防止大部分吞点击）**——act 点击前必须确认：
- `enabled`（托管 `_isEnabled`，可读）；
- `visible`（标定后的原生位，§D3）；
- `positionStable`（两次采样一致）；
- **无阻塞态**：当前不在 modal / targeting / pause / transition。

**(b) 暴露"会静默吞输入"的阻塞态**（这是最被低估的信号）：
项目记忆里已有教训——"无选中牌时按 Escape 会打开暂停菜单，导致后续所有输入被静默吞掉"。
说明 **modal / pause / targeting 这些状态会吃掉点击**。把它们作为 `state` 的一等字段暴露
（现状已有 `run.targeting`、`modal` 屏、`pause` 屏），循环就知道"此刻点击会被吞，先处理阻塞态"。
可进一步标定的原生信号（按性价比排序）：
- `NModalContainer.<OpenModal>`（托管，已有）→ 是否有弹窗压栈；
- `NTargetManager._targetMode`（托管，已有，记忆约束要求用它判瞄准）→ 是否在瞄准；
- Godot `Viewport.gui_focus_owner` / `Control.mouse_filter`（原生，需标定，**高成本低收益，不建议优先做**）。

**(c) 后置校验：声明的预期转换（D1 的修复，最关键）**
点击后轮询**该动作声明的具体 postcondition**，而不是通用指纹 diff。三种"吞"的区分：

| 现象 | 判据 | 归类 |
|---|---|---|
| 点空了（坐标/命中问题） | 前置 stable+visible 通过，但 postcondition 完全没发生，且状态无任何变化 | `applied_but_unverified` → 重读 |
| 游戏在过渡（点了没用） | `flags.transition` 或状态机处于非操作相位 | 前置就该 `not_ready`，不该发输入 |
| 游戏选择忽略（禁用态） | 前置 `enabled=false` / `visible=false` | 前置就该 `not_ready` / `stale_choice` |

**结论**：除了"再读状态对比"，确实没有完美的通用回执；但**前置 enabled+visible+stable+无阻塞态**
能挡掉绝大多数吞点击，**后置声明转换**能无歧义判定"到底有没有生效"。把这两件事做扎实，
比去标定 `gui_focus_owner` 这类原生焦点字段划算得多。

---

## 7. 一致性：双读 + 过渡守卫做一致性，version token 做 staleness（问题 7）

**建议：不要追求"跨域原子快照"（只读+不挂起做不到）；用双读+过渡守卫保证一致性，用 version token 给循环做 staleness。**

现状（[ClrmdStateReader.ReadWithRetry](../src/Reading/ClrmdStateReader.cs#L44-L91)）：
- 捕获 `TornReadException` → 同一附加下重读一次；
- 硬失败 → 重附加一次；
- `suspend:false`（[ClrmdStateReader.cs:119](../src/Reading/ClrmdStateReader.cs#L119)），游戏全程在跑。

**关键事实：ClrMD 读托管堆 与 ReadProcessMemory 读原生布局，无法在不挂起进程的前提下做成原子。**
所以"快照版本号 + 不一致整体重读"不能作为**一致性保证**，只能作为**循环侧的 staleness 检测**。分两件事：

1. **一致性（桥内部）**：
   - 保留关键字段双读校验（已有，便宜，抓住大部分撕裂）。
   - **先读托管模型（权威语义），再读原生 rect（坐标）**；原生 rect 只是托管实体的投影。
   - 用 `flags.transition`（`IsChangingRooms`）做总守卫：过渡为真 → 整份快照判 `waiting`，丢弃，不返回半新半旧。
   - act 点击前**对目标 choice 的原生 rect 再读一次**（act 本来就重读快照），把"读→点"窗口缩到最小。
2. **staleness（循环侧）**：
   - 引入单调 `stateVersion`，由几个权威计数派生：`RoundNumber`、screen 身份、roomId、rewardSetId、menuLayer。
   - 它不是"一致性证明"，而是"世界有没有变"的廉价 token。循环 act 带上 version，落后 → `stale_choice`。

**不要过度设计**分布式快照协议。双读 + 过渡守卫 + act 前重读，已经能把撕裂危害压到很低；
version token 解决的是"循环拿着旧选择"的问题，与一致性是两回事，别混为一谈。

---

## 8. 未知字段退化：fail-closed，`unknown → ready=false`（问题 8）

**建议：读不到 → `ready=false` 且 `choices=[]`（fail-closed），绝不退化成"看起来正常"的默认值。**

- 现状反例：[ObserveMenu.Layer 默认 "main"](../src/Actions/ObserveView.cs#L121)。
  虽然 [bridge-state-api.md §6](bridge-state-api.md) 规定"子菜单栈读不到 → `menu.unknown`，不假装在主菜单本体"，
  但 record 的默认值是 `main`，一旦读取路径漏设 unknown 就会退化成 main——**这正是案例 A 的根因**。
  建议：把默认值改成 `unknown`，并让 ObserveView 对 `layer==unknown` 返回 `waiting`/`ready=false`，不给任何按钮。
- **整屏未知** vs **单个 choice 不可判定**，分开处理：
  - 整屏读不到 / 关键判据缺失 → `state` 保留已知部分，`ready=false`，`choices=[]`。循环 wait/重读，绝不基于猜测点击。
  - 单个 choice 的 enabled/visible 读不到 → **把该 choice 从数组删掉**（或 `enabled=false` + `data.unknown=true`），
    其余可判定的 choice 照常给。不要因为一个 choice 不可判定就把整屏判死。
- **对循环最安全的语义**：`ready=false` + 空 choices = "现在什么都别做，重读"。
  这比"保留 state 但删 choice"更保守；两者都可接受，但**绝不能**让不可判定的 choice 以 `enabled=true` 出现。

原则一句话：**宁可让循环多等一轮，也不让一个猜出来的默认值驱动一次点击。**

---

## 9. 分层评价：L0–L4 合理，把 L4 从"通用 diff"升级成"声明转换"（问题 9）

**L0–L4 划分合理，且与现有文件一一对应。最成熟的范式是"affordance + 前置/后置条件契约"，落点就在 L4。**

| 层 | 职责 | 现有文件 | 评价 |
|---|---|---|---|
| L0 读数 | rect / visible / enabled / 位置稳定 | [ClrmdStateReader.*](../src/Reading/ClrmdStateReader.cs) + [NativePositions](../src/Native/NativePositions.cs) / [NativeUi](../src/Native/NativeUi.cs) | 合理；缺通用 visible（D3） |
| L1 视图 | screen/layer/data/choices 同构 | [RunSnapshot](../src/Contracts/RunSnapshot.cs) → [ObserveView](../src/Actions/ObserveView.cs) | 合理；已同构 |
| L2 决策 | choices 从可点件派生；ready 单一判据 | [ObserveView.Interactive](../src/Actions/ObserveView.cs#L137) | 合理；补 visible+stable |
| L3 动作 | act(id)=重读→查件→校验→点→等转换 | [DecisionActions](../src/Actions/DecisionActions.cs) + [ScreenActions](../src/Actions/ScreenActions.cs) | 合理；但每屏手写（6.5） |
| L4 验证 | 动作自带 expected transition | [VerifyChange/HasChanged/Fingerprint](../src/Actions/ScreenActions.cs#L840-L903) | **弱环：现在是通用 diff，不是声明转换（D1）** |

**范式选择**：

- **MDP / 强化学习**：过度。调用方（LLM/策略）才是 policy，桥只需提供干净的 state+action 空间，不需要在桥内做决策学习。
- **状态机**：✅ 采纳。每个屏是一个状态，每个 choice 是一条带守卫的转移。
- **能力表 / affordance**：✅ 采纳。choice = `{ id, kind, precondition, input, expectedPostcondition }`。
- **声明式 UI 树 diff**：L0 已经在做（原生节点矩形/父子链）。

**最有杠杆的改动：把 L4 做成"每个 choice kind 声明一个 postcondition 谓词"的表，而不是通用指纹。**

```csharp
// 示意：声明转换表（取代 HasChanged 通用 diff）
// menu:singleplayer 的成功 ≠ "menu 变了任何一点"，而是 "layer 变成 singleplayer"
ExpectedTransition("menu:singleplayer", after => after.Menu?.Layer == "singleplayer");
ExpectedTransition("menu:standard",     after => after.Screen == "menu.character_select");
ExpectedTransition("endturn",           after => after.Combat.Turn > before.Combat.Turn
                                              && after.Combat.Phase == 3);
ExpectedTransition("play:<uid>",        after => !after.Combat.Hand.Any(c => c.Uid == uid)
                                              || after.Combat.Player.Energy < before.Energy
                                              || 目标敌人 Hp 下降);
```

这样**案例 A 会被自动抓住**：点进"每日挑战"让 `layer==daily`，不满足 `singleplayer` 的 postcondition →
`applied_but_unverified`，循环重读发现走错了，而不是误判成功继续乱点。
项目记忆里"出牌验证三选一""结束回合双重条件"其实已经是声明转换的雏形——把它们**推广到所有屏**即可。

**关于 6.5（每屏手写）**：L1/L3 的"每屏一段 payload + switch + 动作 + 等待"可以用**声明式能力表**收敛：
每屏注册一组 `{ 语义来源字段路径, choice 派生规则, postcondition }`，公共框架负责"重读→校验→点→验证"。
这是中期重构方向，**优先级低于 D1/D2/D3**——先修正确性，再降扩展成本。

---

## 10. 测试策略：声明转换单测 + 确定性时序仿真 + 实录回放（问题 10）

除 mock reader + golden 快照外，重点补三类（尤其针对"点击不生效"的时序问题）：

1. **声明转换单测（直接回归案例 A/B，无需游戏）**
   对每个 choice kind 喂 `(before, after)` 状态对，断言验证器**接受正确转换、拒绝错误转换**。
   例：`menu:singleplayer` 的 after 是 `layer==daily` → 必须判失败。这条测试就是案例 A 的回归守卫。

2. **就绪真值表测试**
   枚举 `phase / flags.transition / enabled / visible / stable` 组合 → 断言 `ready`。
   覆盖"状态机说可以但 UI 还在滑入"（game_over 淡入）→ `ready=false`。

3. **确定性时序仿真（解决"点击被吞"不可复现）**
   做一个**假时钟 + 假 reader**：点击后按预设脚本推进游戏状态（模拟动画/过渡/禁用态延迟），
   而不是真 sleep。于是可以确定性地复现：
   - game_over 按钮 1.2s 后才 enable → 验证桥在 enable 前 `not_ready`、enable 后才点；
   - 子菜单滑入期间坐标在变 → 验证 `stable=false` 时不点；
   - 点击落空 → 验证产出 `applied_but_unverified` 而非盲重试。
   现有 `SeqTest`（173 断言）已覆盖动作序列与超时/失败路径，**扩展它接入这个仿真状态机**即可。

4. **实录回放（golden trace）**
   项目硬约束要求全链路落盘日志。利用它：录一整局真实 `RunSnapshot` 序列，离线回放穿过
   ObserveView + 验证器，做"决策视图 + 验证结论"的 golden 回归。游戏版本升级后重录对比。

5. **原生偏移标定守卫**
   [NativePositions](../src/Native/NativePositions.cs#L26-L35) 的偏移是活体标定的，游戏版本一变就漂。
   用 NativeProbe verify 模式对已知节点做断言；读不到/校验不过 → `unknown`（fail-closed），**绝不猜**。

6. **不变量测试（property）**
   - `ready=false` 时任何 act 都不发输入；
   - 失败后绝不重试同一 id（必须 stale→重读）；
   - 任何 choice 的 `enabled=true` 都蕴含 visible 已知为真。

---

## 11. 优先级路线图（可执行）

按"先修正确性，再降扩展成本"排序：

### P0 —— 修掉造成真实误操作的三个坏味道

- **D1 声明转换取代通用 diff**（最高杠杆）
  在 [ScreenActions](../src/Actions/ScreenActions.cs#L840-L903) 引入 per-kind `ExpectedTransition` 表，
  `VerifyChange` 改为校验声明 postcondition；`HasChanged/Fingerprint` 降级为调试旁证。
  先把 menu / game_over / endturn / play 四类接上（案例 A/B 直接相关）。
- **D2 去掉稳定化 sleep**
  删除 [QuitToMainMenu:640](../src/Actions/ScreenActions.cs#L640)、[MenuAction:689](../src/Actions/ScreenActions.cs#L689)、
  [OpenShop:75](../src/Actions/ScreenActions.cs#L75)、[PauseAction:561](../src/Actions/ScreenActions.cs#L561) 的 `Thread.Sleep`，
  换成"位置稳定采样 + 游戏状态机"判定（§3）。`WaitFor` 的轮询 `Sleep(PollMs)` 是**合法轮询**，保留。
- **D3 fail-closed + 通用 visible**
  把 [ObserveMenu.Layer](../src/Actions/ObserveView.cs#L121) 默认改 `unknown`；
  用 NativeProbe 对"已知可见/已知隐藏"同类节点做内存 diff，标定 `CanvasItem.visible` 位，
  在 [NativePositions](../src/Native/NativePositions.cs) 加 `OfCanvasVisible` 偏移，[NativeUi](../src/Native/NativeUi.cs) 统一读 visible。

### P1 —— 让循环语义无歧义

- 拆 `ActionOutcome.Status`：`rejected` → `not_ready / stale_choice / failed`；新增 `applied_but_unverified` 语义（§5）。
- act 在 `applied / stale_choice / unverified` 都附带最新 state（§5）。
- 引入 `stateVersion` staleness token（§2/§7）。
- 把纯 index 的 id 换成语义 id（card/relic/char），或加 act 内容守卫（§2）。

### P2 —— 多步交互原子化

- 把 targeting / potion popup / shop leave 的中间态暴露成 state，下一步暴露成 choice（§4）。
- `play` 的 `target` 参数改为"下一轮 enemy choice"；复合动作降级为可选宏。

### P3 —— 降扩展成本

- L1/L3 声明式能力表收敛"每屏手写"（§9 / 6.5）。
- 合并 `options/also/targets` 为单一 `choices[]`（§1）。

> 交付约束（项目记忆）：每个 P 阶段同步更新 `bridge-state-api.md` / `state-map.md` /
> `handoff-fullrun-api.md` / `README.md`，并配套单测、保证 SeqTest 全绿后再交付。

---

## 12. 对"是不是根本不该这么做"的正面回答

**不，应该这么做，而且已经走在正确的路上。**

"读内存 + 点坐标"的外挂式桥，在"不能改游戏/不能注入/不能挂起"的硬约束下，
**唯一可行的抽象就是"统一状态 + 统一选择 + 声明式验证"**。评审提议的契约与分层完全成立，
且与现有 `/api/observe` + `/api/act` 高度吻合。

真正的风险不在范式，而在三个执行细节（D1 通用 diff、D2 sleep、D3 fail-open + 缺 visible）。
它们让"看起来同构"的接口在边界情形下产生误操作。**把这三处修掉，比引入任何新范式都更能达成目标。**

唯一需要克制的冲动：不要为了"更通用"去标定原生输入焦点、做跨域原子快照、或在桥内塞 MDP——
那些是高成本低收益的过度设计。**游戏自己的状态机 + 声明转换 + fail-closed，就是这套约束下的最优解。**

---

## 13. 落地后复审（c2df035）：更改清单

> §0–§12 是对设计评审的回应（写于落地前）。D1/D2/D3、status 五态拆分、`stateVersion`、
> 主菜单/角色选择支持已在 `c2df035` 落地。本节是对**落地后**代码的复审
> （取证：构建 0 错误、SeqTest **173 断言**全绿），回应落地后复审问题表，按严重级排序。

### 13.0 先校准复审本身的两处偏差

1. **「InputSent 无调用方、属潜在坑」不准确。** [DecisionActions.cs:67](../src/Actions/DecisionActions.cs#L67)
   内联了同一段白名单逻辑，是活调用方。后果已可证实：`play:*`/`endturn` 成功态是 `played`/`ended`
   （[SequencePlayer.cs:396](../src/Actions/SequencePlayer.cs#L396)、[:467](../src/Actions/SequencePlayer.cs#L467)），
   不在白名单内，且 `PlayOne` 不设 `SnapshotAfter` → **战斗类 act 响应永远不带 `state`**，
   "act 直接带出新状态"（§5）的设计在战斗域失效。这是活缺陷，不是潜在坑。
2. **复审漏了 status 词表冲突**：`skipped` 在 RunActions/ScreenActions 表示"点了且验证成功"，
   在 SequencePlayer 表示"没发输入"（费用不足/怪物回合）；`failed` 在 SequencePlayer 还用于
   "点了但验证失败"（[SequencePlayer.cs:409](../src/Actions/SequencePlayer.cs#L409)、[:496](../src/Actions/SequencePlayer.cs#L496)）。
   因此**无论白名单还是黑名单推断 InputSent 都必错**，修法见 13.2。

### 13.1 高：stateVersion 超 JS 安全整数（确认缺陷）

- 现状：[ObserveView.cs:391](../src/Actions/ObserveView.cs#L391) 返回完整 64 位 FNV，JSON 以数字输出；
  JS `JSON.parse` 丢精度后回传必不等 → 永久 `stale_choice`，动作全被拒。
- 建议：一行掩码截到 53 位，保持数字契约不变：`return (long)(hash & ((1UL << 53) - 1));`。
  version 只做相等比较，53 位熵足够；[BridgeServer.cs:489-493](../src/Server/BridgeServer.cs#L489-L493)
  的 `TryGetInt64` 解析无需改。
- 不推荐改字符串序列化：要动解析端、文档、所有客户端，收益相同。
- 配套：改 `bridge-state-api.md:294` 示例值；SeqTest 加断言 `version <= 9007199254740991`。

### 13.2 中：InputSent 与战斗 act 缺 state（确认缺陷，见 13.0）

- 建议：把 `InputSent` 从"按 status 推断"改为**生产端显式声明**的 `init` 属性
  （[ActionOutcome.cs:38](../src/Contracts/ActionOutcome.cs#L38)）：凡发过点击/按键的路径置 true
  （RunActions、ScreenActions 的 `VerifyChange`/`Completed`/两个 `Unverified`、MapActions）；
  SequencePlayer 的 `StepResult` 同样加该字段（played/ended/验证失败/超时=true；
  skipped/gone/dry-run/前置拒绝=false），`PlayOne` 透传。
- [DecisionActions.cs:67](../src/Actions/DecisionActions.cs#L67) 改用 `outcome.InputSent` → 战斗 act 恢复附带 `state`。
- 理由：status 是开放的具体动词表（selected/bought/opened/played/ended/traveling…），
  用字符串白/黑名单推断布尔量永远追不上词表；显式声明按构造正确。
- 配套：SeqTest 加断言"play 成功后 act 响应 `state != null`"。

### 13.3 中：legacy `unverified` 未并入五态契约（确认缺陷）

- 现状：[MapActions.cs:64](../src/Actions/MapActions.cs#L64) 与 [ScreenActions.cs:901](../src/Actions/ScreenActions.cs#L901)
  （静态 `Unverified`，唯一调用方 LeaveShop [:135](../src/Actions/ScreenActions.cs#L135)）仍返回契约外的 `unverified`。
- 建议：两处改 `applied_but_unverified`（都是"点了但超时"），并补 `RetryAfterMs`/`SnapshotAfter`，
  对齐实例版 `Unverified`（[:815-826](../src/Actions/ScreenActions.cs#L815-L826)）的字段形状；随后删除静态重载或合并为一个。
- 配套：SeqTest 补 map 超时、shop:leave 超时的 status 断言。

### 13.4 低：手牌签名只含 slot（确认，弱信号补强）

- [ObserveView.cs:353](../src/Actions/ObserveView.cs#L353) 改 `x => $"{x.Slot}:{x.Uid}"`。同槽换牌不再漏报变化；
  仍定位廉价信号，不作一致性证明（§7）。SeqTest 加"同 slot 不同 uid → version 变"。

### 13.5 低：文档漂移（确认，一次性同步）

- 实测断言数 **173**（文档里的 147 已过期）。需改：
  - `agent.md`：:19（非目标含主菜单/选人，已支持）、:29/:96/:137（147）、:58/:103（ok/unverified、rejected 旧词）、:116（主菜单"只识别"）；
  - `docs/index.md`：:15/:29/:40/:80/:91/:92/:149，及 :94 HEAD 已为 `c2df035`；
  - `bridge-state-api.md:389` "单调 stateVersion" 措辞——FNV 哈希不单调，应写"相等比较 token"。

### 13.6 低：version 前置双读（设计如此，不改）

- [DecisionActions.cs:46](../src/Actions/DecisionActions.cs#L46) 的预读是 advisory 闸门，ActCore 内部重读才是权威校验；
  两层故意不原子。建议只补一句注释/文档说明，**不要**合并成一次读（会丢掉点击前重校验）。

### 13.7 实施顺序与验证

高（1 行）→ 中 InputSent → 中 unverified → 低签名 → 低文档；每步跑构建 + SeqTest 全绿再进下一步。
全部为逻辑层改动，**无需实机验证**。新增断言：version 安全范围、战斗 act 带 state、
map/shop:leave 超时 status、同槽换牌 version 敏感。