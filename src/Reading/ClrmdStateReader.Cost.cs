using GameBridge.StateReading;

namespace GameBridge;

/// <summary>
/// 手牌运行时费用（agent-fix-requests 第 8 条）：按游戏 Hook.ModifyEnergyCostInCombat 的
/// 两轮遍历（全部 non-late → 全部 late）重放全局费用修正，并给出"费用是否可信"的判据。
///
/// 反编译依据（sts2 v0.114.0）：
/// - CardEnergyCost.GetWithModifiers(All)：_base → _localModifiers → Hook.ModifyEnergyCostInCombat → max(0, ·)；
/// - Hook.ModifyEnergyCostInCombat：originalCost &lt; 0 原样返回；listener 顺序 =
///   ICombatState.IterateHookListeners：每个 creature（先 _allies 后 _enemies）的 _powers，
///   玩家的 _relics（跳过 melted），然后是药水/orbs/所有牌堆卡/Modifiers/RunModels；
/// - 全部 override 中只有 12 个真实实现（其余是测试 mock），逐条在 <see cref="ApplyCostHooks"/> 重放。
/// 需要但读不到的运行时状态（owner / Cards 阈值 / VoidForm 计数）一律置 CostVerified=false（fail-closed）。
/// </summary>
public sealed partial class ClrmdStateReader
{
    private const int CostCardTypeAttack = 1;
    private const int CostCardTypeSkill = 2;
    private const int CostCardTypePower = 3;

    /// <summary>会改能量费用的模型（12 个已逆出实现；名字取类型短名）。</summary>
    private static bool IsCostListener(string type) => type is
        "BrilliantScarf" or "SpikedGauntlets" or "BorrowedTimePower" or "CorruptionPower"
        or "CuriousPower" or "EnsemblePower" or "FreeAttackPower" or "FreeSkillPower"
        or "FreePowerPower" or "TangledPower" or "VeilpiercerPower" or "VoidFormPower";

    /// <summary>late 轮次才执行的实现（其余在 non-late 轮）。</summary>
    private static bool IsLateCostListener(string type) => type is
        "BrilliantScarf" or "CorruptionPower" or "EnsemblePower" or "FreeAttackPower"
        or "FreeSkillPower" or "FreePowerPower" or "VeilpiercerPower" or "VoidFormPower";

    /// <summary>一个会改费用的 listener；Amount 只对 power 有意义（PowerModel._amount）。</summary>
    private readonly record struct CostListener(string Type, ulong Addr, int Amount);

    /// <summary>规则判定所需的卡牌上下文（地址来自托管堆；0=读不到）。</summary>
    private readonly record struct CardCostContext(ulong OwnerPlayer, ulong OwnerCreature, int Type,
        bool Ethereal, bool Entangled);

    /// <summary>
    /// 按 ICombatState.IterateHookListeners 的顺序收集会改费用的 listener。
    /// 只保留已实现规则的 12 个类型；顺序敏感（先全部 non-late，再全部 late）。
    /// </summary>
    private List<CostListener> ReadCostListeners(ulong combatState)
    {
        ClrReadHelper h = _helper!;
        var listeners = new List<CostListener>();
        List<ulong> allies = h.ReadListAddrs(h.ReadAddr(combatState, "_allies"));
        List<ulong> enemies = h.ReadListAddrs(h.ReadAddr(combatState, "_enemies"));
        foreach (List<ulong> side in new[] { allies, enemies })
        {
            foreach (ulong creature in side)
            {
                foreach (ulong power in h.ReadListAddrs(h.ReadAddr(creature, "_powers")))
                {
                    string type = ShortTypeName(h.TypeOf(power));
                    if (IsCostListener(type))
                        listeners.Add(new CostListener(type, power, h.ReadInt(power, "_amount")));
                }

                ulong player = h.ReadAddr(creature, "<Player>k__BackingField");
                if (player == 0)
                    continue;
                foreach (ulong relic in h.ReadListAddrs(h.ReadAddr(player, "_relics")))
                {
                    string type = ShortTypeName(h.TypeOf(relic));
                    if (IsCostListener(type) && !h.ReadBool(relic, "_isMelted"))
                        listeners.Add(new CostListener(type, relic, 0));
                }
            }
        }
        return listeners;
    }

