using GameBridge.StateReading;

namespace GameBridge;

/// <summary>
/// 事件 / 商店 / 休息 / 宝箱 四屏读取（P3）。
/// 原则：只读、零写入；模型给语义，原生矩形给坐标；screen 不匹配时绝不扫描（代价可控）。
/// </summary>
public sealed partial class ClrmdStateReader
{
    private const string NEventOptionButtonType = "MegaCrit.Sts2.Core.Nodes.Events.NEventOptionButton";
    private const string NRestSiteButtonType = "MegaCrit.Sts2.Core.Nodes.RestSite.NRestSiteButton";

    // ---- 事件 ---------------------------------------------------------------

    /// <summary>
    /// 事件屏：EventModel._currentOptions 给选项，NEventLayout._optionsContainer 的原生子节点给坐标
    /// （AddOptions 按索引创建，顺序一致）。IsFinished 时游戏会用一个合成 Proceed 选项替换列表。
    /// 自定义布局（FakeMerchant 问号房商店）没有 _optionsContainer：商品读事件自带 MerchantInventory，
    /// 前进坐标取 NFakeMerchant._proceedButton。
    /// </summary>
    private EventPayload? ReadEventPayload(ulong roomNode, int gold)
    {
        ClrReadHelper h = _helper!;
        ulong model = h.ReadAddr(roomNode, "_event");
        if (model == 0)
            return null;

        ulong container = h.ReadAddr(roomNode, "_eventContainer");
        ulong layout = container != 0 ? h.ReadAddr(container, "_currentScene") : 0;
        string layoutType = ShortTypeName(h.TypeOf(layout));

        bool finished = h.ReadBool(model, "_isFinished");
        List<ulong> optionAddrs = h.ReadListAddrs(h.ReadAddr(model, "_currentOptions"));

        string kind = layoutType.Contains("NCombatEventLayout", StringComparison.Ordinal) ? "combat"
            : layoutType.Contains("NAncientEventLayout", StringComparison.Ordinal) ? "ancient"
            : layoutType.Contains("NEventLayout", StringComparison.Ordinal) ? "default"
            : "custom";
        // 0.114.0 类型名判定失效时的兜底：按基类链归一（子类新增/改名时不至于误走 custom）。
        if (kind == "custom" && layout != 0)
        {
            string baseType = ShortTypeName(h.TypeOf(layout)?.BaseType);
            if (baseType.Contains("NCombatEventLayout", StringComparison.Ordinal)) kind = "combat";
            else if (baseType.Contains("NAncientEventLayout", StringComparison.Ordinal)) kind = "ancient";
            else if (baseType == "NEventLayout") kind = "default";
        }

        ShopPayload? embeddedShop = null;
        if (kind == "custom" && layoutType.Contains("NFakeMerchant", StringComparison.Ordinal))
            embeddedShop = ReadFakeMerchantShop(layout, model, gold);

        List<ScreenPoint?> screens;
        if (kind == "custom")
        {
            // 自定义布局没有标准选项容器：退回堆枚举（仅此屏一次）；问号房商店无选项按钮，跳过。
            screens = embeddedShop is not null ? new List<ScreenPoint?>() : FindOptionButtonScreens(h, model);
        }
        else
        {
            int expected = finished ? 1 : optionAddrs.Count;
            screens = ReadChildrenCenters(h.ReadAddr(layout, "_optionsContainer"), expected);
        }

        var options = new List<EventOptionInfo>();
        if (finished)
        {
            ScreenPoint? proceed = screens.Count > 0 ? screens[0] : null;
            // 0.114.0 普通布局没有独立的 proceed/continue 字段：NEventRoom.SetOptions 把 PROCEED 做成普通
            // EventOption 塞进 _optionsContainer（按钮 IsProceed=true）。容器读不到（按钮未生成/布局变体）时，
            // 退回堆内按 _event 过滤的 IsProceed 按钮取中心；仍读不到保持 null（fail-closed）。
            if (proceed is null && embeddedShop is null)
                proceed = FindProceedButtonScreen(h, model);
            // 合成 Proceed 选项：index=0，文本 key=PROCEED，与 NEventRoom.SetOptions 一致。
            options.Add(new EventOptionInfo
            {
                Index = 0,
                TextKey = "PROCEED",
                Proceed = true,
                Screen = proceed,
            });
            // FakeMerchant 的「前进」（返回地图）是 NFakeMerchant._proceedButton，不在选项容器里。
            if (options[0].Screen is null && embeddedShop?.ProceedScreen is not null)
                options[0] = options[0] with { Screen = embeddedShop.ProceedScreen };
        }
        else
        {
            for (int i = 0; i < optionAddrs.Count; i++)
                options.Add(ReadEventOption(optionAddrs[i], i, screens.Count > i ? screens[i] : null));
        }

        return new EventPayload
        {
            Kind = kind,
            ModelId = ReadModelEntry(model),
            IsFinished = finished,
            Options = options,
            Shop = embeddedShop,
        };
    }

    /// <summary>
    /// 问号房 FakeMerchant（事件内嵌商店）：FakeMerchant._inventory 的 _relicEntries 给商品/价格，
    /// NFakeMerchant.%Inventory（NMerchantInventory）的 _relicContainer 子节点给坐标（Initialize 按索引填充）。
    /// 货架未展开时 _slotsContainer 被平移到 y=-1000，坐标会被越界校验拦掉（fail-closed）。
    /// </summary>
    private ShopPayload? ReadFakeMerchantShop(ulong layout, ulong eventModel, int gold)
    {
        ClrReadHelper h = _helper!;
        ulong shopNode = h.ReadAddr(layout, "<Inventory>k__BackingField");
        ulong invModel = h.ReadAddr(eventModel, "_inventory");
        if (shopNode == 0 || invModel == 0)
            return null;

        List<ulong> relics = h.ReadListAddrs(h.ReadAddr(invModel, "_relicEntries"));
        List<ScreenPoint?> centers = ReadSlotCenters(h.ReadAddr(shopNode, "_relicContainer"), relics.Count);
        var entries = new List<ShopEntryInfo>();
        for (int i = 0; i < relics.Count; i++)
        {
            // IsStocked 是 Model != null 的计算属性，买走即置 null；价格直接取 _cost（事件房不触发商人调价 hook）。
            ulong relic = h.ReadAddr(relics[i], "<Model>k__BackingField");
            int cost = h.ReadInt(relics[i], "_cost");
            entries.Add(new ShopEntryInfo
            {
                Index = i,
                Category = "relic",
                LocalIndex = i,
                Item = relic != 0 ? ReadModelEntry(relic) : "",
                Cost = cost,
                EnoughGold = cost <= gold,
                Stocked = relic != 0,
                Screen = i < centers.Count ? centers[i] : null,
            });
        }

        return new ShopPayload
        {
            Embedded = true,
            IsOpen = h.ReadBool(shopNode, "<IsOpen>k__BackingField"),
            Gold = gold,
            OpenScreen = TryNativeCenter(h.ReadAddr(layout, "<MerchantButton>k__BackingField")),
            Entries = entries,
            BackScreen = TryNativeCenter(h.ReadAddr(shopNode, "_backButton")),
            ProceedScreen = TryNativeCenter(h.ReadAddr(layout, "_proceedButton")),
        };
    }

