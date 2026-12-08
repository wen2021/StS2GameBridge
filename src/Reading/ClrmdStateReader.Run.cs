using GameBridge.StateReading;
using Microsoft.Diagnostics.Runtime;

namespace GameBridge;

/// <summary>
/// 全流程读取（GET /api/run）：重放 ActiveScreenContext.GetCurrentScreen 决策树（纯托管字段链），
/// 挂 run 元信息与各屏负载。判别树见 docs/p0-screen-machine.md §9；字段路径见 docs/p0-room-graphs.md。
/// 复用 <see cref="ClrmdStateReader"/> 的只读附加/撕裂重读；全程零写入。
/// </summary>
public sealed partial class ClrmdStateReader
{
    private RunSnapshot ReadRunCore()
    {
        ClrReadHelper h = _helper!;

        ulong rm = h.ReadStaticObj(RunManagerType, "<Instance>k__BackingField").Address;
        ulong ngame = h.ReadStaticObj(NGameType, "<Instance>k__BackingField").Address;

        ulong root = 0;
        string rootType = "";
        if (ngame != 0)
        {
            ulong sceneContainer = h.ReadAddr(ngame, "<RootSceneContainer>k__BackingField");
            if (sceneContainer != 0)
            {
                root = h.ReadAddr(sceneContainer, "_currentScene");
                rootType = ShortTypeName(h.TypeOf(root));
            }
        }

        ulong state = rm != 0 ? h.ReadAddr(rm, "<State>k__BackingField") : 0;

        // D1 teardown：清理中，或 RunState 已置 null 但根还挂在 NRun（CleanUp→LoadMainMenu 窗口）。
        if (rm != 0 && h.ReadBool(rm, "<IsCleaningUp>k__BackingField"))
            return Basic("teardown", rootType, null);
        if (state == 0 && rootType == "NRun")
            return Basic("teardown", rootType, null);

        // D2/D3 根场景分支
        if (rootType == "NLogoAnimation")
            return Basic("logo", rootType, null);
        if (rootType == "NMainMenu")
            return ReadMenuScreen(root);

        // D4 局内
        if (rootType == "NRun" && state != 0)
            return ReadInRun(root, rm, state);

        return Basic("boot", rootType, null);
    }

    private static RunSnapshot Basic(string screen, string rootType, string? detail) => new()
    {
        Ok = true,
        Attached = true,
        Screen = screen,
        ScreenDetail = detail,
        RootType = rootType,
    };

    // ---- 主菜单（实现在 ClrmdStateReader.Menu.cs）---------------------------

    // ---- 局内 ---------------------------------------------------------------