    /// <summary>
    /// 重放 Hook.ModifyEnergyCostInCombat。返回 false = 有规则依赖读不到的运行时状态，
    /// 费用不可信（调用方必须按 fail-closed 处理）。
    /// </summary>
    private bool ApplyCostHooks(List<CostListener> listeners, in CardCostContext card, int cost, out int modified)
    {
        ClrReadHelper h = _helper!;
        modified = cost;
        bool verified = card.OwnerPlayer != 0 && card.OwnerCreature != 0;

        for (int pass = 0; pass < 2; pass++)
        {
            foreach (CostListener l in listeners)
            {
                if ((pass == 1) != IsLateCostListener(l.Type))
                    continue;

                switch (l.Type)
                {
                    // ---- non-late：加费/减费 ----
                    case "SpikedGauntlets":
                        if (!TryPowerOwner(h, l.Addr, out ulong gauntletOwner))
                        {
                            verified = false;
                            break;
                        }
                        if (card.OwnerCreature != 0 && gauntletOwner == card.OwnerCreature
                            && card.Type == CostCardTypePower)
                            modified += 1;
                        break;

                    case "BorrowedTimePower":
                        if (!TryPowerOwner(h, l.Addr, out ulong borrowedOwner))
                        {
                            verified = false;
                            break;
                        }
                        if (card.OwnerCreature != 0 && borrowedOwner == card.OwnerCreature)
                            modified += l.Amount;
                        break;

                    case "CuriousPower":
                        if (!TryPowerOwner(h, l.Addr, out ulong curiousOwner))
                        {
                            verified = false;
                            break;
                        }
                        // 只对 cost>0 的 Power 牌生效，减到 0 为止。
                        if (card.OwnerCreature != 0 && curiousOwner == card.OwnerCreature
                            && card.Type == CostCardTypePower && modified > 0)
                            modified = Math.Max(0, modified - l.Amount);
                        break;

                    case "TangledPower":
                        // 只对带 Entangled affliction 的本地玩家的牌加费（无 pile 限制）。
                        if (!card.Entangled)
                            break;
                        if (!TryPowerOwnerPlayer(h, l.Addr, out ulong tangledOwner))
                        {
                            verified = false;
                            break;
                        }
                        if (card.OwnerPlayer != 0 && tangledOwner == card.OwnerPlayer)
                            modified += l.Amount;
                        break;

                    // ---- late：置 0 ----
                    case "BrilliantScarf":
                    {
                        if (!TryRelicOwner(h, l.Addr, out ulong scarfOwner)
                            || !TryReadCardsThreshold(l.Addr, out int threshold))
                        {
                            verified = false;
                            break;
                        }
                        if (card.OwnerPlayer != 0 && scarfOwner == card.OwnerPlayer
                            && h.ReadInt(l.Addr, "_cardsPlayedThisTurn") == threshold - 1)
                            modified = 0;
                        break;
                    }

                    case "CorruptionPower":
                        if (!TryPowerOwner(h, l.Addr, out ulong corruptionOwner))
                        {
                            verified = false;
                            break;
                        }
                        if (card.OwnerCreature != 0 && corruptionOwner == card.OwnerCreature
                            && card.Type == CostCardTypeSkill)
                            modified = 0;
                        break;

                    case "EnsemblePower":
                        // 非 same-owner 且 pile ∈ Hand/Play → 0（手牌满足 pile 条件）。
                        if (!TryPowerOwner(h, l.Addr, out ulong ensembleOwner))
                        {
                            verified = false;
                            break;
                        }
                        if (card.OwnerCreature != 0 && ensembleOwner != card.OwnerCreature)
                            modified = 0;
                        break;

                    case "FreeAttackPower":
                    case "FreeSkillPower":
                    case "FreePowerPower":
                        if (!TryPowerOwner(h, l.Addr, out ulong freeOwner))
                        {
                            verified = false;
                            break;
                        }
                        if (card.OwnerCreature != 0 && freeOwner == card.OwnerCreature
                            && card.Type == FreeCostCardType(l.Type))
                            modified = 0;
                        break;

                    case "VeilpiercerPower":
                        if (!TryPowerOwner(h, l.Addr, out ulong veilOwner))
                        {
                            verified = false;
                            break;
                        }
                        if (card.OwnerCreature != 0 && veilOwner == card.OwnerCreature && card.Ethereal)
                            modified = 0;
                        break;

                    case "VoidFormPower":
                    {
                        if (!TryPowerOwner(h, l.Addr, out ulong voidOwner))
                        {
                            verified = false;
                            break;
                        }
                        if (card.OwnerCreature == 0 || voidOwner != card.OwnerCreature)
                            break;
                        // Data.cardsPlayedThisTurn >= Amount 时本回合已用尽，不再免费。
                        if (!TryReadVoidFormPlayed(l.Addr, out int played))
                        {
                            verified = false;
                            break;
                        }
                        if (played < l.Amount)
                            modified = 0;
                        break;
                    }
                }
            }
        }
        return verified;
    }