    private List<ScreenPoint?> FindOptionButtonScreens(ClrReadHelper h, ulong eventModel)
    {
        var screens = new List<ScreenPoint?>();
        List<(int Index, ScreenPoint? Screen)> hits = new();
        foreach (ulong button in h.FindInstances(NEventOptionButtonType, "_event", eventModel))
            hits.Add((h.ReadInt(button, "<Index>k__BackingField"), TryNativeCenter(button)));
        foreach ((int index, ScreenPoint? screen) in hits.OrderBy(x => x.Index))
            screens.Add(screen);
        return screens;
    }

    /// <summary>
    /// 事件结束态兜底：堆内按 `_event` 过滤选项按钮，取 `Option.IsProceed=true` 且坐标可读的第一个。
    /// 不猜坐标，扫不到就返回 null（由调用方保持 fail-closed）。
    /// </summary>
    private ScreenPoint? FindProceedButtonScreen(ClrReadHelper h, ulong eventModel)
    {
        foreach (ulong button in h.FindInstances(NEventOptionButtonType, "_event", eventModel))
        {
            ulong option = h.ReadAddr(button, "<Option>k__BackingField");
            if (option == 0 || !h.ReadBool(option, "<IsProceed>k__BackingField"))
                continue;
            ScreenPoint? screen = TryNativeCenter(button);
            if (screen is not null)
                return screen;
        }
        return null;
    }

    private EventOptionInfo ReadEventOption(ulong option, int index, ScreenPoint? screen)
    {
        ClrReadHelper h = _helper!;
        ulong title = h.ReadAddr(option, "<Title>k__BackingField");
        return new EventOptionInfo
        {
            Index = index,
            TextKey = h.ReadStr(option, "<TextKey>k__BackingField") ?? "",
            TitleKey = title != 0 ? h.ReadStr(title, "locEntryKey") ?? "" : "",
            Locked = h.ReadBool(option, "<IsLocked>k__BackingField"),
            Proceed = h.ReadBool(option, "<IsProceed>k__BackingField"),
            Chosen = h.ReadBool(option, "<WasChosen>k__BackingField"),
            Relic = ReadRelicId(h.ReadAddr(option, "<Relic>k__BackingField")),
            Screen = screen,
        };
    }

    // ---- 商店 ---------------------------------------------------------------

    /// <summary>
    /// 商店屏：模型侧 MerchantInventory 的分类条目列表给语义（费用/库存/商品 id）；
    /// 坐标取 NMerchantInventory 各分类容器的原生子节点（Initialize 按索引填充，顺序一致）。
    /// </summary>
    private ShopPayload? ReadShopPayload(ulong roomNode, int gold)
    {
        ClrReadHelper h = _helper!;
        ulong invNode = h.ReadAddr(roomNode, "<Inventory>k__BackingField");
        if (invNode == 0)
            return null;
        ulong inv = h.ReadAddr(invNode, "<Inventory>k__BackingField");
        if (inv == 0)
            return null;

        // 快速模式（Blitz）商店：货架是 _blitzEntries + %BlitzSlots（3 列），没有标准四个分类容器。
        List<ulong> blitz = h.ReadListAddrs(h.ReadAddr(inv, "_blitzEntries"));
        if (blitz.Count > 0)
        {
            var blitzEntries = new List<ShopEntryInfo>();
            List<ScreenPoint?> blitzCenters =
                ReadSlotCenters(h.ReadAddr(invNode, "_blitzContainer"), blitz.Count);
            for (int i = 0; i < blitz.Count; i++)
            {
                blitzEntries.Add(new ShopEntryInfo
                {
                    Index = i,
                    Category = "blitz",
                    LocalIndex = i,
                    Item = BlitzEntryName(ShortTypeName(h.TypeOf(blitz[i]))),
                    Cost = 0,
                    EnoughGold = true,
                    Stocked = h.ReadInt(blitz[i], "<Status>k__BackingField") == 0,
                    Screen = i < blitzCenters.Count ? blitzCenters[i] : null,
                });
            }

            return new ShopPayload
            {
                IsOpen = h.ReadBool(invNode, "<IsOpen>k__BackingField"),
                Gold = gold,
                OpenScreen = TryNativeCenter(h.ReadAddr(roomNode, "_merchantButton")),
                Entries = blitzEntries,
                IsBlitz = true,
                ChoicesRemaining = h.ReadInt(inv, "<BlitzChoicesRemaining>k__BackingField"),
                BackScreen = TryNativeCenter(h.ReadAddr(invNode, "_backButton")),
                ProceedScreen = TryNativeCenter(h.ReadAddr(roomNode, "_proceedButton")),
            };
        }

        var entries = new List<ShopEntryInfo>();
        int index = 0;

        List<ulong> charCards = h.ReadListAddrs(h.ReadAddr(inv, "_characterCardEntries"));
        AddShopCardEntries(h, entries, charCards, "card", index,
            ReadSlotCenters(h.ReadAddr(invNode, "_characterCardContainer"), charCards.Count), gold);
        index = entries.Count;

        List<ulong> colorless = h.ReadListAddrs(h.ReadAddr(inv, "_colorlessCardEntries"));
        AddShopCardEntries(h, entries, colorless, "colorless", index,
            ReadSlotCenters(h.ReadAddr(invNode, "_colorlessCardContainer"), colorless.Count), gold);
        index = entries.Count;

        List<ulong> relics = h.ReadListAddrs(h.ReadAddr(inv, "_relicEntries"));
        AddShopModelEntries(h, entries, relics, "relic", index,
            ReadSlotCenters(h.ReadAddr(invNode, "_relicContainer"), relics.Count), gold);
        index = entries.Count;

        List<ulong> potions = h.ReadListAddrs(h.ReadAddr(inv, "_potionEntries"));
        AddShopModelEntries(h, entries, potions, "potion", index,
            ReadSlotCenters(h.ReadAddr(invNode, "_potionContainer"), potions.Count), gold);
        index = entries.Count;

        ulong removal = h.ReadAddr(inv, "<CardRemovalEntry>k__BackingField");
        if (removal != 0)
        {
            entries.Add(new ShopEntryInfo
            {
                Index = index,
                Category = "removal",
                LocalIndex = 0,
                Item = "remove_card",
                Cost = h.ReadInt(removal, "_cost"),
                EnoughGold = h.ReadInt(removal, "_cost") <= gold,
                Stocked = !h.ReadBool(removal, "<Used>k__BackingField"),
                Screen = TrySlotCenter(h.ReadAddr(invNode, "_cardRemovalNode")),
            });
        }

        return new ShopPayload
        {
            IsOpen = h.ReadBool(invNode, "<IsOpen>k__BackingField"),
            Gold = gold,
            OpenScreen = TryNativeCenter(h.ReadAddr(roomNode, "_merchantButton")),
            Entries = entries,
            BackScreen = TryNativeCenter(h.ReadAddr(invNode, "_backButton")),
            ProceedScreen = TryNativeCenter(h.ReadAddr(roomNode, "_proceedButton")),
        };
    }

