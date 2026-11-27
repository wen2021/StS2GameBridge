namespace GameBridge;

/// <summary>
/// 决策视图（GET /api/observe）：只给"现在要做什么决策"+ 语义化选项 id。
/// 刻意不含坐标、按钮、NXxx 类型名、UI 时序——这些属于执行层（/api/run + /api/act 内部）。
/// </summary>
public sealed record ObserveSnapshot
{
    public bool Ok { get; init; } = true;
    public string? Error { get; init; }

    /// <summary>决策域相位：combat | reward_choice | card_choice | relic_choice | map_choice |
    /// event_choice | shop | rest | treasure | game_over | menu | waiting | unknown。</summary>
    public string Phase { get; init; } = "unknown";
    /// <summary>true=动画/过渡/不是我的回合，唯一正确反应是隔 <see cref="RetryAfterMs"/> 再读一次。</summary>
    public bool Waiting { get; init; }
    public string? WaitingReason { get; init; }
    public int? RetryAfterMs { get; init; }

    /// <summary>该相位是否已有动作实现（false = 只能识别，等 P2/P3/P4）。</summary>
    public bool Supported { get; init; } = true;
    public string? Note { get; init; }

    public List<ObserveOption> Options { get; init; } = new();
    /// <summary>非主选项（如 endturn / skip），同样是可执行 id。</summary>
    public List<ObserveOption> Also { get; init; } = new();
    /// <summary>战斗目标（id=enemy:&lt;uid&gt;，用作 act 的 target）。</summary>
    public List<ObserveOption> Targets { get; init; } = new();

    public ObservePlayer? Player { get; init; }
    /// <summary>phase==combat 时的战斗数值（能量/回合/牌堆计数/自身 power），无坐标。</summary>
    public ObserveCombat? Combat { get; init; }
    public RunMeta? Run { get; init; }

    /// <summary>phase==map_choice 时的整张有向图（无坐标）。</summary>
    public MapGraph? Graph { get; init; }

    /// <summary>调试用：底层屏幕枚举，决策层应忽略。</summary>
    public string? Screen { get; init; }

    public static ObserveSnapshot Failure(string error) => new() { Ok = false, Error = error, Phase = "unknown" };
}

public sealed record ObserveOption
{
    /// <summary>动作 id：reward:&lt;type&gt;:&lt;index&gt; / card:&lt;i&gt; / play:&lt;uid&gt; / enemy:&lt;uid&gt; / skip / endturn。</summary>
    public string Id { get; init; } = "";
    public string Kind { get; init; } = "";
    public string Label { get; init; } = "";
    public bool Enabled { get; init; } = true;
    public Dictionary<string, object?>? Data { get; init; }
}

/// <summary>决策层的玩家视图：只留决策要用的数值，剥掉坐标等 UI 字段。</summary>
public sealed record ObservePlayer
{
    public string Character { get; init; } = "";
    public int Hp { get; init; }
    public int MaxHp { get; init; }
    public int Block { get; init; }
    public int Gold { get; init; }
    public int MaxPotionSlots { get; init; }
    public List<RelicInfo> Relics { get; init; } = new();
    public List<PotionInfo> Potions { get; init; } = new();
    public int DeckCount { get; init; }
    public List<ObserveCard> Deck { get; init; } = new();
}

public sealed record ObserveCard
{
    public string Id { get; init; } = "";
    public bool Upgraded { get; init; }
}

/// <summary>决策视图的战斗数值：够做费用/牌堆/修正规划，不含手牌与敌人详情（那些在 options/targets）。</summary>
public sealed record ObserveCombat
{
    public int Turn { get; init; }
    public int Energy { get; init; }
    public int MaxEnergy { get; init; }
    public PileSnapshot Piles { get; init; } = new();
    public List<PowerSnapshot> Powers { get; init; } = new();
}

