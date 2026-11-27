# P0 —— 任意屏幕原生节点树 dump 与命名规律（进程外只读）

- 目标：Slay the Spire 2 **v0.114.0**（Godot **4.5.1 mono** 导出，x86_64），活体 **pid=38960**，客户区 **1361×764**（live `GetClientRect`）。
- 当前屏幕：**局内事件屏**（Neow "Ancient" 事件）。`RunState` 非 null，`_currentRooms[0]=EventRoom`，`NRun._roomContainer._currentScene=NEventRoom`，`CombatManager._turnState=null`（`inCombat=False`）。玩家 IRONCLAD 80/80，gold=99，relics=1，deck=10。
- 方法：ClrMD 4.2 **被动附加**（`suspend:false`）拿托管 `NativePtr` → `ReadProcessMemory` 读原生 Godot 节点树。**全程只读，零输入**：无 focus/click/key、无截屏、未运行 `mark`。运行前后 `Get-Process` `Responding=True`、`StartTime=2026-11-27 12:34:38` 不变。
- 偏移来源：`docs/native-coords.md`（仅对 Godot 4.5.1 mono x86_64 有效）。复用 `tools/GameBridge/src/Native/NativePositions.cs`（只读引用，未改）。
- 交付：泛化后的 `tools/NativeProbe/Program.cs`（tree/name/dump 任意屏幕）+ 本报告。日志：`tools/NativeProbe/p0-tree-{room,ngame,run,topbar,topbar4,room8}.log`。

> 原生偏移只对 **Godot 4.5.1 mono x86_64** 标定；换版本需重标定。类型推断（Control/Node2D）是按偏移合理性的**启发式**，非托管类型确证。

---

## 0. TL;DR

- **tree/name/dump 已泛化到任意屏幕**：去掉 `NCombatRoom` 硬门禁，根可选 `room`（默认）/`ngame`/`run`；tree 带深度上限（默认 5）与每层子节点上限（默认 24）；name 支持子串/路径查找并打印 parent 链全局坐标 + 客户区换算。`scan/verify/mark` 仍走原战斗链（门禁保留，非战斗屏返回 6，已实测）。
- **事件选项按钮定位结论**：`OptionsContainer`（稳定名）下挂 3 个选项按钮。**只有第一个保留场景根名 `AncientEventOptionButton`，其余被 Godot 自动改名 `@Control@1207`/`@Control@1209`**（同名兄弟去重）。三者内部结构完全一致。按钮中心（虚拟 1920×1080）= **(960,800)/(960,896)/(960,992)** → 客户区 **(680.5,565.9)/(680.5,633.8)/(680.5,701.7)**。
- **关键陷阱**：① 不能靠按钮名找全所有选项（自动名逐实例变化）→ 应**定位容器再枚举子节点**。② Godot 缓存 `global_transform`（@0x3e8）对子节点**滞后/脏**（实测按钮 cachedGlobal=(0,0) 或偏差 ~4px）→ 全局坐标必须走 **parent 链累加**。③ `TryGlobalTransform` 返回的是节点**全局原点**（已含自身 local pos），矩形中心 = `origin + scale*size/2`，**不可再加 local pos**（本次修复的一个双重计数 bug）。
- **全局 UI 命名稳定**：`Game→RootSceneContainer→Run→GlobalUi→TopBar→{LeftAlignedStuff,RightAlignedStuff}`，顶栏按钮语义名 `Map/Deck/PauseButton/TopBarHp/TopBarGold` 等，跨屏幕常驻（在 `run` 根下，不在 `room` 根下）。

---

## 1. 泛化后的 NativeProbe 用法

构建/运行环境（每个 pwsh 会话先设；沙箱 Low IL 坑：必须 `dotnet exec`，不跑 apphost exe）：

```pwsh
$env:DOTNET_CLI_HOME='D:\makemod\sthes2\.dotnet_home'
$env:NUGET_PACKAGES='D:\makemod\sthes2\.nuget\packages'
dotnet build D:\makemod\sthes2\tools\NativeProbe\NativeProbe.csproj -c Release
$dll='D:\makemod\sthes2\tools\NativeProbe\bin\Release\net10.0-windows\NativeProbe.dll'
$gd='D:\Steam\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64'
dotnet exec $dll <pid> $gd <mode> [mode-args...]
```