    /// <summary>BlitzMerchant&lt;Xxx&gt;Entry → Xxx（与 BlitzMerchantEntryType 枚举同名）。</summary>
    private static string BlitzEntryName(string typeName)
    {
        const string prefix = "BlitzMerchant";
        const string suffix = "Entry";
        string name = typeName;
        if (name.StartsWith(prefix, StringComparison.Ordinal))
            name = name[prefix.Length..];
        if (name.EndsWith(suffix, StringComparison.Ordinal))
            name = name[..^suffix.Length];
        return name;
    }

    private void AddShopCardEntries(ClrReadHelper h, List<ShopEntryInfo> into, List<ulong> raw,
        string category, int baseIndex, List<ScreenPoint?> screens, int gold)
    {
        for (int i = 0; i < raw.Count; i++)
        {
            ulong creation = h.ReadAddr(raw[i], "<CreationResult>k__BackingField");
            ulong card = creation != 0 ? ReadCreationCard(creation) : 0;
            int cost = h.ReadInt(raw[i], "_cost");
            into.Add(new ShopEntryInfo
            {
                Index = baseIndex + i,
                Category = category,
                LocalIndex = i,
                Item = card != 0 ? ReadModelEntry(card) : "",
                Uid = card,
                Cost = cost,
                EnoughGold = cost <= gold,
                Stocked = creation != 0,
                Screen = i < screens.Count ? screens[i] : null,
            });
        }
    }

    private void AddShopModelEntries(ClrReadHelper h, List<ShopEntryInfo> into, List<ulong> raw,
        string category, int baseIndex, List<ScreenPoint?> screens, int gold)
    {
        for (int i = 0; i < raw.Count; i++)
        {
            ulong model = h.ReadAddr(raw[i], "<Model>k__BackingField");
            int cost = h.ReadInt(raw[i], "_cost");
            into.Add(new ShopEntryInfo
            {
                Index = baseIndex + i,
                Category = category,
                LocalIndex = i,
                Item = model != 0 ? ReadModelEntry(model) : "",
                Cost = cost,
                EnoughGold = cost <= gold,
                Stocked = model != 0,
                Screen = i < screens.Count ? screens[i] : null,
            });
        }
    }

    // ---- 休息处 -------------------------------------------------------------

    /// <summary>
    /// 休息屏：RestSiteSynchronizer._restSites[local].options 给选项；
    /// 按钮可点性取 NRestSiteButton._isUnclickable（IsEnabled 是计算属性，无背衬字段）。
    /// 坐标取 NRestSiteRoom._choicesContainer 原生子节点顺序（UpdateRestSiteOptions 按序创建）。
    /// </summary>
    private RestPayload? ReadRestPayload(ulong rm, ulong roomNode, ulong state)
    {
        ClrReadHelper h = _helper!;
        ulong sync = h.ReadAddr(rm, "<RestSiteSynchronizer>k__BackingField");
        if (sync == 0)
            return null;

        List<ulong> restSites = h.ReadListAddrs(h.ReadAddr(sync, "_restSites"));
        if (restSites.Count == 0)
            return null;
        int slot = LocalPlayerSlot(state);
        if (slot >= restSites.Count)
            slot = 0;

        List<ulong> optionAddrs = h.ReadListAddrs(h.ReadAddr(restSites[slot], "options"));
        List<ScreenPoint?> screens = ReadChildrenCenters(h.ReadAddr(roomNode, "_choicesContainer"), optionAddrs.Count);

        Dictionary<ulong, bool> unclickable = ReadRestButtonState(h);
        var options = new List<RestOptionInfo>();
        for (int i = 0; i < optionAddrs.Count; i++)
        {
            options.Add(new RestOptionInfo
            {
                Index = i,
                OptionId = RestOptionId(ShortTypeName(h.TypeOf(optionAddrs[i]))),
                Enabled = !unclickable.TryGetValue(optionAddrs[i], out bool off) || !off,
                Screen = i < screens.Count ? screens[i] : null,
            });
        }

        return new RestPayload
        {
            Options = options,
            ProceedScreen = TryNativeCenter(h.ReadAddr(roomNode, "_proceedButton")),
        };
    }

    private Dictionary<ulong, bool> ReadRestButtonState(ClrReadHelper h)
    {
        var map = new Dictionary<ulong, bool>();
        foreach (ulong button in h.FindInstances(NRestSiteButtonType))
        {
            ulong option = h.ReadAddr(button, "_option");
            if (option != 0)
                map[option] = h.ReadBool(button, "_isUnclickable");
        }
        return map;
    }

    /// <summary>RestSiteOption 子类 → OptionId（OptionId 是返回常量的重写属性，内存里没有可读字段）。</summary>
    private static string RestOptionId(string typeShort) => typeShort switch
    {
        "HealRestSiteOption" => "HEAL",
        "SmithRestSiteOption" => "SMITH",
        "MendRestSiteOption" => "MEND",
        "RestoreRestSiteOption" => "RESTORE",
        "LiftRestSiteOption" => "LIFT",
        "KindleRestSiteOption" => "KINDLE",
        "HatchRestSiteOption" => "HATCH",
        "EvolveRestSiteOption" => "EVOLVE",
        "DigRestSiteOption" => "DIG",
        "CookRestSiteOption" => "COOK",
        "CloneRestSiteOption" => "CLONE",
        _ => typeSuffix(typeShort),
    };

