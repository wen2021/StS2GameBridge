namespace GameBridge;

/// <summary>
/// 事件 / 商店 / 休息 / 宝箱 的语义动作（P3）：每个动作都"重读校验 → 点击 → 重读验证"。
/// 坐标、按钮、滚动、UI 时序全部留在这里，决策层只给 id。
/// </summary>
public sealed class ScreenActions
{
    private const int PollMs = 150;
    private const int ChangeTimeoutMs = 3000;

    private readonly IRunStateReader _run;
    private readonly InputSender _input;

    public ScreenActions(IRunStateReader run, InputSender input)
    {
        _run = run;
        _input = input;
    }

    // ---- 事件 ---------------------------------------------------------------

    /// <summary>event:&lt;index&gt;：点第 index 个事件选项（index 为当前 options 的稳定序号）。</summary>
    public ActionOutcome ChooseEventOption(int index)
    {
        RunSnapshot before = _run.ReadRun();
        if (!before.Ok)
            return Fail($"run read failed: {before.Error}");
        if (before.Screen is not ("event" or "event_combat"))
            return Fail($"not on event screen (screen={before.Screen})");

        EventPayload? payload = before.Event;
        if (payload is null)
            return Fail("event payload unavailable");

        EventOptionInfo? option = payload.Options.FirstOrDefault(o => o.Index == index);
        if (option is null)
            return Fail($"event option {index} out of range (count={payload.Options.Count})");
        if (option.Locked)
            return Fail($"event option {index} ({option.TextKey}) is locked");
        if (option.Screen is null)
            return Fail($"event option {index} has no clickable coordinate");

        ScreenPoint at = option.Screen;
        _input.Click(at.X, at.Y);
        return VerifyChange(before, at, "selected");
    }

    // ---- 商店 ---------------------------------------------------------------

    /// <summary>shop:open：点商人展开货架（展开前条目坐标都在屏外，不能买）。</summary>
    public ActionOutcome OpenShop()
    {
        RunSnapshot before = _run.ReadRun();
        if (!before.Ok)
            return Fail($"run read failed: {before.Error}");
        if (before.Screen != "shop")
            return Fail($"not on shop screen (screen={before.Screen})");

        ShopPayload? payload = before.Shop;
        if (payload is null)
            return Fail("shop payload unavailable");
        if (payload.IsOpen)
            return Fail("shop inventory is already open");
        if (payload.OpenScreen is null)
            return Fail("merchant button coordinate unavailable");

        ScreenPoint at = payload.OpenScreen;
        _input.Click(at.X, at.Y);

        RunSnapshot after = WaitFor(before, s => s.Screen != "shop" || s.Shop is { IsOpen: true }, 4000, out bool opened);
        if (opened)
        {
            // 等面板滑入稳定，后续读取的坐标才是最终位置。
            Thread.Sleep(350);
            after = _run.ReadRun();
        }
        return new ActionOutcome
        {
            Ok = opened,
            Status = opened ? "opened" : "unverified",
            ClickedAt = at,
            ScreenBefore = before.Screen,
            ScreenAfter = after.Ok ? after.Screen : null,
            Reason = opened ? null : "shop inventory did not open after click",
        };
    }

    /// <summary>shop:&lt;index&gt;：购买第 index 个货架条目（先校验库存与金币）。</summary>
    public ActionOutcome BuyShopEntry(int index)
    {
        RunSnapshot before = _run.ReadRun();
        if (!before.Ok)
            return Fail($"run read failed: {before.Error}");
        if (before.Screen != "shop")
            return Fail($"not on shop screen (screen={before.Screen})");

        ShopPayload? payload = before.Shop;
        if (payload is null)
            return Fail("shop payload unavailable");
        if (!payload.IsOpen)
            return Fail("shop inventory is closed (send shop:open first)");

        ShopEntryInfo? entry = payload.Entries.FirstOrDefault(e => e.Index == index);
        if (entry is null)
            return Fail($"shop entry {index} out of range (count={payload.Entries.Count})");
        if (!entry.Stocked)
            return Fail($"shop entry {index} ({entry.Item}) is out of stock");
        if (!entry.EnoughGold)
            return Fail($"not enough gold for shop entry {index} (cost={entry.Cost}, gold={payload.Gold})");
        if (entry.Screen is null)
            return Fail($"shop entry {index} has no clickable coordinate");

        ScreenPoint at = entry.Screen;
        _input.Click(at.X, at.Y);
        return VerifyChange(before, at, "bought");
    }