| mode | 参数 | 屏幕要求 | 说明 |
|---|---|---|---|
| `screen` | — | 任意 | 运行级屏幕判别（RunManager/房间栈/玩家元信息）。 |
| `tree` | `[root] [depth=5] [childCap=24]` | **任意** | 缩进原生节点树：名字 + 类型推断 + localRect/origin + scale + children 数。root=`room`(默认)/`ngame`/`run`。depth∈[1,12]，childCap∈[1,128]，总节点预算 4000。tree 还打印根的托管 node/list 字段提示（含 NativePtr）。 |
| `name` | `<pattern> [root] [depth=10]` | **任意** | 按名字找节点：子串（忽略大小写）BFS 全子树；或 `'/'` 分隔**路径**（从根逐级匹配子节点）。打印 path + localRect + parent 链全局中心 + cachedGlobal 旁证 + 客户区换算。最多 24 匹配，访问预算 20000。 |
| `dump` | `[root] [lo=0x100] [hi=0x520]` | **任意** | 选定根节点的原始 float 窗口 + 子节点摘要。**无 root 参数且当前为战斗房时**回退旧战斗多节点 dump（兼容）。lo/hi 支持 `0x` 十六进制。 |
| `scan`/`verify` | — | 战斗 | 旧偏移标定（需 NCombatRoom + 活敌）。非战斗返回 6。 |
| `mark` | — | 战斗 | 旧：**切前台 + 截屏**画十字。只读任务**禁跑**。 |

安全护栏：未知 mode 不再静默落入 `mark`，而是打印用法并返回 1（防止误触发前台/截屏）。

示例（本次实测）：

```pwsh
dotnet exec $dll 38960 $gd screen
dotnet exec $dll 38960 $gd tree room 6        # 事件房节点树
dotnet exec $dll 38960 $gd tree ngame 3       # 全局 UI 浅层
dotnet exec $dll 38960 $gd tree run 2 30      # GlobalUi 14 子
dotnet exec $dll 38960 $gd name OptionButton room 10
dotnet exec $dll 38960 $gd name PauseButton run 10     # 全局 UI 按钮（room 根下找不到）
dotnet exec $dll 38960 $gd name "OptionsContainer/Control" room 10  # 路径模式（须从根逐级）
dotnet exec $dll 38960 $gd dump room 0x4b0 0x4d0       # 任意 Control 的 rect float
```

---

## 2. 活体 dump：事件屏（Neow "Ancient"）

### 2.1 房间节点树（代表性精简，完整见 p0-tree-room.log / p0-tree-room8.log）

```
EventRoom [Control] rect=(0,0,1920,1080) children=1
  EventContainer [Control] rect=(0,0,1920,1080) children=1
    AncientEventLayout [Control] rect=(0,0,1920,1080) children=7
      AncientBgContainer [Control] rect=(0,40,1920,1080) scale=(0.89,0.89) children=1
        Neow [Control] children=21            # 背景：TextureRect / water_reflection* / SpineSprite(40×@SpineMesh2D@N) / fog* / light* / stars ...
      VfxContainer [Control] children=1       # child[0] PARENT-MISMATCH(0x19a00000000) skipped（见 §7）
      Title [Control] rect=(532,184,856,135)
      ContentContainer [Control] rect=(380,320,1160,720) children=1
        Content [Control] rect=(80,324,1000,398) children=2
          DialogueContainer [Control] rect=(100,0,800,94) → AncientDialogueLine (3 子)
          OptionsContainer [Control] rect=(0,106,1000,292) children=3   # ← 选项按钮容器
            AncientEventOptionButton [Control] rect=(0,0,1000,100)   children=6
            @Control@1207            [Control] rect=(0,96,1000,100)  children=6
            @Control@1209            [Control] rect=(0,192,1000,100) children=6
      DialogueHitbox [Control] rect=(0,0,1920,1080)
      FakeNextButtonContainer [Control] rect=(0,960,1920,120) → FakeNextButton rect=(1228,40,395,48)
      AncientNameBanner [Control] → Epithet → Title → @VScrollBar@1167
```