    private static string typeSuffix(string typeShort)
        => typeShort.Replace("RestSiteOption", "", StringComparison.Ordinal).ToUpperInvariant();

    // ---- 宝箱 ---------------------------------------------------------------

    /// <summary>
    /// 宝箱屏：NTreasureRoom 的字段给阶段（开箱前/遗物选择/可离开）；
    /// 遗物列表取 TreasureRoomRelicSynchronizer._currentRelics，坐标取 _relicCollection._holdersInUse（同序）。
    /// </summary>
    private TreasurePayload? ReadTreasurePayload(ulong rm, ulong roomNode, ulong state)
    {
        ClrReadHelper h = _helper!;
        ulong collection = h.ReadAddr(roomNode, "_relicCollection");
        ulong proceed = h.ReadAddr(roomNode, "_proceedButton");

        var relics = new List<TreasureRelicInfo>();
        List<ulong> holders = collection != 0
            ? h.ReadListAddrs(h.ReadAddr(collection, "_holdersInUse"))
            : new List<ulong>();
        ulong sync = h.ReadAddr(rm, "<TreasureRoomRelicSynchronizer>k__BackingField");
        List<ulong> models = sync != 0
            ? h.ReadListAddrs(h.ReadAddr(sync, "_currentRelics"))
            : new List<ulong>();

        for (int i = 0; i < holders.Count; i++)
        {
            // 领取后 _currentRelics 会先清空、holder 还在淡出：没有模型的 holder 不报。
            if (i >= models.Count)
                break;
            relics.Add(new TreasureRelicInfo
            {
                Index = h.ReadInt(holders[i], "<Index>k__BackingField"),
                Id = ReadModelEntry(models[i]),
                Screen = TryNativeCenter(holders[i]),
            });
        }

        // 多人投票（TreasureRoomRelicSynchronizer._votes：每个玩家一条 PlayerVote，
        // voteReceived=false 表示还没选；index=null 表示跳过）。
        List<ulong> votes = sync != 0
            ? h.ReadListAddrs(h.ReadAddr(sync, "_votes"))
            : new List<ulong>();
        int slot = state != 0 ? LocalPlayerSlot(state) : 0;
        int votesReceived = 0;
        bool localVoted = false;
        int? localVoteIndex = null;
        for (int i = 0; i < votes.Count; i++)
        {
            bool received = h.ReadBool(votes[i], "voteReceived");
            if (received)
                votesReceived++;
            if (i == slot)
            {
                localVoted = received;
                localVoteIndex = received ? h.ReadNullableInt(votes[i], "index") : null;
            }
        }

        bool open = h.ReadBool(roomNode, "_isRelicCollectionOpen");

        return new TreasurePayload
        {
            RelicCollectionOpen = open,
            ProceedState = h.ReadInt(roomNode, "_proceedButtonState"),
            ProceedIsSkip = proceed != 0 && h.ReadBool(proceed, "<IsSkip>k__BackingField"),
            ChestScreen = TryNativeCenter(h.ReadAddr(roomNode, "_chestButton")),
            ProceedScreen = TryNativeCenter(proceed),
            Relics = relics,
            PlayerCount = votes.Count,
            VotesReceived = votesReceived,
            LocalVoted = localVoted,
            LocalVoteIndex = localVoteIndex,
            // 本地已选、但还有队友没选：此刻再点任何遗物都不会推进，应等待。
            WaitingForOthers = open && votes.Count > 1 && localVoted && votesReceived < votes.Count,
        };
    }

    // ---- 药水槽（P4） -------------------------------------------------------

    /// <summary>NTargetManager.IsInSelection：GlobalUi.TargetManager._targetMode != None。</summary>
    private bool ReadTargeting(ulong gui) => TryReadTargeting(gui, out bool targeting) && targeting;

    /// <summary>同上，但区分"读到 false"与"读不到"：返回 false 表示链路断，targeting 不可信。</summary>
    private bool TryReadTargeting(ulong gui, out bool targeting)
    {
        targeting = false;
        if (gui == 0)
            return false;
        ClrReadHelper h = _helper!;
        ulong targetManager = h.ReadAddr(gui, "<TargetManager>k__BackingField");
        if (targetManager == 0)
            return false;
        targeting = h.ReadInt(targetManager, "_targetMode") != 0;
        return true;
    }

    /// <summary>
    /// 顶栏药水槽：run.GlobalUi → TopBar.PotionContainer → _holders。
    /// popup 打开时（holder._popup != null）顺带给出 Use/Discard 按钮坐标。
    /// </summary>
    private List<PotionSlotInfo> ReadPotionUi(ulong gui)
    {
        var list = new List<PotionSlotInfo>();
        if (gui == 0)
            return list;
        ClrReadHelper h = _helper!;
        ulong topBar = h.ReadAddr(gui, "<TopBar>k__BackingField");
        ulong container = topBar != 0 ? h.ReadAddr(topBar, "<PotionContainer>k__BackingField") : 0;
        if (container == 0)
            return list;

        List<ulong> holders = h.ReadListAddrs(h.ReadAddr(container, "_holders"));
        for (int i = 0; i < holders.Count; i++)
        {
            ulong holder = holders[i];
            ulong potionNode = h.ReadAddr(holder, "<Potion>k__BackingField");
            if (potionNode == 0)
                continue;
            ulong popup = h.ReadAddr(holder, "_popup");
            list.Add(new PotionSlotInfo
            {
                Index = i,
                Id = ReadModelEntry(h.ReadAddr(potionNode, "_model")),
                Screen = TryNativeCenter(holder),
                PopupUseScreen = popup != 0 ? TryNativeCenter(h.ReadAddr(popup, "_useButton")) : null,
                PopupDiscardScreen = popup != 0 ? TryNativeCenter(h.ReadAddr(popup, "_discardButton")) : null,
                Targeting = h.ReadBool(holder, "_potionTargeting"),
            });
        }
        return list;
    }

    // ---- 三选一遗物 / 终局（P4） -------------------------------------------

