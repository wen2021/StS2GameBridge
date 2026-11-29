# Godot 4.5.1 原生对象内存布局 —— 敌人屏幕坐标（进程外只读）

- 目标：Slay the Spire 2 **v0.114.0**（Godot **4.5.1 mono** 导出，.NET 9 自包含，x86_64），PID 18508。
- 场景：战斗中，单个绿色蜥蜴敌人 **Nibbit** 46/46，位于画面右侧。
- 方法：**经验标定**（ClrMD 4.2 只读活体附加拿托管 `NativePtr` → `ReadProcessMemory` 读原生内存 → 找 float 模式 → 截屏画十字闭环验证）。不猜偏移。
- 交付：`tools/GameBridge/src/Native/NativePositions.cs`（`TryGetCenter`）、`tools/NativeProbe/`（可复现探针）、本报告。
- 安全：全程只读。无注入、无 `WriteProcessMemory`、无挂起、**无键盘鼠标输入**。仅 `SetForegroundWindow`/截屏。运行前后 `Get-Process` `Responding=True`、`StartTime=2026-11-27 10:38:14` 不变。

> 偏移仅对 **Godot 4.5.1 mono x86_64 导出** 标定；其它 Godot 版本/构建可能不同。

---

## 0. TL;DR

- **NCreature 是一个 0×0 的 Control 锚点（"脚底"），不是身体。** 其全局位置 ≈ (1440,740)（设计坐标）。
- **身体锚点（2026-11-29 修正）托管字段优先**：`NCreature.<Visuals>` → `<VfxSpawnPosition>`（`%CenterPos`，Marker2D，
  身体/VFX 中心）→ 子树 `Hitbox` 中心 → NCreature 原点。
  四怪 / 螃蟹 boss（Crusher/Rocket 自定义场景）的旧失败来自"CenterPos/Hitbox 必须是直接子节点、Visuals=child[0]"假设；
  托管字段 + `TryComposeTo` 组合不依赖层级与名字。`TryGetCenter` 仍保留为最后兜底。
- **`%Bounds` 不能当点击锚点**：它是布局包围盒（`NCombatRoom` 按 `Bounds.Size` 排敌人），中心与身体中心实测可差
  100+ px（四怪战斗实测点击偏左上 ~100/65 客户区像素）。只在 `diagnose` 里作候选旁证。
- **NCreature→屏幕的变换取 NCreature 自身缓存的 `global_transform`（`0x3e8`）**：这是渲染真正用的值，
  含祖先 Control 的 pivot/缩放（多怪时相机/容器整体缩放，pivot 不在原点会让 parent 链累加整体偏左上，
  实测 4 怪战斗偏 ~150/90 虚拟像素）。缓存读不到才退回 parent 链累加（历史算法，不处理 pivot）。
  子节点自身的缓存仍不可用（定位后会滞后，§3），所以「NCreature 缓存 + 子树局部链」组合。
- 诊断：`GET /api/diagnose` 或 CLI `diagnose` 输出每个敌人的 node/native、visuals/bounds/centerpos 指针、
  锚点来源与失败原因（`creature_node_missing` / `position_outside_client` / `no_anchor` …）。
- 虚拟→客户区换算：`client = (vx*1361/1920, vy*764/1080)`。身体中心 → 客户区 **(1020.8, 472.5)**，十字落在蜥蜴躯干上；意图点 → (1020.8,404.6)，落在意图图标上。**验证通过。**

---

## 1. 原生偏移表（相对对象基址 `NativePtr`，x86_64）

| 偏移 | 字段 | 类型/布局 | 标定证据 |
|---|---|---|---|
| `0x128` | `Node::data.parent` | `Node*` | NCreature→EnemyContainer、Visuals→NCreature、VfxSpawn→Visuals、Hitbox→NCreature 全部命中 |
| `0x168` | 子节点数量 | `int32` | NCreature=6、Visuals=4，与枚举一致 |
| `0x170` | 子节点数组指针 | `Node**`，元素 8 字节步进 | 解引用后按名匹配到 Visuals/Hitbox/Intents/CenterPos |
| `0x1c0` | `Node::data.name`（StringName） | 指针链 | `[0x1c0]→P1`；`[P1+8]→P2`；`P2` 起为 UTF-32 字符（0 结尾）。"Hitbox"=U+0048,0069,0074,0062,006F,0078 |
| `0x3e8` | CanvasItem **缓存** `global_transform` | `Transform2D`（origin 在 `+0x10`） | NCreature origin=(1440,740)；**对子节点滞后**（见 §3），仅作旁证 |
| `0x4a8` | `Control.rect_scale` | `Vector2` | 各 Control=(1,1) |
| `0x4b8` | `Control` **局部** `Rect2` | `pos.x,pos.y,size.x,size.y` | NCreature=(480,200,0,0)；Hitbox=(-135,-146,270,146)；SceneContainer=(0,0,1920,1080) |
| `0x42c` | `Node2D` **局部** `Transform2D` | 6×float（origin 在 `+0x10`） | VfxSpawn origin=(0,-72)；IntentPos=(0,-180)；Visuals=(0,0) |

