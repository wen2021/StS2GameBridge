# Slay the Spire 2 v0.114.0 — 外部只读内存读取对象图地图（ClrMD）

- 来源程序集：`D:\Steam\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64\sts2.dll`（Godot 4.5.1 + .NET 9，x86_64）
- 全部结论来自对 0.114 的实际反编译（ilspycmd），新鲜输出在 `D:\makemod\sthes2\docs\dc\*.cs`（每个类型一个文件）；全量类型列表 `docs\types-0.114.txt`（类）、`types-0.114-e.txt`（枚举）、`types-0.114-s.txt`（结构体）、`types-0.114-i.txt`（接口）。
- `decomp\`（0.113.1）与 `decomp114\`（部分、含空文件）仅作旧参考。**注意 0.114 中 `CardModel` 已从 `Core.Entities.Cards` 移到 `Core.Models`。**
- 每个结论后标注来源类型。字段名均按 IL 元数据核实（含编译器生成名）。

## 0. ClrMD 读取约定（先读这节）

1. **自动属性**没有同名字段，实际字段是 `<PropName>k__BackingField`。例如 `CombatState.RoundNumber` → 字段 `<RoundNumber>k__BackingField`（int32）。下文给出属性名时，除非注明"普通字段"，一律按此规则换算。
2. **主构造函数捕获参数**生成 `<paramName>P` 字段。已核实：`LocString` 的表/键是 `<locTable>P`、`<locEntryKey>P`（string）。`CardPile` 的 `type` 参数只用于属性初始化，实际只有 `<Type>k__BackingField`。
3. **静态单例**都是静态只读自动属性：读该类型的**静态字段** `<Instance>k__BackingField`（对象引用）。
4. 值类型布局（x86_64）：
   - `Godot.Vector2` = 2×float32，顺序 `X`,`Y`（共 8 字节，已核实 IL）。
   - `decimal` = 16 字节：4×int32（flags, hi, lo, mid）。数值 = (lo | mid<<32 | hi<<64) × 10^-(flags>>16 & 0xFF)，符号位 flags 最高位。DynamicVar 的三个值都是 decimal。
   - `Nullable<T>`（如 `uint? CombatId`）：偏移 0 是 bool hasValue，偏移 4 是 T 值（uint/int 对齐到 4）。
   - `CombatId` 是 struct，内部一个 int：`<Value>k__BackingField`（已 IL 核实）。
5. 集合按 .NET 9 标准布局读：
   - `List<T>`：`_items`（T[]）+ `_size`（int）。数组元素从索引 0 连续存放。
   - `Dictionary<TKey,TValue>`：`_entries`（Entry[]，每项 hashCode:int, next:int, key, value）+ `_count`。遍历 `_entries[0.._count)` 取有效项（hashCode>=0 的槽）。`DynamicVarSet._vars` 是 `Dictionary<string,DynamicVar>`，按 key 字符串找 "Damage"/"Block" 等。
   - `HashSet<T>` 同理（`_slots`/`_entries`）。
6. **虚属性没有实例字段**：`CardModel.TargetType`、`CardModel.Type`、`CardModel.Rarity`、`CanonicalEnergyCost`、`MonsterModel.MinInitialHp/MaxInitialHp` 等是每张卡/每个怪的子类 override 返回常量。外部读取要么按 `Id.Entry` 建一张常量映射表（从 `docs\dc` 或 `MegaCrit.Sts2.Core.Models.Cards.*` / `Monsters.*` 子类反编译提取），要么读对象的 MethodTable 名匹配子类。**费用例外**：`CardEnergyCost.Canonical` 在首次访问 `EnergyCost` 时已缓存为实例字段，可直接读。
7. Godot 节点包装类（`N*`）继承 `Godot.Node/Control/Node2D`，其 `Position`/`GlobalPosition`/`Size` 等**全部是原生属性，托管侧没有字段**。托管侧唯一桥接字段是 `Godot.GodotObject.NativePtr`（`internal nint`，8 字节，指向原生 Godot 对象）。见 §6。
8. 读取时机：游戏主线程持续改写这些对象；外部只读快照可能撕裂（尤其 List 增删瞬间）。建议多次采样校验 `_size` 与数组长度一致性。

---

## 1. 全局静态根（候选入口清单）

| 静态入口（类型.静态字段） | 类型 | 指向 | 用途 |
|---|---|---|---|
| `MegaCrit.Sts2.Core.Combat.CombatManager.<Instance>k__BackingField` | CombatManager | 战斗管理器单例 | **战斗状态主入口**（§2） |
| `MegaCrit.Sts2.Core.Runs.RunManager.<Instance>k__BackingField` | RunManager | 对局管理器单例 | **run 状态主入口**；`<State>k__BackingField`(private RunState?) 为 null 表示不在对局中 |
| `MegaCrit.Sts2.Core.Nodes.NGame.<Instance>k__BackingField` | NGame (Godot Node) | 游戏根节点 | **UI 树入口**（§6）。⚠️ P0 纠错：主菜单时**不置 null**（唯一 null 点是测试专用 Reset()，NGame.cs L971-974）；主菜单时为 null 的是 NRun.Instance 与 RunManager.State（见 §12） |
| `MegaCrit.Sts2.Core.Context.LocalContext.<NetId>k__BackingField` | `ulong?`（静态属性 NetId） | 本地玩家 NetId | 多人中识别"我"；单人也有值 |
| `MegaCrit.Sts2.Core.Saves.SaveManager.Instance`（同规则） | SaveManager | 存档/设置 | 非战斗状态，略 |

来源：CombatManager.cs L91、RunManager.cs L81/L313、NGame.cs L442、LocalContext.cs L19。

派生（非静态字段、是计算属性，**不能直接读**，列出是为了说明等价路径）：
- `NRun.Instance` = `NGame.Instance?.CurrentRunNode`；`NCombatRoom.Instance` = `NRun.Instance?.CombatRoom`；`NPlayerHand.Instance` = `NCombatRoom.Instance?.Ui.Hand`。外部读取必须沿 §6 的字段链走，不能调属性。
- `RunManager.IsInProgress` = `State != null`；`CombatManager.IsInProgress` = `_turnState?.IsInProgress ?? false`。

已知线索类型确认存在：`MegaCrit.Sts2.Core.Multiplayer.Connection.HandshakeManager`（联机握手校验）、`MegaCrit.Sts2.Core.Modding.ModManager`（mod 加载）。二者都不是游戏状态根，读取战斗状态不需要经过它们。

### 1.1 RunState（对局状态）
`MegaCrit.Sts2.Core.Runs.RunState`（来源 RunState.cs）：
| 字段 | 类型 | 说明 |
|---|---|---|
| `_players` | List\<Player> | 所有玩家（单人 1 个） |
| `_currentRooms` | List\<AbstractRoom> | 房间栈；**最后一个元素是当前房间**；战斗中是 `CombatRoom` |
| `_currentActIndex` | int | 当前幕索引 |
| `<GameMode>k__BackingField` | GameMode 枚举 | 普通/每日/自定义/Dread 等 |
| `<AscensionLevel>k__BackingField` | int | 进阶等级 |
| `<Rng>k__BackingField` | RunRngSet | 随机数（种子等） |
| `_allCards` | List\<CardModel> | run 内创建过的所有卡 |

`MegaCrit.Sts2.Core.Rooms.CombatRoom`（来源 CombatRoom.cs）：
- `<CombatState>k__BackingField` : CombatState —— 本房间战斗状态（get-only 自动属性）。
- 判断当前房间是否战斗：`_currentRooms` 末元素的运行时类型 == CombatRoom（或派生）。

---

## 2. 战斗状态

### 2.1 主访问链（推荐）
```
CombatManager.<Instance>k__BackingField            (静态, CombatManager)
  └─ _turnState                                    (CombatTurnState?, 普通字段; null = 无战斗)
       ├─ <IsInProgress>k__BackingField            (bool)  ← 「当前在战斗中」的权威判据
       ├─ <IsStarting>k__BackingField              (bool)  战斗初始化中
       ├─ <IsEnemyTurnStarted>k__BackingField      (bool)
       ├─ <EndingPlayerTurnPhaseOne/Two>k__BackingField (bool)
       ├─ <Id>k__BackingField                      (CombatId struct, 战斗序号)
       └─ <State>k__BackingField                   (CombatState)  ← 战斗状态对象
