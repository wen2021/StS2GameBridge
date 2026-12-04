using System.Text.Json;

namespace GameBridge;

/// <summary>
/// 决策层动作入口（POST /api/act）：只收语义 id，坐标/按钮/滚动/时序全部在执行层内部完成。
/// id 规则见 <see cref="ObserveOption.Id"/>：play:&lt;uid&gt; / reward:&lt;type&gt;:&lt;index&gt; / card:&lt;i&gt; /
/// card_alt:&lt;i&gt; / enemy:&lt;uid&gt; / skip / endturn / menu:&lt;button&gt; / char:&lt;index&gt;|confirm|back。
/// </summary>
public sealed class DecisionActions
{
    private readonly IRunStateReader _run;
    private readonly IStateReader _state;
    private readonly RunActions _rewards;
    private readonly SequencePlayer _sequence;
    private readonly MapActions? _maps;
    private readonly ScreenActions? _screens;
    private readonly Func<string, string, string?>? _localize;

    public DecisionActions(
        IRunStateReader run,
        IStateReader state,
        RunActions rewards,
        SequencePlayer sequence,
        MapActions? maps = null,
        ScreenActions? screens = null,
        Func<string, string, string?>? localize = null)
    {
        _run = run;
        _state = state;
        _rewards = rewards;
        _sequence = sequence;
        _maps = maps;
        _screens = screens;
        _localize = localize;
    }

    /// <summary>执行一个语义动作；target 用于 play:*（enemy:&lt;uid&gt; / none / 省略=first）
    /// 与 potion:use:*（敌人槽位 / enemy:&lt;uid&gt; / none）。</summary>
    public ActionOutcome Act(string id, string? target) => Act(id, target, version: null);

    /// <summary>
    /// 执行一个语义动作。<paramref name="version"/> 是调用方读到的
    /// <see cref="ObserveSnapshot.StateVersion"/>（"0x…" 字符串或十进制均可）：
    /// 与当前不符说明世界已变，直接 stale_choice，不发输入。
    /// </summary>
    public ActionOutcome Act(string id, string? target, string? version)
    {
        long? expectedVersion = null;
        if (!string.IsNullOrWhiteSpace(version))
        {
            expectedVersion = ObserveView.ParseVersion(version);
            if (expectedVersion is null)
            {
                return ActionOutcome.Fail($"bad version: {version} (expected 0x… or decimal)",
                    "failed", Codes.BadVersion);
            }
        }

        if (expectedVersion is { } expected)
        {
            // advisory 闸门：这里只做"世界变没变"的廉价预判；ActCore 内部各自重读后的校验才是权威。
            // 两层故意不合成为一次读——否则会丢掉"点击前重新校验坐标/启用态"这道防线。
            RunSnapshot now = _run.ReadRun();
            long currentVersion = ObserveView.Version(now);
            if (!now.Ok || currentVersion != expected)
            {
                BridgeLog.Write($"[act] id={id} stale: version {expected} != {currentVersion}");
                return new ActionOutcome
                {
                    Ok = false,
                    Status = "stale_choice",
                    Reason = $"state version changed ({version} -> {ObserveView.StateVersionHex(currentVersion)}); re-read and choose again",
                    ScreenAfter = now.Ok ? now.Screen : null,
                    State = now.Ok ? ObserveView.Build(now, _localize) : null,
                };
            }
        }

        BridgeLog.Write($"[act] id={id} target={target}");
        ActionOutcome outcome = ActCore(id, target);

        // 统一补齐失败码：applied_but_unverified 的语义就是"没验证到"，各屏不必各自重复声明。
        if (outcome.Code is null && outcome.Status == "applied_but_unverified")
            outcome = outcome with { Code = Codes.VerifyFailed };

        // act 直接带出新状态：循环下一次迭代不用再读一次（"做出选择 + process(返回值)"）。
        RunSnapshot? after = outcome.SnapshotAfter;
        if (after is null && outcome.InputSent)
            after = _run.ReadRun();
        if (after is { Ok: true })
            outcome = outcome with { State = ObserveView.Build(after, _localize) };

        BridgeLog.Write($"[act] id={id} => ok={outcome.Ok} status={outcome.Status} "
                        + $"screen={outcome.ScreenBefore}->{outcome.ScreenAfter} clickedAt={outcome.ClickedAt} reason={outcome.Reason}");

        return outcome;
    }