    /// <summary>shop:leave：先关货架（若展开），再点 ProceedButton 离开商店。</summary>
    public ActionOutcome LeaveShop()
    {
        RunSnapshot before = _run.ReadRun();
        if (!before.Ok)
            return Fail($"run read failed: {before.Error}");
        if (before.Screen != "shop")
            return Fail($"not on shop screen (screen={before.Screen})");

        ShopPayload? payload = before.Shop;
        if (payload is null)
            return Fail("shop payload unavailable");

        if (payload.IsOpen)
        {
            if (payload.BackScreen is null)
                return Fail("shop back button coordinate unavailable");
            ScreenPoint back = payload.BackScreen;
            _input.Click(back.X, back.Y);

            RunSnapshot closed = WaitFor(before, s => s.Shop is { IsOpen: false }, 2500, out bool didClose);
            if (!didClose)
                return Unverified(back, before.Screen, closed, "shop inventory did not close after click");
            payload = closed.Shop ?? payload;
            before = closed;
        }

        if (payload.ProceedScreen is null)
            return Fail("shop proceed button coordinate unavailable");
        ScreenPoint at = payload.ProceedScreen;
        _input.Click(at.X, at.Y);
        return VerifyChange(before, at, "left");
    }

    // ---- 休息处 -------------------------------------------------------------

    /// <summary>rest:&lt;OptionId&gt;：按 OptionId（HEAL/SMITH/...）选休息处选项。</summary>
    public ActionOutcome ChooseRestOption(string optionId)
    {
        RunSnapshot before = _run.ReadRun();
        if (!before.Ok)
            return Fail($"run read failed: {before.Error}");
        if (before.Screen != "rest")
            return Fail($"not on rest screen (screen={before.Screen})");

        RestPayload? payload = before.Rest;
        if (payload is null)
            return Fail("rest payload unavailable");

        RestOptionInfo? option = payload.Options.FirstOrDefault(
            o => string.Equals(o.OptionId, optionId, StringComparison.OrdinalIgnoreCase));
        if (option is null)
            return Fail($"rest option {optionId} not available (have: {string.Join(",", payload.Options.Select(o => o.OptionId))})");
        if (!option.Enabled)
            return Fail($"rest option {optionId} is disabled");
        if (option.Screen is null)
            return Fail($"rest option {optionId} has no clickable coordinate");

        ScreenPoint at = option.Screen;
        _input.Click(at.X, at.Y);
        return VerifyChange(before, at, "selected");
    }

    /// <summary>rest:skip：选项已清空时点 Proceed（跳过剩余休息选项）。</summary>
    public ActionOutcome SkipRest()
    {
        RunSnapshot before = _run.ReadRun();
        if (!before.Ok)
            return Fail($"run read failed: {before.Error}");
        if (before.Screen != "rest")
            return Fail($"not on rest screen (screen={before.Screen})");

        RestPayload? payload = before.Rest;
        if (payload is null)
            return Fail("rest payload unavailable");
        if (payload.Options.Count > 0)
            return Fail($"rest options still available ({payload.Options.Count}); choose one first");
        if (payload.ProceedScreen is null)
            return Fail("rest proceed button coordinate unavailable");

        ScreenPoint at = payload.ProceedScreen;
        _input.Click(at.X, at.Y);
        return VerifyChange(before, at, "skipped");
    }

    // ---- 宝箱 ---------------------------------------------------------------