```
来源：CombatManager.cs L49/L91/L167、CombatTurnState.cs L32-L104（字段名已 IL 核实）。

「在战斗中」判定 = `_turnState != null && _turnState.<IsInProgress>k__BackingField == true`。
辅助判据：RunManager.`<State>k__BackingField` != null 且 RunState.`_currentRooms` 末元素是 CombatRoom；UI 侧 NCombatRoom 存在且 `<Mode>k__BackingField == CombatRoomMode.ActiveCombat(0)`。

### 2.2 CombatState
`MegaCrit.Sts2.Core.Combat.CombatState`（来源 CombatState.cs，字段已 IL 核实）：
| 字段 | 类型 | 说明 |
|---|---|---|
| `_allies` | List\<Creature> | 友方生物（玩家+宠物） |
| `_enemies` | List\<Creature> | **敌人列表**（§5） |
| `<RoundNumber>k__BackingField` | int | **回合数**（玩家+敌人一整轮 = 1 round，从 1 开始） |
| `<CurrentSide>k__BackingField` | CombatSide 枚举 | **当前回合归属**：None=0, Player=1, Enemy=2 |
| `<RunState>k__BackingField` | IRunState（实际 RunState） | 反向指回 run |
| `_encounter` | EncounterModel? | 当前遭遇（含槽位/怪物生成信息） |
| `_allCards` | List\<CardModel> | 本场战斗创建的所有卡（含浮空卡） |
| `_nextCreatureId` | uint | 下一个生物 CombatId |
| `_escapedCreatures` | List\<Creature> | 逃跑移除的生物 |
| `<Modifiers>k__BackingField` / `<BadgeModels>k__BackingField` / `<RunModels>k__BackingField` / `<Dominion>k__BackingField` | 各模型列表 | 自定义/每日修饰等 |

注意：`Allies`/`Enemies`/`Players`/`HittableEnemies` 等属性是 LINQ 计算，无字段；直接读 `_allies`/`_enemies`。玩家列表 = `_allies` 中 `<Player>k__BackingField != null` 的 Creature 的 Player。
桥的 `CombatSnapshot.Allies`（第 9 条）= 该列表中**排除本地 Creature** 的项；宠物（`<Player>==null`）不算队友；死亡队友保留 `alive=false`。

### 2.3 玩家回合阶段
`PlayerCombatState._phase`（PlayerTurnPhase 枚举）：None=0（非战斗/敌方回合）, Start=1, AutoPrePlay=2, **Play=3（可手动出牌）**, AutoPostPlay=4, End=5。来源 PlayerTurnPhase.cs。
`PlayerCombatState.<TurnNumber>k__BackingField`（int）：该玩家自己的回合计数（额外回合会+1，与 RoundNumber 不同）。来源 PlayerCombatState.cs L40。

---

## 3. 玩家

### 3.1 Player
`MegaCrit.Sts2.Core.Entities.Players.Player`（来源 Player.cs，IL 核实）：
| 字段 | 类型 | 说明 |
|---|---|---|
| `<NetId>k__BackingField` | ulong | 玩家网络 ID（与 LocalContext.NetId 比较识别本地玩家） |
| `<Character>k__BackingField` | CharacterModel | 角色（铁甲战士等；Id/Title） |
| `<Creature>k__BackingField` | Creature | **玩家的战斗生物实体**（血量/格挡/power 在这） |
| `<PlayerCombatState>k__BackingField` | PlayerCombatState? | 战斗内状态（能量/手牌；非战斗为 null） |
| `<Deck>k__BackingField` | CardPile | 永久牌组（PileType.Deck） |
| `_runState` | IRunState | 所属 run |
| `_gold` | int | 金币 |
| `<MaxEnergy>k__BackingField` | int | 每回合能量上限（基础值，如 3） |
| `_relics` | List\<RelicModel> | 遗物 |
| `_potionSlots` | List\<PotionModel?> | 药水槽 |
| `<IsActiveForHooks>k__BackingField` | bool | 死亡后置 false |

### 3.2 Creature（玩家与敌人共用）
`MegaCrit.Sts2.Core.Entities.Creatures.Creature`（来源 Creature.cs，IL 核实）：
| 字段 | 类型 | 说明 |
|---|---|---|
| `_currentHp` | int | **当前血量** |
| `_maxHp` | int | **最大血量** |
| `_block` | int | **格挡** |
| `_powers` | List\<PowerModel> | **buff/debuff（power）列表** |
| `<Monster>k__BackingField` | MonsterModel? | 敌人模型；玩家为 null |
| `<Player>k__BackingField` | Player? | 玩家；敌人为 null |
| `<Side>k__BackingField` | CombatSide | 阵营 |
| `<CombatId>k__BackingField` | uint? | 战斗内目标 ID（出牌目标用） |
| `<CombatState>k__BackingField` | ICombatState? | 所属战斗 |
| `<SlotName>k__BackingField` | string? | 遭遇槽位名（敌人布局用，§6） |
| `<HpDisplay>k__BackingField` | HpDisplay 枚举 | Normal=0/InfiniteWithNumbers=1/InfiniteWithoutNumbers=2 |
| `<MonsterMaxHpBeforeModification>k__BackingField` | int? | 怪物血量修改前值 |
| `_petOwner` | Player? | 宠物主人 |
| `<IsAttacking>k__BackingField` | bool | 正在攻击动画中 |

玩家血量/格挡 = `Player.<Creature>k__BackingField` 的 `_currentHp/_maxHp/_block`。
来源 Creature.cs L28-L210。`IsAlive` = `_currentHp > 0`（计算属性）。

### 3.3 PlayerCombatState（能量与牌堆）
`MegaCrit.Sts2.Core.Entities.Players.PlayerCombatState`（来源 PlayerCombatState.cs，IL 核实）：
| 字段 | 类型 | 说明 |
|---|---|---|
| `_energy` | int | **当前能量（费用）** |
| `_stars` | int | 当前星能（第二资源） |
| `_phase` | PlayerTurnPhase | 回合阶段（§2.3） |
| `<TurnNumber>k__BackingField` | int | 玩家回合数 |
| `<Hand>k__BackingField` | CardPile | **手牌**（§4） |
| `<DrawPile>k__BackingField` | CardPile | 抽牌堆 |
| `<DiscardPile>k__BackingField` | CardPile | 弃牌堆 |
| `<ExhaustPile>k__BackingField` | CardPile | 消耗堆 |
| `<PlayPile>k__BackingField` | CardPile | 打出中临时堆 |
| `<OrbQueue>k__BackingField` | OrbQueue | 充能球 |
| `_player` | Player | 反向引用 |
| `_pets` | List\<Creature> | 宠物 |
| `_arrows` | List\<ArrowSlot> | 箭槽（Fool 角色） |

能量访问链：`CombatManager.Instance → _turnState → State → _allies[i](玩家Creature) → <Player>k__BackingField → <PlayerCombatState>k__BackingField → _energy`。
每回合上限：`Player.<MaxEnergy>k__BackingField`（实际 MaxEnergy 还会被 Hook 修改，无字段缓存）。

### 3.4 PowerModel（buff）
`MegaCrit.Sts2.Core.Models.PowerModel`（来源 PowerModel.cs）：
| 字段 | 类型 | 说明 |
|---|---|---|
| `_amount` | int | **层数/数值**（Amount 属性包装它；DisplayAmount 默认=Amount） |
| `_amountOnTurnStart` | int | 回合开始时层数 |
| `_owner` | Creature? | 携带者 |
| `_applier` | Creature? | 施加者 |
| `_target` | Creature? | 目标（部分 power） |
| `_dynamicVars` | DynamicVarSet? | power 的数值变量（如 Shrink 的 DamageDecrease=30） |
| `_canonicalInstance` | PowerModel | 原型 |
| 继承 `<Id>k__BackingField` | ModelId | **power 的 id**（如 `POWER_MODEL.SHRINK`，Entry="SHRINK"） |

`Type`（Buff/Debuff）与 `StackType` 是虚属性（子类常量）。识别具体 power 用 `Id.Entry` 或运行时类型名（`MegaCrit.Sts2.Core.Models.Powers.ShrinkPower` 等）。
**Shrink**：`MegaCrit.Sts2.Core.Models.Powers.ShrinkPower`（来源 ShrinkPower.cs）：
- 挂在被缩小者的 `Creature._powers` 里；`_amount`<0 表示无限持续。
- 效果不是改卡字段，而是 hook：`ModifyDamageMultiplicative` 返回 `(100 - DynamicVars["DamageDecrease"].BaseValue)/100`（默认 30 → 伤害×0.7），只影响该生物打出的攻击。
- 视觉缩小：`NCreature._tempScale = 0.5`（§6）。
- 每回合结束 `_amount` 递减（PowerCmd.Decrement）。

---

## 4. 手牌与卡牌

### 4.1 容器 CardPile
`MegaCrit.Sts2.Core.Entities.Cards.CardPile`（来源 CardPile.cs，IL 核实）：
- `_cards` : **List\<CardModel> —— 枚举手牌就是读这个列表**（顺序即手牌顺序，索引 0 = 最左）。
- `<Type>k__BackingField` : PileType 枚举（None=0, Draw=1, Hand=2, Discard=3, Exhaust=4, Play=5, Deck=6）。
- 静态 `MaxCardsInHand` 是计算属性（常量 10），无字段。

手牌访问链：
```
CombatManager.Instance → _turnState → <State> → _allies（找 Player!=null 且 NetId==LocalContext.NetId）
  → <Player>k__BackingField → <PlayerCombatState>k__BackingField → <Hand>k__BackingField → _cards