托管字段提示（`NEventRoom` 自身）：`_eventContainer:NSceneContainer→'EventContainer'`、`<VfxContainer>k__BackingField:Godot.Control→'VfxContainer'`。选项按钮对象不在 NEventRoom 直属字段，而在 `AncientEventLayout` 子树（托管侧由布局对象管理）。

### 2.2 选项按钮内部结构（3 个实例完全一致）

```
<optionButton> [Control] rect=(0,0,1000,100)
  RedFlash   [Control] rect=(-112,-211,1222,502) scale=(1,1.05)   # 反馈闪光
  BlueFlash  [Control] rect=(-111,-201,1222,502)
  Image      [Control] rect=(0,0,1000,100)                       # 按钮底图（=按钮可视矩形）
  Outline    [Control] rect=(-12,-13,1024,124) scale=(1,1.05)
  HBoxContainer [Control] rect=(22,13,942,74) children=3
    RelicIcon [Control] rect=(0,0,60,74)      # 选项图标（此事件为遗物图标）
    Spacer    [Control] rect=(60,0,10,74)
    Text      [Control] rect=(70,0,830,74)    # 选项文本
  PlayerVoteContainer [Control] rect=(751,65,249,30)             # 多人投票
```

### 2.3 选项按钮全局坐标 → 客户区换算（全部 parent 链实测）

`OptionsContainer` 全局原点 = (460,750)（=ContentContainer 380,320 + Content 80,324 + 自身 0,106），scale=1。按钮中心 = 容器全局 + 按钮 local pos + size/2。

| 按钮 | 原生名 | localRect | 全局中心(virtual) | 客户区(1361×764) | cachedGlobal 旁证 |
|---|---|---|---|---|---|
| 选项1 | `AncientEventOptionButton` | (0,0,1000,100) | **(960,800)** | **(680.5,565.9)** | (0,0) 脏 |
| 选项2 | `@Control@1207` | (0,96,1000,100) | **(960,896)** | **(680.5,633.8)** | (456.29,845.59) 滞后~4px |
| 选项3 | `@Control@1209` | (0,192,1000,100) | **(960,992)** | **(680.5,701.7)** | (0,0) 脏 |

换算：`client=(vx*1361/1920, vy*764/1080)`。三按钮等宽 1000、高 100、垂直间距 96，水平居中于 x=960。`Image` 子节点矩形 = 按钮可视区域，可作点击落点。

---

## 3. 全局 UI 树（ngame / run 根）

### 3.1 `Game` 根（NGame.Instance，22 子，浅层见 p0-tree-ngame.log）

```
Game [Control] rect=(0,0,1920,1080) children=22
  FmodBankLoader / AudioManager / DebugAudioManager / ScreenShake / HitStop / FeedbackOpener   [Node?]
  InputManager → ControllerManager → Label
  HotkeyManager / CursorManager / MuteInBackgroundHandler / BackgroundModeHandler            [Node?]
  RootSceneContainer [Control] → Run [Control] children=4
  InspectionContainer / RemoteCursorContainer / ReactionContainer / HoverTipsContainer        [Control]
  ReactionWheel [Control] rect=(-125,-124,500,500) scale=0.75 → 8×Wedge + Marker              # 表情轮盘
  ModalContainer [Control] → Backstop                                                         # 模态遮罩
  GameTransitionRect [Control] → GradientTransition / SimpleTransition                        # 转场
  MultiplayerTimeoutOverlay [Control] → ColorRect/Title/Icon/Description
  AssetLoader [Node2D] / CanvasLayer [Node?] → ConsoleScreen → OutputContainer/InputContainer # 调试控制台
```

### 3.2 `Run` → `GlobalUi`（14 子，常驻 run 级 UI，p0-tree-run.log）