    /// <summary>treasure:open：开箱（之后进入遗物选择）。</summary>
    public ActionOutcome OpenTreasure()
    {
        RunSnapshot before = _run.ReadRun();
        if (!before.Ok)
            return Fail($"run read failed: {before.Error}");
        if (before.Screen != "treasure")
            return Fail($"not on treasure screen (screen={before.Screen})");

        TreasurePayload? payload = before.Treasure;
        if (payload is null)
            return Fail("treasure payload unavailable");
        if (payload.RelicCollectionOpen)
            return Fail("chest is already open (relic selection active)");
        if (payload.ChestScreen is null)
            return Fail("chest button coordinate unavailable");

        ScreenPoint at = payload.ChestScreen;
        _input.Click(at.X, at.Y);

        RunSnapshot after = WaitFor(before,
            s => s.Screen != "treasure" || s.Treasure is { RelicCollectionOpen: true } || s.Treasure is { ProceedState: >= 2 },
          4000, out bool opened);
        return new ActionOutcome
        {
            Ok = opened,
            Status = opened ? "opened" : "unverified",
            ClickedAt = at,
            ScreenBefore = before.Screen,
            ScreenAfter = after.Ok ? after.Screen : null,
            Reason = opened ? null : "chest did not open after click",
        };
    }

    /// <summary>treasure:relic:&lt;index&gt;：在遗物选择界面选第 index 个遗物。</summary>
    public ActionOutcome PickTreasureRelic(int index)
    {
        RunSnapshot before = _run.ReadRun();
        if (!before.Ok)
            return Fail($"run read failed: {before.Error}");
        if (before.Screen != "treasure")
            return Fail($"not on treasure screen (screen={before.Screen})");

        TreasurePayload? payload = before.Treasure;
        if (payload is null)
            return Fail("treasure payload unavailable");
        if (!payload.RelicCollectionOpen)
            return Fail("relic selection is not open (open the chest first)");

        TreasureRelicInfo? relic = payload.Relics.FirstOrDefault(r => r.Index == index);
        if (relic is null)
            return Fail($"treasure relic {index} out of range (count={payload.Relics.Count})");
        if (relic.Screen is null)
            return Fail($"treasure relic {index} ({relic.Id}) has no clickable coordinate");

        ScreenPoint at = relic.Screen;
        _input.Click(at.X, at.Y);
        return VerifyChange(before, at, "selected");
    }

    /// <summary>treasure:proceed / treasure:skip：点 ProceedButton（skip 要求按钮当前是 Skip）。</summary>
    public ActionOutcome ProceedTreasure(bool requireSkip)
    {
        RunSnapshot before = _run.ReadRun();
        if (!before.Ok)
            return Fail($"run read failed: {before.Error}");
        if (before.Screen != "treasure")
            return Fail($"not on treasure screen (screen={before.Screen})");

        TreasurePayload? payload = before.Treasure;
        if (payload is null)
            return Fail("treasure payload unavailable");
        if (payload.ProceedState < 2)
            return Fail($"treasure proceed button not ready (state={payload.ProceedState})");
        if (requireSkip && !payload.ProceedIsSkip)
            return Fail("treasure skip button is not available yet");
        if (payload.ProceedScreen is null)
            return Fail("treasure proceed button coordinate unavailable");

        ScreenPoint at = payload.ProceedScreen;
        _input.Click(at.X, at.Y);
        return VerifyChange(before, at, requireSkip ? "skipped" : "proceeded");
    }

    // ---- 选卡屏 -------------------------------------------------------------

    /// <summary>card_select:&lt;i&gt;：选中/取消第 i 张（约束来自 prefs；不在预览态才允许改选）。</summary>
    public ActionOutcome SelectCard(int index)
    {
        RunSnapshot before = _run.ReadRun();
        if (!before.Ok)
            return Fail($"run read failed: {before.Error}");
        if (before.Screen != "card_select")
            return Fail($"not on card selection screen (screen={before.Screen})");

        CardSelectPayload? payload = before.CardSelect;
        if (payload is null)
            return Fail("card_select payload unavailable");
        if (payload.PreviewActive)
            return Fail("selection is in preview state; send card_select:confirm or card_select:cancel");

        // 整组选牌屏：点整组即选中并打开预览。
        if (payload.Bundles.Count > 0)
        {
            CardSelectBundleInfo? bundle = payload.Bundles.FirstOrDefault(b => b.Index == index);
            if (bundle is null)
                return Fail($"bundle {index} out of range (count={payload.Bundles.Count})");
            if (bundle.Screen is null)
                return Fail($"bundle {index} has no clickable coordinate");

            ScreenPoint bundleAt = bundle.Screen;
            _input.Click(bundleAt.X, bundleAt.Y);
            RunSnapshot after = WaitFor(before, s => s.CardSelect is { PreviewActive: true }, ChangeTimeoutMs, out bool opened);
            return new ActionOutcome
            {
                Ok = opened,
                Status = opened ? "bundle_selected" : "unverified",
                ClickedAt = bundleAt,
                ScreenBefore = before.Screen,
                ScreenAfter = after.Ok ? after.Screen : null,
                Reason = opened ? null : "bundle preview did not open",
            };
        }

        CardSelectCardInfo? card = payload.Cards.FirstOrDefault(c => c.Index == index);
        if (card is null)
            return Fail($"card {index} out of range (count={payload.Cards.Count})");
        if (payload.PrefsRead && !card.Selected && payload.SelectedCount >= payload.MaxSelect)
            return Fail($"selection is already full (max={payload.MaxSelect})");

        ScreenPoint? at = EnsureCardVisible(ref before, index);
        if (at is null)
            return Fail($"card {index} has no clickable coordinate (scrolling failed)");

        bool willSelect = !card.Selected;
        _input.Click(at.X, at.Y);
        return VerifyChange(before, at, willSelect ? "selected" : "deselected");
    }