```
或从 run 根：`RunManager.Instance → <State> → _players[i] → ...`（同上）。

### 4.2 CardModel
`MegaCrit.Sts2.Core.Models.CardModel`（0.114 命名空间！来源 CardModel.cs）：
| 字段 | 类型 | 说明 |
|---|---|---|
| 继承 `<Id>k__BackingField` | ModelId | **卡牌 id**（`CARD_MODEL.STRIKE` 等；Entry="STRIKE"） |
| 继承 `<IsMutable>k__BackingField` | bool | true=战斗中的可变实例；false=原型 |
| `_owner` | Player? | 所属玩家 |
| `_energyCost` | CardEnergyCost? | **费用对象**（懒创建；§4.3） |
| `_dynamicVars` | DynamicVarSet? | **伤害/格挡等数值**（懒创建；§4.4） |
| `_currentUpgradeLevel` | int | **升级等级**（0=未升级；IsUpgraded = >0） |
| `_keywords` | HashSet\<CardKeyword>? | 本地关键词（懒创建，含原型关键词） |
| `_keywordsAddedFromOutside` / `_keywordsRemovedFromOutside` | HashSet\<CardKeyword> | 外部增删的关键词 |
| `_exhaustOnNextPlay` | bool | 下次打出强制消耗 |
| `_hasSingleTurnRetain` | bool | 本回合临时保留 |
| `_hasSingleTurnSly` | bool | 本回合临时 Sly |
| `_baseReplayCount` / `_extraReplayThisTurn` | int | 重放次数（永久/本回合） |
| `_baseStarCost` / `_starCostSet` | int / bool | 星能费用基础值 |
| `_temporaryStarCosts` | List\<TemporaryCardCost> | 临时星能费用 |
| `_currentTarget` | Creature? | 当前预览目标 |
| `_transformIntoAfterPlay` | CardModel? | 打出后变形目标 |
| `_deckVersion` | CardModel? | 对应的牌组版本 |
| `_cloneOf` / `_isDupe` | CardModel? / bool | 克隆/复制来源 |
| `_titleLocString` | LocString? | 标题本地化缓存 |
| `_pool` | CardPoolModel? | 卡池（颜色） |
| `<Enchantment>k__BackingField` | EnchantmentModel? | 附魔 |
| `<Affliction>k__BackingField` | AfflictionModel? |  affliction（如变诅咒） |
| `<HasBeenRemovedFromState>k__BackingField` | bool | 已移出状态 |
| `_upgradePreviewType` / `_isEnchantmentPreview` | 枚举/bool | 预览标记 |

**名称/本地化键**：标题键 = `"cards"` 表 + `Id.Entry + ".title"`；描述键 = `Id.Entry + ".description"`（TitleLocString/Description 属性按此构造，来源 CardModel.cs L130/L149）。LocString 实例字段：`<locTable>P`、`<locEntryKey>P`（string）、`_variables`（Dictionary）。本地化文本本体在 LocManager 的表里（原生/托管 JSON），外部程序建议直接用 id 键查自己的表。
**ModelId**（record 类，来源 ModelId.cs）：`<Category>k__BackingField`、`<Entry>k__BackingField`（均 string，get-only 自动属性）。

**虚属性（无字段，需按子类/Id 映射）**：`TargetType`（TargetType 枚举：None=0, Self=1, **AnyEnemy=2（需指定敌人）**, AllEnemies=3, RandomEnemy=4, AnyPlayer=5, AnyAlly=6, AllAllies=7, TargetedNoCreature=8, Osty=9）、`Type`（CardType：None=0, Attack=1, Skill=2, Power=3, Status=4, Curse=5, Quest=6）、`Rarity`、`CanonicalKeywords`、`MaxUpgradeLevel`（默认1）。来源 CardModel.cs L348/L577、TargetType.cs、CardType.cs。

**关键词枚举 CardKeyword**：None=0, **Exhaust=1（消耗）**, **Ethereal=2（虚无）**, Innate=3（固有）, Unplayable=4（不能打出）, **Retain=5（保留）**, Sly=6, Eternal=7（永恒）。来源 CardKeyword.cs。
当前关键词集合 = `_keywords` ∪ `_keywordsAddedFromOutside` − `_keywordsRemovedFromOutside`，再叠加全局 hook（如 HexPower 给全体手牌加 Ethereal）——全局部分无字段，只能读 power 列表推断。

### 4.3 费用：基础值 vs 当前生效值
`MegaCrit.Sts2.Core.Entities.Cards.CardEnergyCost`（来源 CardEnergyCost.cs）：
| 字段 | 类型 | 说明 |
|---|---|---|
| `<Canonical>k__BackingField` | int | **印刷基础费用**（升级不改它） |
| `_base` | int | **当前基础费用**（升级/SetCustomBaseCost 会改；降级重置为 Canonical） |
| `<CostsX>k__BackingField` | bool | X 费卡 |
| `_capturedXValue` | int | X 卡打出时捕获的能量值 |
| `_localModifiers` | List\<LocalCostModifier> | **临时费用修正列表**（本回合减费等） |
| `<WasJustUpgraded>k__BackingField` | bool | 刚升级标记 |
| `_card` | CardModel | 反向引用 |

**当前生效费用是计算值，没有单字段缓存**，算法（GetWithModifiers，L94）：
```
cost = _base
若 _base < 0 或 CostsX：直接返回（X 卡实际花费 = 玩家当前能量）
按顺序应用 _localModifiers 每项（LocalCostModifier.Modify）
再应用全局 hook（Hook.ModifyEnergyCostInCombat：其他卡/power/遗物的全局修正）
最后 max(0, cost)
```
`LocalCostModifier`（来源 LocalCostModifier.cs）：`<Amount>k__BackingField`(int)、`<Type>k__BackingField`(LocalCostType: None=0, Absolute=1 设为, Relative=2 加减)、`<Expiration>k__BackingField`(Flags: EndOfCombat=0, EndOfTurn=2, WhenPlayed=4)、`<IsReduceOnly>k__BackingField`(bool，只降不升)。
Modify 规则：Absolute → IsReduceOnly ? min(cur,Amount) : Amount；Relative → IsReduceOnly ? min(cur,cur+Amount) : cur+Amount。
清理：回合结束移除带 EndOfTurn 的项（EndOfTurnCleanup）；打出后移除带 WhenPlayed 的项（AfterCardPlayedCleanup）。
**外部读取建议**：读 `_base` + 逐项重放 `_localModifiers` 得到"本地当前费用"；全局修正按 `Hook.ModifyEnergyCostInCombat` 重放——
listener 顺序 = `ICombatState.IterateHookListeners()`（先 `_allies` 后 `_enemies` 的 `_powers`，再各玩家 `_relics`（跳过 `_isMelted`），然后药水/orbs/所有牌堆卡/Modifiers/RunModels），
先跑全部 non-late 再跑全部 late。桥已实现（`src/Reading/ClrmdStateReader.Cost.cs`，12 个真实 override），
读不到 owner/Cards 阈值/VoidForm 计数或 `ChoLimbs`/`Coda`（依赖 MelodyCmd 历史）时置 `CostVerified=false`（fail-closed）。X 卡显示费用 = 玩家 `_energy`。

星能费用：`CardModel._baseStarCost`（基础）+ `_temporaryStarCosts`（TemporaryCardCost：`<Cost>k__BackingField` int、`<ClearsWhenTurnEnds>k__BackingField` bool、`<ClearsWhenCardIsPlayed>k__BackingField` bool；取列表最后一项生效）。另有 TemporaryCardCostOffset（`<Offset>k__BackingField` int + 同样两个 bool）用于相对偏移。来源 TemporaryCardCost.cs / TemporaryCardCostOffset.cs。

### 4.4 伤害/格挡数值：DynamicVar
`MegaCrit.Sts2.Core.Localization.DynamicVars.DynamicVarSet`（来源 DynamicVarSet.cs）：
- `_vars` : Dictionary\<string, DynamicVar>。常用键：`"Damage"`(DamageVar)、`"Block"`(BlockVar)、`"CalculatedDamage"`、`"CalculatedBlock"`、`"CalculationBase"`、`"ExtraDamage"`、`"HitCount"`、`"Repeat"`、`"Energy"`、`"Stars"`、`"Heal"`、`"PoisonPower"`、`"StrengthPower"` 等。

`DynamicVar`（来源 DynamicVar.cs）——**基础值与当前值分开的核心**：
| 字段 | 类型 | 说明 |
|---|---|---|
| `_baseValue` | decimal | **基础值**（游戏逻辑结算用；升级直接改它） |
| `_enchantedValue` | decimal | 附魔修正后值（通常=base） |
| `_previewValue` | decimal | **当前显示值**（含力量/敏捷/Weak/Vulnerable/Shrink 等全部 hook 修正；由 UpdateCardPreview 刷新，仅显示用） |
| `<Name>k__BackingField` | string | 变量名 |
| `<WasJustUpgraded>k__BackingField` | bool | 刚升级 |
| `_owner` | AbstractModel? | 所属模型 |

- `DamageVar`（继承）：`<Props>k__BackingField`（ValueProp 枚举，标记是否攻击等）。UpdateCardPreview 走 Hook.ModifyDamage（来源 DamageVar.cs）。
- `CalculatedDamageVar`：依赖 CalculationBase/ExtraDamage 计算（如 BodySlam），`<Props>k__BackingField`、`<IsFromOsty>k__BackingField`。
- **注意**：`_previewValue` 只在 UI 刷新预览（悬停/拖拽/状态变化触发 UpdateDynamicVarPreview）时更新，不是每帧实时值；读它得到"最近一次显示的生效值"。真正结算值在打出时由 hook 现算，无字段。
- 访问链：`CardModel._dynamicVars → _vars["Damage"] → _baseValue / _previewValue`。若 `_dynamicVars` 为 null（原型卡未初始化），数值在子类 CanonicalVars 里（虚属性，需映射）。

### 4.5 战斗中的卡是克隆
战斗开始时从 `Player.Deck` 克隆出战斗卡放入 DrawPile（PileType.Deck 注释，CardPile.cs/PileType.cs）。因此**手牌里的 CardModel 与牌组里的不是同一对象**；战斗内临时修改不会污染牌组。`_deckVersion` 指回牌组版本。

---

## 5. 敌人

### 5.1 列表与模型
敌人列表 = `CombatState._enemies`（List\<Creature>）。每个敌人：
- 血量/格挡/power：Creature 字段（§3.2）。
- id/名称：`Creature.<Monster>k__BackingField`（MonsterModel）→ 继承 `<Id>k__BackingField`（ModelId，`MONSTER_MODEL.XXX`）；名称本地化键 = `"monsters"` 表 + `Id.Entry + ".name"`（MonsterModel.Title，来源 MonsterModel.cs L54）。
- `MonsterModel` 关键字段（来源 MonsterModel.cs）：
  | 字段 | 类型 | 说明 |
  |---|---|---|
  | `_creature` | Creature? | 反向引用 |
  | `<NextMove>k__BackingField` | MoveState | **当前意图所属招式** |
  | `_moveStateMachine` | MonsterMoveStateMachine? | 招式状态机 |
  | `_isPerformingMove` | bool | 正在执行招式 |
  | `_spawnedThisTurn` | bool | 本回合刚生成 |
  | `_rng` / `_runRng` | Rng / RunRngSet | AI 随机 |
  | `_canonicalInstance` | MonsterModel | 原型 |
  - MinInitialHp/MaxInitialHp 是虚属性（子类常量）；实际血量读 Creature。
  - `IsStunned` = NextMove.Id == "STUNNED"。

### 5.2 意图（Intent）
`MoveState`（MegaCrit.Sts2.Core.MonsterMoves.MonsterMoveStateMachine.MoveState，来源 MoveState.cs）：
- `<Intents>k__BackingField` : IReadOnlyList\<AbstractIntent>（实际是 AbstractIntent[]）——**意图列表**。
- `<StateId>k__BackingField` : string —— 招式 id（如 "ATTACK_MOVE"）。
- `_onPerform` : Func\<IReadOnlyList\<Creature>, Task>（执行委托）。

`AbstractIntent` 子类（MegaCrit.Sts2.Core.MonsterMoves.Intents.*）：
- `IntentType` 是虚属性（子类常量），枚举 IntentType：Attack=0, Buff=1, Debuff=2, DebuffStrong=3, Defend=4, Escape=5, Heal=6, Hidden=7, Summon=8, Sleep=9, Stun=10, StatusCard=11, CardDebuff=12, DeathBlow=13, Unknown=14。外部按运行时类型名判断即可（SingleAttackIntent/MultiAttackIntent/DefendIntent/BuffIntent/DebuffIntent/...）。
- **攻击数值**：`AttackIntent.<DamageCalc>k__BackingField` : Func\<decimal>? —— **伤害是委托，不是 int 字段**（来源 AttackIntent.cs L23）。
  - `SingleAttackIntent(int damage)` 构造时把 damage 捕获进闭包：外部可读委托对象的 `_target` 字段（闭包实例，编译器生成类）里的 int 字段（名为 `damage`）拿到基础伤害；`Repeats`=1。
  - `MultiAttackIntent`：`_repeat`（int，普通字段）= 攻击次数；`_repeatCalc`（Func\<int>?）非 null 时次数动态。伤害同样在 DamageCalc 闭包。
  - **最终显示伤害** = DamageCalc() 经 Hook.ModifyDamage（含 Shrink/Weak/Vulnerable 等）——现算，无字段。UI 侧 NIntent 也没有托管数值缓存（`_valueLabel` 是原生文本节点）。
  - 部分怪物用动态 Func（捕获怪物自身状态），闭包读法不通用；兜底方案：按怪物 Id + MoveState.StateId 查常量表。
- DefendIntent/BuffIntent 等无数值字段（纯类型标记）。

意图访问链：`Creature.<Monster>k__BackingField → <NextMove>k__BackingField → <Intents>k__BackingField（数组）`。

### 5.3 遭遇与槽位
`EncounterModel`（来源 EncounterModel.cs）：`_monstersWithSlots`（IReadOnlyList\<(MonsterModel, string?)>?，值Tuple数组）、`_spawnedEnemies`（List\<MonsterModel>?）、`Slots` 虚属性（子类返回槽位名列表）。`Creature.<SlotName>k__BackingField` 与槽位对应（布局用，§6）。

---

## 6. 屏幕坐标（重点结论）

### 6.0 总结论
- **敌人：托管侧不缓存任何坐标字段。** 布局算法在 `NCombatRoom.PositionEnemies/PositionCreaturesWithSlots` 里一次性算出后直接写进 Godot 节点（`NCreature.Position`/`GlobalPosition`，原生属性）。要拿精确屏幕坐标必须经 `NativePtr` 读原生内存。
- **手牌：托管侧有两级可读数据**：① 静态布局表 `HandPosHelper._cardPositionData`（手牌扇形相对坐标，完全托管可读）；② 每张卡 holder 的 `_targetPosition/_targetAngle/_targetScale`（托管 Vector2/float 字段）。它们是**相对 CardHolderContainer 的目标值**；容器自身屏幕位置仍在原生侧。
- 所有 Godot 包装对象的原生指针字段：`Godot.GodotObject.NativePtr`（internal nint，实例字段，来源 Godot.GodotObject.cs L289）。Node/Control/Node2D 全继承它。

### 6.1 UI 根字段链（全部托管可读）
```
NGame.<Instance>k__BackingField                      (静态, NGame)
  └─ <RootSceneContainer>k__BackingField             (NSceneContainer)
       └─ _currentScene                              (Control?; 运行时为 NRun)
            [NRun] _roomContainer                    (NSceneContainer)
                 └─ _currentScene                    (Control?; 运行时为 NCombatRoom 或 NEventRoom)
                      [NCombatRoom]
                        ├─ <Ui>k__BackingField       (NCombatUi)
                        │    ├─ <Hand>k__BackingField            (NPlayerHand)
                        │    │    ├─ <CardHolderContainer>k__BackingField (Control; 手牌父节点, 原生children)
                        │    │    ├─ <FocusedHolder>k__BackingField       (NHandCardHolder?)
                        │    │    ├─ _holdersAwaitingQueue        (HashSet<NHandCardHolder>)
                        │    │    ├─ _selectedCards               (List<CardModel>)
                        │    │    ├─ _currentCardPlay             (NCardPlay?)
                        │    │    └─ _combatState                 (CombatState? 缓存)
                        │    ├─ _state                            (CombatState 缓存)
                        │    ├─ _energyCounter                    (NEnergyCounter; _player→Player)
                        │    ├─ <EndTurnButton>k__BackingField    (NEndTurnButton)
                        │    ├─ <PlayContainer>k__BackingField    (Control)
                        │    └─ _originalPlayContainerCardPositions (Dictionary<NCard,Vector2>, peek模式备份)
                        ├─ _creatureNodes              (List<NCreature>)  ← 敌人/玩家节点列表
                        ├─ _removingCreatureNodes      (List<NCreature>)  死亡动画中的节点
                        ├─ _allyContainer / _enemyContainer (Control)
                        ├─ <SceneContainer>k__BackingField (Control; 相机缩放/偏移作用于此)
                        ├─ <Mode>k__BackingField       (CombatRoomMode: ActiveCombat=0, FinishedCombat=1, VisualOnly=2)
                        └─ _visuals                    (ICombatRoomVisuals, 实际 CombatRoom)
