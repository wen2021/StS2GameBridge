# ClrmdStateReader 实现报告（GameBridge 只读战斗状态读取器）

- **游戏**: Slay the Spire 2 v0.114.0，PID 18508（.NET 9 自包含），实测时正在战斗中
- **ClrMD**: Microsoft.Diagnostics.Runtime 4.2.751201（GameBridge.csproj 已引用，未改 csproj）
- **结论**: **跑通。** 对活体游戏只读附加（`suspend:false`，零注入/零写内存/零挂起），产出战斗全量快照，关键字段与当前战局逐项吻合。
- **产物**:
  - [`src/Reading/ClrmdStateReader.cs`](../src/Reading/ClrmdStateReader.cs) — `ClrmdStateReader : IStateReader, IDisposable`
  - [`src/Reading/ClrReadHelper.cs`](../src/Reading/ClrReadHelper.cs) — 底层读取助手（字段缓存 + 集合/decimal/nullable/字符串/数组）
  - [`tools/StateTest/`](../tools/StateTest/) — net10.0-windows 控制台测试（`UseAppHost=false`，ProjectReference → GameBridge）
  - [`docs/state-sample.json`](state-sample.json) — 实测快照

## 1. 实现结构

### 1.1 附加管理（懒附加 + 重附加）
- 构造接收 `GameWindow`，用其 `ProcessId`（为 0 时 `Refresh()` 重找）。
- `EnsureAttached()`：`DataTarget.AttachToProcess(pid, suspend:false, DataTargetOptions{ SymbolCachePath=工作区\.symbolcache })` → `ClrVersions[0].CreateRuntime()`（自动 DAC，失败回退游戏目录 `mscordaccore.dll`）→ 建 `ClrReadHelper`。
- 缓存 `DataTarget`/`ClrRuntime`/helper 与 `_attachedPid`；**pid 变化**或**读硬失败**时 `DisposeAttach()` 后重附加。符号/DAC 缓存只写工作区，绝不碰游戏目录。
- `Read()` 容错：撕裂（`TornReadException`）同一附加下重读一次；硬失败丢弃附加并重附加一次；仍失败返回 `Ok=false + Error`。附加失败 `Ok=false, Attached=false`。

### 1.2 读取路径（照抄 state-map §9）
```
CombatManager.<Instance>k__BackingField (静态)
  → _turnState → <IsInProgress>k__BackingField（权威在战斗判据）→ <State>k__BackingField (CombatState)
  → <RoundNumber>k__BackingField (Turn) / <CurrentSide>k__BackingField (PlayerTurn=side==1)
LocalContext.<NetId>k__BackingField (静态 ulong?) 匹配 _allies 中 <Player>.<NetId> → 本地玩家
  → <PlayerCombatState>._energy / ._phase (Phase) / <Hand>._cards / <DrawPile/DiscardPile/ExhaustPile>._cards._size
  → 玩家 Creature._currentHp/_maxHp/_block/_powers；<MaxEnergy>
敌人 _enemies → Creature._currentHp/_maxHp/_block/_powers/<CombatId>(uint?)/<Monster>
  → <Monster>.<Id>.Entry (id) / <NextMove>.<Intents>[] (意图)
队友 _allies（排除本地 Creature 与 <Player>==null 的宠物）
  → AllySnapshot：<Player>.<NetId>/<Character> + Creature._currentHp/_maxHp/_block/_powers/<CombatId>
```
不在战斗（`_turnState==null` 或 `IsInProgress==false` 或 `State==null`）→ `InCombat=false`、空列表、`Ok=true`。