    /// <summary>card_select:confirm：预览态点 %PreviewConfirm；否则点主确认进入预览。</summary>
    public ActionOutcome ConfirmCardSelect()
    {
        RunSnapshot before = _run.ReadRun();
        if (!before.Ok)
            return Fail($"run read failed: {before.Error}");
        if (before.Screen != "card_select")
            return Fail($"not on card selection screen (screen={before.Screen})");

        CardSelectPayload? payload = before.CardSelect;
        if (payload is null)
            return Fail("card_select payload unavailable");

        if (payload.PreviewActive)
        {
            if (payload.PreviewConfirmScreen is null)
                return Fail("preview confirm button coordinate unavailable");
            ScreenPoint at = payload.PreviewConfirmScreen;
            _input.Click(at.X, at.Y);
            RunSnapshot after = WaitFor(before, s => s.Screen != "card_select", ChangeTimeoutMs, out bool done);
            return new ActionOutcome
            {
                Ok = done,
                Status = done ? "confirmed" : "unverified",
                ClickedAt = at,
                ScreenBefore = before.Screen,
                ScreenAfter = after.Ok ? after.Screen : null,
                Reason = done ? null : "card selection screen did not close after confirm",
            };
        }

        if (!payload.ConfirmEnabled || payload.ConfirmScreen is null)
            return Fail($"confirm is not available (selected={payload.SelectedCount}, min={payload.MinSelect})");

        ScreenPoint confirmAt = payload.ConfirmScreen;
        _input.Click(confirmAt.X, confirmAt.Y);
        RunSnapshot preview = WaitFor(before, s => s.CardSelect is { PreviewActive: true }, ChangeTimeoutMs, out bool shown);
        return new ActionOutcome
        {
            Ok = shown,
            Status = shown ? "preview" : "unverified",
            ClickedAt = confirmAt,
            ScreenBefore = before.Screen,
            ScreenAfter = preview.Ok ? preview.Screen : null,
            Reason = shown ? null : "preview did not open after confirm",
        };
    }

    /// <summary>card_select:cancel：点 %Close 取消整屏选择（仅 Cancelable 时有意义）。</summary>
    public ActionOutcome CancelCardSelect()
    {
        RunSnapshot before = _run.ReadRun();
        if (!before.Ok)
            return Fail($"run read failed: {before.Error}");
        if (before.Screen != "card_select")
            return Fail($"not on card selection screen (screen={before.Screen})");

        CardSelectPayload? payload = before.CardSelect;
        if (payload is null)
            return Fail("card_select payload unavailable");
        if (!payload.Cancelable)
            return Fail("this selection is not cancelable");
        if (payload.CancelScreen is null)
            return Fail("cancel button coordinate unavailable");

        ScreenPoint at = payload.CancelScreen;
        _input.Click(at.X, at.Y);
        return VerifyChange(before, at, "cancelled");
    }