    /// <summary>NChooseARelicSelection：_relics（IReadOnlyList&lt;RelicModel&gt;）+ _relicRow 子节点 + "SkipButton"。</summary>
    private RelicSelectPayload? ReadRelicSelectPayload(ulong screen)
    {
        if (screen == 0)
            return null;
        ClrReadHelper h = _helper!;
        List<ulong> relics = h.ReadListAddrs(h.ReadAddr(screen, "_relics"));

        var centers = new List<ScreenPoint?>();
        if (_readNative is not null)
        {
            ulong row = h.ReadAddr(screen, "_relicRow");
            ulong rowNative = row != 0 ? NativeUi.NativePtr(h, row) : 0;
            if (rowNative != 0)
                centers.AddRange(NativeUi.Children(rowNative, _readNative).Select(TryNativeCenterOfNative));
        }

        var infos = new List<RelicChoiceInfo>();
        for (int i = 0; i < relics.Count; i++)
        {
            infos.Add(new RelicChoiceInfo
            {
                Index = i,
                Id = ReadModelEntry(relics[i]),
                Screen = i < centers.Count ? centers[i] : null,
            });
        }

        return new RelicSelectPayload
        {
            Relics = infos,
            SkipScreen = TryNativeCenter(h.ReadAddr(screen, "_skipButton")),
            Selected = h.ReadBool(screen, "_relicSelected"),
        };
    }

    /// <summary>NGameOverScreen：%ContinueButton / %ViewRunButton / %MainMenuButton。</summary>
    private GameOverPayload? ReadGameOverPayload(ulong screen)
    {
        if (screen == 0)
            return null;
        ClrReadHelper h = _helper!;
        ulong continueButton = h.ReadAddr(screen, "_continueButton");
        ulong viewRunButton = h.ReadAddr(screen, "_viewRunButton");
        ulong mainMenuButton = h.ReadAddr(screen, "_mainMenuButton");
        return new GameOverPayload
        {
            ContinueScreen = TryNativeCenter(continueButton),
            ViewRunScreen = TryNativeCenter(viewRunButton),
            MainMenuScreen = TryNativeCenter(mainMenuButton),
            // 终局屏的按钮是 Disable() 起步、动画结束才 Enable()（NGameOverScreen.cs L474 / L644）。
            ContinueEnabled = continueButton != 0 && h.ReadBool(continueButton, "_isEnabled"),
            ViewRunEnabled = viewRunButton != 0 && h.ReadBool(viewRunButton, "_isEnabled"),
            MainMenuEnabled = mainMenuButton != 0 && h.ReadBool(mainMenuButton, "_isEnabled"),
        };
    }

    // ---- 选卡屏（P4） -------------------------------------------------------

    private const string CardSelectorPrefsType = "MegaCrit.Sts2.Core.CardSelection.CardSelectorPrefs";
    // 布局常量（反编译 NCardGrid）：_cardSize = NCard.defaultSize(300,422) × NCardHolder.smallScale(0.8)，
    // CardPadding = 40f，_topMargin = 80f。位置公式见 NCardGrid.UpdateGridPositions。
    private const float GridCardW = 240f;
    private const float GridCardH = 337.6f;
    private const float GridCardPad = 40f;
    private const float GridTopMargin = 80f;

    /// <summary>
    /// 选卡屏：候选牌取 NCardGrid._cards（List&lt;CardModel&gt;，顺序即显示序），
    /// 已选取 screen._selectedCards（HashSet&lt;CardModel&gt;），约束取 _prefs（内联 struct）。
    /// 点击坐标按 UpdateGridPositions 公式计算，不遍历卡牌节点。
    /// </summary>
    /// <summary>
    /// 战斗内手牌选择模式（screen=hand_select）：NPlayerHand._currentMode = 2(SimpleSelect)/3(UpgradeSelect)。
    /// 没有 overlay、没有网格。候选牌顺序取 CardHolderContainer 的原生子节点（= 牌堆顺序去掉已选走的 holder），
    /// 坐标取每个 holder 的命中区中心——**不再用数字键**（数字键走 ActiveHolders，带过滤时会错位）。
    /// 入口既可能是 NCombatRoom，也可能是事件房内嵌战斗（NEventRoom.EmbeddedCombatRoom）。
    /// </summary>
    private HandSelectPayload? ReadHandSelectPayload(ulong roomNode, CombatSnapshot? combat)
    {
        ClrReadHelper h = _helper!;
        ulong combatRoom = ResolveCombatRoomNode(roomNode, out string roomKind);
        if (combatRoom == 0)
            return null;

        ulong ui = h.ReadAddr(combatRoom, "<Ui>k__BackingField");
        ulong hand = ui != 0 ? h.ReadAddr(ui, "<Hand>k__BackingField") : 0;
        if (hand == 0)
            return null;

        int mode = h.ReadInt(hand, "_currentMode");
        if (mode < 2)
            return null;

        ulong prefs = h.StructAddress(hand, "_prefs");
        int min = h.ReadStructInt(CardSelectorPrefsType, prefs, "<MinSelect>k__BackingField", -1);
        int max = h.ReadStructInt(CardSelectorPrefsType, prefs, "<MaxSelect>k__BackingField", -1);
        bool manual = h.ReadStructBool(CardSelectorPrefsType, prefs, "<RequireManualConfirmation>k__BackingField");
        bool cancelable = h.ReadStructBool(CardSelectorPrefsType, prefs, "<Cancelable>k__BackingField");
        bool prefsRead = prefs != 0 && min >= 0 && max >= 0;

        List<ulong> selected = h.ReadListAddrs(h.ReadAddr(hand, "_selectedCards"));
        var selectedSet = new HashSet<ulong>(selected);

        ulong confirm = h.ReadAddr(hand, "_selectModeConfirmButton");
        bool confirmEnabled = confirm != 0 && h.ReadBool(confirm, "_isEnabled");

        // holder 容器：子节点顺序 = 牌堆顺序（Add(card, GetHandInsertIndex) 按模型顺序插入），
        // 被选走的 holder 会被 RemoveCardHolder 移出容器，所以剩余成员 = 手牌 - 已选。
        List<CardSnapshot> handCards = combat?.Hand ?? new List<CardSnapshot>();
        List<CardSnapshot> expected = handCards.Where(c => !selectedSet.Contains(c.Uid)).ToList();
        List<ulong> holders = ReadHolderNodes(hand);
        bool layoutExact = holders.Count == expected.Count && holders.Count > 0;

        var cards = new List<HandSelectCardInfo>();
        for (int i = 0; i < expected.Count; i++)
        {
            CardSnapshot c = expected[i];
            cards.Add(new HandSelectCardInfo
            {
                Index = i,
                Slot = c.Slot,
                Uid = c.Uid,
                Id = c.Id,
                Upgraded = c.Upgraded,
                Selected = false,
                Screen = layoutExact ? TryHandHolderCenter(holders[i]) : null,
                Visible = null,
            });
        }

        return new HandSelectPayload
        {
            Mode = mode == 3 ? "upgrade_select" : "simple_select",
            ModeCode = mode,
            MinSelect = min,
            MaxSelect = max,
            PrefsRead = prefsRead,
            RequireManualConfirmation = manual,
            Cancelable = cancelable,
            SelectedCount = selected.Count,
            SelectedUids = selected,
            ConfirmEnabled = confirmEnabled,
            ConfirmScreen = TryNativeCenter(confirm),
            CancelScreen = cancelable ? TryNativeCenter(h.ReadAddr(hand, "_selectModeBackstop")) : null,
            RoomKind = roomKind,
            LayoutExact = layoutExact,
            Cards = cards,
        };
    }