/// <summary>决策视图中的地图（有向图，无坐标/无 UI 概念）。</summary>
public sealed record MapGraph
{
    public string? Current { get; init; }
    public string? Start { get; init; }
    public string? Boss { get; init; }
    public List<string> Visited { get; init; } = new();
    public List<MapGraphNode> Nodes { get; init; } = new();
}

public sealed record MapGraphNode
{
    public string Id { get; init; } = "";
    public int Col { get; init; }
    public int Row { get; init; }
    public string Type { get; init; } = "";
    public bool Reachable { get; init; }
    public bool Visited { get; init; }
    public List<string> Children { get; init; } = new();
}

/// <summary>把执行层快照（<see cref="RunSnapshot"/>）翻译成决策视图。零额外读取。</summary>
public static class ObserveView
{
    public static ObserveSnapshot Build(RunSnapshot run)
    {
        if (!run.Ok)
            return ObserveSnapshot.Failure(run.Error ?? "run read failed");

        // 过渡优先：此刻任何屏幕结论都不可信。
        if (run.Flags.Transition)
            return Waiting(run, "transition", 300);

        switch (run.Screen)
        {
            case "combat":
                return BuildCombat(run);
            case "combat_post":
                return Waiting(run, "combat_post", 400);
            case "rewards":
                return BuildRewards(run);
            case "card_reward":
                return BuildCardChoice(run);
            case "card_select":
                return BuildCardSelect(run);
            case "relic_select":
                return BuildRelicSelect(run);
            case "map":
                return BuildMap(run);
            case "event":
                return BuildEvent(run);
            case "event_combat":
                // 事件内嵌战斗：已开打时就是普通战斗决策；尚未开打则仍是对白/选项。
                return run.Combat is { InCombat: true } ? BuildCombat(run) : BuildEvent(run);
            case "shop":
                return BuildShop(run);
            case "rest":
                return BuildRest(run);
            case "treasure":
                return BuildTreasure(run);
            case "game_over":
                return BuildGameOver(run);
            case "menu":
            case "menu.submenu":
            case "menu.patch_notes":
                return Unsupported(run, "menu", "main menu is out of scope");
            default:
                return Waiting(run, run.Screen, 500);
        }
    }

    /// <summary>剥掉 UI 字段（牌组卡的 screen 等）后的玩家视图。</summary>
    private static ObservePlayer? Me(RunSnapshot run)
    {
        RunPlayer? p = run.Player;
        if (p is null)
            return null;
        return new ObservePlayer
        {
            Character = p.Character,
            Hp = p.Hp,
            MaxHp = p.MaxHp,
            Block = p.Block,
            Gold = p.Gold,
            MaxPotionSlots = p.MaxPotionSlots,
            Relics = p.Relics,
            Potions = p.Potions,
            DeckCount = p.DeckCount,
            Deck = p.Deck.Select(c => new ObserveCard { Id = c.Id, Upgraded = c.Upgraded }).ToList(),
        };
    }

    private static ObserveSnapshot Waiting(RunSnapshot run, string reason, int retryAfterMs) => new()    {
        Ok = true,
        Phase = "waiting",
        Waiting = true,
        WaitingReason = reason,
        RetryAfterMs = retryAfterMs,
        Player = Me(run),
        Run = run.Run,
        Screen = run.Screen,
    };

    private static ObserveSnapshot Unsupported(RunSnapshot run, string phase, string note) => new()
    {
        Ok = true,
        Phase = phase,
        Supported = false,
        Note = note,
        Player = Me(run),
        Run = run.Run,
        Screen = run.Screen,
    };

