namespace GameBridge;

/// <summary>
/// 一个动作"声明"的预期状态转换：点击后必须观测到它成立，才算 applied。
/// 取代旧的通用指纹 diff（"任何一点变化就算成功"）——那会把"点错按钮"误判成成功。
/// </summary>
public sealed record Transition(string Name, Func<RunSnapshot, RunSnapshot, bool> Test)
{
    public bool Holds(RunSnapshot before, RunSnapshot after) => Test(before, after);
}

/// <summary>
/// 转换表：每个动作在这里选一条命题，不在动作实现里各写各的判断。
/// 全部纯函数（before/after 两份快照），可直接单测——这是"点错按钮"类事故的回归守卫。
/// </summary>
public static class Expected
{
    private static int Count<T>(IEnumerable<T>? items) => items?.Count() ?? 0;

    private static string Join(IEnumerable<string>? items) => string.Join(",", items ?? Array.Empty<string>());

    // ---- 通用 ---------------------------------------------------------------

    /// <summary>屏幕离开 before 所在屏（谨慎使用：只在"离开本屏"就是唯一后果时才用）。</summary>
    public static Transition LeftScreen(string screen) => new($"left:{screen}", (_, a) => a.Screen != screen);

    public static Transition ScreenIs(string screen) => new($"screen:{screen}", (_, a) => a.Screen == screen);

    // ---- 战斗 ---------------------------------------------------------------

    /// <summary>打出某张手牌：该 uid 离开手牌，或能量下降，或敌人血量下降，或已离开战斗。</summary>
    public static Transition CardPlayed(ulong uid) => new($"play:{uid}", (b, a) =>
    {
        if (a.Combat is null || a.Screen != b.Screen)
            return true;
        // "不在手牌里"只有在该 uid 本来在手里时才算证据（否则任何无关点击都会被判成功）。
        bool wasInHand = b.Combat?.Hand.Any(c => c.Uid == uid) == true;
        if (wasInHand && !a.Combat.Hand.Any(c => c.Uid == uid))
            return true;
        int bEnergy = b.Combat?.Player?.Energy ?? 0;
        int aEnergy = a.Combat.Player?.Energy ?? 0;
        if (aEnergy < bEnergy)
            return true;
        foreach (EnemySnapshot enemy in a.Combat.Enemies)
        {
            EnemySnapshot? prev = b.Combat?.Enemies.FirstOrDefault(e => e.Uid == enemy.Uid);
            if (prev is not null && enemy.Hp < prev.Hp)
                return true;
        }
        return (a.Combat.Player?.Block ?? 0) > (b.Combat?.Player?.Block ?? 0);
    });

    /// <summary>结束回合：轮次前进且重新进入 Play 阶段（唯一可出牌的相位）。</summary>
    public static Transition EndTurnToPlay => new("endturn:turn+1&phase=3", (b, a) =>
        a.Combat is not null && a.Combat.Turn > (b.Combat?.Turn ?? 0) && a.Combat.Phase == 3);

    /// <summary>进入瞄准态（打出需要选目标的牌、或用指向性药水后）。</summary>
    public static Transition TargetingStarted => new("combat:targeting", (_, a) => a.Targeting);

    // ---- 奖励 / 选卡 ---------------------------------------------------------

    /// <summary>奖励被领取：按钮数减少 / 该项变已取 / 金币上升 / 离开奖励屏。</summary>
    public static Transition RewardTaken(int index) => new($"reward:{index}", (b, a) =>
    {
        if (a.Screen != b.Screen)
            return true;
        RewardsPayload? bRewards = b.Rewards;
        RewardsPayload? aRewards = a.Rewards;
        if (bRewards is null || aRewards is null)
            return true;
        if (aRewards.SetId != bRewards.SetId || aRewards.ButtonsLeft != bRewards.ButtonsLeft)
            return true;
        if ((a.Player?.Gold ?? 0) > (b.Player?.Gold ?? 0))
            return true;
        RewardItem? prev = bRewards.Items.FirstOrDefault(i => i.Index == index);
        RewardItem? now = aRewards.Items.FirstOrDefault(i => i.Index == index);
        // 两边都没有该项 = 什么都没发生（不能据此判成功）。
        if (prev is null || now is null)
            return false;
        return (now.Taken && !prev.Taken) || (prev.Clickable && !now.Clickable);
    });