    private RunSnapshot ReadInRun(ulong run, ulong rm, ulong state)
    {
        ClrReadHelper h = _helper!;

        ulong gui = h.ReadAddr(run, "<GlobalUi>k__BackingField");
        ulong overlayStack = gui != 0 ? h.ReadAddr(gui, "<Overlays>k__BackingField") : 0;
        List<ulong> overlays = overlayStack != 0
            ? h.ReadListAddrs(h.ReadAddr(overlayStack, "_overlays"))
            : new List<ulong>();

        // 栈顶（跳过已失效对象：T6 窗口内 _items 可能短暂含 freed 对象）
        ulong overlayTop = 0;
        for (int i = overlays.Count - 1; i >= 0; i--)
        {
            if (overlays[i] != 0 && h.TypeOf(overlays[i]) is not null)
            {
                overlayTop = overlays[i];
                break;
            }
        }

        ulong capstoneContainer = gui != 0 ? h.ReadAddr(gui, "<CapstoneContainer>k__BackingField") : 0;
        ulong capstone = capstoneContainer != 0
            ? h.ReadAddr(capstoneContainer, "<CurrentCapstoneScreen>k__BackingField")
            : 0;
        ulong mapScreen = gui != 0 ? h.ReadAddr(gui, "<MapScreen>k__BackingField") : 0;
        ulong modalContainer = h.ReadStaticObj(NModalContainerType, "<Instance>k__BackingField").Address;
        ulong modal = modalContainer != 0 ? h.ReadAddr(modalContainer, "<OpenModal>k__BackingField") : 0;

        ulong cm = h.ReadStaticObj(CombatManagerType, "<Instance>k__BackingField").Address;
        ulong turnState = cm != 0 ? h.ReadAddr(cm, "_turnState") : 0;
        bool combatInProgress = turnState != 0 && h.ReadBool(turnState, "<IsInProgress>k__BackingField");

        List<ulong> rooms = h.ReadListAddrs(h.ReadAddr(state, "_currentRooms"));
        ulong roomModel = rooms.Count > 0 ? rooms[^1] : 0;
        ulong roomContainer = h.ReadAddr(run, "_roomContainer");
        ulong roomNode = roomContainer != 0 ? h.ReadAddr(roomContainer, "_currentScene") : 0;

        // D5..D9 判别（按官方优先级短路）
        string screen;
        string? detail = null;
        bool rewardsComplete = false;
        ulong rewardsScreen = 0;

        if (modal != 0)
        {
            screen = "modal";
            detail = ShortTypeName(h.TypeOf(modal));
        }
        else if (capstone != 0)
        {
            (screen, detail) = MapCapstone(capstone);
        }
        else if (mapScreen != 0 && h.ReadBool(mapScreen, "<IsOpen>k__BackingField"))
        {
            screen = "map";
            detail = h.ReadBool(mapScreen, "<IsTraveling>k__BackingField") ? "traveling" : null;
        }
        else if (overlayTop != 0)
        {
            (screen, detail) = MapOverlay(overlayTop, out rewardsComplete);
            if (screen == "rewards")
                rewardsScreen = overlayTop;
        }
        else
        {
            (screen, detail) = MapRoomNode(roomNode, roomModel, combatInProgress);
        }

        List<ulong> players = h.ReadListAddrs(h.ReadAddr(state, "_players"));
        bool allDead = players.Count > 0;
        foreach (ulong p in players)
        {
            ulong creature = h.ReadAddr(p, "<Creature>k__BackingField");
            if (creature == 0 || h.ReadInt(creature, "_currentHp") > 0)
            {
                allDead = false;
                break;
            }
        }

        string modelType = ShortTypeName(h.TypeOf(roomModel));
        bool transition = h.ReadBool(rm, "<IsChangingRooms>k__BackingField");

        // 战斗态交叉校验（单向异常检测）：CombatManager 说在打，但当前没有战斗场景
        // （NCombatRoom / 事件内嵌战斗布局）→ 说明场景尚未切换或读到了过渡窗口。
        // 反向（NCombatRoom 且已结束）= combat_post，属正常态，不算 mismatch。
        bool nodeCombat = ShortTypeName(h.TypeOf(roomNode)).Contains("NCombatRoom", StringComparison.Ordinal);
        bool combatUi = nodeCombat || screen == "event_combat";

        var flags = new RunFlags
        {
            Transition = transition,
            RoomMismatch = rooms.Count == 0 || !RoomTypesMatch(modelType, ShortTypeName(h.TypeOf(roomNode))),
            CombatMismatch = !transition && combatInProgress && !combatUi,
            RewardsComplete = rewardsComplete,
            MapTraveling = mapScreen != 0 && h.ReadBool(mapScreen, "<IsTraveling>k__BackingField"),
            CombatPaused = cm != 0 && h.ReadBool(cm, "<IsPaused>k__BackingField"),
            RunPaused = h.ReadBool(rm, "_isPaused"),
            GameOverModel = allDead,
        };

        var snapshot = new RunSnapshot
        {
            Ok = true,
            Attached = true,
            Screen = screen,
            ScreenDetail = detail,
            RootType = "NRun",
            Flags = flags,
            Run = ReadRunMeta(rm, state, players),
            Player = ReadLocalPlayer(state, players),
            Room = ReadRoomInfo(roomModel, roomNode),
            Rewards = ReadRewards(rm, state, rewardsScreen),
            End = ReadEndInfo(rm),
        };

        snapshot = snapshot with { PotionSlots = ReadPotionUi(gui), Targeting = ReadTargeting(gui) };

        if (screen is "card_reward")
            snapshot = snapshot with { CardReward = ReadCardReward(overlayTop) };

        if (screen is "card_select")
            snapshot = snapshot with { CardSelect = ReadCardSelectPayload(overlayTop) };

        if (screen is "relic_select")
            snapshot = snapshot with { RelicSelect = ReadRelicSelectPayload(overlayTop) };

        if (screen is "game_over")
            snapshot = snapshot with { GameOver = ReadGameOverPayload(overlayTop) };

        if (screen is "rewards")
        {
            // ProceedButton 在 NRewardsScreen 上，与奖励栈是否已空无关（全部领完也要点它退出）。
            ulong proceedButton = h.ReadAddr(overlayTop, "_proceedButton");
            snapshot = snapshot with { Ui = new ScreenUi { Proceed = TryNativeCenter(proceedButton) } };
        }

        if (screen is "pause" && capstone != 0)
            snapshot = snapshot with { Pause = ReadPausePayload(capstone) };

        if (screen is "modal" && modal != 0)
            snapshot = snapshot with { Modal = ReadModalPayload(modal) };

        if (screen is "combat" or "combat_post" or "event_combat")
            snapshot = snapshot with { Combat = ReadCore() };

        // 战斗内手牌选择模式（NPlayerHand.Mode.SimpleSelect/UpgradeSelect）没有 overlay，
        // 之前会被当成普通 combat：上层于是反复 play:，点击只会选中/取消手牌。
        // 这里把它单独成屏，出牌选项由 select:* 取代。
        if (screen is "combat" or "event_combat")
        {
            HandSelectPayload? handSelect = ReadHandSelectPayload(roomNode, snapshot.Combat);
            if (handSelect is not null)
                snapshot = snapshot with { Screen = "hand_select", ScreenDetail = handSelect.Mode, HandSelect = handSelect };
        }

        if (screen is "map" && mapScreen != 0)
            snapshot = snapshot with { Map = ReadMapPayload(mapScreen, state) };

        // P3 四屏负载：只在对应屏读取（休息处含一次堆枚举，别放进无关屏）。
        if (screen is "event" or "event_combat")
            snapshot = snapshot with { Event = ReadEventPayload(roomNode, snapshot.Player?.Gold ?? 0) };

        if (screen is "shop")
            snapshot = snapshot with { Shop = ReadShopPayload(roomNode, snapshot.Player?.Gold ?? 0) };

        if (screen is "rest")
            snapshot = snapshot with { Rest = ReadRestPayload(rm, roomNode, state) };

        if (screen is "treasure")
            snapshot = snapshot with { Treasure = ReadTreasurePayload(rm, roomNode, state) };

        return snapshot;
    }