```
来源：NGame.cs L442-L450、NSceneContainer.cs L47、NRun.cs L138-L165、NCombatRoom.cs L248-L311、NCombatUi.cs L214-L268、NPlayerHand.cs L393-L524。
注意 NEventRoom 内嵌战斗时走 `NEventRoom.EmbeddedCombatRoom`（NRun.CombatRoom 属性逻辑）。

### 6.2 敌人模型 → 节点引用链
```
Creature ──匹配──> NCombatRoom._creatureNodes[i]
                    其中 NCreature.<Entity>k__BackingField == 该 Creature
NCreature (Godot.Control 子类) 字段：
  <Entity>k__BackingField          Creature        反向引用
  <Visuals>k__BackingField         NCreatureVisuals
  <Hitbox>k__BackingField          Control         命中框
  <IntentContainer>k__BackingField Control         意图容器（出牌箭头目标点=它的GlobalPosition）
  _stateDisplay                    NCreatureStateDisplay  血条/格挡/power显示
  _tempScale                       float           Shrink 等临时缩放（默认1；Shrink→0.5）
  <IsInteractable>k__BackingField  bool
NCreatureVisuals 字段：
  <Bounds>k__BackingField          Control         包围盒（布局宽度来源, Size在原生侧）
  <IntentPosition>k__BackingField  Marker2D        意图锚点
  <VfxSpawnPosition>k__BackingField Marker2D       身体中心锚点（%CenterPos）
  <DefaultScale>k__BackingField    float           默认缩放
  _body                            Node2D          spine 身体
  <SpineBody>k__BackingField       MegaSprite?
