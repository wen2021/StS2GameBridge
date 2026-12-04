using System.Diagnostics;
using GameBridge.StateReading;
using Microsoft.Diagnostics.Runtime;

namespace GameBridge;

/// <summary>
/// ClrMD 只读战斗状态读取器（实现 <see cref="IStateReader"/>）。
/// 懒附加游戏进程（suspend:false，不注入/不写内存/不挂起），按 docs/state-map.md §9
/// 的静态根路径读战斗全量快照。缓存 runtime 与 ClrType/字段句柄；pid 变化或读失败时重附加。
/// 对游戏全程只读。
/// </summary>
public sealed partial class ClrmdStateReader : IStateReader, IPileReader, IRunStateReader, IMapReader, IDisposable
{
    private const string CombatManagerType = "MegaCrit.Sts2.Core.Combat.CombatManager";
    private const string LocalContextType = "MegaCrit.Sts2.Core.Context.LocalContext";
    private const string NGameType = "MegaCrit.Sts2.Core.Nodes.NGame";
    private const string RunManagerType = "MegaCrit.Sts2.Core.Runs.RunManager";
    private const string NModalContainerType = "MegaCrit.Sts2.Core.Nodes.CommonUi.NModalContainer";
    private const string DefaultGameDir = @"D:\Steam\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64";
    private const string SymbolCacheDir = @"D:\makemod\sthes2\.symbolcache";

    private readonly GameWindow _window;

    private DataTarget? _dataTarget;
    private ClrRuntime? _runtime;
    private ClrReadHelper? _helper;
    private ReadNativeMemory? _readNative;
    private int _attachedPid;
    private bool _disposed;

    public ClrmdStateReader(GameWindow window)
    {
        _window = window ?? throw new ArgumentNullException(nameof(window));
    }

    /// <summary>读一份战斗快照。内部处理附加/重附加与撕裂重读；失败返回 Ok=false。</summary>
    public CombatSnapshot Read() => ReadWithRetry(ReadCore, (error, attached) => Fail(error, attached));

    /// <summary>读一份全流程快照（/api/run）。附加/撕裂处理与 <see cref="Read"/> 相同。</summary>
    public RunSnapshot ReadRun() => ReadWithRetry(ReadRunCore, (error, attached) => RunSnapshot.Failure(error, attached));