    /// <summary>card_select:skip：点 %SkipButton（仅 CanSkip 时可跳过整屏选择）。</summary>
    public ActionOutcome SkipCardSelect()
    {
        RunSnapshot before = _run.ReadRun();
        if (!before.Ok)
            return Fail($"run read failed: {before.Error}");
        if (before.Screen != "card_select")
            return Fail($"not on card selection screen (screen={before.Screen})");

        CardSelectPayload? payload = before.CardSelect;
        if (payload is null)
            return Fail("card_select payload unavailable");
        if (!payload.CanSkip || payload.SkipScreen is null)
            return Fail("skip is not available");

        ScreenPoint at = payload.SkipScreen;
        _input.Click(at.X, at.Y);
        return VerifyChange(before, at, "skipped");
    }

    /// <summary>
    /// 确保第 i 张卡在网格可视区内：坐标由网格公式算出，不可见时按方向滚轮滚动后重读，最多 12 次。
    /// </summary>
    private ScreenPoint? EnsureCardVisible(ref RunSnapshot snap, int index)
    {
        for (int attempt = 0; attempt < 12; attempt++)
        {
            CardSelectPayload? p = snap.CardSelect;
            CardSelectCardInfo? card = p?.Cards.FirstOrDefault(c => c.Index == index);
            if (p is null || card is null)
                return null;
            if (card.Visible && card.Screen is not null)
                return card.Screen;
            if (p.GridCenter is null || card.Direction.Length == 0)
                return null;

            // Win32：正值 = 滚轮向前（向上滚），负值 = 向用户方向（向下滚）。
            _input.Wheel(p.GridCenter.X, p.GridCenter.Y, card.Direction == "above" ? 3 : -3);
            Thread.Sleep(200);
            RunSnapshot next = _run.ReadRun();
            if (!next.Ok || next.Screen != "card_select")
                return null;
            snap = next;
        }
        return null;
    }

    // ---- 三选一遗物 / 终局 ---------------------------------------------

    /// <summary>relic:&lt;i&gt;：点第 i 个遗物 holder，等该屏关闭。</summary>
    public ActionOutcome SelectRelic(int index)
    {
        RunSnapshot before = _run.ReadRun();
        if (!before.Ok)
            return Fail($"run read failed: {before.Error}");
        if (before.Screen != "relic_select")
            return Fail($"not on relic selection screen (screen={before.Screen})");

        RelicChoiceInfo? relic = before.RelicSelect?.Relics.FirstOrDefault(r => r.Index == index);
        if (relic is null)
            return Fail($"relic {index} out of range (count={before.RelicSelect?.Relics.Count ?? 0})");
        if (relic.Screen is null)
            return Fail($"relic {index} has no clickable coordinate");

        ScreenPoint at = relic.Screen;
        _input.Click(at.X, at.Y);
        RunSnapshot after = WaitFor(before, s => s.Screen != "relic_select", ChangeTimeoutMs, out bool done);
        return done
            ? Completed(at, before, after, "selected")
            : Unverified(at, before, after, "relic selection screen did not close");
    }

    /// <summary>relic:skip：点 "SkipButton" 跳过三选一。</summary>
    public ActionOutcome SkipRelic()
    {
        RunSnapshot before = _run.ReadRun();
        if (!before.Ok)
            return Fail($"run read failed: {before.Error}");
        if (before.Screen != "relic_select")
            return Fail($"not on relic selection screen (screen={before.Screen})");

        ScreenPoint? at = before.RelicSelect?.SkipScreen;
        if (at is null)
            return Fail("relic skip button coordinate unavailable");

        _input.Click(at.X, at.Y);
        RunSnapshot after = WaitFor(before, s => s.Screen != "relic_select", ChangeTimeoutMs, out bool done);
        return done
            ? Completed(at, before, after, "skipped")
            : Unverified(at, before, after, "relic selection screen did not close");
    }

    /// <summary>game_over:continue|view_run|main_menu：点对应按钮。</summary>
    public ActionOutcome GameOverAction(string verb)
    {
        RunSnapshot before = _run.ReadRun();
        if (!before.Ok)
            return Fail($"run read failed: {before.Error}");
        if (before.Screen != "game_over")
            return Fail($"not on game over screen (screen={before.Screen})");

        GameOverPayload? p = before.GameOver;
        ScreenPoint? at = verb switch
        {
            "continue" => p?.ContinueScreen,
            "view_run" => p?.ViewRunScreen,
            "main_menu" => p?.MainMenuScreen,
            _ => null,
        };
        if (at is null)
            return Fail($"game_over verb '{verb}' is not available");

        _input.Click(at!.X, at.Y);
        RunSnapshot after = WaitFor(before,
            s => s.Screen != "game_over" || Fingerprint(s) != Fingerprint(before),
            3000, out bool changed);
        return changed
            ? Completed(at, before, after, verb == "main_menu" ? "returned_to_menu" : "clicked")
            : Unverified(at, before, after, "game over screen did not react");
    }

