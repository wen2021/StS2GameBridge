# GameBridge —— 把游戏操作变成接口调用（完全外置，零视觉依赖）

一个独立进程，不写 `mods` 目录、不改游戏文件、不注入游戏进程：

- **读状态**：用 ClrMD（微软官方诊断库）**只读附加**游戏托管堆，直接读出能量、手牌每张卡的完整内容、敌人血量/意图/buff、牌堆计数——不需要截图识别，不依赖模型视觉；
- **定位敌人**：沿 Godot 节点引用读原生内存，给出每个敌人**可直接点击的客户区坐标**；
- **操作游戏**：Win32 `SendInput` 把「选牌 / 出牌 / 结束回合」翻译成游戏自带键位 + 鼠标；
- **批量出牌**：`play-sequence` 按顺序打出一串牌，每步执行前重读状态、执行后验证，卡牌被变形/消耗/抽牌漂移都能正确处理；
- 对外暴露本地 HTTP JSON 接口与 CLI，任何脚本/程序都可以调用。

因为游戏根本不知道它存在，**联机握手的模组列表、Model ID hash 都不会变**，对方不需要装任何东西。

> 背景：之前试过 `DOTNET_STARTUP_HOOKS` 外置挂载，实测不行——Godot 用 hostfxr「取函数指针」方式托管 .NET，
> CoreCLR 不走托管 Main，startup hook 永远不会被调用。状态读取最终走 ClrMD 活体附加（只读、不挂起、不注入）。

## 能力一览（全部活体验证）

| 能力 | 状态 | 方式 |
| --- | --- | --- |
| 全量战斗快照 | ✅ | `GET /api/state` / CLI `state`：手牌 id/费用/当前费用/伤害/目标类型/关键词、敌人血量/意图/buff、能量、牌堆 |
| 敌人定位 | ✅ | `GET /api/enemies`：客户区坐标，`screenSource=native`（Godot 原生内存实测标定） |
| 批量顺序出牌 | ✅ | `POST /api/action/play-sequence` / CLI `seq`：uid>id>slot 解析、目标策略、每步重读+验证 |
| 单步操作 | ✅ | select / play-at / endturn / confirm / cancel / map / keys |
| 找窗口 / 切前台 / 截屏 | ✅ | status / focus / capture |
| 安全保护 | ✅ | 切不到前台**拒绝发送输入**；快照读失败拒绝执行；验证失败右键清理（不按 Escape，避免误开暂停菜单） |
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
dotnet ...GameBridge.dll seq '{\"steps\":[{\"card\":\"STRIKE_IRONCLAD\",\"target\":\"first\"},{\"endTurn\":true}]}'
dotnet ...GameBridge.dll seq plan.json         # 也接受 json 文件
dotnet ...GameBridge.dll capture --out captures\now.png --focus
dotnet ...GameBridge.dll key M
```

> 注意：在某些沙箱环境里工作区编译出的 exe 会被降完整性级别导致 `OpenProcess` 被拒，
> 此时用 `dotnet exec GameBridge.dll`（或 `dotnet run`）代替直接跑 exe。普通机器无此问题。

## HTTP 接口

全部返回 JSON；出错 `{"ok":false,"error":"..."}`。

### 状态（只读，ClrMD）

```
GET /api/state      全量快照（结构见下）
GET /api/enemies    敌人子集（含 screen 坐标）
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
    "currentCost": 2,           // 当前生效费用（含临时修正；X 卡=当前能量）
    "target": "enemy",          // enemy|self|none|all|ally
    "type": "attack",
    "damage": 8,                // 当前显示值（含力量/易伤等 hook 的最近预览）
    "damageBase": 8,            // 基础值
    "block": 0, "upgraded": false, "keywords": [], "playable": true,
    "transformsInto": null      // 打出后变形目标
  } ],
  "enemies": [ {
    "slot": 0, "uid": 0, "id": "NIBBIT",
    "hp": 21, "maxHp": 46, "block": 0, "alive": true,
    "intent": { "type": "attack", "value": 6, "hits": 1 },
    "powers": [ { "id": "DOOM_POWER", "amount": 13 } ],
    "screen": { "x": 1021, "y": 473 },   // 客户区像素，可直接点
    "screenSource": "native", "combatId": 1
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
  ClrmdStateReader.cs      ClrMD 只读快照（懒附加/重附加、字段缓存、撕裂重读）
  StateReading/            底层读取助手（List/Dictionary/decimal/Nullable…）
  NativePositions.cs       Godot 4.5.1 原生坐标（parent 链累加 + CenterPos/Hitbox）
  CardCatalog.cs           726 张卡属性目录（v0.114.0 反编译生成）
  SequencePlayer.cs        批量出牌（每步重读+验证）+ 生产执行适配器
  CombatSnapshot.cs        快照契约记录 + IStateReader
  BridgeServer.cs          手写 HTTP/1.1（127.0.0.1，免 URL ACL）
  GameActions.cs           键位翻译（来自游戏 settings.save）
  InputSender.cs           SendInput + 前台安全阀
  GameWindow.cs            窗口查找/客户区/AttachThreadInput 切前台
```

- 对象图地图：[docs/state-map.md](../../docs/state-map.md)（字段名全部 IL 核实）
- ClrMD 附加验证：[docs/clrmd-poc.md](../../docs/clrmd-poc.md)
- 原生坐标标定：[docs/native-coords.md](../../docs/native-coords.md)（Godot 4.5.1 偏移表 + 验证截图）
- 卡牌目录报告：[docs/card-catalog.md](../../docs/card-catalog.md)
- API 契约：[docs/bridge-state-api.md](../../docs/bridge-state-api.md)
- 测试：`tools/SeqTest`（63 断言）、`tools/StateTest`、`tools/NativeProbe`、`tools/CardCatalogCheck`

## 已知限制

1. **必须在前台**：输入只能打到前台窗口；切不过来就报错，绝不乱按键。
2. **截屏是桌面抓图**：被遮挡时截到遮挡物（状态读取不受影响，走内存）。
3. **原生偏移绑定 Godot 4.5.1**：游戏更新引擎后需重新标定（`tools/NativeProbe` 可复现）。
4. **全局 hook 未重放**：currentCost 含本地修正不含全局遗物修正；damage 是最近预览值而非结算值（实战误差极小）。
5. **意图伤害读闭包基础值**：动态委托的怪读不到数值时给 0（类型仍准确）。
6. **名称暂为 id**：本地化文本表后续可接（键规则已知：`cards` 表 + `ID.title`）。
7. 多人局里读的是**本地玩家**视角（LocalContext.NetId 匹配）。

## 下一步

状态 + 执行都齐了，自动出牌策略可以完全跑在本进程里：
读快照 → 评分（斩杀/保命/效率）→ 生成 steps → `play-sequence`。
对游戏来说就是「一个人在按键盘」，联机模组校验完全不受影响。