### 1.3 卡牌（`ReadCard`）
- `id = <Id>.Entry`；`Name` 暂填 id（中文名/描述走 `GET /api/card-text`，见 bridge-state-api.md §23）。`Uid`=托管地址，`Slot`=手牌序号。
- **费用**：`_energyCost`（懒创建可能 null）→ `<Canonical>`(印刷 Cost)、`_base`、`<CostsX>`。CurrentCost 与 `CardEnergyCost.GetWithModifiers(All)` 同序：`_base` → `_localModifiers`（Absolute/Relative × IsReduceOnly）→ **全局 hook 重放**（`Hook.ModifyEnergyCostInCombat`，见 §1.7）→ `max(0,·)`；X 卡 CurrentCost=当前能量；`_base<0` 直接返回；`_energyCost==null` 用 `CardCatalog.CanonicalCost` 兜底且 `CostVerified=false`。
- **伤害/格挡**：`_dynamicVars._vars` 字典 `"Damage"`/`"Block"`（回退 `"CalculatedDamage"`/`"CalculatedBlock"`）的 `_baseValue`/`_previewValue`（decimal 16 字节按 §0.4 读）。Damage=preview、DamageBase=base、Block=preview。
- **升级**：`_currentUpgradeLevel>0`。
- **关键词**：`_keywords ∪ _keywordsAddedFromOutside − _keywordsRemovedFromOutside`（HashSet 读）；`_keywords==null` 时用 `CardCatalog.Keywords` 兜底。映射 exhaust/ethereal/innate/unplayable/retain/sly/eternal。
- **TargetType/Type**：优先背衬字段 `<TargetType>/<Type>k__BackingField`，`CardCatalog.TryGet(类型短名)` 命中则覆盖；**3 张条件卡运行时判定**（见 §3）。target 映射 enemy/none/all/self/ally。
- **CostVerified / PlayableReason**：`CostVerified=false` 表示费用没能按游戏完整规则重放（`_energyCost` 缺失、owner 读不到、BrilliantScarf 的 Cards 阈值或 VoidForm 计数读不到、ChoLimbs/Coda 依赖 MelodyCmd 历史）。`Playable` 只在 `CostVerified` 时依赖费用比较，原因优先级 `unplayable_keyword > cost_unverified > not_enough_energy > turn_phase`，可打出时 `PlayableReason=null`。
- **Playable** = `CostVerified && CurrentCost<=energy && 无 unplayable && phase==3`（fail-closed）。
- **TransformsInto** = `_transformIntoAfterPlay.<Id>.Entry`。

### 1.4 敌人意图（`ReadIntent`）
- `<NextMove>.<Intents>[]`，复合意图优先取攻击类（Single/Multi/DeathBlow），否则第一个。
- 按运行时类型短名分类：SingleAttack→attack、MultiAttack→multi-attack、Defend→defend、Buff→buff、Debuff/CardDebuff→debuff、DeathBlow→death、Escape/Heal/Sleep/Status/Stun/Summon→同名、Hidden/Unknown→unknown。
- **攻击基础伤害**：`<DamageCalc>k__BackingField`(Func<decimal>) → 委托 `_target` 闭包对象 → int 字段 `damage`。读不到给 0 并保留类型。
- **MultiAttack 次数**：`_repeat`（`_repeatCalc` 动态时兜底 1）。

### 1.5 敌人坐标（`BuildCreatureNodeMap` + NativePositions）
- UI 链 §6.1：`NGame.<Instance> → <RootSceneContainer>._currentScene (NRun) → _roomContainer._currentScene (NCombatRoom) → _creatureNodes`；NEventRoom 内嵌战斗走 `<EmbeddedCombatRoom>`。
- 按 `NCreature.<Entity>k__BackingField == 敌人 Creature 地址` 匹配，读 `Godot.GodotObject.NativePtr`（internal nint，按 ulong 读 8 字节）。
- 调 `NativePositions.TryGetCenter(nativePtr, readNative)`；`readNative = (addr,buf) => DataTarget.DataReader.Read(addr,buf)==buf.Length`（`IMemoryReader.Read(ulong,Span<byte>)`，已查 XML 确认）。
- 虚拟 1920×1080 → 客户区：`x*ClientRect.Width/1920, y*ClientRect.Height/1080`（读前 `UpdateClientRect()`）。返回 null 时 `Screen=null, ScreenSource=null`；有值时 `ScreenSource="native"`。