    // ---- 药水 ---------------------------------------------------------------

    /// <summary>potion:use:&lt;slot&gt; [target]：点槽位 → popup → Use；进入瞄准态时点目标敌人。</summary>
    public ActionOutcome UsePotion(int slot, int? targetSlot = null) => PotionCore(slot, discard: false, targetSlot);

    /// <summary>potion:discard:&lt;slot&gt;：点槽位 → popup → 点 Discard → 等药水离开腰带。</summary>
    public ActionOutcome DiscardPotion(int slot) => PotionCore(slot, discard: true);

    private ActionOutcome PotionCore(int slot, bool discard, int? targetSlot = null)
    {
        RunSnapshot before = _run.ReadRun();
        if (!before.Ok)
            return Fail($"run read failed: {before.Error}");

        PotionSlotInfo? info = before.PotionSlots.FirstOrDefault(x => x.Index == slot);
        if (info is null)
            return Fail($"potion slot {slot} is empty or not found");
        if (info.Screen is null)
            return Fail($"potion slot {slot} has no clickable coordinate");

        ScreenPoint slotAt = info.Screen;
        _input.Click(slotAt.X, slotAt.Y);
        RunSnapshot popped = WaitFor(before,
            s => PopupScreen(s, slot, discard) is not null, ChangeTimeoutMs, out bool opened);
        if (!opened)
            return Fail($"potion popup did not open (slot={slot})");

        ScreenPoint at = PopupScreen(popped, slot, discard)!;
        int potionsBefore = before.Player.Potions.Count;
        _input.Click(at.X, at.Y);

        // 点 Use 后三种走向：直接结算（自身/无目标）、进入瞄准态（popup 关闭等目标）、或按钮禁用（popup 仍在）。
        RunSnapshot afterUse = WaitFor(popped,
            s => PotionGone(s, potionsBefore) || PotionTargeting(s, slot) || !PotionPopupOpen(s, slot),
            ChangeTimeoutMs, out bool reacted);
        if (!reacted)
            return Unverified(at, before, afterUse, "potion neither resolved nor entered targeting");
        if (PotionGone(afterUse, potionsBefore))
            return Completed(at, before, afterUse, discard ? "discarded" : "used");

        // 瞄准态：按 target 指定敌人槽位，否则取第一个有坐标的存活敌人。
        EnemySnapshot? enemy = PickPotionTarget(afterUse, targetSlot);
        if (enemy?.Screen is null)
            return Fail("potion is targeting but no enemy coordinate is available (pass a target)");
        ScreenPoint enemyAt = enemy.Screen;
        _input.Click(enemyAt.X, enemyAt.Y);
        RunSnapshot after = WaitFor(afterUse,
            s => PotionGone(s, potionsBefore), ChangeTimeoutMs, out bool done);
        if (!done)
            return Unverified(enemyAt, before, after, "potion still in belt after target click");
        return Completed(enemyAt, before, after, "used");
    }

    private ActionOutcome Completed(ScreenPoint at, RunSnapshot before, RunSnapshot after, string status)
        => new()
        {
            Ok = true,
            Status = status,
            ClickedAt = at,
            ScreenBefore = before.Screen,
            ScreenAfter = after.Ok ? after.Screen : null,
        };

    private ActionOutcome Unverified(ScreenPoint at, RunSnapshot before, RunSnapshot after, string reason)
        => new()
        {
            Ok = false,
            Status = "unverified",
            ClickedAt = at,
            ScreenBefore = before.Screen,
            ScreenAfter = after.Ok ? after.Screen : null,
            Reason = reason,
        };

    private static bool PotionGone(RunSnapshot s, int countBefore)
        => s.Player.Potions.Count < countBefore;

    private static bool PotionTargeting(RunSnapshot s, int slot)
        => s.Targeting || s.PotionSlots.FirstOrDefault(x => x.Index == slot)?.Targeting == true;