    /// <summary>capstone 分支（D6）：暂停/设置/图鉴/反馈/看牌堆/牌组等。</summary>
    private (string Screen, string? Detail) MapCapstone(ulong capstone)
    {
        ClrReadHelper h = _helper!;
        string type = ShortTypeName(h.TypeOf(capstone));
        switch (type)
        {
            case "NCapstoneSubmenuStack":
            {
                int t = h.ReadInt(capstone, "<Type>k__BackingField");
                string screen = t switch
                {
                    4 => "pause",
                    1 => "settings",
                    2 => "compendium",
                    3 => "feedback",
                    _ => "capstone",
                };
                return (screen, $"NCapstoneSubmenuStack(type={t})");
            }
            case "NCardPileScreen":
            {
                ulong pile = h.ReadAddr(capstone, "<Pile>k__BackingField");
                int pileType = pile != 0 ? h.ReadInt(pile, "<Type>k__BackingField") : -1;
                return ("card_pile", $"NCardPileScreen(pile={pileType})");
            }
            case "NDeckViewScreen":
                return ("deck_view", type);
            case "NSimpleCardsViewScreen":
                return ("simple_cards_view", type);
            case "NMultiplayerPlayerExpandedState":
                return ("remote_player", type);
            case "NSettingsScreen":
                return ("settings", type);
            default:
                return ("capstone", type);
        }
    }

    /// <summary>overlay 分支（D8）：按栈顶运行时类型名映射。</summary>
    private (string Screen, string? Detail) MapOverlay(ulong overlay, out bool rewardsComplete)
    {
        rewardsComplete = false;
        string type = ShortTypeName(_helper!.TypeOf(overlay));
        switch (type)
        {
            case "NGameOverScreen":
                return ("game_over", type);
            case "NRewardsScreen":
                // IsComplete：奖励全部处理完，只剩 proceed（按钮文字变 Continue/Proceed）。
                rewardsComplete = _helper!.ReadBool(overlay, "<IsComplete>k__BackingField");
                return ("rewards", type);
            case "NCardRewardSelectionScreen":
                return ("card_reward", type);
            case "NChooseARelicSelection":
                return ("relic_select", type);
            case "NCardGridSelectionScreen":
            case "NDeckUpgradeSelectScreen":
            case "NDeckTransformSelectScreen":
            case "NDeckEnchantSelectScreen":
            case "NDeckCardSelectScreen":
            case "NCombatPileCardSelectScreen":
            case "NSimpleCardSelectScreen":
            case "NChooseACardSelectionScreen":
            case "NChooseABundleSelectionScreen":
                return ("card_select", type);
            case "NCrystalSphereScreen":
                return ("event.crystal_sphere", type);
            case "NByrdEvolutionVfx":
                return ("vfx.byrd_evolution", type);
            default:
                return ("overlay_other", type);
        }
    }