    private ActionOutcome ActCore(string id, string? target)
    {
        if (string.IsNullOrWhiteSpace(id))
            return ActionOutcome.Fail("missing id");

        if (id == "skip")
        {
            // rewards = 跳过整套奖励；card_reward = 点 SKIP 替代按钮（只跳过本次选卡）。
            RunSnapshot snap = _run.ReadRun();
            return snap.Ok && snap.Screen == "card_reward"
                ? _rewards.SkipCardReward()
                : _rewards.SkipRewards();
        }

        if (id == "endturn")
            return PlayOne(new SequenceStep { EndTurn = true }, "endturn");

        if (id.StartsWith("reward:", StringComparison.Ordinal))
            return ActReward(id);

        if (id.StartsWith("card_alt:", StringComparison.Ordinal))
        {
            if (!int.TryParse(id.AsSpan("card_alt:".Length), out int altIndex))
                return ActionOutcome.Fail($"bad card_alt id: {id} (expected card_alt:<index>)");
            return _rewards.PickCardAlternative(altIndex);
        }

        if (id.StartsWith("card:", StringComparison.Ordinal))
        {
            if (!int.TryParse(id.AsSpan(5), out int index))
                return ActionOutcome.Fail($"bad card id: {id}");
            return _rewards.PickCardReward(index);
        }

        if (id.StartsWith("card_select:", StringComparison.Ordinal))
            return ActCardSelect(id);

        if (id.StartsWith("select:", StringComparison.Ordinal))
            return ActHandSelect(id);

        if (id.StartsWith("map:", StringComparison.Ordinal))
            return ActMap(id);

        if (id.StartsWith("event:", StringComparison.Ordinal))
            return ActEvent(id);

        if (id.StartsWith("shop:", StringComparison.Ordinal))
            return ActShop(id);

        if (id.StartsWith("rest:", StringComparison.Ordinal))
            return ActRest(id);

        if (id.StartsWith("treasure:", StringComparison.Ordinal))
            return ActTreasure(id);

        if (id.StartsWith("relic:", StringComparison.Ordinal))
            return ActRelic(id);

        if (id.StartsWith("game_over:", StringComparison.Ordinal))
            return ActGameOver(id);

        if (id.StartsWith("potion:", StringComparison.Ordinal))
            return ActPotion(id, target);

        if (id.StartsWith("menu:", StringComparison.Ordinal))
            return ActMenu(id);

        if (id.StartsWith("pause:", StringComparison.Ordinal))
        {
            if (_screens is null)
                return ActionOutcome.Fail("screen actions not configured");
            string button = id.AsSpan("pause:".Length).ToString();
            return button.Length == 0
                ? ActionOutcome.Fail($"bad pause id: {id} (expected pause:<button>)")
                : _screens.PauseAction(button);
        }

        if (id.StartsWith("modal:", StringComparison.Ordinal))
        {
            if (_screens is null)
                return ActionOutcome.Fail("screen actions not configured");
            string verb = id.AsSpan("modal:".Length).ToString();
            return verb switch
            {
                "yes" => _screens.ModalAction(true),
                "no" => _screens.ModalAction(false),
                _ => ActionOutcome.Fail($"bad modal id: {id} (expected modal:yes | modal:no)"),
            };
        }

        if (id == "quit:main_menu")
            return _screens?.QuitToMainMenu() ?? ActionOutcome.Fail("screen actions not configured");

        if (id.StartsWith("char:", StringComparison.Ordinal))
            return ActChar(id);

        if (id.StartsWith("play:", StringComparison.Ordinal))
            return ActPlay(id, target);

        return ActionOutcome.Fail($"unsupported action id: {id}");
    }

    /// <summary>menu:&lt;button&gt; 主菜单族按钮。</summary>
    private ActionOutcome ActMenu(string id)
    {
        if (_screens is null)
            return ActionOutcome.Fail("screen actions not configured");

        string button = id.AsSpan("menu:".Length).ToString();
        if (button.Length == 0)
            return ActionOutcome.Fail($"bad menu id: {id} (expected menu:<button>)");
        return _screens.MenuAction(button);
    }