```
来源：NCreature.cs L412-L498、NCreatureVisuals.cs L184-L239、NCombatRoom.GetCreatureNode L688（按 Entity 相等匹配）。
**精确坐标读法**：`NCreature.NativePtr` → 原生 Control 的 rect_position/rect_global_position；中心点用 `Visuals.<VfxSpawnPosition>k__BackingField.NativePtr` → 原生 Marker2D(Node2D) 的 global transform origin。原生偏移需对照 Godot 4.5.1 源码（Control::rect_global_position；Node2D::transform，Transform2D=6×float32，origin 在第 5/6 个 float）；本游戏为标准单精度构建。
**托管近似**（不读原生时的估算）：设计分辨率 1920×1080（`NGame.devResolution` 静态 Vector2 字段）。无槽位遭遇的敌人布局（NCombatRoom.PositionEnemies L521，常量是 const 无字段，值如下）：
- 中心基准 x = 960 / cameraScaling（cameraScaling = Encounter.GetCameraScaling()，子类常量）；
- 敌人间距 padding=70（过挤时压缩到最小 5）；左边界最小 150（_centerSafeZone）；
- y = 200（_yPos），奇数索引敌人 y 减去 40~60 的交错偏移；
- 每个敌人 x = 累计宽度 + 自身 Bounds.Size.X/2（宽度在原生侧）。
- `_enemyContainer.Position = SceneContainer.Size*0.5`，SceneContainer 还有相机缩放/偏移（原生）。
有槽位遭遇：`creature.GlobalPosition = EncounterSlots.GetNode<Marker2D>(SlotName).GlobalPosition`（一次性拷贝，槽位 Marker 在遭遇场景里，纯原生）。
结论：**敌人坐标没有托管捷径，必须走 NativePtr；托管侧只能给布局常量与近似公式。**

### 6.3 手牌坐标（托管可读部分）
1. **静态布局表** `MegaCrit.Sts2.Core.Helpers.HandPosHelper`（来源 HandPosHelper.cs，全部静态字段可直接读）：
   - `_cardPositionData` : Vector2[][]，`[手牌数-1][卡索引]` = 该卡相对手牌容器的目标位置。例：5 张手牌 = [(-340,10), (-170,-30), (0,-50), (170,-30), (340,10)]；10 张 = [(-610,38), (-472,5), (-340,-21), (-200,-41), (-64,-50), (64,-50), (200,-41), (340,-21), (472,5), (610,38)]。全表见 dc 文件。
   - `_cardAngleData` : float[][]，同索引 = 旋转角（度）。
   - `_baseScale` : Vector2 = (0.8, 0.8)；GetScale 再乘手牌数系数（8张0.95, 9张0.9, 10张0.85, 11张0.8, 12张0.75）。
2. **每张卡 holder 的托管缓存**（NHandCardHolder，来源 NHandCardHolder.cs L259-L263）：
   - `_targetPosition` : Vector2（布局目标位置，含聚焦偏移修正）
   - `_targetAngle` : float
   - `_targetScale` : Vector2
   - `_hand` : NPlayerHand（反向引用，可用来过滤"属于当前手牌"的 holder）
   实际 Position 每帧向 target 插值（原生侧），target 是托管可读的稳定值。
3. **holder → 卡模型**：`NCardHolder.<CardNode>k__BackingField`（NCard?）→ `NCard._model`（CardModel?）。NCard 静态 `defaultSize` = Vector2(300,422)（卡面设计尺寸）。NCardHolder.`_hitbox`（NClickableControl）。
4. **枚举 holder 的两条路**：
   a) `CardHolderContainer` 的 children 在**原生侧**（GetChildren 是原生调用）→ 需读原生 Node 子节点链；
   b) **纯托管替代**：ClrMD 堆枚举所有 `NHandCardHolder` 实例，过滤 `_hand == 当前NPlayerHand` 且可见（可见性在原生侧，可用 `_targetPosition` 合理性+在 CardModel 手牌列表中匹配 `CardNode._model` 来筛）。手牌卡模型列表（§4）与 holder 通过 `CardNode._model` 引用相等匹配。
   **选牌态（hand_select）实际采用 a 的降级版**：不枚举托管 holder（堆枚举几百 ms，不能进 observe 热路径），
   而是按"容器子节点数 == 手牌数 − 已选数"对齐——`Add(card, GetHandInsertIndex)` 按模型顺序插入，
   被选走的 holder 会被 `RemoveCardHolder` 移出容器，所以剩余顺序仍是牌堆顺序。数量不一致时
   直接判 `layoutExact=false`、坐标给 null（fail-closed），不做任何推断。
5. 容器屏幕位置：`CardHolderContainer.NativePtr` → 原生 Control global position。手牌整体在屏幕底部中央；NPlayerHand 的显隐位移常量 `_showPosition=(0,0)`、`_hidePosition=(0,500)`、`_disablePosition=(0,100)`（静态 Vector2 字段）。
6. 聚焦卡（悬停放大）：`NPlayerHand.<FocusedHolder>k__BackingField`；聚焦时该卡角度=0、缩放=1、y 抬高（RefreshLayout L845-L855），其余卡向两侧让位（±最多100px 偏移）。
7. **数字键语义（别再用来选牌）**：`NPlayerHand._UnhandledInput` L1443-1491 按下数字键时取 `ActiveHolders`
   （= `Holders.Where(IsVisibleInTree())`，而 `Holders` 就是容器子节点）的第 i 个；`Mode.SimpleSelect` 下即选中该牌。
   带过滤的选牌会把不合格 holder 置 `Visible=false` 再 `RefreshLayout()`（按 `ActiveHolders.Count` 重排），
   下标整体左移 —— 所以"数字键序号" ≠ "cards[] 下标"。选牌统一改成点 holder 命中区（`%Hitbox` 中心）。

### 6.4 其它托管坐标线索
- `NCombatUi._originalPlayContainerCardPositions` / `_originalPlayContainerCardScales`（Dictionary\<NCard, Vector2>）：peek 模式前打出区卡位备份。
- `NCreature.PowerAppliedVfxPositionOffset` 静态 Vector2(0,-200)。
- 出牌飞行目标：`CardPileCmd` 用 `NCombatRoom.Instance.GetCreatureNode(owner).IntentContainer.GlobalPosition`（CardPileCmd.cs L882）——再次印证 IntentContainer 是敌人"代表点"。

---

## 7. 出牌/结束回合命令（仅记录流程，不注入）

出牌流程（来源 CardModel.cs L1949-L1963、PlayCardAction.cs、NPlayerHand.cs L1150、NCardPlay.cs）：
```
UI: NPlayerHand.StartCardPlay(NHandCardHolder holder, bool startedViaShortcut)
    → NMouseCardPlay/NControllerCardPlay.Create(holder) → 拖拽/选目标
    → CardModel.TryManualPlay(Creature? target)
        → CanPlayTargeting(target) 校验
        → EnqueueManualPlay(target)
            → RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(new PlayCardAction(this, target))