    /// <summary>整套奖励被跳过 / 退出：离开奖励屏，或奖励集合清空 / 换栈。</summary>
    public static Transition RewardsLeft => new("rewards:left", (b, a) =>
    {
        if (a.Screen != b.Screen)
            return true;
        RewardsPayload? bRewards = b.Rewards;
        RewardsPayload? aRewards = a.Rewards;
        if (bRewards is null || aRewards is null)
            return true;
        return aRewards.SetId != bRewards.SetId || aRewards.Items.Count < bRewards.Items.Count;
    });

    /// <summary>选卡奖励被选中/替代选项生效：离开该屏、进入选牌屏、选项减少，或选项换了一批
    /// （REROLL 原地刷新时数量不变，只能靠 id 变化判定）。</summary>
    public static Transition CardRewardTaken => new("card_reward:taken", (b, a) =>
        a.Screen != b.Screen || Count(a.CardReward?.Options) < Count(b.CardReward?.Options)
        || a.Screen == "card_select"
        || Join(a.CardReward?.Options.Select(o => o.Id))
           != Join(b.CardReward?.Options.Select(o => o.Id)));

    // ---- 事件 / 商店 / 休息 / 宝箱 -------------------------------------------

    /// <summary>事件选项生效：离开事件屏，或选项集合/文本变了（选项被消耗）。</summary>
    public static Transition EventOptionChosen(int index) => new($"event:{index}", (b, a) =>
    {
        if (a.Screen != b.Screen)
            return true;
        if (a.Event is null || b.Event is null)
            return true;
        string bKeys = Join(b.Event.Options.Select(o => $"{o.Index}:{o.TextKey}"));
        string aKeys = Join(a.Event.Options.Select(o => $"{o.Index}:{o.TextKey}"));
        if (bKeys != aKeys)
            return true;
        return Join(a.Event.Options.Select(o => o.TextKey)) != Join(b.Event.Options.Select(o => o.TextKey))
               || !a.Event.Options.Any(o => o.Index == index);
    });

    /// <summary>货架展开。</summary>
    public static Transition ShopOpened => new("shop:opened", (_, a) => a.Screen != "shop" || a.Shop is { IsOpen: true });

    /// <summary>购买成功：金币下降 / 该条变售罄 / 离开商店。</summary>
    public static Transition ShopEntryBought(int index) => new($"shop:buy:{index}", (b, a) =>
    {
        if (a.Screen != "shop")
            return true;
        if ((a.Player?.Gold ?? 0) < (b.Player?.Gold ?? 0))
            return true;
        ShopEntryInfo? prev = b.Shop?.Entries.FirstOrDefault(e => e.Index == index);
        ShopEntryInfo? now = a.Shop?.Entries.FirstOrDefault(e => e.Index == index);
        return prev is { Stocked: true } && now is { Stocked: false };
    });

    /// <summary>离开商店。</summary>
    public static Transition ShopLeft => new("shop:left", (_, a) => a.Screen != "shop");

    /// <summary>事件内嵌商店（FakeMerchant）货架展开。</summary>
    public static Transition EmbeddedShopOpened => new("event_shop:opened", (_, a) =>
        a.Screen != "event" || a.Event?.Shop is { IsOpen: true });

    /// <summary>事件内嵌商店货架关闭（返回箭头）。</summary>
    public static Transition EmbeddedShopClosed => new("event_shop:closed", (_, a) =>
        a.Screen != "event" || a.Event?.Shop is { IsOpen: false });