    /// <summary>char:&lt;index&gt; 选角色；char:confirm 开局；char:back 返回单人子菜单。</summary>
    private ActionOutcome ActChar(string id)
    {
        if (_screens is null)
            return ActionOutcome.Fail("screen actions not configured");

        string tail = id.AsSpan("char:".Length).ToString();
        if (tail == "confirm")
            return _screens.ConfirmCharacter();
        if (tail == "back")
            return _screens.MenuAction("back");
        if (!int.TryParse(tail, out int index))
            return ActionOutcome.Fail($"bad char id: {id} (expected char:<index> | char:confirm | char:back)");
        return _screens.SelectCharacter(index);
    }

    /// <summary>relic:&lt;i&gt; 选遗物；relic:skip 跳过。</summary>
    private ActionOutcome ActRelic(string id)
    {
        if (_screens is null)
            return ActionOutcome.Fail("screen actions not configured");

        string tail = id.AsSpan("relic:".Length).ToString();
        if (tail == "skip")
            return _screens.SkipRelic();
        if (!int.TryParse(tail, out int index))
            return ActionOutcome.Fail($"bad relic id: {id} (expected relic:<index> | relic:skip)");
        return _screens.SelectRelic(index);
    }

    /// <summary>game_over:continue|view_run|main_menu。</summary>
    private ActionOutcome ActGameOver(string id)
    {
        if (_screens is null)
            return ActionOutcome.Fail("screen actions not configured");

        string verb = id.AsSpan("game_over:".Length).ToString();
        if (verb is not ("continue" or "view_run" or "main_menu"))
            return ActionOutcome.Fail($"bad game_over verb: {verb} (expected continue | view_run | main_menu)");
        return _screens.GameOverAction(verb);
    }

    /// <summary>potion:use:&lt;slot&gt; [target=敌人槽位 / enemy:&lt;uid&gt;] 喝药；potion:discard:&lt;slot&gt; 丢药。</summary>
    private ActionOutcome ActPotion(string id, string? target)
    {
        if (_screens is null)
            return ActionOutcome.Fail("screen actions not configured");

        string[] parts = id.Split(':');
        if (parts.Length != 3 || !int.TryParse(parts[2], out int slot))
            return ActionOutcome.Fail($"bad potion id: {id} (expected potion:use:<slot> | potion:discard:<slot>)");

        int? targetSlot = null;
        if (!string.IsNullOrWhiteSpace(target) && target != "none")
        {
            if (int.TryParse(target, out int t))
            {
                targetSlot = t;
            }
            else if (target.StartsWith("enemy:", StringComparison.Ordinal))
            {
                if (!ulong.TryParse(target.AsSpan(6), out ulong uid))
                    return ActionOutcome.Fail($"bad target id: {target}");
                CombatSnapshot snap = _state.Read();
                if (!snap.Ok)
                    return ActionOutcome.Fail($"state read failed: {snap.Error}", "failed", Codes.StateReadFailed);
                EnemySnapshot? enemy = snap.Enemies.FirstOrDefault(e => e.Uid == uid && e.Alive);
                if (enemy is null)
                    return ActionOutcome.Fail($"target enemy {uid} not alive", "failed", Codes.TargetNotFound);
                targetSlot = enemy.Slot;
            }
            else
            {
                return ActionOutcome.Fail($"bad potion target: {target} (expected <slot> | enemy:<uid> | none)");
            }
        }
        return parts[1] switch
        {
            "use" => _screens.UsePotion(slot, targetSlot),
            "discard" => _screens.DiscardPotion(slot),
            _ => ActionOutcome.Fail($"bad potion verb: {parts[1]}"),
        };
    }

    /// <summary>card_select:&lt;i&gt; 选/取消选第 i 张；card_select:confirm 确认；card_select:cancel 取消整屏。</summary>
    private ActionOutcome ActCardSelect(string id)
    {
        if (_screens is null)
            return ActionOutcome.Fail("screen actions not configured");

        string tail = id.AsSpan("card_select:".Length).ToString();
        if (tail == "confirm")
            return _screens.ConfirmCardSelect();
        if (tail == "cancel")
            return _screens.CancelCardSelect();
        if (tail == "skip")
            return _screens.SkipCardSelect();
        if (!int.TryParse(tail, out int index))
            return ActionOutcome.Fail(
                $"bad card_select id: {id} (expected card_select:<index> | card_select:confirm | card_select:cancel)");
        return _screens.SelectCard(index);
    }