执行: PlayCardAction.ExecuteAction()
    → 卡必须仍在 Hand → SpendResources()（扣能量/星能）→ OnPlayWrapper(...)
```
关键签名：
- `bool CardModel.TryManualPlay(Creature? target)`
- `PlayCardAction(CardModel cardModel, Creature? target)`；字段 `Player`、`NetCombatCard`、`CardModelId`(ModelId)、`TargetId`(uint?)（目标用 CombatId）。
- `Task CardCmd.AutoPlay(PlayerChoiceContext choiceContext, CardModel card, Creature? target, AutoPlayType type = Default, bool skipXCapture = false, bool skipCardPileVisuals = false)`（自动出牌）
- `Task<(int,int)> CardModel.SpendResources()`

结束回合（来源 PlayerCmd.cs L286、CombatManager.cs L954）：
- `void PlayerCmd.EndTurn(Player player, bool canBackOut, Func<Task>? actionDuringEnemyTurn = null)`
  → `CombatManager.Instance.SetReadyToEndTurn(player, canBackOut, actionDuringEnemyTurn)`
- `void CombatManager.SetReadyToEndTurn(Player player, bool canBackOut, Func<Task>? actionDuringEnemyTurn = null)`
- 全员就绪后经 CombatTurnState.`<EndTurnSignalSource>k__BackingField`（TaskCompletionSource）驱动回合循环；`<PlayersReadyToEndTurn>k__BackingField`（HashSet\<Player>）记录已就绪玩家。
- UI 入口：NCombatUi.`<EndTurnButton>k__BackingField`（NEndTurnButton）。

牌堆操作命令（来源 CardPileCmd.cs / CardCmd.cs / CardSelectCmd.cs）：
- `Task<CardModel?> CardPileCmd.Draw(PlayerChoiceContext, Player)`；`Task<IEnumerable<CardModel>> Draw(PlayerChoiceContext, decimal count, Player, bool fromHandDraw = false)`
- `Task<CardPileAddResult> CardPileCmd.Add(CardModel card, PileType newPileType, CardPilePosition position = Bottom, AbstractModel? clonedBy = null, bool skipVisuals = false)`
- `Task CardCmd.Discard(PlayerChoiceContext, CardModel)`；`Task<CardPileAddResult?> CardCmd.Exhaust(PlayerChoiceContext, CardModel, bool causedByEthereal = false, bool skipVisuals = false)`
- `void CardCmd.Upgrade(CardModel card, CardPreviewStyle style = HorizontalLayout)`
- `Task<CardPileAddResult?> CardCmd.Transform(CardModel original, CardModel replacement, CardPreviewStyle style = ...)`
- `Task<IEnumerable<CardModel>> CardSelectCmd.FromHand(PlayerChoiceContext, Player, CardSelectorPrefs, Func<CardModel,bool>? filter, AbstractModel source)`（手牌选择 UI）
- `Task CardPileCmd.Shuffle(PlayerChoiceContext, Player)`；`Task ShuffleIfNecessary(...)`（抽牌堆空时洗入弃牌堆）

---

## 8. 改变手牌内容的机制 → 字段变化清单

| 机制 | 入口 | 改变的字段 |
|---|---|---|
| 抽牌 | CardPileCmd.Draw | DrawPile.`_cards` 移除 → Hand.`_cards` 添加（CardPile.AddInternal/RemoveInternal）；抽牌堆空时先 Shuffle（弃牌堆→抽牌堆） |
| 弃牌 | CardCmd.Discard / 回合结束手牌冲洗 | Hand.`_cards` → DiscardPile.`_cards`；保留卡除外（见下） |
| 消耗 | CardCmd.Exhaust / Exhaust 关键词 | → ExhaustPile.`_cards`；`_exhaustOnNextPlay`=true 的卡打出后也进消耗堆 |
| 虚无 Ethereal | CardKeyword.Ethereal（`_keywords` 或全局 power 授予） | 回合结束仍在手牌 → 消耗（causedByEthereal） |
| 保留 Retain | CardKeyword.Retain 或 `_hasSingleTurnRetain` | ShouldRetainThisTurn=true → 回合结束不进弃牌堆；`_hasSingleTurnRetain` 回合结束清 false（EndOfTurnCleanup） |
| Sly | CardKeyword.Sly 或 `_hasSingleTurnSly` | 回合结束自动打出类效果；临时标志回合结束清除 |
| 变形 | CardCmd.Transform / `_transformIntoAfterPlay` | **整个 CardModel 对象被替换**（ pile 里旧引用移除、新卡加入）；打出后变形读 `_transformIntoAfterPlay` |
| 升级 | CardCmd.Upgrade | `_currentUpgradeLevel`++；OnUpgrade → DynamicVar.`_baseValue` 增加（UpgradeValueBy）、CardEnergyCost.`_base` 改变（UpgradeBy）；`WasJustUpgraded` 标记 |
| 临时减费/改费 | CardEnergyCost.SetThisTurnOrUntilPlayed / SetUntilPlayed / AddThisTurn... | `_localModifiers` 追加 LocalCostModifier；回合结束/打出后按 Expiration 移除 |
| 临时星能费 | TemporaryCardCost.ThisTurn/UntilPlayed/ThisCombat | `_temporaryStarCosts` 追加；回合结束移除 ClearsWhenTurnEnds 项 |
| Shrink（缩小） | ShrinkPower 施加到 Creature | `Creature._powers` 添加 ShrinkPower（`_amount`=层数）；伤害经 hook ×0.7（不改卡字段）；卡显示值经 DamageVar.UpdateCardPreview 写入 `_previewValue`；视觉 `NCreature._tempScale`=0.5 |
| 力量/敏捷/Weak/Vulnerable 等 | 各 PowerModel | `Creature._powers`；卡基础值不变，`_previewValue` 刷新；结算时 hook 现算 |
| 附魔 Enchantment | CardModel.`<Enchantment>k__BackingField` | DynamicVar.`_enchantedValue` 改变；EnchantmentModel.RecalculateValues |
| Affliction | CardModel.`<Affliction>k__BackingField` | 卡被附加 affliction 模型 |
| 重放 Replay | `_baseReplayCount` / `_extraReplayThisTurn` | 打出时多次执行；ExtraReplayThisTurn 回合结束清 0 |
| 复制/克隆 | `_cloneOf` / `_isDupe` | 新 CardModel 加入 pile；dupe 打出后进 Limbo 而非弃牌 |
| 关键词增删 | CardCmd.ApplyKeyword/RemoveKeyword | `_keywordsAddedFromOutside` / `_keywordsRemovedFromOutside` |
| 回合结束统一清理 | CardModel.EndOfTurnCleanup（L1764） | `_exhaustOnNextPlay`=false、`_hasSingleTurnRetain`=false、`_hasSingleTurnSly`=false、`_extraReplayThisTurn`=0、EnergyCost.EndOfTurnCleanup、`_temporaryStarCosts` 清理 |

---

## 9. 推荐读取路径汇总（照抄用）

```text
# 是否在战斗
cm   = static CombatManager.<Instance>k__BackingField
ts   = cm._turnState
inCombat = ts != null && ts.<IsInProgress>k__BackingField
cs   = ts.<State>k__BackingField                      # CombatState
round   = cs.<RoundNumber>k__BackingField             # int
side    = cs.<CurrentSide>k__BackingField             # 1=玩家 2=敌人