    /// <summary>事件内嵌商店购买成功：金币下降 / 该条变售罄 / 离开事件屏。</summary>
    public static Transition EmbeddedShopEntryBought(int index) => new($"event_shop:buy:{index}", (b, a) =>
    {
        if (a.Screen != "event")
            return true;
        if ((a.Player?.Gold ?? 0) < (b.Player?.Gold ?? 0))
            return true;
        ShopEntryInfo? prev = b.Event?.Shop?.Entries.FirstOrDefault(e => e.Index == index);
        ShopEntryInfo? now = a.Event?.Shop?.Entries.FirstOrDefault(e => e.Index == index);
        return prev is { Stocked: true } && now is { Stocked: false };
    });

    /// <summary>休息处选项生效：离开休息屏，或选项减少 / 该选项消失。</summary>
    public static Transition RestOptionUsed(string optionId) => new($"rest:{optionId}", (b, a) =>
    {
        if (a.Screen != "rest")
            return true;
        if (a.Rest is null || b.Rest is null)
            return true;
        return !a.Rest.Options.Any(o => o.OptionId == optionId)
               || a.Rest.Options.Count < b.Rest.Options.Count;
    });

    /// <summary>离开休息屏。</summary>
    public static Transition RestLeft => new("rest:left", (_, a) => a.Screen != "rest");

    /// <summary>宝箱打开：进入遗物选择，或 proceed 状态前进。</summary>
    public static Transition ChestOpened => new("treasure:opened", (_, a) =>
        a.Screen != "treasure" || a.Treasure is { RelicCollectionOpen: true } || a.Treasure is { ProceedState: >= 2 });

    /// <summary>宝箱里的遗物被选中。</summary>
    public static Transition TreasureRelicTaken(int index) => new($"treasure:relic:{index}", (b, a) =>
    {
        if (a.Screen != "treasure")
            return true;
        if (a.Treasure is null || b.Treasure is null)
            return true;
        if (a.Treasure.Relics.Count != b.Treasure.Relics.Count)
            return true;
        TreasureRelicInfo? prev = b.Treasure.Relics.FirstOrDefault(r => r.Index == index);
        TreasureRelicInfo? now = a.Treasure.Relics.FirstOrDefault(r => r.Index == index);
        return prev is not null && now is not null && prev.Id != now.Id;
    });

    /// <summary>宝箱 proceed 生效：离开，或 proceed 状态变化。</summary>
    public static Transition TreasureProceeded => new("treasure:proceeded", (b, a) =>
        a.Screen != "treasure" || a.Treasure?.ProceedState != b.Treasure?.ProceedState);

    // ---- 选卡屏 / 遗物 -------------------------------------------------------

    /// <summary>选卡屏选择状态变化（选中或取消选中同一张）。</summary>
    public static Transition CardSelectionToggled(int index) => new($"card_select:toggle:{index}", (b, a) =>
    {
        if (a.Screen != b.Screen)
            return true;
        if (a.CardSelect is null || b.CardSelect is null)
            return true;
        if (a.CardSelect.PreviewActive != b.CardSelect.PreviewActive)
            return true;
        if (a.CardSelect.SelectedCount != b.CardSelect.SelectedCount)
            return true;
        CardSelectCardInfo? now = a.CardSelect.Cards.FirstOrDefault(c => c.Index == index);
        CardSelectCardInfo? prev = b.CardSelect.Cards.FirstOrDefault(c => c.Index == index);
        return now is not null && prev is not null && now.Selected != prev.Selected;
    });

    /// <summary>进入预览态（整组选择）。</summary>
    public static Transition CardPreviewOpened => new("card_select:preview", (_, a) =>
        a.CardSelect is { PreviewActive: true });

    /// <summary>选卡屏关闭。</summary>
    public static Transition CardSelectClosed => new("card_select:closed", (_, a) => a.Screen != "card_select");

    /// <summary>预览层取消：回到选卡网格（或整屏已关闭）。</summary>
    public static Transition CardPreviewClosed => new("card_select:preview_closed", (_, a) =>
        a.Screen != "card_select" || a.CardSelect is { PreviewActive: false });