    /// <summary>CardHolderContainer 的原生子节点（按容器顺序）；读不到返回空表。</summary>
    private List<ulong> ReadHolderNodes(ulong hand)
    {
        ClrReadHelper h = _helper!;
        if (_readNative is null)
            return new List<ulong>();
        ulong container = h.ReadAddr(hand, "<CardHolderContainer>k__BackingField");
        if (container == 0)
            return new List<ulong>();
        ulong native = NativeUi.NativePtr(h, container);
        return native == 0 ? new List<ulong>() : NativeUi.Children(native, _readNative);
    }

    /// <summary>
    /// 房间节点 → 真正承载 NPlayerHand 的 NCombatRoom：普通战斗是它自己，
    /// 事件房要取 NEventRoom.Layout(NCombatEventLayout).EmbeddedCombatRoom。
    /// 其它房间返回 0（不是战斗/事件战斗）。
    /// </summary>
    private ulong ResolveCombatRoomNode(ulong roomNode, out string kind)
    {
        ClrReadHelper h = _helper!;
        kind = "";
        if (roomNode == 0)
            return 0;

        string type = ShortTypeName(h.TypeOf(roomNode));
        if (type.Contains("NCombatRoom", StringComparison.Ordinal))
        {
            kind = "combat";
            return roomNode;
        }

        if (!type.Contains("NEventRoom", StringComparison.Ordinal))
            return 0;

        ulong container = h.ReadAddr(roomNode, "_eventContainer");
        ulong layout = container != 0 ? h.ReadAddr(container, "_currentScene") : 0;
        if (layout == 0 || !ShortTypeName(h.TypeOf(layout)).Contains("NCombatEventLayout", StringComparison.Ordinal))
            return 0;

        kind = "event";
        return h.ReadAddr(layout, "<EmbeddedCombatRoom>k__BackingField");
    }