# 本地玩家
myNetId = static LocalContext.<NetId>k__BackingField  # ulong?
foreach c in cs._allies:  if c.<Player>k__BackingField.<NetId>k__BackingField == myNetId → me

# 玩家状态
player = me.<Player>k__BackingField
pcs    = player.<PlayerCombatState>k__BackingField
energy = pcs._energy            # 当前能量
maxE   = player.<MaxEnergy>k__BackingField
hp     = me._currentHp ; maxhp = me._maxHp ; block = me._block
powers = me._powers             # List<PowerModel>, 每项 _amount + <Id>k__BackingField.Entry

# 手牌
hand   = pcs.<Hand>k__BackingField._cards             # List<CardModel>
foreach card:
  id     = card.<Id>k__BackingField.<Entry>k__BackingField
  cost   = card._energyCost                           # 可能 null(未访问过); 见 §4.3 重放
  vars   = card._dynamicVars._vars                    # Dictionary; "Damage"/"Block"
  dmgBase = vars["Damage"]._baseValue                 # decimal
  dmgNow  = vars["Damage"]._previewValue              # decimal, 最近显示值
  upgrade = card._currentUpgradeLevel
  keywords= card._keywords (+added -removed)
  # TargetType 无字段: 按 id 映射 (AnyEnemy=2 需要选目标)

# 敌人
foreach e in cs._enemies:
  hp/block = e._currentHp / e._block
  monster  = e.<Monster>k__BackingField
  id       = monster.<Id>k__BackingField.<Entry>k__BackingField
  intents  = monster.<NextMove>k__BackingField.<Intents>k__BackingField   # AbstractIntent[]
  powers   = e._powers                # Shrink 在这里找 (类型名 ShrinkPower / Id.Entry=="SHRINK")
  slot     = e.<SlotName>k__BackingField

# 敌人节点(坐标需原生)
room = NGame.<Instance>k__BackingField.<RootSceneContainer>k__BackingField._currentScene   # NRun
       ._roomContainer._currentScene                                                        # NCombatRoom
foreach n in room._creatureNodes:  if n.<Entity>k__BackingField == e →
  nativePtr = n.NativePtr           # Godot.GodotObject 字段 → 原生 Control
  centerPtr = n.<Visuals>k__BackingField.<VfxSpawnPosition>k__BackingField.NativePtr
  intentPtr = n.<IntentContainer>k__BackingField.NativePtr
  shrinkScale = n._tempScale