    /// <summary>房间分支（D9）：房间节点运行时类型 → 屏幕。</summary>
    private (string Screen, string? Detail) MapRoomNode(ulong roomNode, ulong roomModel, bool combatInProgress)
    {
        ClrReadHelper h = _helper!;
        string nodeType = ShortTypeName(h.TypeOf(roomNode));

        if (roomNode == 0)
            return ("unknown", "room node null");

        switch (nodeType)
        {
            case "NEventRoom":
            {
                ulong eventContainer = h.ReadAddr(roomNode, "_eventContainer");
                ulong layout = eventContainer != 0 ? h.ReadAddr(eventContainer, "_currentScene") : 0;
                string layoutType = ShortTypeName(h.TypeOf(layout));
                if (layoutType.Contains("NCombatEventLayout", StringComparison.Ordinal)
                    && layout != 0
                    && h.ReadBool(layout, "<HasCombatStarted>k__BackingField"))
                {
                    return ("event_combat", layoutType);
                }
                return ("event", layoutType.Length > 0 ? layoutType : nodeType);
            }
            case "NCombatRoom":
                return combatInProgress ? ("combat", nodeType) : ("combat_post", nodeType);
            case "NTreasureRoom":
                return ("treasure", nodeType);
            case "NRestSiteRoom":
                return ("rest", nodeType);
            case "NMapRoom":
                // 正常走 D7（map.IsOpen）先短路；走到这里说明 _Ready 自动开图尚未置位。
                return ("map", "NMapRoom(opening)");
            default:
                // 具体节点是 NMerchantRoom / NStandardMerchantRoom / NFakeMerchantRoom 等变体：
                // 用 "MerchantRoom" 子串匹配（"NMerchantRoom" 会漏掉 NStandardMerchantRoom）。
                if (nodeType.Contains("MerchantRoom", StringComparison.Ordinal))
                {
                    ulong inventory = h.ReadAddr(roomNode, "<Inventory>k__BackingField");
                    bool open = inventory != 0 && h.ReadBool(inventory, "<IsOpen>k__BackingField");
                    return ("shop", open ? "shop.inventory" : nodeType);
                }
                return ("unknown", nodeType);
        }
    }

    private static bool RoomTypesMatch(string modelType, string nodeType)
    {
        if (modelType.Length == 0 || nodeType.Length == 0)
            return false;
        bool modelCombat = modelType.Contains("CombatRoom", StringComparison.Ordinal);
        bool nodeCombat = nodeType.Contains("NCombatRoom", StringComparison.Ordinal);
        if (modelCombat || nodeCombat)
        {
            // 事件内嵌战斗：模型=CombatRoom、节点仍 NEventRoom，属预期组合（T10）。
            return (modelCombat && nodeCombat)
                   || (modelCombat && nodeType.Contains("NEventRoom", StringComparison.Ordinal));
        }
        return nodeType.Contains(modelType, StringComparison.Ordinal);
    }

    // ---- run 元信息 / 玩家 --------------------------------------------------

    private RunMeta ReadRunMeta(ulong rm, ulong state, List<ulong> players)
    {
        ClrReadHelper h = _helper!;

        ulong rng = h.ReadAddr(state, "<Rng>k__BackingField");
        ulong acts = h.ReadAddr(state, "<Acts>k__BackingField");
        List<ulong> actList = ReadSequence(acts);
        int actIndex = h.ReadInt(state, "_currentActIndex");
        string actId = actIndex >= 0 && actIndex < actList.Count ? ReadModelEntry(actList[actIndex]) : "";

        int totalFloor = 0;
        foreach (ulong actHistory in h.ReadListAddrs(h.ReadAddr(state, "_mapPointHistory")))
            totalFloor += h.ReadListCount(actHistory);

        ulong netService = h.ReadAddr(rm, "<NetService>k__BackingField");
        int gameMode = h.ReadInt(state, "<GameMode>k__BackingField");

        return new RunMeta
        {
            Seed = rng != 0 ? h.ReadStr(rng, "<StringSeed>k__BackingField") ?? "" : "",
            GameMode = gameMode,
            GameModeName = gameMode switch
            {
                1 => "standard",
                2 => "daily",
                3 => "dread",
                4 => "blitz",
                _ => "none",
            },
            Ascension = h.ReadInt(state, "<AscensionLevel>k__BackingField"),
            ActIndex = actIndex,
            ActFloor = h.ReadInt(state, "<ActFloor>k__BackingField"),
            TotalFloor = totalFloor,
            ActId = actId,
            NetMode = MapNetMode(ShortTypeName(h.TypeOf(netService))),
            PlayerCount = players.Count,
            LocalNetId = h.ReadStaticNullableULong(LocalContextType, "<NetId>k__BackingField"),
        };
    }