### 1.6 底层读取助手（`ClrReadHelper`）
- 缓存 `ClrType`（按全名）、实例字段（按 MethodTable+名，沿继承链）、静态字段句柄。
- `List<T>`：`_items`+`_size`，批量读元素指针，**读前后校验 `_size` 与 `_items` 一致性**，撕裂抛 `TornReadException`。
- `Dictionary<string,T>`：`_entries`+`_count`，按 Entry 结构字段偏移（key/value）批量读，**按 key 指针非空判有效**（见 §4 坑）。
- `HashSet<枚举>`：`_slots`/`_entries`+`_count`，按 Slot 的 HashCode/Value 偏移读（兼容大小写），空集合 `_slots==null` 返回空。
- decimal：`field.GetAddress` → 读 16 字节（flags,hi,lo,mid）→ `new decimal(lo,mid,hi,neg,scale)`。
- Nullable<T>：`ReadStruct` → `hasValue`/`value` 字段 interior 读。
- string：`ReadString`（字段）/ 原始地址按 .NET x64 布局（len@+8, UTF-16@+12）读。
- 数组：`ClrType.GetArrayElementAddress` + 批量 `IMemoryReader.Read`。

### 1.7 费用全局 hook（`ClrmdStateReader.Cost.cs`）
- 游戏入口：`Hook.ModifyEnergyCostInCombat`（`originalCost<0` 原样返回；否则先遍历全部 listener 的 non-late，再遍历全部 late）。
- listener 顺序 = `ICombatState.IterateHookListeners()`：每个 creature（先 `_allies` 后 `_enemies`）的 `_powers`，
  玩家的 `_relics`（跳过 `_isMelted`），然后是药水/orbs/所有牌堆卡/Modifiers/RunModels。
- 全部 override 中只有 **12 个真实实现**（其余是测试 mock），已逐条重放：
  - non-late：`SpikedGauntlets`（同 owner Power +1）、`BorrowedTimePower`（同 owner +`_amount`）、
    `CuriousPower`（同 owner Power 且 cost>0，−`_amount` 到 0）、`TangledPower`（卡带 `Entangled` affliction 且同玩家 +`_amount`）；
  - late（置 0）：`BrilliantScarf`（同 owner 且本回合已打出 `Cards.BaseValue-1` 张）、`CorruptionPower`（同 owner Skill）、
    `EnsemblePower`（非 same-owner）、`FreeAttackPower`/`FreeSkillPower`/`FreePowerPower`（同 owner 对应类型）、
    `VeilpiercerPower`（同 owner 且 Ethereal）、`VoidFormPower`（同 owner 且 `Data.cardsPlayedThisTurn < _amount`）。
- 手牌 pile 恒为 Hand，直接满足各规则的 `PileType.Hand|Play` 条件。
- `ChoLimbs`/`Coda` 的减费依赖 `MelodyCmd` 本回合历史 → `CostVerified=false`（fail-closed）。

### 1.8 瞄准态（`Targeting` / `TargetingKnown`）
- `NGame.<Instance> → <RootSceneContainer>._currentScene (NRun) → <GlobalUi>k__BackingField → <TargetManager>._targetMode != 0`。
- `TargetingKnown=false` 表示链路断（不在 NRun/GlobalUi/TargetManager 未挂），此时不要用 `Targeting` 判断。
- 用途：`play` 选牌后若 `TargetingKnown && !Targeting`，说明游戏没接受这次选牌（费用/禁打判定），不再点击目标。

### 1.9 队友（`Allies`，多人局）
- `CombatState._allies` 是「玩家 + 宠物」；队友 = `<Player>k__BackingField != null` 且不等于本地 Creature
  （本地玩家仍只出现在 `Player`，宠物/召唤物不算队友）。
- 每人输出 `netId`、`combatId`（`<CombatId>` uint?）、`character`（`Player.<Character>` → `ReadModelEntry`）、
  `hp/maxHp/block`、`alive`（`hp>0`）、`powers`（与敌人同一 `ReadPowers`，顺序 = `_powers` 顺序）。
- 死亡队友仍保留（`alive=false`）；单人局返回空数组，字段不省略。
- `PlayerCount` 语义未改：仍是 `_allies` 数量（含宠物）。

## 2. 实测输出（对照当前战局）