`Transform2D` 内存序（Godot `columns[3]`）：`xx@+0, xy@+4, yx@+8, yy@+0xC, origin.x@+0x10, origin.y@+0x14`。
注意 `xx` 与 `yy`（缩放）**不相邻**（中间隔 xy/yx），读取时须分别取 `+0` 与 `+0xC`。

托管桥接字段：`Godot.GodotObject.NativePtr`（`internal nint`，Godot.GodotObject.cs L289），Node/Control/Node2D 全继承。

---

## 2. 节点链与实测指针（本次运行）

托管链（state-map §6.1）：`NGame.Instance → RootSceneContainer._currentScene(NRun) → _roomContainer._currentScene(NCombatRoom) → _creatureNodes`，按 `Entity.Monster!=null && hp>0` 选敌人。

| 节点 | 托管对象 | 原生 ptr |
|---|---|---|
| NCreature(enemy) | 0x1871a23d9a8 | 0x1c7b768cd00 |
| Visuals(Node2D, child[0], 名="Nibbit") | — | 0x18714492ba0 |
| Hitbox(Control, 名="Hitbox") | — | 0x1c7b76935d0 |
| VfxSpawnPosition(Marker2D, 名="CenterPos") | — | 0x187144981e0 |
| IntentContainer(Control, 名="Intents") | — | 0x18713b87580 |
| EnemyContainer | — | 0x1c7e2fce7e0 |
| SceneContainer | — | 0x1c7e2fc9740 |

NCreature 原生 children（count=6）：`[0]="Nibbit"(Visuals) [1]="HealthBar" [2]="Hitbox" [3]="Intents" [4]="RemoteCards" [5]="SelectionReticle"`。
**Visuals 恒为 child[0]**（`NCreature._Ready`: `MoveChildSafely(Visuals,0)`）；其名字是怪物名而非 "Visuals"，故按索引取。

---

## 3. 关键推导：为什么不用缓存 global_transform

`dump` 模式发现：`0x3e8` 的缓存 `global_transform` 对 **NCreature 本身**是新的（origin=(1440,740)），但对**子节点滞后**：
- Hitbox `0x3e8` origin=(825,394)，而真实全局应为 (1305,594)；
- Visuals `0x3e8` origin=(960,540)，真实应为 (1440,740)；
- VfxSpawn `0x3e8` origin=(0,0)，真实应为 (1440,668)。

即子节点缓存值 = `enemyContainer全局 + 自身局部`，漏掉了 NCreature 的局部位移——是脏缓存。Godot 按需重算 `global_transform`，外部读不会触发重算。

**对策**：全局位置沿 **parent 链累加局部 rect/缩放**（`Position` 赋值时直接写入，恒最新）：
```
pos = NCreature.localRect.pos;  scale = NCreature.rect_scale
cur = NCreature.parent
while cur != 0:
    若 cur 的 rect/scale 非 sane（根 Window 不是 Control，读出垃圾）→ 停
    pos   = cur.localRect.pos + cur.rect_scale * pos
    scale = cur.rect_scale * scale
    cur   = cur.parent
```
实测链：`NCreature(480,200) → EnemyContainer(960,540) → CombatSceneContainer(0,0) → CombatRoom(0,0) → RoomContainer(0,0) → Run(0,0) → RootSceneContainer(0,0) → Game(0,0) → root(Window,停)`，累加得 **(1440,740)**，与缓存旁证一致。相机缩放（`SceneContainer.Scale=GetCameraScaling`）会自然并入 scale，本遭遇=1。

---

## 4. 身体中心公式

首选（CenterPos，身体中心锚点）：
```
center = NCreature全局pos + NCreature全局scale ⊙ (Visuals局部origin + Visuals缩放 ⊙ CenterPos局部origin)
```
实测：`(1440,740) + (1,1)⊙((0,0)+(1,1)⊙(0,-72)) = (1440,668)`。

兜底（Hitbox 局部矩形中心）：
```
center = NCreature全局pos + NCreature全局scale ⊙ (Hitbox.localRect.pos + Hitbox.localRect.size/2)
```
实测：`(1440,740)+( -135+270/2, -146+146/2 ) = (1440,667)`。与 CenterPos 差 1px。