    private static string MapNetMode(string type) => type switch
    {
        "NetSingleplayerGameService" => "singleplayer",
        "NetHostGameService" => "host",
        "NetClientGameService" => "client",
        "NetReplayGameService" => "replay",
        "" => "unknown",
        _ => "unknown",
    };

    private RunPlayer? ReadLocalPlayer(ulong state, List<ulong> players)
    {
        if (players.Count == 0)
            return null;

        ClrReadHelper h = _helper!;
        ulong? localNetId = h.ReadStaticNullableULong(LocalContextType, "<NetId>k__BackingField");
        ulong me = players[0];
        if (localNetId.HasValue)
        {
            foreach (ulong p in players)
            {
                if (h.ReadULong(p, "<NetId>k__BackingField") == localNetId.Value)
                {
                    me = p;
                    break;
                }
            }
        }

        ulong creature = h.ReadAddr(me, "<Creature>k__BackingField");
        ulong relics = h.ReadAddr(me, "_relics");
        ulong potionSlots = h.ReadAddr(me, "_potionSlots");
        ulong deck = h.ReadAddr(me, "<Deck>k__BackingField");

        var relicList = new List<RelicInfo>();
        foreach (ulong r in h.ReadListAddrs(relics))
        {
            relicList.Add(new RelicInfo
            {
                Id = ReadModelEntry(r),
                Stack = h.ReadInt(r, "<StackCount>k__BackingField"),
                Status = h.ReadInt(r, "_status"),
            });
        }

        var potionList = new List<PotionInfo>();
        List<ulong> slots = h.ReadListAddrs(potionSlots);
        for (int i = 0; i < slots.Count; i++)
        {
            if (slots[i] == 0)
                continue; // 空槽
            potionList.Add(new PotionInfo
            {
                Slot = i,
                Id = ReadModelEntry(slots[i]),
                Queued = h.ReadBool(slots[i], "<IsQueued>k__BackingField"),
            });
        }

        var deckList = new List<RunCardInfo>();
        foreach (ulong card in h.ReadListAddrs(h.ReadAddr(deck, "_cards")))
            deckList.Add(ReadRunCardInfo(card));

        return new RunPlayer
        {
            NetId = h.ReadULong(me, "<NetId>k__BackingField"),
            Character = ReadModelEntry(h.ReadAddr(me, "<Character>k__BackingField")),
            Hp = h.ReadInt(creature, "_currentHp"),
            MaxHp = h.ReadInt(creature, "_maxHp"),
            Block = h.ReadInt(creature, "_block"),
            Gold = h.ReadInt(me, "_gold"),
            MaxPotionSlots = slots.Count,
            Relics = relicList,
            Potions = potionList,
            DeckCount = deckList.Count,
            Deck = deckList,
        };
    }

    private RoomInfo ReadRoomInfo(ulong roomModel, ulong roomNode)
    {
        ClrReadHelper h = _helper!;
        string modelType = ShortTypeName(h.TypeOf(roomModel));
        string modelId = "";
        if (modelType.Contains("EventRoom", StringComparison.Ordinal))
            modelId = ReadModelEntry(h.ReadAddr(roomModel, "<CanonicalEvent>k__BackingField"));

        return new RoomInfo
        {
            ModelType = modelType,
            NodeType = ShortTypeName(h.TypeOf(roomNode)),
            Id = roomModel != 0 ? h.ReadNullableInt(roomModel, "<Id>k__BackingField") : null,
            ModelId = modelId,
        };
    }

