# 卡牌属性修正表生成报告（CardCatalog）

- **游戏版本**: Slay the Spire 2 **v0.114.0**
- **来源程序集**: `D:\Steam\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64\sts2.dll`（只读，未修改任何游戏文件）
- **产物**: [`src/Reading/CardCatalog.cs`](../src/Reading/CardCatalog.cs)（726 条，按类型短名索引）
- **生成日期**: 2026-11-27

## 1. 收录规模

| 项 | 数量 |
|---|---|
| CardModel 子类总数（全部收录） | **726** |
| `MegaCrit.Sts2.Core.Models.Cards`（真实卡牌） | 718 |
| `MegaCrit.Sts2.Core.Models.Cards.Mocks`（测试用 mock） | 8（含 abstract 中间基类 `MockCardModel`） |
| 属性 override 声明总数（TargetType/Type/Rarity） | 23（真实卡 5 + mock 18） |
| 其中非常量 override | 7（真实卡 4 + mock 3） |
| `CanonicalKeywords` override（固有关键词非空） | 196（真实卡 193 + mock 3） |
| 无固有关键词（基类返回空数组） | 530 |
| 印刷费用为 -1 的卡（不可打出类） | 34 |

交叉校验：`docs/types-0.114.txt` 中 `MegaCrit.Sts2.Core.Models.Cards.*` 顶层类共 **718** 个，与目录逐名比对 **无缺失、无多余**。除 `Models.Cards` / `Models.Cards.Mocks` 外，全程序集（3898 个反编译文件）未发现其它命名空间的 CardModel 子类；唯一中间基类为 `MockCardModel`。

## 2. 生成方法

1. **整体反编译**: `.tools\ilspycmd.cmd`（ILSpy 11.2.0.10050）`sts2.dll -p -o docs\full-decomp`，得到 3898 个 .cs 文件。
2. **继承闭包扫描** (`docs/card-analysis/scan_cards.py`): 解析全部类声明与基类列表，从 `MegaCrit.Sts2.Core.Models.CardModel` 出发 BFS（按命名空间/using 解析基类名），得 726 个子类。
3. **成员提取** (`extract_cards.py`): 对每个子类提取
   - 构造函数 `: base(canonicalEnergyCost, CardType.X, CardRarity.X, TargetType.X[, shouldShowInCardLibrary])` 实参（719 个显式构造全部为字面量/枚举常量，**无异常实参**；7 个 mock 子类无显式构造，隐式调用 `MockCardModel()`）；
   - `override TargetType/CardType/CardRarity`（表达式体与块 getter 两种形式）；
   - `override IEnumerable<CardKeyword> CanonicalKeywords` 中的 `CardKeyword.*` 成员（全部为 `<>z__ReadOnlySingleElementList` / `<>z__ReadOnlyArray(new CardKeyword[N]{...})` 常量构造，**无一非常量**）。
4. **生效值合成** (`gen_catalog.py`): 沿继承链自基向派生应用 override（派生优先）；常量 override 直接覆盖构造值；非常量 override 按第 4 节策略取值并加行内注释警示。
5. **编译验证**: `tools/CardCatalogCheck/`（net10.0 控制台，`<Compile Include="..\GameBridge\src\Reading\CardCatalog.cs" Link=...>`）`dotnet build` **0 警告 0 错误**；运行自检输出 `CardCatalog entries: 726`，`Bash => TT=2 CT=1 Rarity=1 Cost=2 Keywords=[]` 与单卡反编译 `decomp/Bash.cs` 一致。

API 形状按 lead 要求保持不变：`internal sealed record CardInfo(int TargetType, int CardType, int Rarity, int[] Keywords, int CanonicalCost)`、`ByTypeName`（`StringComparer.Ordinal`）、`TryGet(string, out CardInfo)`；数据经静态构造函数填充。

## 3. 枚举数值映射

TargetType / CardType / CardKeyword 按任务给定映射；**CardRarity 从反编译 `MegaCrit.Sts2.Core.Entities.Cards.CardRarity.cs` 读得**（`docs/dc` 与 `docs/full-decomp` 一致）：

| 枚举 | 值 |
|---|---|
| TargetType | None=0, Self=1, AnyEnemy=2, AllEnemies=3, RandomEnemy=4, AnyPlayer=5, AnyAlly=6, AllAllies=7, TargetedNoCreature=8, Osty=9 |
| CardType | None=0, Attack=1, Skill=2, Power=3, Status=4, Curse=5, Quest=6 |
| CardRarity | None=0, Basic=1, Common=2, Uncommon=3, Rare=4, Ancient=5, Event=6, Token=7, Status=8, Curse=9, Quest=10 |
| CardKeyword | None=0, Exhaust=1, Ethereal=2, Innate=3, Unplayable=4, Retain=5, Sly=6, Eternal=7 |

固有关键词分布（196 张非空卡）：Exhaust 131、Unplayable 30、Ethereal 21、Retain 16、Innate 10、Sly 8、Eternal 7。`Keywords` 数组保持反编译中的声明顺序；运行时 `Keywords` getter 用 `HashSet.UnionWith(CanonicalKeywords)` 懒创建 `_keywords`，成员集合一致、顺序不保证。

## 4. override 清单与非常量警示

### 4.1 真实卡牌（Models.Cards，5 处声明 / 4 张卡）