    /// <summary>同一附加下的统一重试策略：撕裂→重读一次；硬失败→重附加一次。</summary>
    private T ReadWithRetry<T>(Func<T> core, Func<string, bool, T> fail)
    {
        if (_disposed)
            return fail("reader disposed", false);

        try
        {
            EnsureAttached();
        }
        catch (Exception ex)
        {
            return fail($"attach failed: {ex.Message}", false);
        }

        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                _window.UpdateClientRect();
                return core();
            }
            catch (TornReadException)
            {
                // 撕裂：同一附加下重读一次。
                continue;
            }
            catch (Exception ex)
            {
                // 硬失败（对象失效/附加断开）：丢弃附加并重附加一次。
                DisposeAttach();
                if (attempt == 0)
                {
                    try
                    {
                        EnsureAttached();
                    }
                    catch (Exception ex2)
                    {
                        return fail($"reattach failed: {ex2.Message}", false);
                    }
                    continue;
                }
                return fail($"read failed: {ex.Message}", _helper is not null);
            }
        }

        return fail("torn read persisted after retry", true);
    }

    private static CombatSnapshot Fail(string error, bool attached) => new()
    {
        Ok = false,
        Error = error,
        Attached = attached,
        InCombat = false,
    };

    // ---- 附加管理 -----------------------------------------------------------

    private void EnsureAttached()
    {
        int pid = _window.ProcessId;
        if (pid == 0)
        {
            _window.Refresh();
            pid = _window.ProcessId;
        }
        if (pid == 0)
            throw new InvalidOperationException("game window/process not found");

        if (_dataTarget is not null && _helper is not null && _attachedPid == pid)
            return; // 复用已有附加（读失败会触发重附加）

        DisposeAttach();

        _dataTarget = DataTarget.AttachToProcess(pid, suspend: false, new DataTargetOptions
        {
            SymbolCachePath = SymbolCacheDir, // 符号/DAC 缓存放工作区，绝不写游戏目录
        });
        if (_dataTarget.ClrVersions.Length == 0)
            throw new InvalidOperationException("no CLR found in target process");

        ClrInfo ci = _dataTarget.ClrVersions[0];
        ClrRuntime rt;
        try
        {
            rt = ci.CreateRuntime(); // 自动 DAC（游戏自带 mscordaccore.dll）
        }
        catch
        {
            string dac = Path.Combine(GetGameDir(pid), "mscordaccore.dll");
            rt = ci.CreateRuntime(dac); // 显式 DAC 回退（只读使用）
        }
        _runtime = rt;

        ClrAppDomain domain = rt.AppDomains.Length > 0
            ? rt.AppDomains[0]
            : throw new InvalidOperationException("target has no AppDomain");
        ClrModule? sts2 = null;
        foreach (ClrModule m in domain.Modules)
        {
            if (m.Name?.EndsWith("sts2.dll", StringComparison.OrdinalIgnoreCase) == true)
            {
                sts2 = m;
                break;
            }
        }

        _helper = new ClrReadHelper(rt, sts2);
        _readNative = (address, buffer) => _dataTarget!.DataReader.Read(address, buffer) == buffer.Length;
        _attachedPid = pid;
    }

    private static string GetGameDir(int pid)
    {
        try
        {
            using Process p = Process.GetProcessById(pid);
            string? file = p.MainModule?.FileName;
            if (!string.IsNullOrEmpty(file))
                return Path.GetDirectoryName(file) ?? DefaultGameDir;
        }
        catch
        {
            // 进程可能刚好退出或拒绝访问 MainModule，回退到已知目录。
        }
        return DefaultGameDir;
    }

    private void DisposeAttach()
    {
        _helper = null;
        _readNative = null;
        _attachedPid = 0;
        try { _runtime?.Dispose(); } catch { }
        try { _dataTarget?.Dispose(); } catch { }
        _runtime = null;
        _dataTarget = null;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        DisposeAttach();
    }

    /// <summary>诊断：dump 本地玩家手牌每张卡的 _dynamicVars 字典原始 key 与 base/preview 值。</summary>
    public string DiagnoseHand()
    {
        EnsureAttached();
        ClrReadHelper h = _helper!;
        var sb = new System.Text.StringBuilder();
        ulong cm = h.ReadStaticObj(CombatManagerType, "<Instance>k__BackingField").Address;
        ulong ts = h.ReadAddr(cm, "_turnState");
        ulong cs = h.ReadAddr(ts, "<State>k__BackingField");
        foreach (ulong c in h.ReadListAddrs(h.ReadAddr(cs, "_allies")))
        {
            ulong p = h.ReadAddr(c, "<Player>k__BackingField");
            if (p == 0)
                continue;
            ulong pcs = h.ReadAddr(p, "<PlayerCombatState>k__BackingField");
            var firstCards = h.ReadListAddrs(h.ReadAddr(h.ReadAddr(pcs, "<Hand>k__BackingField"), "_cards"));
            if (firstCards.Count > 0)
                sb.AppendLine("kwstruct: " + h.DumpHashSetStructure(h.ReadAddr(firstCards[0], "_keywords")));
            foreach (string pileName in new[] { "Hand", "DrawPile", "DiscardPile" })
            {
                ulong pile = h.ReadAddr(pcs, $"<{pileName}>k__BackingField");
                sb.AppendLine($"== {pileName} ==");
                foreach (ulong card in h.ReadListAddrs(h.ReadAddr(pile, "_cards")))
                {
                    string id = ReadModelEntry(card);
                    string typeShort = ShortTypeName(h.TypeOf(card));
                    ulong kw = h.ReadAddr(card, "_keywords");
                    string kwDump = kw == 0 ? "<null>" : string.Join(",", h.ReadHashSetIntValues(kw));
                    int kwCount = kw == 0 ? -1 : h.ReadInt(kw, "_count");
                    sb.AppendLine($"card {id} ({typeShort}) _keywords=0x{kw:x} _count={kwCount} values=[{kwDump}]");
                    ulong dv = h.ReadAddr(card, "_dynamicVars");
                    if (dv == 0)
                        continue;
                    ulong vars = h.ReadAddr(dv, "_vars");
                    foreach ((string key, ulong val) in h.DumpDict(vars))
                    {
                        decimal b = h.ReadDecimal(val, "_baseValue");
                        decimal pv = h.ReadDecimal(val, "_previewValue");
                        sb.AppendLine($"    [\"{key}\"] base={b} preview={pv}");
                    }
                }
            }
            break;
        }
        return sb.ToString();
    }

    /// <summary>诊断：dump 敌人 Creature 地址 → NCreature.NativePtr 映射，验证坐标接线。</summary>
    public string DiagnoseNodes()
    {
        EnsureAttached();
        ClrReadHelper h = _helper!;
        var sb = new System.Text.StringBuilder();
        Dictionary<ulong, CreatureNodeRef> map = BuildCreatureNodeMap();
        sb.AppendLine($"creatureNodes mapped: {map.Count}");
        ulong cm = h.ReadStaticObj(CombatManagerType, "<Instance>k__BackingField").Address;
        ulong cs = h.ReadAddr(h.ReadAddr(cm, "_turnState"), "<State>k__BackingField");
        foreach (ulong e in h.ReadListAddrs(h.ReadAddr(cs, "_enemies")))
        {
            string id = ReadModelEntry(h.ReadAddr(e, "<Monster>k__BackingField"));
            bool mapped = map.TryGetValue(e, out CreatureNodeRef nodeRef);
            (ScreenPoint? pt, string? src, string? err) = mapped
                ? ReadCreatureAnchor(nodeRef)
                : (null, null, "creature_node_missing");
            sb.AppendLine($"enemy {id} creature=0x{e:x} node=0x{(mapped ? nodeRef.Managed : 0):x} "
                          + $"native=0x{(mapped ? nodeRef.Native : 0):x} source={src ?? "-"} "
                          + $"screen={(pt is { } p ? $"{p.X},{p.Y}" : "-")} error={err ?? "-"}");
            if (mapped && nodeRef.Managed != 0)
            {
                ulong visuals = h.ReadAddr(nodeRef.Managed, "<Visuals>k__BackingField");
                ulong visualsNative = visuals != 0 ? NativeUi.NativePtr(h, visuals) : 0;
                ulong bounds = visuals != 0 ? h.ReadAddr(visuals, "<Bounds>k__BackingField") : 0;
                ulong boundsNative = bounds != 0 ? NativeUi.NativePtr(h, bounds) : 0;
                ulong center = visuals != 0 ? h.ReadAddr(visuals, "<VfxSpawnPosition>k__BackingField") : 0;
                ulong centerNative = center != 0 ? NativeUi.NativePtr(h, center) : 0;
                ulong bodyManaged = visuals != 0 ? h.ReadAddr(visuals, "_body") : 0;
                ulong bodyNative = bodyManaged != 0 ? NativeUi.NativePtr(h, bodyManaged) : 0;
                sb.AppendLine($"  visuals=0x{visuals:x}/0x{visualsNative:x} bounds=0x{bounds:x}/0x{boundsNative:x} "
                              + $"centerpos=0x{center:x}/0x{centerNative:x} body=0x{bodyNative:x}");

                // 各候选锚点分别给出客户区坐标：bounds 只作旁证，点击用 centerpos→hitbox→origin。
                // frame 优先取 CanvasItem 缓存 global_transform（渲染真值），同时打印 parent 链结果供对比。
                if (_readNative is not null && nodeRef.Native != 0 && ReadCreatureFrame(nodeRef.Native) is { } frame)
                {
                    string chainText = NativePositions.TryGlobalTransform(nodeRef.Native, _readNative,
                        out float chainX, out float chainY, out _, out _)
                        ? $"{Math.Round(chainX)},{Math.Round(chainY)}"
                        : "-";
                    sb.AppendLine($"  frame={(frame.Cached ? "cached" : "chain")} "
                                  + $"global={Math.Round(frame.Ox)},{Math.Round(frame.Oy)} chain={chainText} "
                                  + $"basis={frame.Xx:0.###},{frame.Xy:0.###},{frame.Yx:0.###},{frame.Yy:0.###}");

                    var parts = new List<string>();
                    foreach (string candidate in new[] { "centerpos", "hitbox", "bounds", "origin" })
                    {
                        (ScreenPoint? candidatePoint, bool resolved) = ReadAnchorPoint(nodeRef, candidate, visuals,
                            visualsNative, bodyNative, frame);
                        parts.Add($"{candidate}={(candidatePoint is { } q ? $"{q.X},{q.Y}" : resolved ? "outside" : "unresolved")}");
                    }
                    sb.AppendLine("  candidates: " + string.Join("  ", parts));
                }
            }
        }
        GameWindow.Rect rect = _window.ClientRect;
        sb.AppendLine($"clientRect={rect.Width}x{rect.Height}");
        return sb.ToString();
    }

    // ---- 快照主流程（state-map §9）------------------------------------------

    private CombatSnapshot ReadCore()
    {
        ClrReadHelper h = _helper!;

        ulong cm = h.ReadStaticObj(CombatManagerType, "<Instance>k__BackingField").Address;
        if (cm == 0)
            return NotInCombat();
        ulong ts = h.ReadAddr(cm, "_turnState");
        if (ts == 0)
            return NotInCombat();
        if (!h.ReadBool(ts, "<IsInProgress>k__BackingField"))
            return NotInCombat();
        ulong cs = h.ReadAddr(ts, "<State>k__BackingField");
        if (cs == 0)
            return NotInCombat();

        int round = h.ReadInt(cs, "<RoundNumber>k__BackingField");
        int side = h.ReadInt(cs, "<CurrentSide>k__BackingField");

        // 本地玩家：LocalContext.NetId 匹配 _allies 中 Player.NetId。
        ResolveLocalPlayer(h, cs, out ulong meCreature, out ulong playerAddr);

        int energy = 0, maxEnergy = 0, phase = 0;
        int pHp = 0, pMaxHp = 0, pBlock = 0;
        var playerPowers = new List<PowerSnapshot>();
        var hand = new List<CardSnapshot>();
        PileSnapshot piles = new();

        if (playerAddr != 0)
        {
            maxEnergy = h.ReadInt(playerAddr, "<MaxEnergy>k__BackingField");
            pHp = h.ReadInt(meCreature, "_currentHp");
            pMaxHp = h.ReadInt(meCreature, "_maxHp");
            pBlock = h.ReadInt(meCreature, "_block");
            playerPowers = ReadPowers(meCreature);

            ulong pcs = h.ReadAddr(playerAddr, "<PlayerCombatState>k__BackingField");
            if (pcs != 0)
            {
                energy = h.ReadInt(pcs, "_energy");
                phase = h.ReadInt(pcs, "_phase");

                ulong handPile = h.ReadAddr(pcs, "<Hand>k__BackingField");
                List<ulong> cards = h.ReadListAddrs(h.ReadAddr(handPile, "_cards"));
                // 费用全局 hook 的 listener 列表每份快照只建一次（顺序与游戏 IterateHookListeners 一致）。
                List<CostListener> costHooks = ReadCostListeners(cs);
                for (int i = 0; i < cards.Count; i++)
                    hand.Add(ReadCard(cards[i], i, energy, phase, meCreature, costHooks));

                piles = new PileSnapshot
                {
                    Draw = h.ReadListCount(h.ReadAddr(h.ReadAddr(pcs, "<DrawPile>k__BackingField"), "_cards")),
                    Discard = h.ReadListCount(h.ReadAddr(h.ReadAddr(pcs, "<DiscardPile>k__BackingField"), "_cards")),
                    Exhaust = h.ReadListCount(h.ReadAddr(h.ReadAddr(pcs, "<ExhaustPile>k__BackingField"), "_cards")),
                };
            }
        }

        // 敌人 + 坐标（UI 链 → NativePtr → NativePositions）。
        Dictionary<ulong, CreatureNodeRef> nodeMap = BuildCreatureNodeMap();
        var enemies = new List<EnemySnapshot>();
        List<ulong> enemyAddrs = h.ReadListAddrs(h.ReadAddr(cs, "_enemies"));
        for (int i = 0; i < enemyAddrs.Count; i++)
            enemies.Add(ReadEnemy(enemyAddrs[i], i, nodeMap));

        // 队友（多人局）：_allies 排除本地 Creature 与宠物（<Player>==null）。
        List<ulong> allyCreatures = h.ReadListAddrs(h.ReadAddr(cs, "_allies"));
        List<AllySnapshot> allies = ReadAllies(allyCreatures, meCreature);

        PlayerSnapshot? player = playerAddr != 0
            ? new PlayerSnapshot
            {
                Hp = pHp,
                MaxHp = pMaxHp,
                Block = pBlock,
                Energy = energy,
                MaxEnergy = maxEnergy,
                Powers = playerPowers,
            }
            : null;

        // 多人回合就绪：本地玩家点过"结束回合"后，phase 仍是 Play，要等所有玩家都 ready
        // 才统一进入 AutoPostPlay。这期间不能再出牌，否则会反复点无效操作。
        List<ulong> readyPlayers = h.ReadHashSetRefValues(h.ReadAddr(ts, "<PlayersReadyToEndTurn>k__BackingField"));
        bool localEndTurnReady = playerAddr != 0 && readyPlayers.Contains(playerAddr);
        int playerCount = allyCreatures.Count;
        (bool targetingKnown, bool targeting) = ReadTargetingState();

        return new CombatSnapshot
        {
            Ok = true,
            Attached = true,
            InCombat = true,
            Turn = round,
            PlayerTurn = side == 1,
            Phase = phase,
            LocalEndTurnReady = localEndTurnReady,
            PlayersReadyToEndTurn = readyPlayers.Count,
            PlayerCount = playerCount,
            Player = player,
            Allies = allies,
            Hand = hand,
            Enemies = enemies,
            Piles = piles,
            Targeting = targeting,
            TargetingKnown = targetingKnown,
        };
    }

    private static CombatSnapshot NotInCombat() => new()
    {
        Ok = true,
        Attached = true,
        InCombat = false,
    };

    /// <summary>本地玩家解析：LocalContext.NetId 匹配 _allies 中 Player.NetId；否则取第一个 ally。</summary>
    private void ResolveLocalPlayer(ClrReadHelper h, ulong combatState, out ulong meCreature, out ulong playerAddr)
    {
        ulong? myNetId = h.ReadStaticNullableULong(LocalContextType, "<NetId>k__BackingField");
        List<ulong> allies = h.ReadListAddrs(h.ReadAddr(combatState, "_allies"));
        meCreature = 0;
        playerAddr = 0;
        foreach (ulong c in allies)
        {
            ulong p = h.ReadAddr(c, "<Player>k__BackingField");
            if (p == 0)
                continue;
            if (meCreature == 0)
            {
                meCreature = c;
                playerAddr = p;
            }
            if (myNetId.HasValue && h.ReadULong(p, "<NetId>k__BackingField") == myNetId.Value)
            {
                meCreature = c;
                playerAddr = p;
                return;
            }
        }
    }

    // ---- 牌堆内容（按需：/api/piles）-----------------------------------------

    public PileContentsSnapshot ReadPiles() => ReadWithRetry(ReadPilesCore,
        (error, _) => new PileContentsSnapshot { Ok = false, Error = error });

    private PileContentsSnapshot ReadPilesCore()
    {
        ClrReadHelper h = _helper!;
        ulong cm = h.ReadStaticObj(CombatManagerType, "<Instance>k__BackingField").Address;
        if (cm == 0)
            return new PileContentsSnapshot { Ok = false, Error = "not in combat: CombatManager missing" };
        ulong ts = h.ReadAddr(cm, "_turnState");
        if (ts == 0 || !h.ReadBool(ts, "<IsInProgress>k__BackingField"))
            return new PileContentsSnapshot { Ok = false, Error = "not in combat: turn not in progress" };
        ulong cs = h.ReadAddr(ts, "<State>k__BackingField");
        if (cs == 0)
            return new PileContentsSnapshot { Ok = false, Error = "not in combat: turn state missing" };

        ResolveLocalPlayer(h, cs, out _, out ulong playerAddr);
        ulong pcs = playerAddr == 0 ? 0 : h.ReadAddr(playerAddr, "<PlayerCombatState>k__BackingField");
        if (pcs == 0)
            return new PileContentsSnapshot { Ok = false, Error = "local player combat state missing" };

        return new PileContentsSnapshot
        {
            Ok = true,
            Draw = ReadPileCards(h, pcs, "DrawPile"),
            Discard = ReadPileCards(h, pcs, "DiscardPile"),
            Exhaust = ReadPileCards(h, pcs, "ExhaustPile"),
        };
    }

    private List<CardRefSnapshot> ReadPileCards(ClrReadHelper h, ulong pcs, string pileName)
    {
        var list = new List<CardRefSnapshot>();
        ulong pile = h.ReadAddr(pcs, $"<{pileName}>k__BackingField");
        if (pile == 0)
            return list;
        foreach (ulong card in h.ReadListAddrs(h.ReadAddr(pile, "_cards")))
        {
            string typeShort = ShortTypeName(h.TypeOf(card));
            bool catalogHit = CardCatalog.TryGet(typeShort, out CardInfo cat);
            ulong ec = h.ReadAddr(card, "_energyCost");
            int cost = ec != 0 ? h.ReadInt(ec, "<Canonical>k__BackingField") : catalogHit ? cat.CanonicalCost : 0;
            int ct = h.ReadInt(card, "<Type>k__BackingField");
            if (catalogHit)
                ct = cat.CardType;
            list.Add(new CardRefSnapshot
            {
                Id = ReadModelEntry(card),
                Upgraded = h.ReadInt(card, "_currentUpgradeLevel") > 0,
                Cost = cost,
                Type = MapCardType(ct),
            });
        }
        return list;
    }

    // ---- 卡牌 ---------------------------------------------------------------

    private CardSnapshot ReadCard(ulong cardAddr, int slot, int energy, int phase, ulong myCreature,
        List<CostListener> costHooks)
    {
        ClrReadHelper h = _helper!;
        string id = ReadModelEntry(cardAddr);
        string typeShort = ShortTypeName(h.TypeOf(cardAddr));
        bool catalogHit = CardCatalog.TryGet(typeShort, out CardInfo cat);

        // 费用：_energyCost 懒创建，可能 null。
        // 与 CardEnergyCost.GetWithModifiers(All) 同序：_base → _localModifiers → 全局 hook → max(0, ·)。
        ulong ec = h.ReadAddr(cardAddr, "_energyCost");
        int cost;
        int baseCost = 0;
        int localCost = 0;
        bool costsX = false;
        bool ecRead = ec != 0;
        if (ecRead)
        {
            cost = h.ReadInt(ec, "<Canonical>k__BackingField");
            baseCost = h.ReadInt(ec, "_base");
            costsX = h.ReadBool(ec, "<CostsX>k__BackingField");
            if (!costsX && baseCost >= 0)
            {
                localCost = baseCost;
                foreach (ulong m in h.ReadListAddrs(h.ReadAddr(ec, "_localModifiers")))
                {
                    int amount = h.ReadInt(m, "<Amount>k__BackingField");
                    int mtype = h.ReadInt(m, "<Type>k__BackingField");
                    bool reduceOnly = h.ReadBool(m, "<IsReduceOnly>k__BackingField");
                    localCost = mtype switch
                    {
                        1 => reduceOnly ? Math.Min(localCost, amount) : amount,          // Absolute
                        2 => reduceOnly ? Math.Min(localCost, localCost + amount) : localCost + amount,  // Relative
                        _ => localCost,
                    };
                }
            }
        }
        else
        {
            cost = catalogHit ? cat.CanonicalCost : 0;
        }

        // 伤害/格挡：_dynamicVars._vars["Damage"/"Block"] 的 decimal。
        int damage = 0, damageBase = 0, block = 0;
        ulong dv = h.ReadAddr(cardAddr, "_dynamicVars");
        if (dv != 0)
        {
            ulong vars = h.ReadAddr(dv, "_vars");
            ulong dmgVar = h.FindDictValueAddr(vars, "Damage");
            if (dmgVar == 0)
                dmgVar = h.FindDictValueAddr(vars, "CalculatedDamage");
            if (dmgVar != 0)
            {
                damageBase = (int)h.ReadDecimal(dmgVar, "_baseValue");
                damage = (int)h.ReadDecimal(dmgVar, "_previewValue");
            }
            ulong blkVar = h.FindDictValueAddr(vars, "Block");
            if (blkVar == 0)
                blkVar = h.FindDictValueAddr(vars, "CalculatedBlock");
            if (blkVar != 0)
                block = (int)h.ReadDecimal(blkVar, "_previewValue");
        }

        bool upgraded = h.ReadInt(cardAddr, "_currentUpgradeLevel") > 0;
        List<string> keywords = ReadKeywords(cardAddr, catalogHit ? cat.Keywords : null);

        // TargetType/Type：优先背衬字段，目录命中则覆盖；3 张条件卡运行时判定。
        int tt = h.ReadInt(cardAddr, "<TargetType>k__BackingField");
        int ct = h.ReadInt(cardAddr, "<Type>k__BackingField");
        if (catalogHit)
        {
            tt = cat.TargetType;
            ct = cat.CardType;
        }
        switch (typeShort)
        {
            case "Shiv":
            {
                ulong ownerCreature = OwnerCreature(cardAddr, myCreature);
                tt = HasPowerEntry(ownerCreature, "FAN_OF_KNIVES", "FanOfKnivesPower") ? 3 : 2;
                break;
            }
            case "SovereignBlade":
            {
                ulong ownerCreature = OwnerCreature(cardAddr, myCreature);
                tt = HasPowerEntry(ownerCreature, "SEEKING_EDGE", "SeekingEdgePower") ? 3 : 2;
                break;
            }
            case "MadScience":
            {
                int tinker = h.ReadInt(cardAddr, "_tinkerTimeType"); // CardType 枚举
                ct = tinker;
                tt = tinker == 1 ? 2 : 1; // Attack→AnyEnemy，否则 Self
                break;
            }
        }

        // 费用（全局 hook）：Corruption/Free*/Tangled/BrilliantScarf/VoidForm 等运行时修正。
        // 读不到必需状态时 CostVerified=false，Playable 一律 false（fail-closed，见第 8 条）。
        bool costVerified = true;
        int currentCost;
        if (costsX)
        {
            currentCost = energy; // X 卡 GetAmountToSpend = 当前能量
        }
        else if (ecRead && baseCost < 0)
        {
            currentCost = baseCost; // 负基础费原样返回（§4.3）
        }
        else if (!ecRead)
        {
            currentCost = cost;
            costVerified = false;
        }
        else
        {
            ulong ownerPlayer = h.ReadAddr(cardAddr, "_owner");
            ulong ownerCreature = ownerPlayer != 0
                ? h.ReadAddr(ownerPlayer, "<Creature>k__BackingField")
                : 0;
            ulong affliction = h.ReadAddr(cardAddr, "<Affliction>k__BackingField");
            bool entangled = affliction != 0 && ShortTypeName(h.TypeOf(affliction)) == "Entangled";
            // ChoLimbs/Coda 的减费依赖 MelodyCmd 本回合历史（桥读不到）→ 只对这两张牌 fail-closed。
            if (typeShort is "ChoLimbs" or "Coda" && localCost > 0)
                costVerified = false;
            else
                costVerified = ApplyCostHooks(costHooks,
                    new CardCostContext(ownerPlayer, ownerCreature, ct,
                        keywords.Contains("ethereal"), entangled),
                    localCost, out localCost);
            currentCost = Math.Max(0, localCost);
        }

        string? playableReason = null;
        if (keywords.Contains("unplayable"))
            playableReason = "unplayable_keyword";
        else if (!costVerified)
            playableReason = "cost_unverified";
        else if (currentCost > energy)
            playableReason = "not_enough_energy";
        else if (phase != 3)
            playableReason = "turn_phase";

        bool playable = playableReason is null;

        string? transforms = null;
        ulong tAddr = h.ReadAddr(cardAddr, "_transformIntoAfterPlay");
        if (tAddr != 0)
            transforms = ReadModelEntry(tAddr);

        return new CardSnapshot
        {
            Slot = slot,
            Uid = cardAddr,
            Id = id,
            Name = id, // 本地化表后续再做
            Cost = cost,
            CurrentCost = currentCost,
            CostsX = costsX,
            Target = MapTarget(tt),
            Type = MapCardType(ct),
            Damage = damage,
            DamageBase = damageBase,
            Block = block,
            Upgraded = upgraded,
            Keywords = keywords,
            CostVerified = costVerified,
            Playable = playable,
            PlayableReason = playableReason,
            TransformsInto = transforms,
        };
    }

    private ulong OwnerCreature(ulong cardAddr, ulong fallback)
    {
        ClrReadHelper h = _helper!;
        ulong owner = h.ReadAddr(cardAddr, "_owner");
        if (owner != 0)
        {
            ulong creature = h.ReadAddr(owner, "<Creature>k__BackingField");
            if (creature != 0)
                return creature;
        }
        return fallback;
    }

    private List<string> ReadKeywords(ulong cardAddr, int[]? catalogKeywords)
    {
        ClrReadHelper h = _helper!;
        var set = new HashSet<int>();
        ulong kw = h.ReadAddr(cardAddr, "_keywords");
        if (kw != 0)
        {
            foreach (int v in h.ReadHashSetIntValues(kw))
                set.Add(v);
            foreach (int v in h.ReadHashSetIntValues(h.ReadAddr(cardAddr, "_keywordsAddedFromOutside")))
                set.Add(v);
            foreach (int v in h.ReadHashSetIntValues(h.ReadAddr(cardAddr, "_keywordsRemovedFromOutside")))
                set.Remove(v);
        }
        else if (catalogKeywords is not null)
        {
            foreach (int v in catalogKeywords)
                set.Add(v);
        }

        var result = new List<string>();
        foreach (int v in set.OrderBy(x => x))
            if (KeywordNames.TryGetValue(v, out string? name))
                result.Add(name);
        return result;
    }

    private bool HasPowerEntry(ulong creatureAddr, string entrySubstr, string typeNameSubstr)
    {
        if (creatureAddr == 0)
            return false;
        ClrReadHelper h = _helper!;
        foreach (ulong p in h.ReadListAddrs(h.ReadAddr(creatureAddr, "_powers")))
        {
            string entry = ReadModelEntry(p);
            if (entry.Contains(entrySubstr, StringComparison.Ordinal))
                return true;
            string tn = h.TypeOf(p)?.Name ?? "";
            if (tn.Contains(typeNameSubstr, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    // ---- 敌人 / 意图 --------------------------------------------------------

    private EnemySnapshot ReadEnemy(ulong creatureAddr, int slot, Dictionary<ulong, CreatureNodeRef> nodeMap)
    {
        ClrReadHelper h = _helper!;
        int hp = h.ReadInt(creatureAddr, "_currentHp");
        int maxHp = h.ReadInt(creatureAddr, "_maxHp");
        int block = h.ReadInt(creatureAddr, "_block");
        ulong monster = h.ReadAddr(creatureAddr, "<Monster>k__BackingField");
        string id = monster != 0 ? ReadModelEntry(monster) : "";
        uint? combatId = h.ReadNullableUInt(creatureAddr, "<CombatId>k__BackingField");
        List<PowerSnapshot> powers = ReadPowers(creatureAddr);
        IntentSnapshot? intent = monster != 0 ? ReadIntent(monster) : null;

        ScreenPoint? screen = null;
        string? screenSource = null;
        string? positionError = null;
        bool nodeMapped = nodeMap.TryGetValue(creatureAddr, out CreatureNodeRef nodeRef);
        if (nodeMapped)
        {
            (screen, screenSource, positionError) = ReadCreatureAnchor(nodeRef);
            // 新链路全失败时退回旧的 child[0]/CenterPos/Hitbox 算法（老屏型仍可用）。
            if (screen is null && nodeRef.Native != 0 && _readNative is not null
                && NativePositions.TryGetCenter(nodeRef.Native, _readNative) is { } legacy)
            {
                screen = ToClientVirtual(legacy.X, legacy.Y, out _);
                if (screen is not null)
                {
                    screenSource = "native";
                    positionError = null;
                }
            }
        }
        else
        {
            positionError = "creature_node_missing";
        }

        return new EnemySnapshot
        {
            Slot = slot,
            Uid = creatureAddr,
            Id = id,
            Name = id,
            Hp = hp,
            MaxHp = maxHp,
            Block = block,
            Alive = hp > 0,
            Intent = intent,
            Powers = powers,
            Screen = screen,
            ScreenSource = screenSource,
            NodeMapped = nodeMapped,
            PositionError = positionError,
            CombatId = combatId,
        };
    }

    private IntentSnapshot? ReadIntent(ulong monsterAddr)
    {
        ClrReadHelper h = _helper!;
        ulong nextMove = h.ReadAddr(monsterAddr, "<NextMove>k__BackingField");
        if (nextMove == 0)
            return null;
        ulong intentsAddr = h.ReadAddr(nextMove, "<Intents>k__BackingField");
        List<ulong> intents = h.ReadObjectArrayAddrs(intentsAddr);
        if (intents.Count == 0)
            return null;

        // 复合意图优先取攻击类，否则取第一个。
        ulong chosen = 0;
        foreach (ulong a in intents)
        {
            string sn = ShortTypeName(h.TypeOf(a));
            if (sn is "SingleAttackIntent" or "MultiAttackIntent" or "DeathBlowIntent")
            {
                chosen = a;
                break;
            }
        }
        if (chosen == 0)
            chosen = intents[0];

        string typeShort = ShortTypeName(h.TypeOf(chosen));
        string type = MapIntentType(typeShort);
        int? value = null, hits = null;
        if (type is "attack" or "multi-attack" or "death")
        {
            value = ReadAttackDamage(chosen);
            if (typeShort == "MultiAttackIntent")
            {
                int repeat = h.ReadInt(chosen, "_repeat");
                hits = repeat > 0 ? repeat : null; // 动态次数（_repeatCalc）读不到 → null，不猜 1
            }
            else
            {
                hits = 1;
            }
        }

        return new IntentSnapshot { Type = type, Value = value, Hits = hits };
    }

    /// <summary>攻击基础伤害：DamageCalc 委托 → _target 闭包对象里的 int 字段 damage；读不到返回 null。</summary>
    private int? ReadAttackDamage(ulong intentAddr)
    {
        ClrReadHelper h = _helper!;
        ulong calc = h.ReadAddr(intentAddr, "<DamageCalc>k__BackingField");
        if (calc == 0)
            return null;
        ulong closure = h.ReadAddr(calc, "_target");
        if (closure == 0)
            return null;
        ClrInstanceField? damageField = h.Field(h.TypeOf(closure), "damage");
        if (damageField is not null && damageField.IsPrimitive)
            return damageField.Read<int>(closure, interior: false);
        return null; // 动态委托闭包无 damage 字段 → 未知（保留意图类型）
    }

    private List<PowerSnapshot> ReadPowers(ulong creatureAddr)
    {
        ClrReadHelper h = _helper!;
        var list = new List<PowerSnapshot>();
        foreach (ulong p in h.ReadListAddrs(h.ReadAddr(creatureAddr, "_powers")))
        {
            list.Add(new PowerSnapshot
            {
                Id = ReadModelEntry(p),
                Amount = h.ReadInt(p, "_amount"),
            });
        }
        return list;
    }

    /// <summary>
    /// 多人局队友：_allies 是「玩家 + 宠物」，只保留 &lt;Player&gt; != null 且不是本地 Creature 的项。
    /// 死亡队友仍返回（Alive=false），与 enemies 行为一致；单人局返回空列表。
    /// </summary>
    private List<AllySnapshot> ReadAllies(List<ulong> allyCreatures, ulong meCreature)
    {
        ClrReadHelper h = _helper!;
        var list = new List<AllySnapshot>();
        foreach (ulong c in allyCreatures)
        {
            if (c == meCreature)
                continue; // 本地玩家在 Player，不重复
            ulong p = h.ReadAddr(c, "<Player>k__BackingField");
            if (p == 0)
                continue; // 宠物/召唤物不是队友
            int hp = h.ReadInt(c, "_currentHp");
            list.Add(new AllySnapshot
            {
                NetId = h.ReadULong(p, "<NetId>k__BackingField"),
                CombatId = h.ReadNullableUInt(c, "<CombatId>k__BackingField"),
                Character = ReadModelEntry(h.ReadAddr(p, "<Character>k__BackingField")),
                Hp = hp,
                MaxHp = h.ReadInt(c, "_maxHp"),
                Block = h.ReadInt(c, "_block"),
                Alive = hp > 0,
                Powers = ReadPowers(c),
            });
        }
        return list;
    }

    // ---- 敌人节点坐标（UI 链 §6.1）------------------------------------------

    /// <summary>托管 NCreature 地址 + 原生指针（锚点解析两者都要）。</summary>
    private readonly record struct CreatureNodeRef(ulong Managed, ulong Native);

    /// <summary>沿 NGame→NRun→NCombatRoom._creatureNodes 建 Creature地址→节点映射（托管 + 原生）。</summary>
    private Dictionary<ulong, CreatureNodeRef> BuildCreatureNodeMap()
    {
        var map = new Dictionary<ulong, CreatureNodeRef>();
        ClrReadHelper h = _helper!;
        ulong ngame = h.ReadStaticObj(NGameType, "<Instance>k__BackingField").Address;
        if (ngame == 0)
            return map;
        ulong rootContainer = h.ReadAddr(ngame, "<RootSceneContainer>k__BackingField");
        if (rootContainer == 0)
            return map;
        ulong nrun = h.ReadAddr(rootContainer, "_currentScene");
        if (nrun == 0)
            return map;
        ulong roomContainer = h.ReadAddr(nrun, "_roomContainer");
        if (roomContainer == 0)
            return map;
        ulong room = h.ReadAddr(roomContainer, "_currentScene");
        if (room == 0)
            return map;

        string roomType = h.TypeOf(room)?.Name ?? "";
        if (roomType.Contains("NEventRoom", StringComparison.Ordinal))
        {
            // 事件内嵌战斗：走 EmbeddedCombatRoom。
            room = h.ReadAddr(room, "<EmbeddedCombatRoom>k__BackingField");
            if (room == 0)
                return map;
            roomType = h.TypeOf(room)?.Name ?? "";
        }
        if (!roomType.Contains("NCombatRoom", StringComparison.Ordinal))
            return map;

        foreach (ulong node in h.ReadListAddrs(h.ReadAddr(room, "_creatureNodes")))
        {
            ulong entity = h.ReadAddr(node, "<Entity>k__BackingField");
            if (entity == 0)
                continue;
            ClrInstanceField? npField = h.Field(h.TypeOf(node), "NativePtr");
            // NativePtr 是 internal nint（x64 下 8 字节），按 ulong 读原始指针值。
            ulong nativePtr = npField is null ? 0 : npField.Read<ulong>(node, interior: false);
            map[entity] = new CreatureNodeRef(node, nativePtr);
        }
        return map;
    }

    /// <summary>点击锚点候选（按优先级）。</summary>
    private static readonly string[] ClickAnchorSources = { "centerpos", "hitbox", "origin" };

    /// <summary>NCreature 局部坐标 → 屏幕虚拟坐标的仿射变换（Cached=来自 CanvasItem global_transform）。</summary>
    private readonly record struct CreatureFrame(float Xx, float Xy, float Yx, float Yy, float Ox, float Oy,
        bool Cached)
    {
        public (float X, float Y) Apply(float x, float y)
            => (Ox + Xx * x + Yx * y, Oy + Xy * x + Yy * y);
    }

    /// <summary>
    /// NCreature → 屏幕的变换。优先读 CanvasItem 缓存 global_transform：这是渲染真正用的值，
    /// 含祖先 Control 的 pivot/缩放与相机缩放/偏移（多怪时 `_enemyContainer` 会整体缩放，忽略 pivot 会偏上百像素）。
    /// 缓存读不到才退回 parent 链累加（历史算法，不处理 pivot）。
    /// </summary>
    private CreatureFrame? ReadCreatureFrame(ulong native)
    {
        if (_readNative is null)
            return null;
        if (NativePositions.TryReadCachedGlobal(native, _readNative,
                out float xx, out float xy, out float yx, out float yy, out float ox, out float oy))
            return new CreatureFrame(xx, xy, yx, yy, ox, oy, true);
        if (NativePositions.TryGlobalTransform(native, _readNative,
                out float gx, out float gy, out float sx, out float sy))
            return new CreatureFrame(sx, 0f, 0f, sy, gx, gy, false);
        return null;
    }

    /// <summary>
    /// 敌人锚点（虚拟 1920×1080）。优先用托管字段，不依赖 child[0]/节点名：
    ///   &lt;VfxSpawnPosition&gt;（%CenterPos，身体/VFX 中心）→ 子树 Hitbox 中心 → NCreature 原点。
    /// %Bounds 是**布局包围盒**（NCombatRoom 按它的 Size 排敌人），中心与身体中心可差上百像素，
    /// 不参与点击坐标，只在 DiagnoseNodes 里作为候选输出。
    /// 返回 (客户区坐标, 来源, 失败原因)；来源 = centerpos|hitbox|origin。
    /// </summary>
    private (ScreenPoint? Screen, string? Source, string? Error) ReadCreatureAnchor(CreatureNodeRef nodeRef)
    {
        if (_readNative is null || _helper is null)
            return (null, null, "native_reader_missing");
        if (nodeRef.Native == 0)
            return (null, null, "creature_node_native_missing");
        if (ReadCreatureFrame(nodeRef.Native) is not { } frame)
            return (null, null, "creature_global_unreadable");

        ReadCreatureVisuals(nodeRef.Managed, out ulong visualsManaged, out ulong visuals, out ulong body);

        bool outside = false;
        foreach (string source in ClickAnchorSources)
        {
            (ScreenPoint? point, bool resolved) = ReadAnchorPoint(nodeRef, source, visualsManaged, visuals, body,
                frame);
            if (point is not null)
                return (point, source, null);
            // 锚点算得出坐标但落在客户区外：整只怪在屏幕外，换来源也没用。
            if (resolved)
                outside = true;
        }
        return outside ? (null, null, "position_outside_client") : (null, null, "no_anchor");
    }

    /// <summary>NCreature.&lt;Visuals&gt; 及 NCreatureVisuals._body 的原生指针（混合链按 Node2D 组合）。</summary>
    private void ReadCreatureVisuals(ulong nodeManaged, out ulong visualsManaged, out ulong visualsNative,
        out ulong bodyNative)
    {
        visualsManaged = 0;
        visualsNative = 0;
        bodyNative = 0;
        if (nodeManaged == 0 || _helper is null)
            return;
        ClrReadHelper h = _helper;
        visualsManaged = h.ReadAddr(nodeManaged, "<Visuals>k__BackingField");
        if (visualsManaged == 0)
            return;
        visualsNative = NativeUi.NativePtr(h, visualsManaged);
        ulong bodyManaged = h.ReadAddr(visualsManaged, "_body");
        bodyNative = bodyManaged != 0 ? NativeUi.NativePtr(h, bodyManaged) : 0;
    }

    /// <summary>
    /// 单个锚点候选。Resolved=true 表示算出了坐标（Point=null 表示落在客户区外）；
    /// Resolved=false 表示该来源读不到（字段/层级/矩形缺失）。
    /// source: centerpos | hitbox | bounds | origin。
    /// </summary>
    private (ScreenPoint? Point, bool Resolved) ReadAnchorPoint(CreatureNodeRef nodeRef, string source,
        ulong visualsManaged, ulong visuals, ulong body, CreatureFrame frame)
    {
        ClrReadHelper h = _helper!;
        switch (source)
        {
            case "centerpos":
            {
                ulong managed = visualsManaged != 0
                    ? h.ReadAddr(visualsManaged, "<VfxSpawnPosition>k__BackingField")
                    : 0;
                ulong node = managed != 0 ? NativeUi.NativePtr(h, managed) : 0;
                if (node == 0
                    || !NativePositions.TryComposeTo(node, nodeRef.Native, visuals, body, nodeIs2D: true,
                        _readNative!, out float vx, out float vy, out _, out _))
                    return (null, false);
                (float px, float py) = frame.Apply(vx, vy);
                return (ToClientVirtual(px, py, out bool inside), inside);
            }
            case "hitbox":
            case "bounds":
            {
                ulong node;
                if (source == "bounds")
                {
                    ulong managed = visualsManaged != 0
                        ? h.ReadAddr(visualsManaged, "<Bounds>k__BackingField")
                        : 0;
                    node = managed != 0 ? NativeUi.NativePtr(h, managed) : 0;
                }
                else
                {
                    node = NativePositions.FindDescendantByName(nodeRef.Native, "Hitbox", _readNative!, 4);
                }
                if (node == 0
                    || !NativePositions.TryComposeTo(node, nodeRef.Native, visuals, body, nodeIs2D: false,
                        _readNative!, out float lx, out float ly, out float lsx, out float lsy)
                    || !NativePositions.ReadRect(node + NativePositions.OfControlRect, _readNative!,
                        out _, out _, out float w, out float hh)
                    || w <= 0 || hh <= 0 || w > 4000 || hh > 4000)
                    return (null, false);
                (float px, float py) = frame.Apply(lx + lsx * w * 0.5f, ly + lsy * hh * 0.5f);
                return (ToClientVirtual(px, py, out bool inside), inside);
            }
            default: // origin
            {
                (float px, float py) = frame.Apply(0f, 0f);
                return (ToClientVirtual(px, py, out bool inside), inside);
            }
        }
    }

    /// <summary>虚拟 1920×1080 → 客户区像素；越界返回 null 并带 inside=false。</summary>
    private ScreenPoint? ToClientVirtual(float vx, float vy, out bool insideClient)
    {
        insideClient = false;
        GameWindow.Rect rect = _window.ClientRect;
        if (rect.IsEmpty)
            return null;
        int x = (int)Math.Round(vx * rect.Width / 1920.0);
        int y = (int)Math.Round(vy * rect.Height / 1080.0);
        if (x < 0 || y < 0 || x >= rect.Width || y >= rect.Height)
            return null;
        insideClient = true;
        return new ScreenPoint { X = x, Y = y };
    }

    // ---- 小工具 -------------------------------------------------------------

    private string ReadModelEntry(ulong modelAddr)
    {
        if (modelAddr == 0)
            return "";
        ClrReadHelper h = _helper!;
        ulong idAddr = h.ReadAddr(modelAddr, "<Id>k__BackingField");
        if (idAddr == 0)
            return "";
        return h.ReadStr(idAddr, "<Entry>k__BackingField") ?? "";
    }

    private static string ShortTypeName(ClrType? t)
    {
        string? n = t?.Name;
        if (string.IsNullOrEmpty(n))
            return "";
        int plus = n.LastIndexOf('+');
        if (plus >= 0)
            n = n[(plus + 1)..];
        int dot = n.LastIndexOf('.');
        if (dot >= 0)
            n = n[(dot + 1)..];
        return n;
    }

    private static string MapTarget(int targetType) => targetType switch
    {
        1 => "self",
        2 => "enemy",
        3 => "all",
        5 or 6 => "ally",
        7 => "all",
        9 => "ally",
        _ => "none", // None=0, RandomEnemy=4(自动), TargetedNoCreature=8
    };

    private static string MapCardType(int cardType) => cardType switch
    {
        1 => "attack",
        2 => "skill",
        3 => "power",
        4 => "status",
        5 => "curse",
        6 => "quest",
        _ => "",
    };

    private static string MapIntentType(string shortName) => shortName switch
    {
        "SingleAttackIntent" => "attack",
        "MultiAttackIntent" => "multi-attack",
        "DefendIntent" => "defend",
        "BuffIntent" => "buff",
        "DebuffIntent" => "debuff",
        "CardDebuffIntent" => "debuff",
        "DeathBlowIntent" => "death",
        "EscapeIntent" => "escape",
        "HealIntent" => "heal",
        "SleepIntent" => "sleep",
        "StatusIntent" => "status",
        "StunIntent" => "stun",
        "SummonIntent" => "summon",
        _ => "unknown", // HiddenIntent / UnknownIntent / 其它
    };

    private static readonly Dictionary<int, string> KeywordNames = new()
    {
        [1] = "exhaust",
        [2] = "ethereal",
        [3] = "innate",
        [4] = "unplayable",
        [5] = "retain",
        [6] = "sly",
        [7] = "eternal",
    };
}