# 手牌坐标(托管)
ui   = room.<Ui>k__BackingField
handNode = ui.<Hand>k__BackingField
container= handNode.<CardHolderContainer>k__BackingField    # 屏幕位置需 container.NativePtr
# 布局表: static HandPosHelper._cardPositionData[handCount-1][i]  (Vector2)
# 或堆枚举 NHandCardHolder: _hand==handNode, _targetPosition/_targetAngle/_targetScale,
#   CardNode(<CardNode>k__BackingField)._model 与手牌 CardModel 匹配
```

## 10. 枚举速查（已 IL 核实）

- CombatSide: None=0, Player=1, Enemy=2
- PlayerTurnPhase: None=0, Start=1, AutoPrePlay=2, Play=3, AutoPostPlay=4, End=5
- PileType: None=0, Draw=1, Hand=2, Discard=3, Exhaust=4, Play=5, Deck=6
- TargetType: None=0, Self=1, AnyEnemy=2, AllEnemies=3, RandomEnemy=4, AnyPlayer=5, AnyAlly=6, AllAllies=7, TargetedNoCreature=8, Osty=9
- CardKeyword: None=0, Exhaust=1, Ethereal=2, Innate=3, Unplayable=4, Retain=5, Sly=6, Eternal=7
- CardType: None=0, Attack=1, Skill=2, Power=3, Status=4, Curse=5, Quest=6
- IntentType: Attack=0, Buff=1, Debuff=2, DebuffStrong=3, Defend=4, Escape=5, Heal=6, Hidden=7, Summon=8, Sleep=9, Stun=10, StatusCard=11, CardDebuff=12, DeathBlow=13, Unknown=14
- LocalCostType: None=0, Absolute=1, Relative=2
- LocalCostModifierExpiration [Flags]: EndOfCombat=0, EndOfTurn=2, WhenPlayed=4
- CostModifiers [Flags]: None=0, Local=2, Global=4, All=-1
- HpDisplay: Normal=0, InfiniteWithNumbers=1, InfiniteWithoutNumbers=2
- CombatRoomMode: ActiveCombat=0, FinishedCombat=1, VisualOnly=2

## 11. 未解决/需后续原生侦察的点

1. Godot 原生侧偏移（Control rect_global_position、Node2D transform、Node children 链、Viewport stretch 映射）未在本任务验证——需要对照 Godot 4.5.1 源码或动态调试确定；托管桥接字段 `NativePtr` 已确认。
2. 敌人意图的最终显示伤害、卡牌最终结算伤害/费用（全局 hook 部分）是运行时计算，无托管缓存；外部程序要么重放 hook（读 power/遗物列表），要么接受基础值+本地修正。
3. `TargetType`/`CardType`/`Rarity` 等虚属性需按卡 id 建常量表（可从 `MegaCrit.Sts2.Core.Models.Cards.*` 子类批量反编译提取）。
4. 手牌 holder 的原生 children 枚举与托管堆枚举两条路都可行，后者不依赖原生偏移但需堆扫描（ClrMD EnumerateHeapObjects 按类型过滤）。

---

## 12. P0 全流程勘察增补（2026-11-27，四份子代理文档 + lead 抽查验收）

详细结论（全部带 full-decomp 来源行号）在四份专题文档，本节只录架构级事实与索引：

| 文档 | 内容 |
|---|---|
| `docs/p0-screen-machine.md` | 屏幕状态机 + `/api/run` screen 判别决策树 + 12 项待活体验证（§11） |
| `docs/p0-room-graphs.md` | 地图/事件/商店/休息/宝箱/奖励/药水/遗物/种子/局终对象图（983 行）+ 14 项待活体验证（§13） |
| `docs/p0-node-tree.md` | NativeProbe tree/name 泛化 + 活体事件屏 dump + 通用 UI 定位设计建议 |
| `docs/p0-coop-loc.md` | co-op 语义矩阵（10 节）+ 本地化 PCK 提取方案 + 12 项 UNVERIFIED |

lead 抽查已通过：ActiveScreenContext.GetCurrentScreen（L41）、RunManager 各 Synchronizer/NetService/IsChangingRooms/HasRunEnded 自动属性、RunState.Map（L105）/_visitedMapCoords（L32）、NGame.Reset（L971-974）。

### 12.1 架构级核心事实
1. **屏幕判别无缓存字段**：权威是 `ActiveScreenContext.GetCurrentScreen()`（现算函数），外部必须重放其决策树：modal → 主菜单(补丁说明/submenu栈) → 局内 capstone → `NMapScreen.Instance.IsOpen` → overlay 栈顶 → 房间节点。根场景 `NGame.RootSceneContainer._currentScene` 三态（NMainMenu/NRun/NLogoAnimation）。**game_over 与奖励屏都是 overlay**（`NOverlayStack._overlays` 末元素）；暂停 = capstone `NCapstoneSubmenuStack.Type==PauseMenu(4)`。
2. **房间模型是壳，可变状态在 RunManager 的 Synchronizer 里**（按玩家槽位索引，单人=0）：事件=`rm.<EventSynchronizer>k__BackingField._events[0]`（选项=`EventModel._currentOptions`，已选=`EventOption.<WasChosen>k__BackingField`）；奖励=`rm.<RewardsSetSynchronizer>k__BackingField._rewardStates[0].rewardsStack` 末元素 `.set`（领取=`Reward.<SuccessfullySelected>k__BackingField`）；商店/休息/宝箱同理（MerchantSynchronizer/RestSiteSynchronizer/TreasureRoomRelicSynchronizer）。EventRoom 本体只持 `<CanonicalEvent>k__BackingField`。
3. **地图**：`RunState.<Map>k__BackingField`（ActMap 子类统一 `<Grid>k__BackingField` 二维数组 + `<BossMapPoint>/<StartingMapPoint>`；边=MapPoint.`<Children>k__BackingField`/parents HashSet；已访问=`_visitedMapCoords`）。
4. **过渡态**：模型房间栈与节点场景异步不同时变；`RunManager.<IsChangingRooms>k__BackingField` 是过渡权威标志，旅行中 `_currentRooms` 可短暂为空。战斗结束判据只用 `CombatManager._turnState.<IsInProgress>`（NCombatRoom.Mode 战后不变 FinishedCombat，该值仅读档用）；战后 0.5~2s 才出奖励 overlay（combat_post 子态）。
5. **局终**：`rm.<HasRunEnded>/<IsAbandoned>/<WinTime>` + `rm.<History>k__BackingField.<Win>/<WasAbandoned>/<KilledBy*>`。⚠️ 胜利房间=EventRoom 且 Id.Entry=="THE_ARCHITECT"（胜利后杀全员做假结局，别只用全员死亡判胜利）。
6. **co-op**：模式判别读 `rm.<NetService>k__BackingField` 运行时类型（NetSingleplayer/NetHost/NetClient/NetReplayGameService），上限 4 人。地图/共享事件/宝箱遗物=每人一票→全票到齐→**主机用种子 Rng 随机抽票**（非多数决、无超时）；奖励/商店/休息/金币完全各拿各的，商店库存每玩家一份。SendInput 只驱动本地玩家 UI 即可，无需共享资源语义。
7. **本地化**：文本 JSON 在 `SlayTheSpire2.pck` 内（v3 格式，17 语言×46 表，提取配方见 p0-coop-loc.md §B2）；变量替换 SmartFormat.NET 3.3.0 + 9 个自定义 formatter。推荐离线 PCK 提取为主 + ClrMD 读 `<Language>k__BackingField` 选语言。

### 12.2 原生 UI 定位泛化（活体验证过）
- NativeProbe `tree`/`name` 已支持任意屏幕（根可选 room/ngame/run），`screen` 模式读 run 元信息+房间栈。战斗专用 scan/verify/mark 保留。
- **Godot 同名兄弟去重改名陷阱**：事件屏 3 个选项按钮只有第一个保留场景名 `AncientEventOptionButton`，其余被自动改名 `@Control@N`（序号逐实例变）。**按名字找不全 → 定位容器（如 OptionsContainer）再枚举 children，顺序即选项序**。
- **矩形中心公式纠错**：`TryGlobalTransform` 返回的全局原点已含自身 local pos，Control 矩形中心 = `origin + scale×size/2`，不可再加 local pos（双重计数 bug 已在探针修复；GameBridge 泛化时注意）。
- 事件选项按钮实测路径：`EventRoom/EventContainer/AncientEventLayout/ContentContainer/Content/OptionsContainer`；全局 UI（TopBar 等）挂在 Run/GlobalUi 下，不在房间子树。

### 12.3 §1 纠错汇总
- NGame.Instance 主菜单**不置 null**（见 §1 表内注）；主菜单判别用 `RunManager.<State>k__BackingField == null` + 根场景类型 NMainMenu。

### 12.4 P1 落地（2026-11-27）

`/api/run` 全流程快照已实现并活体验收（判别 + 奖励屏读/选/跳过）：

| 实现 | 文档 |
|---|---|
| `tools/GameBridge/src/Reading/ClrmdStateReader.Run.cs`：D1~D10 判别 + run 元信息/玩家/房间/奖励/选卡/局终负载 | `docs/p0-screen-machine.md §13`（偏差表 P1-1~P1-6） |
| `tools/GameBridge/src/Contracts/RunSnapshot.cs`：契约记录类型 | `docs/bridge-state-api.md §6` |
| `tools/GameBridge/src/Native/NativeUi.cs`：托管节点→NativePtr→Hitbox 后代/最大可见后代的客户区中心 | `docs/p0-screen-machine.md §13.2 P1-4` |
| `tools/GameBridge/src/Actions/RunActions.cs`：pick-reward / skip-rewards / pick-card-reward（重读定位+重读验证） | `docs/bridge-state-api.md §7` |

实测链路：event → map → combat → combat_post → rewards（金+卡）→ 点金（gold 99→117）→ 点卡（card_reward，选 TREMBLE，deck 10→11）→ proceed → map。
修正两条勘察结论：netMode 运行时短名带 `GameService` 后缀；奖励**全领完后栈已空但屏幕仍 rewards**，proceed 取 `NRewardsScreen._proceedButton`。

**决策层分层（P1 收尾）**：`src/Actions/ObserveView.cs`（`/api/observe`：phase + 语义 option id，剥掉坐标/按钮）+
`src/Actions/DecisionActions.cs`（`/api/act {"id":...}`），`/api/run` 保留为执行层/调试视图。
契约见 `docs/bridge-state-api.md §8/§9`；决策代码不看 `screen`/坐标/`NXxx`，只看 `phase`+`options[].id`+`waiting`。