运行：`dotnet exec tools\StateTest\bin\Release\net10.0-windows\StateTest.dll`（完整 JSON 见 [`state-sample.json`](state-sample.json)）。

| 字段 | 期望 | 实测 | ✓ |
|---|---|---|---|
| ok / attached / inCombat | true | true / true / true | ✓ |
| turn | 1 | 1 | ✓ |
| playerTurn / phase | 玩家回合 / Play | true / 3 | ✓ |
| 玩家 hp/maxHp | 79/80 | 79/80 | ✓ |
| 玩家 energy/maxEnergy | 以实读为准 | 3/3 | ✓ |
| 敌人 id / hp/maxHp | 46/46 | NIBBIT / 46/46 | ✓ |
| 敌人意图 | attack 12 | attack / value=12 / hits=1 | ✓ |
| 敌人 combatId | — | 1 | ✓ |
| 手牌 | 以实读为准 | 5 张（见下） | ✓ |
| 牌堆 | — | draw=7 discard=0 exhaust=0 | ✓ |

手牌 5 张（slot / id / cost / damage / block / target / type）：
```
0 STRIKE_IRONCLAD  1  dmg6   blk0  enemy  attack
1 BLIGHT_STRIKE    1  dmg8   blk0  enemy  attack
2 DEFEND_IRONCLAD  1  dmg0   blk5  self   skill
3 SCOURGE          1  dmg0   blk0  enemy  skill   (DoomPower=13, Cards=1)
4 DEFEND_IRONCLAD  1  dmg0   blk5  self   skill
```
全部 `playable=true`（能量 3、phase 3、无 unplayable）。`screen=null`（NativePositions 占位返回 null，符合预期）。

**坐标接线独立验证**（`StateTest nodes`）：`_creatureNodes` 映射 2 个节点，NIBBIT `creature=0x18717800028 → nativePtr=0x1c7b768cd00`（非零），clientRect=1361×764。即 UI 链与 NativePtr 读取已正确，待 native-coords 实现 `TryGetCenter` 后坐标即自动流出。

**只读安全核对**：运行前后 `Get-Process -Id 18508` 均 `Responding=True`、`HasExited=False`、WS≈436MB 不变；全程 `suspend:false`，无注入/无 WriteProcessMemory/无输入。

## 3. 条件式 override 卡（按 lead/card-catalog 结论运行时判定）
- **Shiv**：Owner 的 Creature.`_powers` 含 `FanOfKnivesPower`（Id.Entry 含 `FAN_OF_KNIVES`，或类型名含 FanOfKnivesPower）→ TargetType=AllEnemies(3)，否则 AnyEnemy(2)。
- **SovereignBlade**：含 `SeekingEdgePower`（`SEEKING_EDGE`）→ AllEnemies(3)，否则 AnyEnemy(2)。
- **MadScience**：读实例字段 `_tinkerTimeType`（CardType 枚举）→ Type=该值；TargetType = Attack(1)→AnyEnemy(2)，否则 Self(1)（初始 None→Self）。
- 其余卡背衬字段即实际值，CardCatalog 命中时覆盖（与背衬一致），主要用作 `_keywords==null` 的固有关键词兜底。

## 4. 踩坑与修复
1. **`ClrInstanceField.ReadPointer` 不可用**（XML 有记载但程序集未公开）→ 改 `Read<ulong>` 读 8 字节 NativePtr。其余 4.x API（`Fields`/`Read<T>(interior)`/`ReadObject`/`ReadString`/`ReadStruct`/`GetAddress`/`GetFieldByName`/`GetStaticFieldByName`/`AsArray`/`ComponentType`/`ComponentSize`/`GetArrayElementAddress`/`DataTarget.DataReader.Read`）均按包内 XML 核对可用。
2. **Dictionary 哈希误判（关键 bug）**：初版按 `hashCode` int `<=0` 跳过空槽，导致 **Defend 的 Block 读成 0**（`_count=1` 却无条目）。根因：**.NET 9 的 `Entry.hashCode` 是未掩码 uint**，`"Block"` 的哈希最高位为 1，按 int 读成负数被误跳。修复：**改按 key 指针非空判有效**（string key 的空/删除槽 key=null），不再依赖哈希符号。修复后 Defend block=5、Scourge 的 DoomPower/Cards 全部正确读出。
3. **工作区 exe Low IL**：StateTest 设 `UseAppHost=false`，用 `dotnet run`/`dotnet exec`（宿主 Program Files\dotnet.exe，Medium IL），OpenProcess 成功。
4. **dotnet 写用户目录被拒**：每次设 `DOTNET_CLI_HOME`/`NUGET_PACKAGES` 到工作区。
5. **并行 build 冲突**：按 lead 提醒，遇 MSB3027/3021 文件锁等几秒重试（本次未触发）。