    private CardSelectPayload? ReadCardSelectPayload(ulong screen)
    {
        ClrReadHelper h = _helper!;
        if (screen == 0)
            return null;

        string kind = ShortTypeName(h.TypeOf(screen));
        ulong grid = h.ReadAddr(screen, "_grid");

        // 整组选牌屏（NChooseABundleSelectionScreen）：_bundles 是嵌套 List<List<CardModel>>，
        // 组节点按 _bundleRow 中心 + 400 间距排列（OnBundleClicked）。
        if (grid == 0 && kind.Contains("ChooseABundle", StringComparison.Ordinal))
        {
            List<ulong> bundleAddrs = h.ReadListAddrs(h.ReadAddr(screen, "_bundles"));
            var bundles = new List<CardSelectBundleInfo>();
            bool hasRow = false;
            float bgx = 0f, bgy = 0f, bsx = 1f, bsy = 1f;
            var rowCenters = new List<ScreenPoint?>();
            ulong row = h.ReadAddr(screen, "_bundleRow");
            if (row != 0 && _readNative is not null)
            {
                ulong rowNative = NativeUi.NativePtr(h, row);
                if (rowNative != 0
                    && NativePositions.TryGlobalTransform(rowNative, _readNative, out bgx, out bgy, out bsx, out bsy)
                    && NativePositions.ReadRect(rowNative + NativePositions.OfControlRect, _readNative,
                        out _, out _, out float rowW, out float rowH)
                    && rowW > 0 && rowH > 0)
                {
                    hasRow = true;
                    bgx += bsx * rowW * 0.5f;
                    bgy += bsy * rowH * 0.5f;
                }
                // NCardBundle 子节点即各组命中区，顺序与 _bundles 一致（OnBundleClicked 按节点传入）。
                if (rowNative != 0)
                    rowCenters.AddRange(NativeUi.Children(rowNative, _readNative).Select(TryNativeCenterOfNative));
            }

            for (int i = 0; i < bundleAddrs.Count; i++)
            {
                ScreenPoint? point = i < rowCenters.Count && rowCenters[i] is not null
                    ? rowCenters[i]
                    : hasRow
                        ? NativeUi.ToClient(
                            (bgx + bsx * 400f * (i - (bundleAddrs.Count - 1) * 0.5f), bgy),
                            _window.ClientRect)
                        : null;
                bundles.Add(new CardSelectBundleInfo
                {
                    Index = i,
                    CardIds = h.ReadListAddrs(bundleAddrs[i]).Select(ReadModelEntry).ToList(),
                    Screen = point,
                });
            }

            bool chosen = h.ReadAddr(screen, "_selectedBundle") != 0;
            return new CardSelectPayload
            {
                Kind = kind,
                PrefsRead = false,
                MinSelect = -1,
                MaxSelect = -1,
                Cancelable = chosen,
                Bundles = bundles,
                PreviewActive = chosen,
                ConfirmEnabled = false,
                PreviewConfirmScreen = TryNativeCenter(h.ReadAddr(screen, "_previewConfirmButton")),
                PreviewCancelScreen = TryNativeCenter(h.ReadAddr(screen, "_previewCancelButton")),
                CancelScreen = TryNativeCenter(h.ReadAddr(screen, "_previewCancelButton")),
                SkipScreen = TryNativeCenter(h.ReadAddr(screen, "_skipButton")),
                CanSkip = h.ReadBool(screen, "_canSkip"),
            };
        }

        // 单行选牌屏（NChooseACardSelectionScreen，遗物/事件触发，如 LeadPaperweight）：
        // 没有 _grid/_prefs/_selectedCards，候选在 screen._cards（IReadOnlyList<CardModel>），
        // holder 是 _cardRow 的原生子节点；点击即选中并立刻关屏，跳过按钮是另一条出口（_canSkip）。
        if (grid == 0 && kind.Contains("ChooseACard", StringComparison.Ordinal))
        {
            List<ulong> rowCards = ReadSequence(h.ReadAddr(screen, "_cards"));
            var rowCenters = new List<ScreenPoint?>();
            ulong row = h.ReadAddr(screen, "_cardRow");
            ulong rowNative = row != 0 ? NativeUi.NativePtr(h, row) : 0;
            if (rowNative != 0 && _readNative is not null)
                rowCenters.AddRange(NativeUi.Children(rowNative, _readNative, 16).Select(TryNativeCenterOfNative));

            var rowInfos = new List<CardSelectCardInfo>();
            for (int i = 0; i < rowCards.Count; i++)
            {
                ScreenPoint? point = i < rowCenters.Count ? rowCenters[i] : null;
                rowInfos.Add(new CardSelectCardInfo
                {
                    Index = i,
                    Id = ReadModelEntry(rowCards[i]),
                    Uid = rowCards[i],
                    Upgraded = h.ReadInt(rowCards[i], "_currentUpgradeLevel") > 0,
                    Selected = false,
                    Visible = point is not null,
                    Screen = point,
                });
            }

            return new CardSelectPayload
            {
                Kind = kind,
                PrefsRead = false,
                MinSelect = -1,
                MaxSelect = -1,
                Cancelable = false,
                Cards = rowInfos,
                CanSkip = h.ReadBool(screen, "_canSkip"),
                SkipScreen = TryNativeCenter(h.ReadAddr(screen, "_skipButton")),
            };
        }

        List<ulong> cards = grid != 0
            ? h.ReadListAddrs(h.ReadAddr(grid, "_cards"))
            : new List<ulong>();

        ulong prefs = h.StructAddress(screen, "_prefs");
        int min = h.ReadStructInt(CardSelectorPrefsType, prefs, "<MinSelect>k__BackingField", -1);
        int max = h.ReadStructInt(CardSelectorPrefsType, prefs, "<MaxSelect>k__BackingField", -1);
        bool cancelable = h.ReadStructBool(CardSelectorPrefsType, prefs, "<Cancelable>k__BackingField");
        bool prefsRead = prefs != 0 && min >= 0 && max >= 0;

        var selected = new HashSet<ulong>(h.ReadHashSetRefValues(h.ReadAddr(screen, "_selectedCards")));
        int selectedCount = selected.Count;

        // 网格几何：滚动容器（内容）global transform + 本地尺寸 → 每张卡中心；
        // 可视区取 NCardGrid 自身矩形（滚动容器是内容层，Position.Y 即滚动量）。
        float gx = 0f, gy = 0f, sx = 1f, sy = 1f, gridW = 0f, gridH = 0f;
        float vTop = 0f, vBottom = 0f, vLeft = 0f, vRight = 0f;
        bool geometry = false;
        bool viewport = false;
        int columns = 1;
        int yOffset = 0;
        if (grid != 0 && _readNative is not null)
        {
            ulong scroll = h.ReadAddr(grid, "_scrollContainer");
            ulong native = scroll != 0 ? NativeUi.NativePtr(h, scroll) : 0;
            if (native != 0
                && NativePositions.TryGlobalTransform(native, _readNative, out gx, out gy, out sx, out sy)
                && NativePositions.ReadRect(native + NativePositions.OfControlRect, _readNative,
                    out _, out _, out gridW, out gridH)
                && gridW > 0 && gridH > 0)
            {
                geometry = true;
                columns = Math.Max(1, (int)((gridW + GridCardPad) / (GridCardW + GridCardPad)));
                yOffset = h.ReadInt(grid, "<YOffset>k__BackingField");
            }

            ulong gridNative = NativeUi.NativePtr(h, grid);
            if (gridNative != 0
                && NativePositions.TryGlobalTransform(gridNative, _readNative, out float vgx, out float vgy, out float vsx, out float vsy)
                && NativePositions.ReadRect(gridNative + NativePositions.OfControlRect, _readNative,
                    out _, out _, out float vw, out float vh)
                && vw > 0 && vh > 0)
            {
                viewport = true;
                vTop = vgy;
                vBottom = vgy + vsy * vh;
                vLeft = vgx;
                vRight = vgx + vsx * vw;
            }
        }

        float containedW = columns * GridCardW + (columns - 1) * GridCardPad;
        var infos = new List<CardSelectCardInfo>();
        for (int i = 0; i < cards.Count; i++)
        {
            ScreenPoint? point = null;
            bool visible = false;
            string direction = "";
            if (geometry)
            {
                int col = i % columns;
                int row = i / columns;
                float lx = (gridW - containedW) * 0.5f + GridCardW * 0.5f + col * (GridCardW + GridCardPad);
                float ly = yOffset + GridTopMargin + GridCardH * 0.5f + row * (GridCardH + GridCardPad);
                float vx = gx + sx * lx;
                float vy = gy + sy * ly;
                if (viewport)
                {
                    visible = vy >= vTop + 5 && vy <= vBottom - 5 && vx >= vLeft && vx <= vRight;
                    direction = vy > vBottom ? "below" : vy < vTop ? "above" : "";
                }
                else
                {
                    visible = true;
                }
                if (visible)
                    point = NativeUi.ToClient((vx, vy), _window.ClientRect);
            }

            infos.Add(new CardSelectCardInfo
            {
                Index = i,
                Id = ReadModelEntry(cards[i]),
                Uid = cards[i],
                Upgraded = h.ReadInt(cards[i], "_currentUpgradeLevel") > 0,
                Selected = selected.Contains(cards[i]),
                Visible = visible,
                Direction = direction,
                Screen = point,
            });
        }

        ScreenPoint? gridCenter = viewport && geometry
            ? NativeUi.ToClient(((vLeft + vRight) * 0.5f, (vTop + vBottom) * 0.5f), _window.ClientRect)
            : null;
        int? gridTop = viewport ? NativeUi.ToClient((vLeft, vTop), _window.ClientRect)?.Y : null;
        int? gridBottom = viewport ? NativeUi.ToClient((vLeft, vBottom), _window.ClientRect)?.Y : null;

        // NDeckCardSelectScreen 家族：选满 MaxSelect 即自动弹预览层（OnCardClicked）。
        bool previewActive = kind.StartsWith("NDeck", StringComparison.Ordinal)
                             && prefsRead && max > 0 && selectedCount >= max;
        (ScreenPoint? previewConfirm, ScreenPoint? previewCancel) = previewActive
            ? ReadPreviewButtons(screen, max)
            : (null, null);

        return new CardSelectPayload
        {
            Kind = kind,
            MinSelect = min,
            MaxSelect = max,
            PrefsRead = prefsRead,
            Cancelable = cancelable,
            SelectedCount = selectedCount,
            PreviewActive = previewActive,
            ConfirmEnabled = prefsRead && min != max && selectedCount >= min,
            Cards = infos,
            ConfirmScreen = TryNativeCenter(h.ReadAddr(screen, "_confirmButton")),
            PreviewConfirmScreen = previewConfirm,
            PreviewCancelScreen = previewCancel,
            CancelScreen = TryNativeCenter(h.ReadAddr(screen, "_closeButton")),
            GridTopY = gridTop,
            GridBottomY = gridBottom,
            GridCenter = gridCenter,
        };
    }