    /// <summary>
    /// select:&lt;uid&gt; 点该手牌；select:slot:&lt;N&gt; 或旧的 select:&lt;N&gt;(N≤9) 按 hand 槽位选；
    /// select:confirm 确认；select:cancel 退出可取消的选择。
    /// </summary>
    private ActionOutcome ActHandSelect(string id)
    {
        if (_screens is null)
            return ActionOutcome.Fail("screen actions not configured");

        string tail = id.AsSpan("select:".Length).ToString();
        if (tail == "confirm")
            return _screens.ConfirmHandSelect();
        if (tail == "cancel")
            return _screens.CancelHandSelect();

        if (tail.StartsWith("slot:", StringComparison.Ordinal))
        {
            return int.TryParse(tail.AsSpan(5), out int slot)
                ? _screens.SelectHandCardAtSlot(slot)
                : ActionOutcome.Fail($"bad select id: {id} (expected select:slot:<N>)");
        }

        // 兼容一轮：旧格式 select:<slot>，槽位只有 0..9，其余一律当 uid。
        if (int.TryParse(tail, out int legacySlot) && legacySlot is >= 0 and <= 9)
            return _screens.SelectHandCardAtSlot(legacySlot);

        if (ulong.TryParse(tail, out ulong uid))
            return _screens.SelectHandCard(uid);

        return ActionOutcome.Fail(
            $"bad select id: {id} (expected select:<uid> | select:slot:<N> | select:confirm | select:cancel)");
    }

    private ActionOutcome ActEvent(string id)
    {
        if (_screens is null)
            return ActionOutcome.Fail("screen actions not configured");
        if (!int.TryParse(id.AsSpan(6), out int index))
            return ActionOutcome.Fail($"bad event id: {id} (expected event:<index>)");
        return _screens.ChooseEventOption(index);
    }

    private ActionOutcome ActShop(string id)
    {
        if (_screens is null)
            return ActionOutcome.Fail("screen actions not configured");
        string tail = id.AsSpan(5).ToString();
        if (tail == "open")
            return _screens.OpenShop();
        if (tail == "leave")
            return _screens.LeaveShop();
        if (!int.TryParse(tail, out int index))
            return ActionOutcome.Fail($"bad shop id: {id} (expected shop:<index> | shop:open | shop:leave)");
        return _screens.BuyShopEntry(index);
    }

    private ActionOutcome ActRest(string id)
    {
        if (_screens is null)
            return ActionOutcome.Fail("screen actions not configured");
        string optionId = id.AsSpan(5).ToString();
        if (optionId.Length == 0)
            return ActionOutcome.Fail($"bad rest id: {id} (expected rest:<OptionId> | rest:skip)");
        if (string.Equals(optionId, "skip", StringComparison.OrdinalIgnoreCase))
            return _screens.SkipRest();
        return _screens.ChooseRestOption(optionId);
    }

    private ActionOutcome ActTreasure(string id)
    {
        if (_screens is null)
            return ActionOutcome.Fail("screen actions not configured");
        string tail = id.AsSpan(9).ToString();
        if (tail == "open")
            return _screens.OpenTreasure();
        if (tail == "proceed")
            return _screens.ProceedTreasure(requireSkip: false);
        if (tail == "skip")
            return _screens.ProceedTreasure(requireSkip: true);
        if (tail.StartsWith("relic:", StringComparison.Ordinal)
            && int.TryParse(tail.AsSpan(6), out int index))
        {
            return _screens.PickTreasureRelic(index);
        }
        return ActionOutcome.Fail($"bad treasure id: {id} (expected treasure:open | relic:<i> | skip | proceed)");
    }