    private static ObserveSnapshot BuildCombat(RunSnapshot run)
    {
        CombatSnapshot? combat = run.Combat;
        if (combat is null || !combat.InCombat)
            return Waiting(run, "combat_loading", 300);
        if (!combat.PlayerTurn)
            return Waiting(run, "not_my_turn", 300);

        var options = new List<ObserveOption>();
        foreach (CardSnapshot card in combat.Hand)
        {
            options.Add(new ObserveOption
            {
                Id = $"play:{card.Uid}",
                Kind = "card",
                Label = card.Id,
                Enabled = card.Playable,
                Data = new Dictionary<string, object?>
                {
                    ["cost"] = card.CurrentCost,
                    ["damage"] = card.Damage,
                    ["block"] = card.Block,
                    ["target"] = card.Target,
                    ["upgraded"] = card.Upgraded,
                },
            });
        }

        var targets = combat.Enemies
            .Where(e => e.Alive)
            .Select(e => new ObserveOption
            {
                Id = $"enemy:{e.Uid}",
                Kind = "enemy",
                Label = e.Id,
                Data = new Dictionary<string, object?>
                {
                    ["hp"] = e.Hp,
                    ["maxHp"] = e.MaxHp,
                    ["block"] = e.Block,
                    ["powers"] = e.Powers,
                    ["intent"] = e.Intent?.Type,
                    ["intentValue"] = e.Intent?.Value,
                    ["intentHits"] = e.Intent?.Hits,
                    // total 仅当单段与段数都已知时给出；未知不猜。
                    ["intentTotal"] = e.Intent?.Value is int v && e.Intent.Hits is int n ? v * n : null,
                },
            })
            .ToList();

        return new ObserveSnapshot
        {
            Ok = true,
            Phase = "combat",
            Options = options,
            Targets = targets,
            Combat = combat.Player is null
                ? null
                : new ObserveCombat
                {
                    Turn = combat.Turn,
                    Energy = combat.Player.Energy,
                    MaxEnergy = combat.Player.MaxEnergy,
                    Piles = combat.Piles,
                    Powers = combat.Player.Powers,
                },
            Also = new List<ObserveOption> { new() { Id = "endturn", Kind = "endturn", Label = "endTurn" } },
            Player = Me(run),
            Run = run.Run,
            Screen = run.Screen,
        };
    }

    private static ObserveSnapshot BuildRelicSelect(RunSnapshot run)
    {
        RelicSelectPayload? p = run.RelicSelect;
        if (p is null)
            return Waiting(run, "relic_select_loading", 400);

        var options = new List<ObserveOption>();
        foreach (RelicChoiceInfo r in p.Relics)
        {
            options.Add(new ObserveOption
            {
                Id = $"relic:{r.Index}",
                Kind = "relic_choice",
                Label = r.Id,
                Enabled = true,
                Data = new Dictionary<string, object?>
                {
                    ["index"] = r.Index,
                    ["id"] = r.Id,
                },
            });
        }

        return new ObserveSnapshot
        {
            Ok = true,
            Phase = "relic_choice",
            Options = options,
            Also = new List<ObserveOption>
            {
                new() { Id = "relic:skip", Kind = "skip", Label = "skipRelic" },
            },
            Player = Me(run),
            Run = run.Run,
            Screen = run.Screen,
        };
    }

    private static ObserveSnapshot BuildGameOver(RunSnapshot run)
    {
        GameOverPayload? p = run.GameOver;
        bool? win = run.End?.Win;

        var options = new List<ObserveOption>();
        if (p?.ContinueScreen is not null)
            options.Add(new ObserveOption
            {
                Id = "game_over:continue",
                Kind = "confirm",
                Label = "continue",
                Data = new Dictionary<string, object?> { ["win"] = win },
            });
        if (p?.MainMenuScreen is not null)
            options.Add(new ObserveOption { Id = "game_over:main_menu", Kind = "cancel", Label = "mainMenu" });

        return new ObserveSnapshot
        {
            Ok = true,
            Phase = "game_over",
            Options = options,
            Player = Me(run),
            Run = run.Run,
            Screen = run.Screen,
        };
    }