```
Run [Control] children=4
  DebugInfoManager / RunMusicController
  RoomContainer [Control] → EventRoom（当前房间，随屏幕切换）
  GlobalUi [Control] rect=(0,0,1920,1080) children=14
    OverlayScreensContainer / MapScreen(7子) / CapstoneScreenContainer(2子)
    MultiplayerPlayerContainer / RelicInventory(1子) / MultiplayerTimeoutOverlay(4子)
    TopBar [Control] children=7                       # ← 顶栏
    CardPreviewContainer / GridCardPreviewContainer / EventCardPreviewContainer / MessyCardPreviewContainer
    AboveTopBarVfxContainer / DebugInfo(3子) / TargetManager [Node2D] → TargetingArrow(20子)
```

### 3.3 `TopBar` 按钮命名（p0-tree-topbar.log / p0-tree-topbar4.log）

```
TopBar [Control] children=7
  BgImage / TrailContainer / GoldPopup / ActiveScreenProxy
  LeftAlignedStuff [Control] rect=(8,0,1280,83) children=6
    PortraitContainer / TopBarHp(112,0,139,83) / TopBarGold(275,0,172,83)
    PotionMarginifier(471,0,221,83) / RoomIcons(716,0,178,83) / Modifiers
  BlitzMap [Control] rect=(0,0,1920,80)
  RightAlignedStuff [Control] rect=(1264,0,640,80) children=6
    SaveIndicator / Padding / TimerContainer
    Map(400,0,80,80) / Deck(480,0,80,80) / PauseButton(560,0,80,80)
```

顶栏按钮全局坐标示例（RightAlignedStuff 全局原点 (1264,0)，scale=1）：
- `PauseButton` 全局中心 **(1864,40)** → 客户区 **(1321.3,28.3)**（name 模式 root=run 实测；root=room 下 0 匹配，证明全局 UI 不在房间子树）。
- `Map` 中心 (1704,40)→(1207.9,28.3)；`Deck` 中心 (1784,40)→(1264.6,28.3)（由实测 localRect + 容器全局推得）。

---

## 4. 命名规律分析

### 4.1 语义稳定名（跨实例/跨屏幕可靠）
容器与功能按钮多用**语义 PascalCase 名**，由场景/代码显式命名：`EventContainer`、`OptionsContainer`、`ContentContainer`、`TopBar`、`LeftAlignedStuff`、`RightAlignedStuff`、`GlobalUi`、`RoomContainer`、`Map`、`Deck`、`PauseButton`、`TopBarHp`、`TopBarGold`、`RelicInventory`、`MapScreen`、`ModalContainer`、`ReactionWheel`。这些是**首选定位锚点**。

### 4.2 Godot 自动名 `@Type@N`（关键陷阱）
- **同名兄弟去重**：同一场景实例化多份挂到同一父节点时，**第一份保留场景根名**（如 `AncientEventOptionButton`），后续份被 Godot 自动改名 `@Control@1207`、`@Control@1209`（`@`+类型+`@`+全局递增序号）。序号**逐运行/逐实例变化**，不可硬编码。
- 其它自动名：`@SpineMesh2D@1168…`（Spine 网格）、`@VScrollBar@1167`（RichTextLabel 内建滚动条）、`@Control@N`。
- **结论**：找"一组同类按钮"不能靠名字匹配（只会命中第一个）。正确做法：**定位稳定名容器（`OptionsContainer`）→ 枚举其原生 children → 逐个取 localRect 算中心**。子节点顺序即选项顺序。

### 4.3 内部子节点稳定名
按钮/组件内部子节点名稳定（场景内显式命名）：`RedFlash/BlueFlash/Image/Outline/HBoxContainer/RelicIcon/Spacer/Text/PlayerVoteContainer`（选项按钮）；`IconHolder/HotkeyIcon/Label/Arrow`（FakeNextButton）；`TextureRect/Shadow`（ReactionWheel wedge）。可用"容器名 + 内部子名"做相对定位（如选项文本 = `OptionsContainer/*/*/Text`）。