    private RunEndInfo ReadEndInfo(ulong rm)
    {
        ClrReadHelper h = _helper!;
        ulong history = h.ReadAddr(rm, "<History>k__BackingField");
        return new RunEndInfo
        {
            HasRunEnded = h.ReadBool(rm, "<HasRunEnded>k__BackingField"),
            IsAbandoned = h.ReadBool(rm, "<IsAbandoned>k__BackingField"),
            WinTime = h.ReadLong(rm, "<WinTime>k__BackingField"),
            Win = history != 0 ? h.ReadBool(history, "<Win>k__BackingField") : null,
            WasAbandoned = history != 0 ? h.ReadBool(history, "<WasAbandoned>k__BackingField") : null,
            KilledByEncounter = history != 0 ? ReadModelEntry(h.ReadAddr(history, "<KilledByEncounter>k__BackingField")) : null,
            KilledByEvent = history != 0 ? ReadModelEntry(h.ReadAddr(history, "<KilledByEvent>k__BackingField")) : null,
        };
    }

    // ---- 奖励 ---------------------------------------------------------------

    /// <summary>
    /// 当前奖励栈（本地玩家槽位）末端 RewardsSet：rm.RewardsSetSynchronizer._rewardStates[slot].rewardsStack 末元素 .set。
    /// buttons 来自 NRewardsScreen._rewardButtons（按 Reward 对象地址一一对齐，不按序号假设）。
    /// </summary>
    private RewardsPayload? ReadRewards(ulong rm, ulong state, ulong rewardsScreen)
    {
        ClrReadHelper h = _helper!;
        ulong synchronizer = h.ReadAddr(rm, "<RewardsSetSynchronizer>k__BackingField");
        if (synchronizer == 0)
            return null;
        List<ulong> rewardStates = h.ReadListAddrs(h.ReadAddr(synchronizer, "_rewardStates"));
        if (rewardStates.Count == 0)
            return null;

        int slot = LocalPlayerSlot(state);
        if (slot >= rewardStates.Count)
            slot = 0;

        ulong playerState = rewardStates[slot];
        List<ulong> stack = h.ReadListAddrs(h.ReadAddr(playerState, "rewardsStack"));
        if (stack.Count == 0)
            return null;

        ulong setState = stack[^1];
        ulong set = h.ReadAddr(setState, "set");
        if (set == 0)
            return null;

        // 奖励对象地址 → 可点按钮节点（领取后按钮从 _rewardButtons 移除，模型项仍在）
        var buttonByReward = new Dictionary<ulong, ulong>();
        List<ulong> buttons = new();
        if (rewardsScreen != 0)
        {
            buttons = h.ReadListAddrs(h.ReadAddr(rewardsScreen, "_rewardButtons"));
            foreach (ulong button in buttons)
            {
                ulong reward = h.ReadAddr(button, "<Reward>k__BackingField");
                if (reward == 0)
                    reward = h.ReadAddr(button, "<LinkedRewardSet>k__BackingField");
                if (reward != 0)
                    buttonByReward[reward] = button;
            }
        }

        var items = new List<RewardItem>();
        List<ulong> players = h.ReadListAddrs(h.ReadAddr(state, "_players"));
        RunPlayer? me = players.Count > 0 ? ReadLocalPlayer(state, players) : null;
        // 药水槽满时 PotionReward 仍可点（点了才弹替换界面），按游戏自己的 HasOpenPotionSlots
        // 口径标成不可领，避免上层反复尝试选它。
        bool potionsFull = me is not null && me.MaxPotionSlots > 0 && me.Potions.Count >= me.MaxPotionSlots;
        List<ulong> rewards = h.ReadListAddrs(h.ReadAddr(set, "<Rewards>k__BackingField"));
        for (int i = 0; i < rewards.Count; i++)
            items.Add(ReadRewardItem(rewards[i], i, buttonByReward, potionsFull, depth: 0));

        ScreenPoint? proceed = null;
        if (rewardsScreen != 0)
        {
            ulong proceedButton = h.ReadAddr(rewardsScreen, "_proceedButton");
            proceed = TryNativeCenter(proceedButton);
        }

        ulong room = h.ReadAddr(set, "<Room>k__BackingField");

        return new RewardsPayload
        {
            SetId = h.ReadInt(set, "<Id>k__BackingField"),
            DisallowSkipping = h.ReadBool(set, "_disallowSkipping"),
            RoomType = ShortTypeName(h.TypeOf(room)),
            Items = items,
            ProceedScreen = proceed,
            ButtonsLeft = buttons.Count,
        };
    }