意图点（IntentContainer="Intents" 局部矩形中心）：`(1440,740)+(0,-168)=(1440,572)`。

---

## 5. 虚拟→客户区换算（实测确认）

客户区 **1361×764**，设计分辨率 **1920×1080**（`NGame.devResolution`）。
```
client_x = virtual_x * 1361/1920      (≈0.70885)
client_y = virtual_y * 764/1080       (≈0.70741)
```
- 身体中心 (1440,668) → **(1020.8, 472.5)**。
- 意图点 (1440,572) → **(1020.8, 404.6)**。

两标记分别精确落在蜥蜴躯干与意图图标上 ⇒ **无 letterbox 偏移**，内容铺满客户区（x/y 独立缩放，aspect≈expand/ignore）。任务给的目测真值 (1020,485) 偏低 ~13px，系目测误差；游戏锚点实为 668。

**验证截图**：`tools/NativeProbe/shots/verify-final.png`（红十字+绿圈=身体中心，青十字=意图点）；原始 `shots/raw.png`。

---

## 6. TryGetCenter 用法

```csharp
// ncreaturePtr = NCreature 的 Godot.GodotObject.NativePtr（经 ClrMD 读托管字段获得）
// read         = ReadProcessMemory 封装（bool Read(ulong addr, byte[] buf)）
(float X, float Y)? c = NativePositions.TryGetCenter(ncreaturePtr, read);
if (c is null) { /* 读不到/校验不过：不猜，跳过该敌人 */ }
else {
    float clientX = c.Value.X * clientW / 1920f;
    float clientY = c.Value.Y * clientH / 1080f;
}
```
返回设计坐标；任何一步失败返回 `null`。内部辅助（`TryGlobalTransform`/`FindChildByName`/`ReadNodeName`/`ReadPtr`/`ReadVec`/`ReadRect`）均 `internal`，探针已复用。

桥内实际走 `ClrmdStateReader.ReadCreatureAnchor`（托管字段 `%CenterPos` → Hitbox → 原点，`TryComposeTo` 组合），
`TryGetCenter` 只在整条新链路都失败时兜底。

---

## 7. 失败模式与置信度

| 情形 | 行为 |
|---|---|
| 非战斗 / ptr 无效 / 读失败 | `null` |
| children count/ptr 非法、CenterPos+Hitbox 都找不到 | `null` |
| Hitbox parent ≠ ncreaturePtr、尺寸≤0 或 >4000 | `null`（兜底校验） |
| 结果超出 [-500,2500]×[-500,1600] | `null` |
| parent 链到根 Window（非 Control） | 以 scale/pos sanity  gate 停下，保留已累加值 |
| 子节点缓存 global_transform 脏 | 子节点不采用；**NCreature 自身的缓存是渲染真值**（锚点就靠它），读不到才走 parent 链 |
| 相机缩放≠1 | parent 链并入 SceneContainer.Scale，设计坐标仍正确 |
| Shrink(_tempScale≠1) | CenterPos 路径读 Visuals 缩放应能跟随；Hitbox 兜底可能偏差。**未实测**（不能发输入施加 Shrink） |
| 敌人移动/tween 中 | parent 链用最新局部 rect 可跟随；单次外部快照仍可能撕裂 |

**置信度：高**（当前静态单敌战斗，双标记闭环命中）。偏移对 Godot 4.5.1 mono x86_64 有效；换版本需重标定。Shrink/多敌/槽位遭遇未逐一实测，但公式与链式推导对其成立。

---

## 8. 复现

```pwsh
$env:DOTNET_CLI_HOME='D:\makemod\sthes2\.dotnet_home'
$env:NUGET_PACKAGES='D:\makemod\sthes2\.nuget\packages'
# 默认=mark：输出节点指针+内存候选+最终坐标+标记图路径
dotnet run --project D:\makemod\sthes2\tools\NativeProbe\NativeProbe.csproj -c Release
# 或显式 dotnet exec（UseAppHost=false，宿主 Program Files dotnet.exe，Medium IL）
dotnet exec D:\makemod\sthes2\tools\NativeProbe\bin\Release\net10.0-windows\NativeProbe.dll 18508 "<gameDir>" mark
# 标定/侦察模式：scan | dump | tree | name | verify
```
探针以 `<Compile Include="..\GameBridge\src\Native\NativePositions.cs">` 直接编译交付文件，**不构建 GameBridge**（避免与他人并行冲突）。日志：`tools/NativeProbe/{scan1,dump1,tree1,name1,verify2,run-final}.log`。