### 4.4 类型推断（启发式，按偏移合理性）
- **Control**：`rect_scale@0x4a8` ∈(0.01,100) 且 `localRect@0x4b8` pos|·|<5000、size|·|<10000 → 判 Control，输出 rect+scale。
- **Node2D**：否则若 `Transform2D@0x42c` 的 xx/yy∈(0.001,100)、origin|·|<10000 → 判 Node2D，输出 origin+scale（**忽略旋转**，仅取 xx/yy）。
- **Node?**：两者都不合理（纯 Node / 根 Window / 音频管理器等）→ 标 `Node?`，不输出坐标。
- 局限：旋转 Node2D（xx/yy 可为负/小）会被误判 Node?；纯 Node 内存偶然合理可能误判。需要确证时回托管侧读 `NativePtr` 对象的实际类型。

### 4.5 缓存 global_transform 脏（必须 parent 链）
`CanvasItem` 缓存 `global_transform@0x3e8`（origin@+0x10）对子节点**滞后**：实测选项1/3 cachedGlobal=(0,0)，选项2=(456.29,845.59) 而真实全局原点=(460,846)（偏 ~4px，疑似 tween 中）。Godot 按需重算，外部读不触发。**全局坐标一律沿 parent@0x128 链累加各祖先 localRect.pos + rect_scale**（Position 赋值即写入，恒最新），遇根 Window（scale/pos 非 sane）停。

---

## 5. 通用 Control 定位算法（按名字/路径）

```
1. 选根：room（当前房间，随屏幕变）/ run（含 GlobalUi 常驻 UI）/ ngame（含全局 overlay）。
   托管链：NGame.Instance → RootSceneContainer._currentScene(NRun) → _roomContainer._currentScene(任意房间)。
2. 定位容器：name 子串 BFS（忽略大小写）找稳定名锚点（如 OptionsContainer / RightAlignedStuff）。
   或路径模式 "A/B/C"：从根逐级匹配子节点（须完整路径；缺级返回 0）。
3. 枚举目标：读容器 children count@0x168 + arr@0x170，逐子 ReadPtr，校验 child.parent@0x128==容器。
   同类按钮组按索引取（勿靠自动名）。
4. 算全局：TryGlobalTransform(node) 沿 parent 链累加 → 全局原点 (gx,gy) + 全局缩放 (gsx,gsy)。
   矩形中心 = (gx + gsx*w/2, gy + gsy*h/2)。【注意：gx 已含自身 local pos，勿再加 px】
5. 换算客户区：client=(vx*clientW/1920, vy*clientH/1080)。clientW/H 用被动 GetClientRect（不切前台）。
6. sane 门禁：任何一步读失败/NaN/越界 → 放弃该节点，不猜。
```

---

## 6. 对 GameBridge `NativePositions` 泛化的设计建议（仅建议，未改 GameBridge）

现有 `NativePositions` 面向战斗敌人（`TryGetCenter(ncreaturePtr)`）。泛化为"通用 UI 定位器"建议：

1. **保留并复用底层原语**：`TryGlobalTransform`/`FindChildByName`/`ReadNodeName`/`ReadPtr`/`ReadVec`/`ReadRect`/sane 门禁已验证可用，直接作为通用基础。
2. **新增 `TryGetRectCenter(ulong controlPtr, read)`**：对任意 Control，`TryGlobalTransform` 得全局原点后 `center=(gx+gsx*w/2, gy+gsy*h/2)`。**务必修正双重计数**：当前 `TryGetCenter` 里 `gx+gsx*(hx+hw/2)` 之所以正确，是因为 hx 是**子节点 Hitbox** 的 local pos（相对 NCreature）；若对**同一节点**取 rect 中心，gx 已含自身 pos，只能加 `w/2`。建议把"节点全局原点"与"子节点局部偏移"两种语义在 API 上分开，避免误用。
3. **新增 `FindByPath(rootPtr, "A/B/C", read)` 与 `FindAllByName(rootPtr, substr, read)`**：BFS/逐级匹配，返回指针列表；带访问预算与 sane 门禁。
4. **新增 `EnumerateChildren(parentPtr, read)`**：返回校验过 parent 的子指针数组，供"容器+索引"定位同类按钮组（解决 §4.2 自动名陷阱）。
5. **根选择托管链**：在 GameBridge 侧暴露 `NGame.Instance / NRun / 当前房间` 的 NativePtr 获取（任意屏幕），让定位器可选 room/run/ngame 根。全局 UI（TopBar/Map/Deck/Pause）在 run 根，房间内容在 room 根。
6. **事件选项专用 helper（建议）**：`GetEventOptionCenters()` = 找 `OptionsContainer` → 枚举子 → 各取 `Image`/自身 rect 中心。选项顺序=children 顺序。名字匹配只作兜底（仅命中第一个 `AncientEventOptionButton`）。
7. **类型推断可选**：如需区分 Control/Node2D，移植 §4.4 启发式；但生产定位器建议优先信托管类型（ClrMD 读对象实际类型），启发式仅用于纯原生侦察。
8. **客户区尺寸**：用被动 `GetClientRect`（禁 `SetForegroundWindow`），失败回退已知尺寸并标注。
9. **失败即 null**：延续现有"任何一步读不到/校验不过 → null，不猜"的置信度策略。