    private static ObserveSnapshot BuildCardSelect(RunSnapshot run)
    {
        CardSelectPayload? p = run.CardSelect;
        if (p is null)
            return Waiting(run, "card_select_loading", 400);

        var options = new List<ObserveOption>();
        if (p.Bundles.Count > 0)
        {
            foreach (CardSelectBundleInfo b in p.Bundles)
            {
                options.Add(new ObserveOption
                {
                    Id = $"card_select:{b.Index}",
                    Kind = "card_select_bundle",
                    Label = string.Join("+", b.CardIds),
                    Enabled = !p.PreviewActive,
                    Data = new Dictionary<string, object?>
                    {
                        ["index"] = b.Index,
                        ["cards"] = b.CardIds,
                    },
                });
            }
        }
        else
        {
            foreach (CardSelectCardInfo c in p.Cards)
            {
                options.Add(new ObserveOption
                {
                    Id = $"card_select:{c.Index}",
                    Kind = "card_select_card",
                    Label = string.IsNullOrEmpty(c.Id) ? $"card{c.Index}" : c.Id + (c.Upgraded ? "+" : ""),
                    Enabled = !p.PreviewActive
                              && (!p.PrefsRead || c.Selected || p.SelectedCount < p.MaxSelect),
                    Data = new Dictionary<string, object?>
                    {
                        ["index"] = c.Index,
                        ["id"] = c.Id,
                        ["upgraded"] = c.Upgraded,
                        ["selected"] = c.Selected,
                    },
                });
            }
        }

        var also = new List<ObserveOption>();
        if (p.PreviewActive || p.ConfirmEnabled)
            also.Add(new ObserveOption { Id = "card_select:confirm", Kind = "confirm", Label = "confirmSelection" });
        if (p.Cancelable)
            also.Add(new ObserveOption { Id = "card_select:cancel", Kind = "cancel", Label = "cancelSelection" });
        if (p.CanSkip)
            also.Add(new ObserveOption { Id = "card_select:skip", Kind = "skip", Label = "skipSelection" });

        return new ObserveSnapshot
        {
            Ok = true,
            Phase = "card_choice",
            Options = options,
            Also = also,
            Player = Me(run),
            Run = run.Run,
            Screen = run.Screen,
        };
    }

    private static ObserveSnapshot BuildMap(RunSnapshot run)
    {
        MapSnapshot? map = run.Map;
        if (map is null || !map.Ok)
            return Unsupported(run, "map_choice", "map payload unavailable");
        if (!map.IsOpen)
            return Waiting(run, "map_closed", 300);
        if (map.IsTraveling)
            return Waiting(run, "map_traveling", 300);

        var options = new List<ObserveOption>();
        foreach (MapNode node in map.Nodes.Where(n => n.Reachable))
        {
            options.Add(new ObserveOption
            {
                Id = $"map:{node.Id}",
                Kind = "map",
                Label = node.Type,
                Data = new Dictionary<string, object?>
                {
                    ["row"] = node.Row,
                    ["col"] = node.Col,
                    ["type"] = node.Type,
                    ["visited"] = node.Visited,
                },
            });
        }

        var graph = new MapGraph
        {
            Current = map.Current,
            Start = map.Start,
            Boss = map.Boss,
            Visited = map.Visited,
            Nodes = map.Nodes
                .Select(n => new MapGraphNode
                {
                    Id = n.Id,
                    Col = n.Col,
                    Row = n.Row,
                    Type = n.Type,
                    Reachable = n.Reachable,
                    Visited = n.Visited,
                    Children = n.Children,
                })
                .ToList(),
        };

        return new ObserveSnapshot
        {
            Ok = true,
            Phase = "map_choice",
            Options = options,
            Graph = graph,
            Player = Me(run),
            Run = run.Run,
            Screen = run.Screen,
        };
    }

