# 批量顺序出牌（play-sequence）与状态端点接线 — 实现报告

日期：2026-11-27 · 作者：batch-play 子代理 · 契约：`docs/bridge-state-api.md` v2

## 1. 交付物与文件所有权

| 文件 | 动作 | 说明 |
|---|---|---|
| `tools/GameBridge/src/Actions/SequencePlayer.cs` | 新建 | 批量出牌核心逻辑 + 执行抽象 + 请求/响应 record |
| `tools/GameBridge/src/Server/BridgeServer.cs` | 修改 | 构造加 `IStateReader`；新增 3 条路由；JSON camelCase |
| `tools/GameBridge/src/Program.cs` | 修改 | serve 接线 `ClrmdStateReader(window)`；CLI `state`/`enemies`/`seq` |
| `tools/SeqTest/`（Program.cs、FakeStateReader.cs、SeqTest.csproj） | 新建 | 逻辑测试：假 IStateReader + 记录调用的假执行器，63 断言 |
| `tools/SeqTest/WireCheck/`（WireCheck.csproj、StubClrmdStateReader.cs） | 新建 | 私有编译验证：链接 GameBridge 全部源码；stub 仅在真 `ClrmdStateReader.cs` 缺失时编入（csproj Condition），**不在 GameBridge 目录内，不会撞车** |

未触碰：ClrmdStateReader.cs（尚不存在）、NativePositions.cs、CardCatalog.cs、CombatSnapshot.cs、GameActions.cs、GameWindow.cs、InputSender.cs、GameBridge.csproj。
**全程未向活体游戏发送任何输入**（测试全部走假执行器；HTTP 冒烟只测 GET 与 dryRun 序列）。

## 2. 设计

### 2.1 执行抽象（可测试性）

`GameActions` 是密封类且直连真实输入，故抽象出最小接口：

```csharp
public interface ISequenceExecutor
{
    void SelectCard(int slot);   // 数字键选牌
    void ClickAt(int x, int y);  // 客户区坐标点敌人
    void ReleaseCard();          // Down
    void EndTurn();              // E
    void Cancel();               // Escape
}
```

- 生产适配器 `GameActionsExecutor(GameActions, InputSender)`：SelectCard/ReleaseCard/EndTurn/Cancel 转发 GameActions，ClickAt 走 `InputSender.Click` —— **沿用 InputSender 的前台安全阀**（切不到前台抛异常，SequencePlayer 捕获后记 `failed: input rejected`，不会把按键打进别的窗口）。
- `SequencePlayer(IStateReader, ISequenceExecutor, Action<int>? sleep = null)`：等待函数可注入，测试用空等待，endTurn 超时按**轮询次数**（EndTurnTimeoutMs/PollIntervalMs）计，不依赖真实时钟。
- 可调参数：`SelectToPlayDelayMs=450`（选牌→点击/Down）、`EndTurnTimeoutMs=3000`、`PollIntervalMs=150`。

### 2.2 每步流程（不预测、只重读）

1. 步前重读快照（第 0 步用入口快照）。`Ok=false` → 入口直接拒绝整个请求（零输入）；中途读失败 → 该步 `failed` 并中止。
2. 选卡优先级 `uid` 精确 > `card` id 首个匹配（忽略大小写）> `slot` 当前序号。
   - uid 找不到且**曾在之前快照出现过** → `gone`（变形/消耗，不盲打）；从未出现 → `skipped`。
   - card/slot 找不到 → `skipped`。
3. 可行性：`Playable==false` → `skipped: not playable (currentCost=…, energy=…)`。
4. 目标解析：整数（或数字字符串）=敌人 slot；`lowest-hp`/`highest-hp`/`first` 只在**活敌人**里选（按 hp 排序，平手取 slot 小者）；`"none"` 或卡 `target==none` → Down；enemy 牌缺省 target → `first`；all/self/ally 无显式目标 → Down。
   - 目标敌人 `Screen==null` → `failed`，原因带 screenSource（契约：禁止瞎猜坐标）。
5. `dryRun=true`：只解析，记 `dry-run` + reason（含将点击的坐标），零输入、不等待、不中止。
6. 执行：SelectCard(slot) → 等 SelectToPlayDelayMs → ClickAt(screen) 或 ReleaseCard → 等 stepDelayMs。
7. 验证：重读快照，满足任一即 `played`：uid 离手 / 能量下降 / 目标敌人掉血或死亡。否则 `failed`，**先按一次 Escape 清理**再按 stopOnFail 决定。
8. `endTurn:true` 步（忽略同步骤的选卡字段）：按 E → 轮询快照直到 `playerTurn` 变化（记 `ended`）或 3s 超时（记 `failed`）。
9. `stopOnFail=true` 时 `skipped/failed/gone` 均中止后续；`false` 则继续。

### 2.3 响应语义

```json
{ "ok": true, "results": [ { "step":0, "status":"played", "uid":…, "card":"strike",
                            "energyBefore":3, "energyAfter":2, "reason":null } ],
  "finalState": { …同 /api/state… } }
```

- status 集合：`played | skipped | failed | gone | dry-run | ended`。
- `ok=true` 当且仅当：未中止、所有步骤都有结果、且全部为 played/ended/dry-run。skipped/gone/failed 或中止 → `ok:false` + error 说明。
- `finalState` 为收尾重读；收尾读失败时回退最后一份有效快照。
- 快照 Ok=false 的入口拒绝：`{ok:false, error:"state read failed: …", results:[], finalState:坏快照}`。

### 2.4 HTTP / CLI 接线