    /// <summary>遗物三选一结束。</summary>
    public static Transition RelicSelectClosed => new("relic_select:closed", (_, a) => a.Screen != "relic_select");

    // ---- 地图 ---------------------------------------------------------------

    /// <summary>地图移动生效：当前位置变化 / 离开地图 / 开始移动。</summary>
    public static Transition MapMoved(string targetId) => new($"map:{targetId}", (b, a) =>
    {
        if (a.Screen != "map")
            return true;
        if (a.Flags.Transition || a.Flags.MapTraveling)
            return true;
        return a.Map?.Current != b.Map?.Current;
    });

    // ---- 主菜单 / 暂停 / 弹窗 / 局终 -----------------------------------------

    /// <summary>主菜单层切换（main / singleplayer / character_select / patch_notes / modal / other）。</summary>
    public static Transition MenuLayerIs(string layer) => new($"menu:layer={layer}", (b, a) =>
        a.Menu is { } m && m.Layer == layer && (b.Menu is null || m.Layer != b.Menu.Layer || a.Screen != b.Screen));

    /// <summary>进入角色选择屏。</summary>
    public static Transition CharacterSelectOpened => new("menu:character_select", (_, a) =>
        a.Screen == "menu.character_select");

    /// <summary>主菜单层内切换到了另一个子菜单（类型变化）。</summary>
    public static Transition MenuLayerTypeChanged => new("menu:layer_type_changed", (b, a) =>
        a.Screen != b.Screen || (a.Menu?.LayerType ?? "") != (b.Menu?.LayerType ?? ""));

    /// <summary>返回上一层：角色选择屏回单人子菜单，其它子菜单回主菜单本体。</summary>
    public static Transition MenuBackFrom(string layer) => layer == "character_select"
        ? new("menu:back->singleplayer", (_, a) => a.Screen == "menu.submenu" || a.Menu is { Layer: "main" })
        : new("menu:back->main", (_, a) => a.Menu is { Layer: "main" });

    /// <summary>离开主菜单族（开局 / 继续 / 读档）。</summary>
    public static Transition MenuLeft => new("menu:left", (_, a) =>
        !a.Screen.StartsWith("menu", StringComparison.Ordinal));

    /// <summary>主菜单弹出确认框。</summary>
    public static Transition MenuModalOpened => new("menu:modal", (_, a) => a.Screen == "menu.modal");

    /// <summary>角色选中状态变化（点同一张会取消选中）。</summary>
    public static Transition CharacterSelectionChanged(int index, string? id) =>
        new($"char:selected:{index}", (b, a) =>
            a.Screen != b.Screen
            || (a.Menu?.SelectedCharacter ?? "") != (b.Menu?.SelectedCharacter ?? "")
            || a.Menu?.Characters.FirstOrDefault(c => c.Index == index)?.Selected == true
            || id is not null && a.Menu?.Characters.FirstOrDefault(c => c.Index == index)?.Id == id);

    /// <summary>Embark 生效：离开角色选择屏（开始新一局）。</summary>
    public static Transition RunStarted => new("run:started", (_, a) =>
        a.Screen != "menu.character_select");

    /// <summary>暂停菜单关闭（resume / 进入设置 / 放弃流程）。</summary>
    public static Transition PauseLeft => new("pause:left", (_, a) => a.Screen != "pause");

    /// <summary>放弃本局弹出确认框。</summary>
    public static Transition AbandonConfirmOpened => new("pause:abandon_confirm", (_, a) => a.Screen == "modal");

    /// <summary>确认框关闭。</summary>
    public static Transition ModalClosed => new("modal:closed", (_, a) => a.Screen != "modal");

    /// <summary>局终屏按钮生效：main_menu 必须真的回到主菜单，其余只要求离开该屏。</summary>
    public static Transition GameOverHandled(string verb) => new($"game_over:{verb}", (_, a) =>
        verb == "main_menu"
            ? a.Screen.StartsWith("menu", StringComparison.Ordinal)
            : a.Screen != "game_over");
}