    private static ObserveSnapshot BuildRewards(RunSnapshot run)
    {
        RewardsPayload? rewards = run.Rewards;
        var options = new List<ObserveOption>();

        if (rewards is not null)
        {
            foreach (RewardItem item in rewards.Items.Where(i => i.Clickable))
            {
                options.Add(new ObserveOption
                {
                    Id = $"reward:{item.Type}:{item.Index}",
                    Kind = "reward",
                    Label = item.Type,
                    Data = RewardData(item),
                });
            }
        }

        var also = new List<ObserveOption>();
        if (rewards is null || !rewards.DisallowSkipping)
            also.Add(new ObserveOption { Id = "skip", Kind = "skip", Label = "skipOrProceed" });

        return new ObserveSnapshot
        {
            Ok = true,
            Phase = "reward_choice",
            Options = options,
            Also = also,
            Player = Me(run),
            Run = run.Run,
            Screen = run.Screen,
        };
    }

    private static Dictionary<string, object?> RewardData(RewardItem item)
    {
        var data = new Dictionary<string, object?> { ["type"] = item.Type };
        if (item.Gold is not null)
            data["gold"] = item.Gold;
        if (item.Cards is not null)
            data["cards"] = item.Cards.Select(c => c.Id).ToList();
        if (item.Relic is not null)
            data["relic"] = item.Relic;
        if (item.Potion is not null)
            data["potion"] = item.Potion;
        if (item.Card is not null)
            data["card"] = item.Card;
        if (item.Children is not null)
            data["children"] = item.Children.Select(c => c.Type).ToList();
        return data;
    }

    private static ObserveSnapshot BuildCardChoice(RunSnapshot run)
    {
        CardRewardPayload? payload = run.CardReward;
        var options = new List<ObserveOption>();
        if (payload is not null)
        {
            for (int i = 0; i < payload.Options.Count; i++)
            {
                RunCardInfo card = payload.Options[i];
                options.Add(new ObserveOption
                {
                    Id = $"card:{i}",
                    Kind = "card",
                    Label = card.Id,
                    Data = new Dictionary<string, object?> { ["id"] = card.Id, ["upgraded"] = card.Upgraded },
                });
            }
        }

        return new ObserveSnapshot
        {
            Ok = true,
            Phase = "card_choice",
            Options = options,
            Player = Me(run),
            Run = run.Run,
            Screen = run.Screen,
        };
    }

    // ---- P3 四屏 -------------------------------------------------------------

    private static ObserveSnapshot BuildEvent(RunSnapshot run)
    {
        EventPayload? payload = run.Event;
        if (payload is null)
            return Waiting(run, "event_loading", 400);
        // 对白态：事件未结束且还没有选项（文本/动画播放中，唯一正确反应是等）。
        if (!payload.IsFinished && payload.Options.Count == 0)
            return Waiting(run, "event_dialogue", 600);

        var options = new List<ObserveOption>();
        foreach (EventOptionInfo o in payload.Options)
        {
            options.Add(new ObserveOption
            {
                Id = $"event:{o.Index}",
                Kind = o.Proceed ? "proceed" : "event_option",
                Label = o.TextKey.Length > 0 ? o.TextKey : o.TitleKey,
                Enabled = !o.Locked,
                Data = new Dictionary<string, object?>
                {
                    ["index"] = o.Index,
                    ["textKey"] = o.TextKey,
                    ["titleKey"] = o.TitleKey,
                    ["locked"] = o.Locked,
                    ["proceed"] = o.Proceed,
                    ["chosen"] = o.Chosen,
                    ["relic"] = o.Relic,
                },
            });
        }

        return new ObserveSnapshot
        {
            Ok = true,
            Phase = "event_choice",
            Options = options,
            Note = payload.Kind == "default" ? null : payload.Kind,
            Player = Me(run),
            Run = run.Run,
            Screen = run.Screen,
        };
    }