## 5. 耗时（多次运行 representative）
| 阶段 | 耗时 |
|---|---|
| 首次 Read（含附加 + CreateRuntime + 类型 materialize + 全量读） | **~480–1020 ms**（DAC 冷启动偏高，热态 ~480ms） |
| 热态 Read（runtime/类型/字段已缓存） | **~1 ms** |
| 连续 5 次读取 | 全部 ok，turn/hand/enemies 稳定一致 |

附加本身 2–4ms、CreateRuntime 热态 ~100ms（见 clrmd-poc）；首次 Read 的开销主要在 DAC/运行时初始化与首批类型 materialize，之后快照读取极快（~1ms），满足每步重读快照的出牌循环需求。

## 6. 未决问题 / 限制
1. **全局费用 hook 已重放**（见 §1.7）：CurrentCost 现在走 `_base → _localModifiers → Hook.ModifyEnergyCostInCombat → max(0,·)`；读不到必需状态时 `CostVerified=false` 且 `Playable=false`。实机需复验 Tangled/BrilliantScarf 等局面。
2. **意图最终显示伤害**：读闭包基础 damage，未含 Hook.ModifyDamage（Weak/Vulnerable/Shrink 等）。本局 NIBBIT 基础 12 与期望一致；有修正时显示值会偏离。卡牌伤害用 `_previewValue`（最近显示值，含 hook）已较准。
3. **敌人坐标**：`NativePositions.TryGetCenter` 仍是占位（返回 null），故 `Screen=null`。接线已验证（nativePtr 非零），待 native-coords 子代理实现后自动生效。
4. **关键词非空 HashSet 未实测**：本局牌组（Strike/Defend/Bash/Scourge/BlightStrike）无关键词卡，`_keywords` 均 `_count=0`（空集合 `_slots=null` 已验证处理正确）。非空路径按 state-map §0.5 标准 .NET 9 布局实现（字段名解析 HashCode/Value，兼容大小写），未在本战局实证。
5. **target 映射边界**：RandomEnemy=4→none（自动随机，无需点选）、TargetedNoCreature=8→none、Osty=9→ally、AnyPlayer/AnyAlly=5/6→ally、AllAllies=7→all。常见卡（0/1/2/3）映射无歧义。
6. **名称本地化**：快照里 `Name` 仍填 `Id.Entry`（高频快照不背文本）；中文名/描述由 `GET /api/card-text` 按需查（离线 PCK 提表 + 实例变量替换，见 §23）。
7. **撕裂重读**：已实现（List 读前后校验 + 一次重读），本局空闲战斗未触发；激烈动画瞬间的撕裂容忍度待实战检验。

## 7. 复现
```pwsh
$env:DOTNET_CLI_HOME='D:\makemod\sthes2\.dotnet_home'
$env:NUGET_PACKAGES='D:\makemod\sthes2\.nuget\packages'
dotnet run --project D:\makemod\sthes2\tools\StateTest\StateTest.csproj -c Release
# 或：dotnet exec tools\StateTest\bin\Release\net10.0-windows\StateTest.dll [outJson] [reads]
# 诊断：... StateTest.dll diag   （手牌/牌堆 _dynamicVars 与 _keywords 原始值）
#       ... StateTest.dll nodes  （敌人 Creature→NativePtr 映射）
```
> 不要直接跑工作区编译出的 apphost exe（Low IL 会 OpenProcess 被拒）；项目已设 `UseAppHost=false`。