---

## 7. 失败模式与诚实记录（本次实测）

| 现象 | 节点 | 处理 |
|---|---|---|
| PARENT-MISMATCH | `VfxContainer.child[0]=0x199995c6760`，其 parent 读出 `0x19a00000000`（垃圾） | 跳过该子，不递归（疑似 stale/freed 指针或数组含非节点项） |
| PARENT-MISMATCH | `HoverTipsContainer.child[0]=0x1998633ade0`，parent=0x0 | 跳过 |
| Node?（Node2D 偏移不合理） | `water_reflection3/4` | 标 Node?，不输出坐标（可能 scale=0/垃圾） |
| cachedGlobal 脏 | 选项1/3=(0,0)，选项2=(456.29,845.59)≠真实(460,846) | 不采用缓存，走 parent 链 |
| 托管字段 NativePtr=0 | `FeedbackScreen/InspectRelicScreen/InspectCardScreen/_testButton` | 如实记 native=0x0 name=''（未实例化） |
| 非战斗屏跑 scan/verify/mark | 事件屏 | 门禁返回 6（实测 scan exit=6），兼容保留 |

未发现 NaN/巨大坐标值进入最终结果（sane 门禁拦截）。所有坐标均来自实读，未编造。

---

## 8. 复现

```pwsh
$env:DOTNET_CLI_HOME='D:\makemod\sthes2\.dotnet_home'; $env:NUGET_PACKAGES='D:\makemod\sthes2\.nuget\packages'
$dll='D:\makemod\sthes2\tools\NativeProbe\bin\Release\net10.0-windows\NativeProbe.dll'
$gd='D:\Steam\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64'
dotnet exec $dll 38960 $gd screen
dotnet exec $dll 38960 $gd tree room 6
dotnet exec $dll 38960 $gd tree ngame 3
dotnet exec $dll 38960 $gd tree run 2 30
dotnet exec $dll 38960 $gd name OptionButton room 10
dotnet exec $dll 38960 $gd name "@Control@120" room 10
dotnet exec $dll 38960 $gd name PauseButton run 10
```

日志：`tools/NativeProbe/p0-tree-room.log`（depth6）、`p0-tree-room8.log`（depth8 按钮内部）、`p0-tree-ngame.log`、`p0-tree-run.log`（GlobalUi）、`p0-tree-topbar.log`（depth3）、`p0-tree-topbar4.log`（depth4 顶栏按钮）。

---

## 9. 安全声明

全程 ClrMD 被动附加 + `ReadProcessMemory`（`OpenProcess` 仅 `VM_READ|QUERY_INFORMATION`）。**无 WriteProcessMemory、无注入、无挂起、无键盘鼠标输入、无 SetForegroundWindow、无截屏**；未运行 `mark`。客户区尺寸经被动 `GetClientRect` 读取。游戏文件目录只读，未改。运行前后 `Get-Process -Id 38960` `Responding=True`、`StartTime=2026-11-27 12:34:38` 不变。文件改动仅限 `tools/NativeProbe/Program.cs` 与本报告；未改 `tools/GameBridge/` 任何文件、未改 `docs/state-map.md`、未改 `NativeProbe.csproj`。