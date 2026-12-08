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
    /// event_choice | shop | rest | treasure | game_over | menu | character_select | pause | modal | waiting | unknown。</summary>
    public string Phase { get; init; } = "unknown";
    /// <summary>true=此刻返回的 options/also 中的动作可立即执行；
    /// false=游戏处于过渡态（动画/抽牌/敌人行动/加载），任何动作都不该发，
    /// 应等 <see cref="RetryAfterMs"/> 后重读。这是"现在能不能操作"的唯一判据。</summary>
    public bool Interactive { get; init; }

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
    /// <summary>多人局队友（单人/非战斗为 []）。放顶层：waiting 相位不带 combat 块时也要能看到队友状态。</summary>
    public List<AllySnapshot> Allies { get; init; } = new();
    /// <summary>phase==combat 时的战斗数值（能量/回合/牌堆计数/自身 power），无坐标。</summary>
    public ObserveCombat? Combat { get; init; }
    public RunMeta? Run { get; init; }

    /// <summary>phase==map_choice 时的整张有向图（无坐标）。</summary>
    public MapGraph? Graph { get; init; }

    /// <summary>phase==menu / character_select 时的主菜单层信息（无坐标）。</summary>
    public ObserveMenu? Menu { get; init; }

    /// <summary>
    /// staleness token：act 时原样带回，世界已变则直接 stale_choice（不点空一次）。
    /// **字符串（"0x…"）**：内部是 53 位哈希，用 JSON number 输出会被 JS 丢精度，原样回传必然 stale。
    /// </summary>
    public string? StateVersion { get; init; }

    /// <summary>与 <see cref="StateVersion"/> 同值的数值形式（过渡期保留一轮；新调用方请用字符串）。</summary>
    public long? StateVersionNumber { get; init; }

    /// <summary>可判别的失败码（见 <see cref="Codes"/>）；ok=true 时为 null。</summary>
    public string? Code { get; init; }

    /// <summary>调试用：底层屏幕枚举，决策层应忽略。</summary>
    public string? Screen { get; init; }

    public static ObserveSnapshot Failure(string error, string? code = null) => new()
    {
        Ok = false,
        Error = error,
        Code = code,
        Phase = "unknown",
    };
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
    /// <summary>卡牌实例地址（0 = 读不到）。可用于 /api/card-text?uid= 查当前数值文本。</summary>
    public ulong Uid { get; init; }
}

/// <summary>决策视图的战斗数值：够做费用/牌堆/修正规划，不含手牌与敌人详情（那些在 options/targets）。</summary>
public sealed record ObserveCombat
{
    public int Turn { get; init; }
    /// <summary>游戏自己的回合状态机（PlayerTurnPhase）：0=None 1=Start 2=AutoPrePlay
    /// 3=Play（唯一可手动出牌）4=AutoPostPlay 5=End。是否可操作由它判定，不依赖时间。</summary>
    public int Phase { get; init; }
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
    /// <summary>游戏点状态：Travelable | Traveled | Untravelable | None（None 多为读不到，别当可走）。</summary>
    public string State { get; init; } = "";
    public bool Reachable { get; init; }
    public bool Visited { get; init; }
    public List<string> Children { get; init; } = new();
}

/// <summary>决策视图中的主菜单层信息：层 + 已选角色 + 能否开局（无坐标）。</summary>
public sealed record ObserveMenu
{
    /// <summary>main | singleplayer | character_select | patch_notes | modal | other | unknown。
    /// 默认必须是 unknown（fail-closed）：读不到就不能假装在主菜单本体，否则会拿主菜单坐标去点子菜单。</summary>
    public string Layer { get; init; } = "unknown";
    public bool HasSavedRun { get; init; }
    public string? SelectedCharacter { get; init; }
    public bool CanConfirm { get; init; }
    public int Ascension { get; init; }
}