    private static ObserveSnapshot BuildShop(RunSnapshot run)
    {
        ShopPayload? payload = run.Shop;
        if (payload is null)
            return Waiting(run, "shop_loading", 400);
        if (!payload.IsOpen)
        {
            // 货架未展开：唯一动作是点商人打开（点开后条目才可买）。
            return new ObserveSnapshot
            {
                Ok = true,
                Phase = "shop",
                Options = new List<ObserveOption>
                {
                    new() { Id = "shop:open", Kind = "open", Label = "merchant", Enabled = payload.OpenScreen is not null },
                },
                Player = Me(run),
                Run = run.Run,
                Screen = run.Screen,
            };
        }

        var options = new List<ObserveOption>();
        foreach (ShopEntryInfo e in payload.Entries.Where(x => x.Stocked))
        {
            options.Add(new ObserveOption
            {
                Id = $"shop:{e.Index}",
                Kind = e.Category,
                Label = e.Item,
                Enabled = e.EnoughGold,
                Data = new Dictionary<string, object?>
                {
                    ["category"] = e.Category,
                    ["item"] = e.Item,
                    ["cost"] = e.Cost,
                    ["enoughGold"] = e.EnoughGold,
                },
            });
        }

        return new ObserveSnapshot
        {
            Ok = true,
            Phase = "shop",
            Options = options,
            Also = new List<ObserveOption> { new() { Id = "shop:leave", Kind = "leave", Label = "leave" } },
            Player = Me(run),
            Run = run.Run,
            Screen = run.Screen,
        };
    }

    private static ObserveSnapshot BuildRest(RunSnapshot run)
    {
        RestPayload? payload = run.Rest;
        if (payload is null)
            return Waiting(run, "rest_loading", 400);

        var options = new List<ObserveOption>();
        foreach (RestOptionInfo o in payload.Options)
        {
            options.Add(new ObserveOption
            {
                Id = $"rest:{o.OptionId}",
                Kind = "rest",
                Label = o.OptionId,
                Enabled = o.Enabled,
                Data = new Dictionary<string, object?> { ["index"] = o.Index, ["optionId"] = o.OptionId },
            });
        }

        var also = new List<ObserveOption>();
        if (options.Count == 0 && payload.ProceedScreen is not null)
            also.Add(new ObserveOption { Id = "rest:skip", Kind = "skip", Label = "leave" });

        return new ObserveSnapshot
        {
            Ok = true,
            Phase = "rest",
            Options = options,
            Also = also,
            Player = Me(run),
            Run = run.Run,
            Screen = run.Screen,
        };
    }

    private static ObserveSnapshot BuildTreasure(RunSnapshot run)
    {
        TreasurePayload? payload = run.Treasure;
        if (payload is null)
            return Waiting(run, "treasure_loading", 400);

        var options = new List<ObserveOption>();
        if (payload.RelicCollectionOpen)
        {
            foreach (TreasureRelicInfo r in payload.Relics)
            {
                options.Add(new ObserveOption
                {
                    Id = $"treasure:relic:{r.Index}",
                    Kind = "relic",
                    Label = r.Id,
                    Data = new Dictionary<string, object?> { ["index"] = r.Index, ["relic"] = r.Id },
                });
            }
        }
        else if (payload.ChestScreen is not null)
        {
            options.Add(new ObserveOption { Id = "treasure:open", Kind = "open", Label = "chest" });
        }

        var also = new List<ObserveOption>();
        // Skip 按钮开箱后延迟 2.5s 才可用（ProceedButton 文案切到 Skip 且状态=2）。
        if (payload.ProceedState == 2 && payload.ProceedIsSkip)
            also.Add(new ObserveOption { Id = "treasure:skip", Kind = "skip", Label = "skip" });
        if (payload.ProceedState >= 3)
            also.Add(new ObserveOption { Id = "treasure:proceed", Kind = "proceed", Label = "proceed" });

        return new ObserveSnapshot
        {
            Ok = true,
            Phase = "treasure",
            Options = options,
            Also = also,
            Player = Me(run),
            Run = run.Run,
            Screen = run.Screen,
        };
    }
}