- `BridgeServer(GameWindow, InputSender, GameActions, IStateReader, int port)`（新增第 4 参）。
- `GET /api/state` → `IStateReader.Read()` 直接序列化；`GET /api/enemies` → `{ok,enemies}`，坏快照 `{ok:false,error}`。
- `POST /api/action/play-sequence` → camelCase 不敏感反序列化 `SequenceRequest`（target 用 `JsonElement?` 兼容整数/字符串）→ `SequencePlayer.Play`。
- `_json` 加 `PropertyNamingPolicy=CamelCase`（record PascalCase → 契约 camelCase；原有匿名对象本就是小写，不受影响）。
- `GET /` 路由清单已补 3 个新端点；错误统一 `{ok:false,error}`（非法 body → 400）。
- CLI（与现有直调风格一致，不走 HTTP）：
  - `GameBridge state` / `GameBridge enemies`：new ClrmdStateReader(window) → 打印 camelCase JSON，ok=false 时退出码 1。
  - `GameBridge seq <json文件|内联json>`：内联以 `{` 开头判断，否则按文件路径读；直接调 SequencePlayer，退出码随 ok。

## 3. 测试结果

`tools/SeqTest`（net10.0-windows 控制台，UseAppHost=false，`dotnet run -c Release`）：

```
总计: 63 通过, 0 失败
```

| 场景 | 覆盖 |
|---|---|
| [1] 正常顺序打出 | card id / Down / uid+lowest-hp；能量 3→0；输入序列逐条断言 |
| [2] 中途抽牌 slot 漂移 | 打出后抽 2 张插队，uid 仍命中且按漂移后 slot2 选牌 |
| [3] 费用不足 | skipped 带原因；stopOnFail=true 中止（后续零输入）/ false 继续 |
| [4] 变形/消耗 | 见过的 uid 消失记 gone 且不盲打；未见过的 uid 记 skipped |
| [5] 目标解析 | lowest-hp / highest-hp / first / 整数 slot / enemy 缺省 first / 死敌人排除 |
| [6] dryRun | 全 dry-run、零输入、世界未变、reason 含解析坐标 |
| [7] 验证失败 | failed + Escape 清理；stopOnFail 中止/继续 |
| [8] endTurn | 成功 ended；E 未生效 → 3s 超时 failed |
| [9] 坏快照 | 入口拒绝、零输入、无步骤结果 |
| [10] Screen=null | failed 带 screenSource 原因，未发点击 |
| [11] 请求 JSON | camelCase 反序列化、整数/字符串 target、大 uid、选项 |
| [12] HTTP 冒烟 | 假 reader 起真实 BridgeServer(127.0.0.1:5599)：路由清单、state camelCase、enemies 子集、dryRun 序列、坏快照三端点错误形状、非法 body 400 |

编译验证：
- `SeqTest` 构建 0 错误（链接 CombatSnapshot/GameActions/GameWindow/InputSender/Native/ScreenCapture/BridgeLog/BridgeServer/SequencePlayer，不含他人文件）。
- `WireCheck`（链接 GameBridge **全部**源码含 Program.cs + 条件 stub）构建 **0 警告 0 错误** → 接线代码按约定签名 `new ClrmdStateReader(GameWindow)` 可编译。
- `dotnet build GameBridge` 当前仅 4 处 CS0246（Program.cs 找不到 ClrmdStateReader），全部位于等待集成的构造点；state-reader 子代理交付后即消。

## 4. 与 lead 集成的注意事项

1. **唯一依赖**：`ClrmdStateReader.cs` 落地且构造签名为 `new ClrmdStateReader(GameWindow window)`、实现 `IStateReader`，GameBridge 即整体可编译。无需改我的任何文件。
2. **坐标契约**：SequencePlayer 直接把 `EnemySnapshot.Screen` 当**客户区像素**传给 `InputSender.Click`。NativePositions 产出的是 1920×1080 虚拟坐标 —— **换算成客户区像素必须在 ClrmdStateReader 侧完成**（契约 §1 同此要求），SequencePlayer 不做二次换算。
3. **playable 语义**：可行性完全信任快照 `Playable` 字段（含禁止打出标记）；SequencePlayer 不重复判费用。X 卡按 CurrentCost=当前能量处理由 reader 保证。
4. **endTurn 验证**依赖快照 `PlayerTurn` 真实翻转；若 reader 的 Phase/PlayerTurn 映射有延迟，3s 超时内轮询（150ms）可消化。
5. **gone 判定**基于「uid 曾在本次序列任一快照出现」；跨请求不记忆（uid 是进程内地址，重启失效，符合契约）。
6. **stopOnFail 对 skipped/gone 也生效**（契约 §3.3 明确 skipped 中止；gone 同理不盲打后中止）。dryRun 永不中止。
7. **安全阀**：执行期任何输入被 InputSender 拒绝（找不到窗口/切不到前台）→ 该步 `failed: input rejected: …`，尝试 Escape 清理后按 stopOnFail 处理。serve 建议先 `POST /api/focus` 或确保游戏在前台。
8. **实测建议**（lead 实战）：先 `seq` 内联 `{"steps":[…],"dryRun":true}` 验证解析，再真打；stepDelayMs 默认 450 若动画慢可上调。SelectToPlayDelayMs（选牌→点击间隔）目前是 SequencePlayer 属性默认 450，未暴露到请求体，需要时可在 BridgeServer 构造后调整。
9. `tools/SeqTest/WireCheck` 是一次性编译验证脚手架：真 ClrmdStateReader 存在时 stub 自动退出编译；集成确认后可整目录删除，不影响 GameBridge。
10. 并发构建注意：SeqTest/WireCheck 与 GameBridge 共享源码但各自独立 obj/bin，未动他人产物；遇 MSB3027 文件锁稍后重试即可。