/// <summary>把执行层快照（<see cref="RunSnapshot"/>）翻译成决策视图。零额外读取。</summary>
public static class ObserveView
{
    /// <summary>
    /// <paramref name="localize"/> = (table, key) → 本地化文本（读不到返回 null）。
    /// 只用于短文本（角色名 / 卡牌奖励替代按钮名）；不传则回落到模型 id。
    /// </summary>
    public static ObserveSnapshot Build(RunSnapshot run, Func<string, string, string?>? localize = null)
    {
        ObserveSnapshot snap = BuildPhase(run, localize);
        long? version = run.Ok ? Version(run) : null;
        return snap with
        {
            // 过渡态/未支持/没有可执行动作 → 不可交互。调用方只看这一个字段，不必自己推断时序。
            Interactive = snap.Ok && !snap.Waiting && snap.Supported
                          && (snap.Options.Any(o => o.Enabled) || snap.Also.Any(o => o.Enabled)),
            StateVersion = version is { } v ? StateVersionHex(v) : null,
            StateVersionNumber = version,
            // 队友在任何相位都稳定输出（含 waiting/非战斗），单人局为空数组。
            Allies = run.Combat?.Allies ?? new List<AllySnapshot>(),
        };
    }

    /// <summary>版本号 → 十六进制字符串（与 <see cref="ParseVersion"/> 对称）。</summary>
    public static string StateVersionHex(long version) => "0x" + version.ToString("x");