    private static bool PotionPopupOpen(RunSnapshot s, int slot)
    {
        PotionSlotInfo? info = s.PotionSlots.FirstOrDefault(x => x.Index == slot);
        return info?.PopupUseScreen is not null || info?.PopupDiscardScreen is not null;
    }

    private static EnemySnapshot? PickPotionTarget(RunSnapshot s, int? targetSlot)
    {
        if (s.Combat is not { } combat)
            return null;
        if (targetSlot is { } slot)
            return combat.Enemies.FirstOrDefault(e => e.Slot == slot && e.Alive && e.Screen is not null);
        return combat.Enemies.FirstOrDefault(e => e.Alive && e.Screen is not null);
    }

    private static ScreenPoint? PopupScreen(RunSnapshot s, int slot, bool discard)
    {
        PotionSlotInfo? info = s.PotionSlots.FirstOrDefault(x => x.Index == slot);
        return discard ? info?.PopupDiscardScreen : info?.PopupUseScreen;
    }

    // ---- 轮询与摘要 ---------------------------------------------------------

    private ActionOutcome VerifyChange(RunSnapshot before, ScreenPoint at, string status)
    {
        RunSnapshot after = WaitFor(before, s => HasChanged(before, s), ChangeTimeoutMs, out bool changed);
        return new ActionOutcome
        {
            Ok = changed,
            Status = changed ? status : "unverified",
            ClickedAt = at,
            ScreenBefore = before.Screen,
            ScreenAfter = after.Ok ? after.Screen : null,
            Reason = changed ? null : "state did not change after click",
        };
    }

    private RunSnapshot WaitFor(RunSnapshot before, Func<RunSnapshot, bool> done, int timeoutMs, out bool ok)
    {
        long deadline = Environment.TickCount64 + timeoutMs;
        RunSnapshot last = before;
        while (Environment.TickCount64 < deadline)
        {
            Thread.Sleep(PollMs);
            RunSnapshot now = _run.ReadRun();
            if (!now.Ok)
                continue;
            last = now;
            if (done(now))
            {
                ok = true;
                return now;
            }
        }
        ok = false;
        return last;
    }

    /// <summary>可观测差异：屏幕变化，或该屏负载/玩家数值摘要变化（不含坐标）。</summary>
    private static bool HasChanged(RunSnapshot before, RunSnapshot after)
        => before.Screen != after.Screen || Fingerprint(before) != Fingerprint(after);

    private static string Fingerprint(RunSnapshot s)
    {
        var parts = new List<string>();
        if (s.Event is { } e)
            parts.Add($"ev:{e.IsFinished}:{string.Join(",", e.Options.Select(o => $"{o.Index}={o.TextKey}/{o.Chosen}"))}");
        if (s.Shop is { } sh)
            parts.Add($"shop:{sh.IsOpen}:{string.Join(",", sh.Entries.Select(x => $"{x.Index}={x.Stocked}/{x.Cost}"))}");
        if (s.Rest is { } r)
            parts.Add($"rest:{string.Join(",", r.Options.Select(o => $"{o.Index}={o.OptionId}"))}");
        if (s.Treasure is { } t)
            parts.Add($"tre:{t.RelicCollectionOpen}/{t.ProceedState}:{string.Join(",", t.Relics.Select(x => x.Id))}");
        if (s.CardSelect is { } cs)
            parts.Add($"cs:{cs.SelectedCount}/{string.Join(",", cs.Cards.Where(c => c.Selected).Select(c => c.Index))}");
        if (s.CardSelect is { Bundles.Count: > 0 } bsx)
            parts.Add($"bs:{bsx.PreviewActive}/{string.Join("|", bsx.Bundles.Select(b => string.Join("+", b.CardIds)))}");
        if (s.Player is { } p)
            parts.Add($"p:{p.Gold}/{p.DeckCount}/{p.Hp}");
        return string.Join("|", parts);
    }

    private static ActionOutcome Unverified(ScreenPoint at, string screen, RunSnapshot last, string reason) => new()
    {
        Ok = false,
        Status = "unverified",
        ClickedAt = at,
        ScreenBefore = screen,
        ScreenAfter = last.Ok ? last.Screen : null,
        Reason = reason,
    };

    private static ActionOutcome Fail(string reason) => ActionOutcome.Fail(reason);
}