    private static int FreeCostCardType(string listenerType) => listenerType switch
    {
        "FreeAttackPower" => CostCardTypeAttack,
        "FreeSkillPower" => CostCardTypeSkill,
        _ => CostCardTypePower,
    };

    private bool TryPowerOwner(ClrReadHelper h, ulong power, out ulong owner)
    {
        owner = h.ReadAddr(power, "_owner"); // PowerModel._owner 是 Creature
        return owner != 0;
    }

    private bool TryPowerOwnerPlayer(ClrReadHelper h, ulong power, out ulong ownerPlayer)
    {
        ownerPlayer = 0;
        ulong creature = h.ReadAddr(power, "_owner");
        if (creature == 0)
            return false;
        ownerPlayer = h.ReadAddr(creature, "<Player>k__BackingField");
        return ownerPlayer != 0;
    }

    private bool TryRelicOwner(ClrReadHelper h, ulong relic, out ulong ownerPlayer)
    {
        ownerPlayer = h.ReadAddr(relic, "_owner"); // RelicModel._owner 是 Player
        return ownerPlayer != 0;
    }

    /// <summary>BrilliantScarf 的 DynamicVars["Cards"].BaseValue（打出多少张后本回合免费）。</summary>
    private bool TryReadCardsThreshold(ulong relic, out int threshold)
    {
        threshold = 0;
        ClrReadHelper h = _helper!;
        ulong dv = h.ReadAddr(relic, "_dynamicVars");
        ulong vars = dv != 0 ? h.ReadAddr(dv, "_vars") : 0;
        ulong cards = vars != 0 ? h.FindDictValueAddr(vars, "Cards") : 0;
        if (cards == 0)
            return false;
        threshold = (int)h.ReadDecimal(cards, "_baseValue");
        return true;
    }

    /// <summary>VoidFormPower.Data.cardsPlayedThisTurn（_internalData 里的私有内部状态）。</summary>
    private bool TryReadVoidFormPlayed(ulong power, out int played)
    {
        played = 0;
        ClrReadHelper h = _helper!;
        ulong data = h.ReadAddr(power, "_internalData");
        if (data == 0)
            return false;
        played = h.ReadInt(data, "cardsPlayedThisTurn");
        return true;
    }

    /// <summary>瞄准态：NGame→RootSceneContainer→_currentScene(NRun)→GlobalUi→TargetManager._targetMode。</summary>
    private (bool Known, bool Targeting) ReadTargetingState()
    {
        ClrReadHelper h = _helper!;
        ulong ngame = h.ReadStaticObj(NGameType, "<Instance>k__BackingField").Address;
        ulong root = ngame != 0 ? h.ReadAddr(ngame, "<RootSceneContainer>k__BackingField") : 0;
        ulong nrun = root != 0 ? h.ReadAddr(root, "_currentScene") : 0;
        ulong gui = nrun != 0 ? h.ReadAddr(nrun, "<GlobalUi>k__BackingField") : 0;
        bool known = TryReadTargeting(gui, out bool targeting);
        return (known, targeting);
    }
}