    private RewardItem ReadRewardItem(ulong reward, int index, Dictionary<ulong, ulong> buttonByReward, bool potionsFull, int depth)
    {
        ClrReadHelper h = _helper!;
        string type = ShortTypeName(h.TypeOf(reward));

        var item = new RewardItem
        {
            Index = index,
            Type = MapRewardType(type),
            Taken = h.ReadBool(reward, "<SuccessfullySelected>k__BackingField"),
        };

        if (buttonByReward.Count > 0 && buttonByReward.TryGetValue(reward, out ulong button))
            item = item with { Clickable = true, Screen = TryNativeCenter(button) };

        switch (type)
        {
            case "GoldReward":
                item = item with { Gold = h.ReadInt(reward, "<Amount>k__BackingField") };
                break;
            case "CardReward":
            {
                var cards = new List<RunCardInfo>();
                foreach (ulong created in ReadSequence(h.ReadAddr(reward, "_cards")))
                    cards.Add(ReadRunCardInfo(ReadCreationCard(created)));
                item = item with
                {
                    Cards = cards,
                    CanSkip = h.ReadBool(reward, "<CanSkip>k__BackingField"),
                    CanReroll = h.ReadBool(reward, "<CanReroll>k__BackingField"),
                };
                break;
            }
            case "RelicReward":
                item = item with { Relic = ReadModelEntry(h.ReadAddr(reward, "_relic")) };
                break;
            case "PotionReward":
                item = item with
                {
                    Potion = ReadModelEntry(h.ReadAddr(reward, "<Potion>k__BackingField")),
                    Clickable = potionsFull ? false : item.Clickable,
                };
                break;
            case "SpecialCardReward":
                item = item with { Card = ReadModelEntry(h.ReadAddr(reward, "_card")) };
                break;
            case "LinkedRewardSet":
            {
                if (depth >= 2)
                    break;
                var children = new List<RewardItem>();
                List<ulong> subRewards = h.ReadListAddrs(h.ReadAddr(reward, "_rewards"));
                for (int i = 0; i < subRewards.Count; i++)
                    children.Add(ReadRewardItem(subRewards[i], i, buttonByReward, potionsFull, depth + 1));
                item = item with { Children = children };
                break;
            }
        }

        return item;
    }

    private static string MapRewardType(string type) => type switch
    {
        "GoldReward" => "gold",
        "CardReward" => "card",
        "RelicReward" => "relic",
        "PotionReward" => "potion",
        "SpecialCardReward" => "special_card",
        "CardRemovalReward" => "remove_card",
        "CardUpgradeReward" => "upgrade_card",
        "LinkedRewardSet" => "linked",
        "" => "",
        _ => "other",
    };

    /// <summary>选卡屏（card_reward）：NCardRewardSelectionScreen._options + _cardRow 子节点坐标；
    /// 非卡牌选项读 _extraOptions[i].OptionId + _rewardAlternativesContainer 第 i 个子节点坐标。</summary>
    private CardRewardPayload? ReadCardReward(ulong screen)
    {
        ClrReadHelper h = _helper!;
        if (screen == 0)
            return null;

        List<ulong> holders = new();
        ulong cardRow = h.ReadAddr(screen, "_cardRow");
        if (cardRow != 0 && _readNative is not null)
        {
            ulong nativeRow = NativeUi.NativePtr(h, cardRow);
            if (nativeRow != 0)
                holders = NativeUi.Children(nativeRow, _readNative, 16);
        }

        var options = new List<RunCardInfo>();
        List<ulong> raw = ReadSequence(h.ReadAddr(screen, "_options"));
        for (int i = 0; i < raw.Count; i++)
        {
            RunCardInfo info = ReadRunCardInfo(ReadCreationCard(raw[i]));
            if (i < holders.Count)
                info = info with { Screen = TryNativeCenterOfNative(holders[i]) };
            options.Add(info);
        }

        // 替代按钮容器：子节点顺序 = _extraOptions 顺序（RefreshOptions 逐个 AddChild）。
        List<ulong> altButtons = new();
        ulong altContainer = h.ReadAddr(screen, "_rewardAlternativesContainer");
        if (altContainer != 0 && _readNative is not null)
        {
            ulong nativeAlt = NativeUi.NativePtr(h, altContainer);
            if (nativeAlt != 0)
                altButtons = NativeUi.Children(nativeAlt, _readNative, 16);
        }

        var alternatives = new List<CardRewardAlternativeInfo>();
        List<ulong> extraOptions = ReadSequence(h.ReadAddr(screen, "_extraOptions"));
        for (int i = 0; i < extraOptions.Count; i++)
        {
            alternatives.Add(new CardRewardAlternativeInfo
            {
                Index = i,
                OptionId = h.ReadStr(extraOptions[i], "<OptionId>k__BackingField") ?? "",
                Screen = i < altButtons.Count ? TryNativeCenterOfNative(altButtons[i]) : null,
            });
        }

        return new CardRewardPayload
        {
            Options = options,
            Alternatives = alternatives,
            AlternativeCount = alternatives.Count,
        };
    }