    private ActionOutcome ActReward(string id)
    {
        // reward:<type>:<index>；type 参与校验，防止调用方拿着过期索引点错项。
        string[] parts = id.Split(':');
        if (parts.Length != 3 || !int.TryParse(parts[2], out int index))
            return ActionOutcome.Fail($"bad reward id: {id}");
        string type = parts[1];

        RunSnapshot snap = _run.ReadRun();
        if (!snap.Ok)
            return ActionOutcome.Fail($"run read failed: {snap.Error}", "failed", Codes.StateReadFailed);
        if (snap.Screen != "rewards")
            return ActionOutcome.Fail($"not on rewards screen (screen={snap.Screen})", "failed", Codes.NotOnScreen);

        RewardItem? item = snap.Rewards?.Items.FirstOrDefault(i => i.Index == index);
        if (item is null)
            return ActionOutcome.Fail($"reward index {index} out of range", "failed", Codes.TargetNotFound);
        if (!string.Equals(item.Type, type, StringComparison.Ordinal))
            return ActionOutcome.Fail($"reward {index} is {item.Type}, not {type} (stale id?)", "failed", Codes.TargetNotFound);
        if (!item.Clickable)
            return ActionOutcome.Fail($"reward {index} ({type}) is no longer available", "failed", Codes.TargetNotFound);

        return _rewards.PickReward(index);
    }

    private ActionOutcome ActMap(string id)
    {
        if (_maps is null)
            return ActionOutcome.Fail("map actions not configured");
        // map:<col>,<row>
        string[] parts = id.AsSpan(4).ToString().Split(',');
        if (parts.Length != 2 || !int.TryParse(parts[0], out int col) || !int.TryParse(parts[1], out int row))
            return ActionOutcome.Fail($"bad map id: {id} (expected map:<col>,<row>)");
        return _maps.ChooseNode(col, row);
    }

    private ActionOutcome ActPlay(string id, string? target)
    {
        if (!ulong.TryParse(id.AsSpan(5), out ulong uid))
            return ActionOutcome.Fail($"bad play id: {id}");

        JsonElement? resolved = ResolveTarget(target, out string? targetError, out string? targetCode);
        if (targetError is not null)
            return ActionOutcome.Fail(targetError, "failed", targetCode);

        var step = new SequenceStep { Uid = uid, Target = resolved };
        return PlayOne(step, $"play:{uid}");
    }

    /// <summary>target 语义 → 战斗序列目标语法（敌人 slot / none / first）。</summary>
    private JsonElement? ResolveTarget(string? target, out string? error, out string? code)
    {
        error = null;
        code = null;
        if (string.IsNullOrWhiteSpace(target))
            return JsonSerializer.SerializeToElement("first");

        if (target == "none")
            return JsonSerializer.SerializeToElement("none");

        if (target.StartsWith("enemy:", StringComparison.Ordinal))
        {
            if (!ulong.TryParse(target.AsSpan(6), out ulong uid))
            {
                error = $"bad target id: {target}";
                return null;
            }
            CombatSnapshot snap = _state.Read();
            if (!snap.Ok)
            {
                error = $"state read failed: {snap.Error}";
                code = Codes.StateReadFailed;
                return null;
            }
            EnemySnapshot? enemy = snap.Enemies.FirstOrDefault(e => e.Uid == uid && e.Alive);
            if (enemy is null)
            {
                error = $"target enemy {uid} not alive";
                code = Codes.TargetNotFound;
                return null;
            }
            return JsonSerializer.SerializeToElement(enemy.Slot);
        }

        // 兼容直接给 slot 或 low-hp 等策略名。
        return JsonSerializer.SerializeToElement(target);
    }
    private ActionOutcome PlayOne(SequenceStep step, string label)
    {
        SequenceResult result = _sequence.Play(new SequenceRequest
        {
            Steps = new List<SequenceStep> { step },
            StepDelayMs = 450,
            StopOnFail = true,
        });

        if (result.Results.Count == 0)
            return ActionOutcome.Fail(result.Error ?? "sequence produced no result");

        StepResult first = result.Results[0];
        return new ActionOutcome
        {
            Ok = result.Ok,
            Error = result.Ok ? null : (first.Reason ?? result.Error),
            Status = first.Status,
            Code = first.Code,
            Reason = first.Reason,
            ScreenBefore = "combat",
            ScreenAfter = result.FinalState is { InCombat: false } ? "combat_post" : "combat",
            // 战斗步的 status 是 played/ended/failed，不在任何白名单里；InputSent 只能由生产端声明。
            InputSent = first.InputSent,
        };
    }
}