    /// <summary>解析调用方带回的版本号：支持 "0x…" 十六进制与十进制；空/非法返回 null。</summary>
    public static long? ParseVersion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        string s = text.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            return ulong.TryParse(s[2..], System.Globalization.NumberStyles.HexNumber, null, out ulong hex)
                ? (long)(hex & ((1UL << 53) - 1))
                : null;
        }

        return long.TryParse(s, out long dec) ? dec : null;
    }

    private static ObserveSnapshot BuildPhase(RunSnapshot run, Func<string, string, string?>? localize)
    {
        if (!run.Ok)
        {
            // 附加失败 ≠ 读取失败：前者说明游戏没开/已退出，调用方应该等而不是重试动作。
            return ObserveSnapshot.Failure(run.Error ?? "run read failed",
                run.Attached ? Codes.StateReadFailed : Codes.GameProcessMissing);
        }

        // 过渡优先：此刻任何屏幕结论都不可信。
        if (run.Flags.Transition)
            return Waiting(run, "transition", 300);

        switch (run.Screen)
        {
            case "combat":
                return BuildCombat(run);
            case "hand_select":
                return BuildHandSelect(run);
            case "combat_post":
                return Waiting(run, "combat_post", 400);
            case "rewards":
                return BuildRewards(run);
            case "card_reward":
                return BuildCardChoice(run, localize);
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
            case "menu.modal":
                return BuildMenu(run);
            case "menu.character_select":
                return BuildCharacterSelect(run, localize);
            case "pause":
                return BuildPause(run);
            case "modal":
                return BuildModal(run);
            default:
                return Waiting(run, run.Screen, 500);
        }
    }

    /// <summary>暂停菜单：选项 id = pause:&lt;button&gt;（resume/settings/give_up/...）。</summary>
    private static ObserveSnapshot BuildPause(RunSnapshot run)
    {
        PausePayload? pause = run.Pause;
        if (pause is null || pause.Buttons.Count == 0)
            return Waiting(run, "pause_loading", 250);

        var options = new List<ObserveOption>();
        foreach (MenuButtonInfo b in pause.Buttons)
        {
            if (!b.Visible || b.Screen is null)
                continue;
            options.Add(new ObserveOption
            {
                Id = $"pause:{b.Id}",
                Kind = "pause",
                Label = b.Label,
                Enabled = b.Enabled,
            });
        }

        return new ObserveSnapshot
        {
            Ok = true,
            Phase = "pause",
            Options = options,
            Player = Me(run),
            Run = run.Run,
            Screen = run.Screen,
        };
    }

    /// <summary>通用确认弹窗：选项 id = modal:yes / modal:no。</summary>
    private static ObserveSnapshot BuildModal(RunSnapshot run)
    {
        ModalPayload? modal = run.Modal;
        var also = new List<ObserveOption>();
        if (modal?.Yes is not null)
            also.Add(new ObserveOption { Id = "modal:yes", Kind = "confirm", Label = "yes" });
        if (modal?.No is not null)
            also.Add(new ObserveOption { Id = "modal:no", Kind = "cancel", Label = "no" });

        return new ObserveSnapshot
        {
            Ok = true,
            Phase = "modal",
            Also = also,
            Player = Me(run),
            Run = run.Run,
            Screen = run.Screen,
        };
    }

    /// <summary>主菜单族（含子菜单/补丁说明/确认弹窗）：选项 id = menu:&lt;button&gt;。</summary>
    private static ObserveSnapshot BuildMenu(RunSnapshot run)
    {
        MenuPayload? menu = run.Menu;
        if (menu is null)
            return Waiting(run, "menu_loading", 250);
        // fail-closed：层未知 = 不知道该点哪一层，宁可不给选择。
        if (menu.Layer == "unknown")
            return Waiting(run, "menu_layer_unknown", 250);

        var options = new List<ObserveOption>();
        foreach (MenuButtonInfo b in menu.Buttons)
        {
            if (!b.Visible || b.Screen is null)
                continue;
            options.Add(new ObserveOption
            {
                Id = $"menu:{b.Id}",
                Kind = "menu",
                Label = b.Label,
                Enabled = b.Enabled,
            });
        }

        return new ObserveSnapshot
        {
            Ok = true,
            Phase = "menu",
            Options = options,
            Menu = MenuInfo(menu),
            Player = Me(run),
            Run = run.Run,
            Screen = run.Screen,
        };
    }

    /// <summary>角色选择屏：选项 id = char:&lt;index&gt;；also 里给 char:confirm / char:back。
    /// label/data.name 用 characters 表 &lt;ID&gt;.title 的本地化名称；data.id 是真实模型 id。</summary>
    private static ObserveSnapshot BuildCharacterSelect(RunSnapshot run, Func<string, string, string?>? localize)
    {
        MenuPayload? menu = run.Menu;
        if (menu is null)
            return Waiting(run, "character_select_loading", 250);

        MenuButtonInfo? confirm = menu.Buttons.FirstOrDefault(b => b.Id == "confirm" && b.Visible);
        MenuButtonInfo? back = menu.Buttons.FirstOrDefault(b => b.Id == "back" && b.Visible);

        static List<ObserveOption> AlsoOptions(MenuPayload menu, MenuButtonInfo? confirm, MenuButtonInfo? back)
        {
            var also = new List<ObserveOption>();
            if (confirm?.Screen is not null)
                also.Add(new ObserveOption
                {
                    Id = "char:confirm",
                    Kind = "confirm",
                    Label = "embark",
                    Enabled = menu.CanConfirm,
                });
            if (back?.Screen is not null)
                also.Add(new ObserveOption { Id = "char:back", Kind = "back", Label = "back" });
            return also;
        }

        if (menu.Characters.Count == 0)
        {
            // 角色列表读不到但确认键可点：至少给出 char:confirm（当前已选角色可开局），
            // 别让整屏不可交互；两者都没有才按"加载中/读不到"等待。
            if (menu.CanConfirm && confirm?.Screen is not null)
            {
                return new ObserveSnapshot
                {
                    Ok = true,
                    Phase = "character_select",
                    Also = AlsoOptions(menu, confirm, back),
                    Menu = MenuInfo(menu),
                    Player = Me(run),
                    Run = run.Run,
                    Screen = run.Screen,
                };
            }

            // 容器里已有按钮却解析不出角色 = 读不到（不是加载中）：换一个明确原因，
            // 调用方才能止损/上报，而不是无限静默等待。
            return menu.CharactersUnreadable
                ? Waiting(run, "character_select_unreadable", 2000)
                : Waiting(run, "character_select_loading", 250);
        }

        var options = new List<ObserveOption>();
        foreach (MenuCharacterInfo c in menu.Characters)
        {
            // 角色 id 来自模型（IRONCLAD / RANDOM_CHARACTER…），不是 char<i>；名称走 characters 表。
            string? localized = c.Id.Length > 0 ? localize?.Invoke("characters", c.Id + ".title") : null;
            string label = !string.IsNullOrEmpty(localized) ? localized
                : c.Id.Length > 0 ? c.Id
                : c.Random ? "random" : $"char{c.Index}";
            options.Add(new ObserveOption
            {
                Id = $"char:{c.Index}",
                Kind = "character",
                Label = label,
                Enabled = !c.Locked && c.Screen is not null,
                Data = new Dictionary<string, object?>
                {
                    ["index"] = c.Index,
                    ["id"] = c.Id,
                    ["name"] = label,
                    ["locked"] = c.Locked,
                    ["selected"] = c.Selected,
                    ["random"] = c.Random,
                },
            });
        }

        return new ObserveSnapshot
        {
            Ok = true,
            Phase = "character_select",
            Options = options,
            Also = AlsoOptions(menu, confirm, back),
            Menu = MenuInfo(menu),
            Player = Me(run),
            Run = run.Run,
            Screen = run.Screen,
        };
    }

    /// <summary>staleness token：屏幕/房间/轮次/奖励集/菜单层/选中角色 任一变化即变。
    /// 它不是"一致性证明"（只读 + 不挂起做不到原子快照），而是"世界有没有变"的廉价信号：
    /// 循环拿着旧 version 来 act 时，可以直接判 stale_choice，不必先点空一次。
    /// 对外以十六进制字符串输出（见 <see cref="StateVersionHex"/>），避免 JS 53 位精度问题。</summary>
    public static long Version(RunSnapshot run)
    {
        var parts = new List<string> { run.Screen, run.ScreenDetail ?? "" };
        if (run.Combat is { } c)
        {
            parts.Add($"c:{c.Turn}/{c.Phase}/{c.InCombat}");
            parts.Add($"h:{string.Join(",", c.Hand.Select(x => $"{x.Slot}:{x.Uid}"))}");
            parts.Add($"e:{string.Join(",", c.Enemies.Select(x => $"{x.Uid}={x.Hp}"))}");
            parts.Add($"a:{string.Join(",", c.Allies.Select(x => $"{x.NetId}={x.Hp}/{x.Block}"))}");
            parts.Add($"p:{c.Player?.Hp}/{c.Player?.Energy}/{c.Player?.Block}");
        }
        if (run.Combat is null)
            parts.Add($"p:{run.Player?.Hp}/{run.Player?.Gold}/pot:{run.Player?.Potions.Count}");
        if (run.Rewards is { } r)
            parts.Add($"r:{r.SetId}/{r.ButtonsLeft}/{r.Items.Count}");
        if (run.CardReward is { } cr)
            parts.Add($"cr:{string.Join(",", cr.Options.Select(o => o.Id))}"
                      + $"/alt:{string.Join(",", cr.Alternatives.Select(a => a.OptionId))}");
        if (run.CardSelect is { } cs)
            parts.Add($"cs:{cs.SelectedCount}/{cs.PreviewActive}/{string.Join(",", cs.Cards.Select(x => x.Index))}");
        if (run.RelicSelect is { } rs)
            parts.Add($"rs:{string.Join(",", rs.Relics.Select(x => x.Id))}");
        if (run.Event is { } ev)
            parts.Add($"ev:{ev.IsFinished}/{string.Join(",", ev.Options.Select(o => o.TextKey))}");
        if (run.Shop is { } sh)
            parts.Add($"sh:{sh.IsOpen}/{string.Join(",", sh.Entries.Select(x => $"{x.Index}={x.Stocked}"))}");
        if (run.Rest is { } re)
            parts.Add($"re:{string.Join(",", re.Options.Select(o => o.OptionId))}");
        if (run.Treasure is { } tr)
            parts.Add($"tr:{tr.RelicCollectionOpen}/{tr.ProceedState}");
        if (run.Map is { } mp)
            parts.Add($"mp:{mp.Current}/{string.Join(",", mp.Reachable)}");
        if (run.Menu is { } m)
            parts.Add($"m:{m.Layer}/{m.LayerType}/{m.SelectedCharacter}/{m.Buttons.Count}/{m.Characters.Count}");
        if (run.Pause is { } pa)
            parts.Add($"pa:{string.Join(",", pa.Buttons.Select(b => $"{b.Id}={b.Enabled}"))}");

        // FNV-1a：稳定、无分配、跨进程一致（只用于相等比较）。
        const ulong offset = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;
        ulong hash = offset;
        foreach (char ch in string.Join("|", parts))
        {
            hash ^= ch;
            hash *= prime;
        }
        // 只做相等比较：截到 53 位保证 JSON 数字在 JS 安全整数范围内，否则 JS 丢精度后回传必不等 →
        // 永久 stale_choice（动作全被拒）。
        return (long)(hash & ((1UL << 53) - 1));
    }

    private static ObserveMenu MenuInfo(MenuPayload menu) => new()
    {
        Layer = menu.Layer,
        HasSavedRun = menu.HasSavedRun,
        SelectedCharacter = menu.SelectedCharacter,
        CanConfirm = menu.CanConfirm,
        Ascension = menu.Ascension,
    };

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
            Deck = p.Deck.Select(c => new ObserveCard { Id = c.Id, Upgraded = c.Upgraded, Uid = c.Uid }).ToList(),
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

    /// <summary>把 PlayerTurnPhase 数字翻成可读的等待原因，让调用方知道卡在哪个阶段。</summary>
    private static string PhaseReason(int phase) => phase switch
    {
        1 => "turn_start",
        2 => "auto_pre_play",
        4 => "auto_post_play",
        5 => "turn_end",
        _ => $"phase_{phase}",
    };

    private static ObserveSnapshot BuildCombat(RunSnapshot run)
    {
        CombatSnapshot? combat = run.Combat;
        if (combat is null || !combat.InCombat)
            return Waiting(run, "combat_loading", 300);
        // 本地角色已死：多人局进入观战（等队友打完或整局结束），不给任何动作；
        // 单人局一般会直接进局终屏，这里只是兜底，避免被当成"还能出牌"。
        if (combat.Player is { Hp: <= 0 })
            return Waiting(run, "player_dead", 2000);
        if (!combat.PlayerTurn)
            return Waiting(run, "not_my_turn", 300);
        // 多人：自己已结束回合、队友还在出牌。此时本地 phase 仍是 Play，
        // 若继续给 play: 选项，上层会反复出牌/反复点结束回合（游戏端已不再接受）。
        // 单人时 ready 立刻等于总人数，不会命中这条。
        if (combat.LocalEndTurnReady && combat.PlayersReadyToEndTurn < combat.PlayerCount)
            return Waiting(run, "waiting_other_players", 400);
        // 玩家回合但还没进 Play（抽牌/自动结算阶段）：用游戏自己的 PlayerTurnPhase 判定。
        // 实测 phase=1(Start) 时手牌可能已经 5 张，所以"手牌非空"不能当就绪条件；
        // 只有 phase=3(Play) 才是真正可出牌，这也避免了靠固定毫秒数猜动画。
        if (combat.Phase != 3)
            return Waiting(run, PhaseReason(combat.Phase), 120);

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
                    // 费用是否按游戏完整规则重放（全局 hook 已计入）；false 时 cost 只是下界。
                    ["costVerified"] = card.CostVerified,
                    // 不可打出原因：unplayable_keyword | cost_unverified | not_enough_energy | turn_phase。
                    ["playableReason"] = card.PlayableReason,
                    ["energy"] = combat.Player?.Energy,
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
                    // 敌人槽位：potion:use:<slot> 的 target 与 enemy:<uid> 之间的唯一映射依据。
                    ["slot"] = e.Slot,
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
                    Phase = combat.Phase,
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

    /// <summary>
    /// 手牌选择模式（选择一张手牌放到抽牌堆顶/升级/移除等）：
    /// 选项 id = select:&lt;uid&gt;（uid 与 /api/state 的 hand[].uid 同源）；选够后 also 出现 select:confirm。
    /// 不用槽位做 id：被选走的牌会离开候选列表，槽位会漂移；uid 是实例地址，恒定。
    /// </summary>
    private static ObserveSnapshot BuildHandSelect(RunSnapshot run)
    {
        HandSelectPayload? hs = run.HandSelect;
        // 候选为空不一定是"没加载完"：选满（或多选模式下把所有候选都选走）时候选会清空但确认仍可点，
        // 所以只有"没有候选 且 没有确认/取消可用"才判定为加载中。
        bool hasAction = hs is not null
                         && ((hs.ConfirmEnabled && hs.ConfirmScreen is not null)
                             || (hs.Cancelable && hs.CancelScreen is not null));
        if (hs is null || (hs.Cards.Count == 0 && !hasAction))
            return Waiting(run, "hand_select_loading", 200);

        var options = new List<ObserveOption>();
        foreach (HandSelectCardInfo card in hs.Cards)
        {
            options.Add(new ObserveOption
            {
                Id = $"select:{card.Uid}",
                Kind = "card",
                Label = card.Id,
                // 没有坐标 = 现在点不到（holder 容器与手牌没对齐），不要给"可点"的假象。
                Enabled = !card.Selected && card.Screen is not null,
                Data = new Dictionary<string, object?>
                {
                    ["index"] = card.Index,
                    ["slot"] = card.Slot,
                    ["uid"] = card.Uid,
                    ["upgraded"] = card.Upgraded,
                    ["selected"] = card.Selected,
                    ["minSelect"] = hs.MinSelect,
                    ["maxSelect"] = hs.MaxSelect,
                },
            });
        }

        var also = new List<ObserveOption>();
        if (hs.ConfirmEnabled && hs.ConfirmScreen is not null)
            also.Add(new ObserveOption { Id = "select:confirm", Kind = "confirm", Label = "confirmSelection" });
        if (hs.Cancelable && hs.CancelScreen is not null)
            also.Add(new ObserveOption { Id = "select:cancel", Kind = "cancel", Label = "cancelSelection" });

        CombatSnapshot? combat = run.Combat;
        return new ObserveSnapshot
        {
            Ok = true,
            Phase = "hand_select",
            Options = options,
            Also = also,
            Combat = combat?.Player is null
                ? null
                : new ObserveCombat
                {
                    Turn = combat.Turn,
                    Phase = combat.Phase,
                    Energy = combat.Player.Energy,
                    MaxEnergy = combat.Player.MaxEnergy,
                    Piles = combat.Piles,
                    Powers = combat.Player.Powers,
                },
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
        // 按钮在终局动画期间是 Disable() 的：此刻不给选项（给了就是"点一下被吞"）。
        if (p?.CanPress("continue") == true)
            options.Add(new ObserveOption
            {
                Id = "game_over:continue",
                Kind = "confirm",
                Label = "continue",
                Data = new Dictionary<string, object?> { ["win"] = win },
            });
        if (p?.CanPress("main_menu") == true)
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

        // 屏在、但候选一张都读不到：不能返回"空 options 的 card_choice"（调用方无法区分等待与读不到）。
        if (p.Cards.Count == 0 && p.Bundles.Count == 0)
        {
            return new ObserveSnapshot
            {
                Ok = true,
                Phase = "card_choice",
                Supported = false,
                Waiting = true,
                WaitingReason = "card_choice_unreadable",
                RetryAfterMs = 500,
                Note = $"card_select type={p.Kind}: no candidates readable",
                Player = Me(run),
                Run = run.Run,
                Screen = run.Screen,
            };
        }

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
        {
            ScreenPoint? confirmAt = p.PreviewActive ? p.PreviewConfirmScreen ?? p.ConfirmScreen : p.ConfirmScreen;
            also.Add(new ObserveOption
            {
                Id = "card_select:confirm",
                Kind = "confirm",
                Label = "confirmSelection",
                Enabled = confirmAt is not null,
                Data = confirmAt is null
                    ? new Dictionary<string, object?>
                    {
                        ["reason"] = p.PreviewActive ? "preview_confirm_unavailable" : "confirm_unavailable",
                    }
                    : null,
            });
        }
        if (p.Cancelable)
        {
            ScreenPoint? cancelAt = p.PreviewActive ? p.PreviewCancelScreen : p.CancelScreen;
            also.Add(new ObserveOption
            {
                Id = "card_select:cancel",
                Kind = "cancel",
                Label = "cancelSelection",
                Enabled = cancelAt is not null,
                Data = cancelAt is null
                    ? new Dictionary<string, object?>
                    {
                        ["reason"] = p.PreviewActive ? "preview_cancel_unavailable" : "cancel_unavailable",
                    }
                    : null,
            });
        }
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

        // 多人投票：本地已投、队友还没投完 → 此刻点任何节点都不会推进（再点只会改票）。
        if (map.Votes is { Pending: true })
        {
            return new ObserveSnapshot
            {
                Ok = true,
                Phase = "waiting",
                Waiting = true,
                WaitingReason = "waiting_other_players",
                RetryAfterMs = 500,
                Graph = MapGraphOf(map),
                Player = Me(run),
                Run = run.Run,
                Screen = run.Screen,
            };
        }

        var options = new List<ObserveOption>();
        foreach (MapNode node in map.Nodes.Where(n => n.Reachable))
        {
            options.Add(new ObserveOption
            {
                Id = $"map:{node.Id}",
                Kind = "map",
                Label = node.Type,
                // 没有有效坐标 = 此刻点不到（离屏/原生矩形读不到），不要给"可点"的假象。
                Enabled = node.Screen is not null,
                Data = new Dictionary<string, object?>
                {
                    ["row"] = node.Row,
                    ["col"] = node.Col,
                    ["type"] = node.Type,
                    ["visited"] = node.Visited,
                },
            });
        }

        var graph = MapGraphOf(map);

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

    /// <summary>地图 → 决策视图的有向图（无坐标）。</summary>
    private static MapGraph MapGraphOf(MapSnapshot map) => new()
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
                State = n.State,
                Reachable = n.Reachable,
                Visited = n.Visited,
                Children = n.Children,
            })
            .ToList(),
    };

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
        if (item.Cards is { Count: > 0 })
            data["cardUids"] = item.Cards.Select(c => c.Uid).ToList();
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

    private static ObserveSnapshot BuildCardChoice(RunSnapshot run, Func<string, string, string?>? localize)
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
                    Data = new Dictionary<string, object?>
                    {
                        ["id"] = card.Id,
                        ["upgraded"] = card.Upgraded,
                        // 有 uid 就能查含数值的完整描述（/api/card-text?uid=…）。
                        ["uid"] = card.Uid,
                    },
                });
            }

            // 非卡牌选项（跳过/重掷/献祭…）：坐标读不到就不输出（fail-closed，别给点不到的动作）。
            foreach (CardRewardAlternativeInfo alt in payload.Alternatives)
            {
                if (alt.Screen is null)
                    continue;
                bool isSkip = string.Equals(alt.OptionId, "Skip", StringComparison.OrdinalIgnoreCase);
                string locKey = "OPTION_" + alt.OptionId.ToUpperInvariant() + ".name";
                string label = localize?.Invoke("card_reward_ui", locKey) is { Length: > 0 } text
                    ? text
                    : alt.OptionId;
                options.Add(new ObserveOption
                {
                    Id = isSkip ? "skip" : $"card_alt:{alt.Index}",
                    Kind = isSkip ? "skip" : "alternative",
                    Label = label,
                    Data = new Dictionary<string, object?>
                    {
                        ["optionId"] = alt.OptionId,
                        ["index"] = alt.Index,
                    },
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

        // 问号房 FakeMerchant：事件内嵌商店。货架展开时禁掉「前进」（游戏侧 ProceedButton 同样被禁用）。
        ShopPayload? shop = payload.Shop;
        bool shopOpen = shop is { IsOpen: true };
        var options = new List<ObserveOption>();
        foreach (EventOptionInfo o in payload.Options)
        {
            bool blockedByShop = shopOpen && o.Proceed;
            options.Add(new ObserveOption
            {
                Id = $"event:{o.Index}",
                Kind = o.Proceed ? "proceed" : "event_option",
                Label = o.TextKey.Length > 0 ? o.TextKey : o.TitleKey,
                Enabled = !o.Locked && !blockedByShop,
                Data = new Dictionary<string, object?>
                {
                    ["index"] = o.Index,
                    ["textKey"] = o.TextKey,
                    ["titleKey"] = o.TitleKey,
                    ["locked"] = o.Locked,
                    ["proceed"] = o.Proceed,
                    ["chosen"] = o.Chosen,
                    ["relic"] = o.Relic,
                    ["reason"] = blockedByShop ? "inventory_open" : null,
                },
            });
        }

        var also = new List<ObserveOption>();
        if (shop is not null)
        {
            if (!shop.IsOpen)
            {
                // 货架未展开：点商人打开（点开后条目才可买）。
                options.Add(new ObserveOption
                {
                    Id = "shop:open",
                    Kind = "open",
                    Label = "merchant",
                    Enabled = shop.OpenScreen is not null,
                });
            }
            else
            {
                foreach (ShopEntryInfo e in shop.Entries.Where(x => x.Stocked))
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
                            ["embedded"] = true,
                        },
                    });
                }

                // 返回箭头（关闭货架）；关闭后 event:0 才重新可点。
                also.Add(new ObserveOption { Id = "shop:leave", Kind = "leave", Label = "leave" });
            }
        }

        return new ObserveSnapshot
        {
            Ok = true,
            Phase = "event_choice",
            Options = options,
            Also = also,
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

        bool exhausted = payload.IsBlitz && payload.ChoicesRemaining is <= 0;
        var options = new List<ObserveOption>();
        foreach (ShopEntryInfo e in payload.Entries.Where(x => x.Stocked))
        {
            options.Add(new ObserveOption
            {
                Id = $"shop:{e.Index}",
                Kind = e.Category,
                Label = e.Item,
                Enabled = e.EnoughGold && !exhausted,
                Data = new Dictionary<string, object?>
                {
                    ["category"] = e.Category,
                    ["item"] = e.Item,
                    ["uid"] = e.Uid,
                    ["cost"] = e.Cost,
                    ["enoughGold"] = e.EnoughGold,
                    ["blitz"] = payload.IsBlitz,
                    ["reason"] = exhausted ? "blitz_choices_exhausted" : null,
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

        // 多人：本地已选遗物、队友还没选完 → 再点只会改票，等队友。
        if (payload.RelicCollectionOpen && payload.WaitingForOthers)
            return Waiting(run, "waiting_other_players", 500);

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