    private RunCardInfo ReadRunCardInfo(ulong card)
    {
        if (card == 0)
            return new RunCardInfo();
        ClrReadHelper h = _helper!;
        return new RunCardInfo
        {
            Id = ReadModelEntry(card),
            Upgraded = h.ReadInt(card, "_currentUpgradeLevel") > 0,
            Uid = card,
        };
    }

    private ulong ReadCreationCard(ulong creationResult)
    {
        if (creationResult == 0)
            return 0;
        ClrReadHelper h = _helper!;
        ulong modified = h.ReadAddr(creationResult, "_modifiedCard");
        return modified != 0 ? modified : h.ReadAddr(creationResult, "originalCard");
    }

    // ---- 本地玩家槽位 -------------------------------------------------------

    /// <summary>本地玩家在 _players（= RewardsSetSynchronizer._rewardStates 索引顺序）里的槽位。</summary>
    private int LocalPlayerSlot(ulong state)
    {
        ClrReadHelper h = _helper!;
        ulong localNetId = h.ReadStaticNullableULong(LocalContextType, "<NetId>k__BackingField") ?? 0;
        List<ulong> players = h.ReadListAddrs(h.ReadAddr(state, "_players"));
        for (int i = 0; i < players.Count; i++)
        {
            if (h.ReadULong(players[i], "<NetId>k__BackingField") == localNetId)
                return i;
        }
        return 0;
    }

    // ---- 原生坐标 -----------------------------------------------------------

    /// <summary>托管节点 → 客户区中心（读不到返回 null，不猜）。</summary>
    private ScreenPoint? TryNativeCenter(ulong managedNode)
    {
        if (managedNode == 0 || _helper is null || _readNative is null)
            return null;
        return TryNativeCenterOfNative(NativeUi.NativePtr(_helper, managedNode));
    }

    private ScreenPoint? TryNativeCenterOfNative(ulong nativePtr)
    {
        if (nativePtr == 0 || _readNative is null)
            return null;
        if (NativeUi.ToClient(NativeUi.TryClickPoint(nativePtr, _readNative), _window.ClientRect) is not { } point)
            return null;
        // 统一出口校验：落到客户区外（如预览态被禁用的 %Close 在 x=-85）一律视为不可用，不返回窗口外坐标。
        GameWindow.Rect client = _window.ClientRect;
        return !client.IsEmpty
               && point.X >= 0 && point.Y >= 0
               && point.X < client.Width && point.Y < client.Height
            ? point
            : null;
    }

    /// <summary>
    /// 手牌 holder 的点击点：手牌卡片底部会被窗口裁掉，几何中心常在可视区外，
    /// 所以按"矩形 ∩ 虚拟屏"取交集中心（见 NativeUi.TryVisibleClickPoint）。
    /// </summary>
    private ScreenPoint? TryHandHolderCenter(ulong nativeHolder)
    {
        if (nativeHolder == 0 || _readNative is null)
            return null;
        return NativeUi.ToClient(NativeUi.TryVisibleClickPoint(nativeHolder, _readNative), _window.ClientRect);
    }

    // ---- 小工具 -------------------------------------------------------------

    /// <summary>读 List&lt;T&gt; 或 T[]（IReadOnlyList 字段的运行时实现两种都可能）。</summary>
    private List<ulong> ReadSequence(ulong addr)
    {
        ClrReadHelper h = _helper!;
        if (addr == 0)
            return new List<ulong>();
        ClrObject o = h.Obj(addr);
        if (!o.IsValid)
            return new List<ulong>();
        return o.IsArray ? h.ReadObjectArrayAddrs(addr) : h.ReadListAddrs(addr);
    }
}