    /// <summary>
    /// 预览层确认/取消按钮坐标（按优先级多来源兜底）：
    ///   1. NDeckUpgradeSelectScreen / NDeckEnchantSelectScreen：_single|_multiPreview{Confirm,Cancel}Button
    ///      （按 MaxSelect==1 选 single/multi，另一个兜底）；
    ///   2. 其它 NDeck* / 整组选牌屏：_preview{Confirm,Cancel}Button；
    ///   3. 预览容器里名为 Confirm/Cancel 的原生子节点（容器字段读得到时）；
    ///   4. 主确认 _confirmButton（预览确认与主确认重合的屏）。
    /// 坐标统一走 TryNativeCenter（带客户区范围校验），读不到/越界返回 null，绝不返回窗口外坐标。
    /// </summary>
    private (ScreenPoint? Confirm, ScreenPoint? Cancel) ReadPreviewButtons(ulong screen, int max)
    {
        ClrReadHelper h = _helper!;
        bool single = max == 1;

        ulong confirm = h.ReadAddr(screen, single ? "_singlePreviewConfirmButton" : "_multiPreviewConfirmButton");
        if (confirm == 0)
            confirm = h.ReadAddr(screen, single ? "_multiPreviewConfirmButton" : "_singlePreviewConfirmButton");
        if (confirm == 0)
            confirm = h.ReadAddr(screen, "_previewConfirmButton");

        ulong cancel = h.ReadAddr(screen, single ? "_singlePreviewCancelButton" : "_multiPreviewCancelButton");
        if (cancel == 0)
            cancel = h.ReadAddr(screen, single ? "_multiPreviewCancelButton" : "_singlePreviewCancelButton");
        if (cancel == 0)
            cancel = h.ReadAddr(screen, "_previewCancelButton");

        ScreenPoint? confirmAt = TryNativeCenter(confirm);
        ScreenPoint? cancelAt = TryNativeCenter(cancel);

        if (_readNative is not null && (confirmAt is null || cancelAt is null))
        {
            foreach (string field in new[]
                     {
                         single ? "_upgradeSinglePreviewContainer" : "_upgradeMultiPreviewContainer",
                         single ? "_enchantSinglePreviewContainer" : "_enchantMultiPreviewContainer",
                     })
            {
                ulong container = h.ReadAddr(screen, field);
                ulong native = container != 0 ? NativeUi.NativePtr(h, container) : 0;
                if (native == 0)
                    continue;
                if (confirmAt is null)
                {
                    ulong button = NativeUi.FindDescendant(native, "Confirm", _readNative, 3);
                    if (button != 0)
                        confirmAt = TryNativeCenterOfNative(button);
                }
                if (cancelAt is null)
                {
                    ulong button = NativeUi.FindDescendant(native, "Cancel", _readNative, 3);
                    if (button != 0)
                        cancelAt = TryNativeCenterOfNative(button);
                }
            }
        }

        confirmAt ??= TryNativeCenter(h.ReadAddr(screen, "_confirmButton"));
        return (confirmAt, cancelAt);
    }

    // ---- 原生子节点坐标 -----------------------------------------------------

    /// <summary>容器节点的原生子节点中心（顺序即子节点序）。无原生读取能力时返回空列表。</summary>
    private List<ScreenPoint?> ReadChildrenCenters(ulong container, int expected)
    {
        var result = new List<ScreenPoint?>();
        if (container == 0 || _readNative is null || expected <= 0)
            return result;
        ClrReadHelper h = _helper!;
        ulong native = NativeUi.NativePtr(h, container);
        foreach (ulong child in NativeUi.Children(native, _readNative, Math.Max(expected, 1)))
            result.Add(TryNativeCenterOfNative(child));
        return result;
    }

    /// <summary>
    /// 商店槽位中心：槽自身矩形相对可点区域有偏移（rect 从 0,0 铺到 300×422，Hitbox 却以原点为中心），
    /// 必须点槽内的 "Hitbox" 子节点；读不到再退回槽中心。
    /// </summary>
    private List<ScreenPoint?> ReadSlotCenters(ulong container, int expected)
    {
        var result = new List<ScreenPoint?>();
        if (container == 0 || _readNative is null || expected <= 0)
            return result;
        ClrReadHelper h = _helper!;
        ulong native = NativeUi.NativePtr(h, container);
        foreach (ulong slot in NativeUi.Children(native, _readNative, Math.Max(expected, 1)))
        {
            ulong hitbox = NativeUi.FindDescendant(slot, "Hitbox", _readNative, 3);
            result.Add(TryNativeCenterOfNative(hitbox != 0 ? hitbox : slot));
        }
        return result;
    }

    private ScreenPoint? TrySlotCenter(ulong managedNode)
    {
        if (managedNode == 0 || _readNative is null)
            return null;
        ClrReadHelper h = _helper!;
        ulong native = NativeUi.NativePtr(h, managedNode);
        ulong hitbox = NativeUi.FindDescendant(native, "Hitbox", _readNative, 3);
        return TryNativeCenterOfNative(hitbox != 0 ? hitbox : native);
    }

    private string ReadRelicId(ulong relic)
        => relic == 0 ? "" : ReadModelEntry(relic);
}