| 卡 | 属性 | override 形式 | 常量? | 表中取值 |
|---|---|---|---|---|
| Malaise | TargetType | `=> TargetType.AnyEnemy` | ✅ | AnyEnemy=2（与构造值相同，override 冗余，无背衬偏差） |
| Shiv | TargetType | `HasFanOfKnives ? AllEnemies : AnyEnemy` | ⚠️ 条件 | AnyEnemy=2（默认分支） |
| SovereignBlade | TargetType | `HasSeekingEdge ? AllEnemies : AnyEnemy` | ⚠️ 条件 | AnyEnemy=2（默认分支） |
| MadScience | Type | `=> TinkerTimeType` | ⚠️ 运行时状态 | Attack=1（构造背衬值） |
| MadScience | TargetType | `TinkerTimeType != Attack ? Self : AnyEnemy` | ⚠️ 运行时状态 | AnyEnemy=2（构造背衬值） |

**非常量警示（外部读取程序必须特殊处理）：**

- **Shiv**: Owner 拥有 `FanOfKnivesPower` 时实际 TargetType 变为 **AllEnemies=3**；否则 AnyEnemy=2。背衬字段恒为 AnyEnemy。
- **SovereignBlade**: Owner 拥有 `SeekingEdgePower` 时实际 TargetType 变为 **AllEnemies=3**；否则 AnyEnemy=2。背衬字段恒为 AnyEnemy。
- **MadScience**: `Type`/`TargetType` 完全由存档属性 `TinkerTimeType`（背衬字段 `_tinkerTimeType`，`[SavedProperty]`）决定。初始 `CardType.None=0`，此时 TargetType 实际为 **Self=1**；被 TinkerTime 事件设为 Attack/Skill/Power 后 Type 跟随，TargetType 为 Attack→AnyEnemy=2、否则 Self=1。**表中值为构造函数背衬值（Attack/AnyEnemy），对该卡不可直接信任**——需额外读 `_tinkerTimeType` 字段判定。

### 4.2 Mock 卡牌（Models.Cards.Mocks，18 处声明 / 8 个类型）

测试专用（`IsMock => true`），正常对局不会出现，但为完整覆盖 CardModel 子类一并收录。构造链统一走 `MockCardModel() : base(1, Attack, Common, AnyEnemy)`。

| 类型 | Type | TargetType | Rarity | 备注 |
|---|---|---|---|---|
| MockCardModel (abstract) | Attack=1 | AnyEnemy=2 | ⚠️ `_mockRarity`（初始 Common=2） | 中间基类，不可实例化；Rarity 可被 `MockRarity()` 改写 |
| MockAttackCard | Attack=1 | ⚠️ `_targetingType`（初始 AnyEnemy=2） | Common=2⚠️ | TargetType 可被 `MockTargetingType()` 改写 |
| MockSkillCard | Skill=2 | ⚠️ `_targetType`（初始 **Self=1**） | Common=2⚠️ | TargetType 可被 `MockPower()` 改写；**初始值≠背衬 AnyEnemy** |
| MockPowerCard | Power=3 | Self=1 | Common=2⚠️ | |
| MockCurseCard | Curse=5 | None=0 | Curse=9 | 关键词 Unplayable+Ethereal |
| MockStatusCard | Status=4 | None=0 | Status=8 | 关键词 Ethereal |
| MockQuestCard | Quest=6 | None=0 | Quest=10 | 关键词 Unplayable |
| MockTurnEndInHandRecorderCard | Skill=2 | Self=1 | Common=2⚠️ | |

⚠️ = 继承自 `MockCardModel.Rarity => _mockRarity` 的非常量 override（字段初始 Common，可被测试代码改写）。

### 4.3 生效值与背衬值的静态偏差

对真实卡牌：**不存在**常量 override 导致的静态背衬偏差（Malaise 的 override 与构造值相同）；偏差仅来自上述条件/状态型 override。Mock 中静态偏差：MockSkillCard/MockPowerCard/MockTurnEndInHandRecorderCard 的 TargetType（Self≠背衬 AnyEnemy）、MockCurseCard/MockStatusCard/MockQuestCard 的 Type/TargetType/Rarity 全套——表中均已按生效值收录。

## 5. 兜底语义说明

- `TargetType/CardType/Rarity`：外部程序读 `<TargetType>k__BackingField` / `<Type>k__BackingField` / `<Rarity>k__BackingField` 后，用本表按运行时类型短名覆盖为生效值（非常量卡见第 4 节警示）。
- `Keywords`：运行时 `_keywords`（`HashSet<CardKeyword>`）为 null（懒创建未触发）时，用本表固有关键词兜底；非 null 时以运行时集合为准（含升级/外部效果增删）。
- `CanonicalCost`：构造函数传入的印刷费用（`CanonicalEnergyCost` 背衬值）；-1 表示不可打出类卡牌的显示约定。升级/临时费用修改不在此表范围。

## 6. 证据与可复现性

- 反编译输出: `docs/full-decomp/`（3898 文件）
- 分析脚本与中间数据: `docs/card-analysis/scan_cards.py`、`extract_cards.py`、`gen_catalog.py`、`cards-raw.json`、`cards-extracted.json`、`report-data.json`
- 编译验证项目: `tools/CardCatalogCheck/`（net10.0；`dotnet build` 前设 `DOTNET_CLI_HOME=D:\makemod\sthes2\.dotnet_home`、`NUGET_PACKAGES=D:\makemod\sthes2\.nuget\packages`）
- 关键反编译证据: `full-decomp/MegaCrit.Sts2.Core.Models.Cards/{Malaise,Shiv,SovereignBlade,MadScience}.cs`、`...Cards.Mocks/*.cs`、`docs/dc/MegaCrit.Sts2.Core.Models.CardModel.cs`（构造 L1187、`CanonicalKeywords` L579、`Keywords` 懒创建 L591-597）
