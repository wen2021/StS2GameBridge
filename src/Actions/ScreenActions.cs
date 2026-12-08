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
            return Fail($"run read failed: {before.Error}", Codes.StateReadFailed);
        if (before.Screen is not ("event" or "event_combat"))
            return Fail($"not on event screen (screen={before.Screen})", Codes.NotOnScreen);

        EventPayload? payload = before.Event;
        if (payload is null)
            return Fail("event payload unavailable");

        EventOptionInfo? option = payload.Options.FirstOrDefault(o => o.Index == index);
        if (option is null)
            return Fail($"event option {index} out of range (count={payload.Options.Count})");
        if (option.Locked)
            return Fail($"event option {index} ({option.TextKey}) is locked");
        // 内嵌商店展开时游戏会禁用 ProceedButton：先关货架，避免点空。
        if (option.Proceed && payload.Shop is { IsOpen: true })
            return Fail("event inventory is open; close it first (shop:leave)", null, "not_ready");
        if (option.Screen is null)
            return Fail($"event option {index} has no clickable coordinate");

        ScreenPoint at = option.Screen;
        _input.Click(at.X, at.Y);
        return VerifyChange(before, at, "selected", Expected.EventOptionChosen(index));
    }

    // ---- 商店 ---------------------------------------------------------------

    /// <summary>shop:open：点商人展开货架（展开前条目坐标都在屏外，不能买）。事件内嵌商店同样适用。</summary>
    public ActionOutcome OpenShop()
    {
        RunSnapshot before = _run.ReadRun();
        if (!before.Ok)
            return Fail($"run read failed: {before.Error}", Codes.StateReadFailed);

        ShopPayload? payload = ShopOf(before);
        if (payload is null)
            return Fail($"not on shop screen (screen={before.Screen})", Codes.NotOnScreen);
        if (payload.IsOpen)
            return Fail("shop inventory is already open");
        if (payload.OpenScreen is null)
            return Fail("merchant button coordinate unavailable");

        ScreenPoint at = payload.OpenScreen;
        _input.Click(at.X, at.Y);

        Transition expected = payload.Embedded ? Expected.EmbeddedShopOpened : Expected.ShopOpened;
        RunSnapshot after = WaitFor(before, s => expected.Holds(before, s), 4000, out bool opened);
        return new ActionOutcome
        {
            Ok = opened,
            Status = opened ? "opened" : "applied_but_unverified",
            ClickedAt = at,
            ScreenBefore = before.Screen,
            ScreenAfter = after.Ok ? after.Screen : null,
            Reason = opened ? null : $"declared transition '{expected.Name}' not observed after click",
            RetryAfterMs = opened ? null : PollMs,
            SnapshotAfter = after,
            InputSent = true,
        };
    }

    /// <summary>shop:&lt;index&gt;：购买第 index 个货架条目（先校验库存与金币）。事件内嵌商店同样适用。</summary>
    public ActionOutcome BuyShopEntry(int index)
    {
        RunSnapshot before = _run.ReadRun();
        if (!before.Ok)
            return Fail($"run read failed: {before.Error}", Codes.StateReadFailed);

        ShopPayload? payload = ShopOf(before);
        if (payload is null)
            return Fail($"not on shop screen (screen={before.Screen})", Codes.NotOnScreen);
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
        Transition expected = payload.Embedded
            ? Expected.EmbeddedShopEntryBought(index)
            : Expected.ShopEntryBought(index);
        return VerifyChange(before, at, "bought", expected);
    }

    /// <summary>
    /// shop:leave：普通商店先关货架再点 ProceedButton 离开；
    /// 事件内嵌商店（FakeMerchant）只关闭货架（返回箭头），离开事件由 event:0 负责。
    /// </summary>
    public ActionOutcome LeaveShop()
    {
        RunSnapshot before = _run.ReadRun();
        if (!before.Ok)
            return Fail($"run read failed: {before.Error}", Codes.StateReadFailed);

        ShopPayload? payload = ShopOf(before);
        if (payload is null)
            return Fail($"not on shop screen (screen={before.Screen})", Codes.NotOnScreen);

        if (payload.Embedded)
        {
            if (!payload.IsOpen)
                return Fail("event inventory is already closed");
            if (payload.BackScreen is null)
                return Fail("shop back button coordinate unavailable");
            ScreenPoint back = payload.BackScreen;
            _input.Click(back.X, back.Y);

            RunSnapshot afterClose = WaitFor(before, s => Expected.EmbeddedShopClosed.Holds(before, s),
                2500, out bool didClose);
            return new ActionOutcome
            {
                Ok = didClose,
                Status = didClose ? "closed" : "applied_but_unverified",
                ClickedAt = back,
                ScreenBefore = before.Screen,
                ScreenAfter = afterClose.Ok ? afterClose.Screen : null,
                Reason = didClose ? null : "event inventory did not close after click",
                RetryAfterMs = didClose ? null : PollMs,
                SnapshotAfter = afterClose,
                InputSent = true,
            };
        }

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
        return VerifyChange(before, at, "left", Expected.ShopLeft);
    }

    /// <summary>商店负载：普通商店取 RunSnapshot.Shop；事件内嵌商店取 Event.Shop。</summary>
    private static ShopPayload? ShopOf(RunSnapshot run) => run.Screen switch
    {
        "shop" => run.Shop,
        "event" => run.Event?.Shop,
        _ => null,
    };

    // ---- 休息处 -------------------------------------------------------------

    /// <summary>rest:&lt;OptionId&gt;：按 OptionId（HEAL/SMITH/...）选休息处选项。</summary>
    public ActionOutcome ChooseRestOption(string optionId)
    {
        RunSnapshot before = _run.ReadRun();
        if (!before.Ok)
            return Fail($"run read failed: {before.Error}", Codes.StateReadFailed);
        if (before.Screen != "rest")
            return Fail($"not on rest screen (screen={before.Screen})", Codes.NotOnScreen);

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
        return VerifyChange(before, at, "selected", Expected.RestOptionUsed(optionId));
    }

    /// <summary>rest:skip：选项已清空时点 Proceed（跳过剩余休息选项）。</summary>
    public ActionOutcome SkipRest()
    {
        RunSnapshot before = _run.ReadRun();
        if (!before.Ok)
            return Fail($"run read failed: {before.Error}", Codes.StateReadFailed);
        if (before.Screen != "rest")
            return Fail($"not on rest screen (screen={before.Screen})", Codes.NotOnScreen);

        RestPayload? payload = before.Rest;
        if (payload is null)
            return Fail("rest payload unavailable");
        if (payload.Options.Count > 0)
            return Fail($"rest options still available ({payload.Options.Count}); choose one first");
        if (payload.ProceedScreen is null)
            return Fail("rest proceed button coordinate unavailable");

        ScreenPoint at = payload.ProceedScreen;
        _input.Click(at.X, at.Y);
        return VerifyChange(before, at, "skipped", Expected.RestLeft);
    }

    // ---- 宝箱 ---------------------------------------------------------------

    /// <summary>treasure:open：开箱（之后进入遗物选择）。</summary>
    public ActionOutcome OpenTreasure()
    {
        RunSnapshot before = _run.ReadRun();
        if (!before.Ok)
            return Fail($"run read failed: {before.Error}", Codes.StateReadFailed);
        if (before.Screen != "treasure")
            return Fail($"not on treasure screen (screen={before.Screen})", Codes.NotOnScreen);

        TreasurePayload? payload = before.Treasure;
        if (payload is null)
            return Fail("treasure payload unavailable");
        if (payload.RelicCollectionOpen)
            return Fail("chest is already open (relic selection active)");
        if (payload.ChestScreen is null)
            return Fail("chest button coordinate unavailable");

        ScreenPoint at = payload.ChestScreen;
        _input.Click(at.X, at.Y);

        RunSnapshot after = WaitFor(before, s => Expected.ChestOpened.Holds(before, s), 4000, out bool opened);
        return new ActionOutcome
        {
            Ok = opened,
            Status = opened ? "opened" : "applied_but_unverified",
            ClickedAt = at,
            ScreenBefore = before.Screen,
            ScreenAfter = after.Ok ? after.Screen : null,
            Reason = opened ? null : $"declared transition '{Expected.ChestOpened.Name}' not observed after click",
            RetryAfterMs = opened ? null : PollMs,
            SnapshotAfter = after,
            InputSent = true,
        };
    }

    /// <summary>treasure:relic:&lt;index&gt;：在遗物选择界面选第 index 个遗物。</summary>
    public ActionOutcome PickTreasureRelic(int index)
    {
        RunSnapshot before = _run.ReadRun();
        if (!before.Ok)
            return Fail($"run read failed: {before.Error}", Codes.StateReadFailed);
        if (before.Screen != "treasure")
            return Fail($"not on treasure screen (screen={before.Screen})", Codes.NotOnScreen);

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
        return VerifyChange(before, at, "selected", Expected.TreasureRelicTaken(index));
    }

    /// <summary>treasure:proceed / treasure:skip：点 ProceedButton（skip 要求按钮当前是 Skip）。</summary>
    public ActionOutcome ProceedTreasure(bool requireSkip)
    {
        RunSnapshot before = _run.ReadRun();
        if (!before.Ok)
            return Fail($"run read failed: {before.Error}", Codes.StateReadFailed);
        if (before.Screen != "treasure")
            return Fail($"not on treasure screen (screen={before.Screen})", Codes.NotOnScreen);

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
        return VerifyChange(before, at, requireSkip ? "skipped" : "proceeded", Expected.TreasureProceeded);
    }

    // ---- 选卡屏 -------------------------------------------------------------

    /// <summary>card_select:&lt;i&gt;：选中/取消第 i 张（约束来自 prefs；不在预览态才允许改选）。</summary>
    public ActionOutcome SelectCard(int index)
    {
        RunSnapshot before = _run.ReadRun();
        if (!before.Ok)
            return Fail($"run read failed: {before.Error}", Codes.StateReadFailed);
        if (before.Screen != "card_select")
            return Fail($"not on card selection screen (screen={before.Screen})", Codes.NotOnScreen);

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
            RunSnapshot after = WaitFor(before, s => Expected.CardPreviewOpened.Holds(before, s), ChangeTimeoutMs, out bool opened);
            return new ActionOutcome
            {
                Ok = opened,
                Status = opened ? "bundle_selected" : "applied_but_unverified",
                ClickedAt = bundleAt,
                ScreenBefore = before.Screen,
                ScreenAfter = after.Ok ? after.Screen : null,
                Reason = opened ? null : $"declared transition '{Expected.CardPreviewOpened.Name}' not observed after click",
                RetryAfterMs = opened ? null : PollMs,
                SnapshotAfter = after,
                InputSent = true,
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
        return VerifyChange(before, at, willSelect ? "selected" : "deselected", Expected.CardSelectionToggled(index));
    }

    /// <summary>card_select:confirm：预览态点 %PreviewConfirm；否则点主确认进入预览。</summary>
    public ActionOutcome ConfirmCardSelect()
    {
        RunSnapshot before = _run.ReadRun();
        if (!before.Ok)
            return Fail($"run read failed: {before.Error}", Codes.StateReadFailed);
        if (before.Screen != "card_select")
            return Fail($"not on card selection screen (screen={before.Screen})", Codes.NotOnScreen);

        CardSelectPayload? payload = before.CardSelect;
        if (payload is null)
            return Fail("card_select payload unavailable");

        if (payload.PreviewActive)
        {
            // 预览层刚弹出时按钮可能还在滑入/布局中，坐标会短暂读不到：轮询等它出现。
            ScreenPoint? previewAt = payload.PreviewConfirmScreen;
            RunSnapshot latest = before;
            for (int i = 0; previewAt is null && i < 8; i++)
            {
                Thread.Sleep(PollMs);
                RunSnapshot again = _run.ReadRun();
                if (!again.Ok)
                    continue;
                latest = again;
                previewAt = again.CardSelect?.PreviewConfirmScreen;
                if (again.CardSelect is null || !again.CardSelect.PreviewActive)
                    break;
            }
            // 兜底：预览确认与主确认重合时，用主确认按钮的坐标。
            previewAt ??= payload.ConfirmScreen;
            if (previewAt is null)
                return Fail("preview confirm button coordinate unavailable", Codes.PreviewConfirmUnavailable);
            ScreenPoint at = previewAt;
            _input.Click(at.X, at.Y);
            RunSnapshot after = WaitFor(latest, s => Expected.CardSelectClosed.Holds(before, s), ChangeTimeoutMs, out bool done);
            return new ActionOutcome
            {
                Ok = done,
                Status = done ? "confirmed" : "applied_but_unverified",
                ClickedAt = at,
                ScreenBefore = before.Screen,
                ScreenAfter = after.Ok ? after.Screen : null,
                Reason = done ? null : $"declared transition '{Expected.CardSelectClosed.Name}' not observed after click",
                RetryAfterMs = done ? null : PollMs,
                SnapshotAfter = after,
                InputSent = true,
            };
        }

        if (!payload.ConfirmEnabled || payload.ConfirmScreen is null)
            return Fail($"confirm is not available (selected={payload.SelectedCount}, min={payload.MinSelect})");

        ScreenPoint confirmAt = payload.ConfirmScreen;
        _input.Click(confirmAt.X, confirmAt.Y);
        RunSnapshot preview = WaitFor(before, s => Expected.CardPreviewOpened.Holds(before, s), ChangeTimeoutMs, out bool shown);
        return new ActionOutcome
        {
            Ok = shown,
            Status = shown ? "preview" : "applied_but_unverified",
            ClickedAt = confirmAt,
            ScreenBefore = before.Screen,
            ScreenAfter = preview.Ok ? preview.Screen : null,
            Reason = shown ? null : $"declared transition '{Expected.CardPreviewOpened.Name}' not observed after click",
            RetryAfterMs = shown ? null : PollMs,
            SnapshotAfter = preview,
            InputSent = true,
        };
    }

    /// <summary>
    /// card_select:cancel：预览态点预览层取消（退回网格，%Close 此时被禁用）；
    /// 非预览态点 %Close 取消整屏（仅 Cancelable 时有意义）。
    /// </summary>
    public ActionOutcome CancelCardSelect()
    {
        RunSnapshot before = _run.ReadRun();
        if (!before.Ok)
            return Fail($"run read failed: {before.Error}", Codes.StateReadFailed);
        if (before.Screen != "card_select")
            return Fail($"not on card selection screen (screen={before.Screen})", Codes.NotOnScreen);

        CardSelectPayload? payload = before.CardSelect;
        if (payload is null)
            return Fail("card_select payload unavailable");
        if (!payload.Cancelable)
            return Fail("this selection is not cancelable");

        if (payload.PreviewActive)
        {
            // 预览层刚弹出时按钮可能还在滑入/布局中，坐标会短暂读不到：轮询等它出现。
            ScreenPoint? previewAt = payload.PreviewCancelScreen;
            RunSnapshot latest = before;
            for (int i = 0; previewAt is null && i < 8; i++)
            {
                Thread.Sleep(PollMs);
                RunSnapshot again = _run.ReadRun();
                if (!again.Ok)
                    continue;
                latest = again;
                previewAt = again.CardSelect?.PreviewCancelScreen;
                if (again.CardSelect is null || !again.CardSelect.PreviewActive)
                    break;
            }
            if (previewAt is null)
                return Fail("preview cancel button coordinate unavailable", Codes.PreviewCancelUnavailable);

            ScreenPoint clickAt = previewAt;
            _input.Click(clickAt.X, clickAt.Y);
            RunSnapshot after = WaitFor(latest, s => Expected.CardPreviewClosed.Holds(before, s), ChangeTimeoutMs, out bool closed);
            return new ActionOutcome
            {
                Ok = closed,
                Status = closed ? "preview_cancelled" : "applied_but_unverified",
                ClickedAt = clickAt,
                ScreenBefore = before.Screen,
                ScreenAfter = after.Ok ? after.Screen : null,
                Reason = closed ? null : $"declared transition '{Expected.CardPreviewClosed.Name}' not observed after click",
                RetryAfterMs = closed ? null : PollMs,
                SnapshotAfter = after,
                InputSent = true,
            };
        }

        if (payload.CancelScreen is null)
            return Fail("cancel button coordinate unavailable");

        ScreenPoint at = payload.CancelScreen;
        _input.Click(at.X, at.Y);
        return VerifyChange(before, at, "cancelled", Expected.CardSelectClosed);
    }

    /// <summary>card_select:skip：点 %SkipButton（仅 CanSkip 时可跳过整屏选择）。</summary>
    public ActionOutcome SkipCardSelect()
    {
        RunSnapshot before = _run.ReadRun();
        if (!before.Ok)
            return Fail($"run read failed: {before.Error}", Codes.StateReadFailed);
        if (before.Screen != "card_select")
            return Fail($"not on card selection screen (screen={before.Screen})", Codes.NotOnScreen);

        CardSelectPayload? payload = before.CardSelect;
        if (payload is null)
            return Fail("card_select payload unavailable");
        if (!payload.CanSkip || payload.SkipScreen is null)
            return Fail("skip is not available");

        ScreenPoint at = payload.SkipScreen;
        _input.Click(at.X, at.Y);
        return VerifyChange(before, at, "skipped", Expected.CardSelectClosed);
    }

    // ---- 战斗内手牌选择模式（hand_select） --------------------------------
    //
    // 触发来源：CardSelectCmd.FromHand（如 PhotonCut「选择一张手牌放到抽牌堆顶」）。
    // 此时 NPlayerHand 处于 Mode.SimpleSelect/UpgradeSelect：点手牌 = 选中（不是出牌），
    // 选够 MinSelect 后确认按钮滑出，点它才真正生效。出牌/结束回合在此模式下全部无效。
    //
    // 定位用 uid 点 holder 命中区，**不再用数字键**：数字键取 ActiveHolders（= 可见 holder），
    // 带过滤的选牌会把不合格 holder 置为不可见、下标左移，静默选错牌（v0.114 NPlayerHand L1443-1491）。

    /// <summary>select:&lt;uid&gt;：点该手牌 holder；按 _selectedCards 回读校验真正选中项。</summary>
    public ActionOutcome SelectHandCard(ulong uid)
    {
        RunSnapshot before = _run.ReadRun();
        if (!before.Ok)
            return Fail($"run read failed: {before.Error}", Codes.StateReadFailed);
        if (before.Screen != "hand_select")
            return Fail($"not on hand selection (screen={before.Screen})", Codes.NotOnScreen);

        HandSelectPayload? payload = before.HandSelect;
        if (payload is null)
            return Fail("hand_select payload unavailable");

        HandSelectCardInfo? card = payload.Cards.FirstOrDefault(c => c.Uid == uid);
        if (card is null)
        {
            return payload.SelectedUids.Contains(uid)
                ? Fail($"card {uid} is already selected (selected={payload.SelectedCount})",
                    Codes.AlreadySelected, "stale_choice")
                : Fail($"hand card {uid} is not a candidate (candidates={payload.Cards.Count})",
                    Codes.TargetNotFound, "stale_choice");
        }

        return ClickHandCard(before, payload, card);
    }

    /// <summary>select:slot:&lt;N&gt;（兼容旧格式 select:&lt;N&gt;）：按 hand 槽位选同一张牌。</summary>
    public ActionOutcome SelectHandCardAtSlot(int slot)
    {
        RunSnapshot before = _run.ReadRun();
        if (!before.Ok)
            return Fail($"run read failed: {before.Error}", Codes.StateReadFailed);
        if (before.Screen != "hand_select")
            return Fail($"not on hand selection (screen={before.Screen})", Codes.NotOnScreen);

        HandSelectPayload? payload = before.HandSelect;
        if (payload is null)
            return Fail("hand_select payload unavailable");

        HandSelectCardInfo? card = payload.Cards.FirstOrDefault(c => c.Slot == slot);
        if (card is null)
        {
            return Fail(
                $"hand slot {slot} is not a candidate (candidates={string.Join(",", payload.Cards.Select(c => c.Slot))})",
                Codes.TargetNotFound, "stale_choice");
        }

        return ClickHandCard(before, payload, card);
    }

    private ActionOutcome ClickHandCard(RunSnapshot before, HandSelectPayload payload, HandSelectCardInfo card)
    {
        if (payload.PrefsRead && payload.MaxSelect > 0 && payload.SelectedCount >= payload.MaxSelect)
            return Fail($"selection is already full (max={payload.MaxSelect})", Codes.SelectionFull);

        if (card.Screen is not { } at)
            return Fail($"hand card slot {card.Slot} ({card.Id}) has no clickable coordinate "
                        + "(holder container is out of sync with the hand pile)", null, "not_ready");

        _input.Click(at.X, at.Y);

        RunSnapshot after = WaitFor(before, s => HandSelectionMoved(before, s), ChangeTimeoutMs, out bool moved);
        if (!moved)
        {
            return new ActionOutcome
            {
                Ok = false,
                Status = "applied_but_unverified",
                Code = Codes.VerifyFailed,
                ScreenBefore = before.Screen,
                ScreenAfter = after.Ok ? after.Screen : null,
                ClickedAt = at,
                Reason = $"no card entered the selection after clicking {card.Id} (uid {card.Uid})",
                RetryAfterMs = PollMs,
                SnapshotAfter = after,
                InputSent = true,
            };
        }

        // 选牌态在选择瞬间就结束了（游戏自己收尾）：无法再回读 _selectedCards，只能如实标注。
        if (after.Screen != "hand_select" || after.HandSelect is not { } hsAfter)
        {
            return new ActionOutcome
            {
                Ok = true,
                Status = "selected",
                ScreenBefore = before.Screen,
                ScreenAfter = after.Ok ? after.Screen : null,
                ClickedAt = at,
                Reason = "selection closed right after select; selected uid not re-verified",
                SnapshotAfter = after,
                InputSent = true,
            };
        }

        var beforeSet = new HashSet<ulong>(payload.SelectedUids);
        List<ulong> gained = hsAfter.SelectedUids.Where(u => !beforeSet.Contains(u)).ToList();
        if (!gained.Contains(card.Uid))
        {
            return new ActionOutcome
            {
                Ok = false,
                Status = "failed",
                Code = Codes.VerifyFailed,
                ScreenBefore = before.Screen,
                ScreenAfter = after.Ok ? after.Screen : null,
                ClickedAt = at,
                Reason = $"expected uid {card.Uid} / actual uid "
                         + (gained.Count == 0 ? "none" : string.Join(",", gained)),
                SnapshotAfter = after,
                InputSent = true,
            };
        }

        // 选满 MaxSelect：确认按钮已滑出，直接确认，省掉上层一次往返。
        bool reachedMax = hsAfter.MaxSelect > 0 && hsAfter.SelectedCount >= hsAfter.MaxSelect;
        if (!reachedMax)
        {
            return new ActionOutcome
            {
                Ok = true,
                Status = "selected",
                ScreenBefore = before.Screen,
                ScreenAfter = after.Ok ? after.Screen : null,
                ClickedAt = at,
                SnapshotAfter = after,
                InputSent = true,
            };
        }

        ActionOutcome confirmed = ConfirmHandSelect();
        return confirmed with
        {
            ScreenBefore = before.Screen,
            Status = confirmed.Ok ? "selected_and_confirmed" : "selected",
        };
    }

    /// <summary>select:confirm：点手牌选择模式的确认按钮（选够 MinSelect 后可用）。</summary>
    public ActionOutcome ConfirmHandSelect()
    {
        RunSnapshot before = _run.ReadRun();
        if (!before.Ok)
            return Fail($"run read failed: {before.Error}", Codes.StateReadFailed);
        if (before.Screen != "hand_select")
            return Fail($"not on hand selection (screen={before.Screen})", Codes.NotOnScreen);

        HandSelectPayload? payload = before.HandSelect;
        if (payload is null)
            return Fail("hand_select payload unavailable");
        if (!payload.ConfirmEnabled || payload.ConfirmScreen is null)
            return Fail($"confirm is not available (selected={payload.SelectedCount}, min={payload.MinSelect})");

        ScreenPoint at = payload.ConfirmScreen;
        _input.Click(at.X, at.Y);

        RunSnapshot after = WaitFor(before, s => s.Ok && s.Screen != "hand_select", ChangeTimeoutMs, out bool closed);
        return new ActionOutcome
        {
            Ok = closed,
            Status = closed ? "confirmed" : "applied_but_unverified",
            Code = closed ? null : Codes.VerifyFailed,
            ClickedAt = at,
            ScreenBefore = before.Screen,
            ScreenAfter = after.Ok ? after.Screen : null,
            Reason = closed ? null : "hand selection did not close after confirm click",
            RetryAfterMs = closed ? null : PollMs,
            SnapshotAfter = after,
            InputSent = true,
        };
    }

    /// <summary>
    /// select:cancel：退出可取消的手牌选择（仅 prefs.Cancelable 时提供）。
    /// 入口是选择模式的 backstop 面板：右键点它（右键不会被卡牌当成选中，见 NCardHolder.OnMouseReleased
    /// 只对 Left 生效），随后必须观测到选择态结束才算成功。
    /// </summary>
    public ActionOutcome CancelHandSelect()
    {
        RunSnapshot before = _run.ReadRun();
        if (!before.Ok)
            return Fail($"run read failed: {before.Error}", Codes.StateReadFailed);
        if (before.Screen != "hand_select")
            return Fail($"not on hand selection (screen={before.Screen})", Codes.NotOnScreen);

        HandSelectPayload? payload = before.HandSelect;
        if (payload is null)
            return Fail("hand_select payload unavailable");
        if (!payload.Cancelable)
            return Fail("this hand selection is not cancelable", Codes.TargetNotFound);
        if (payload.CancelScreen is not { } at)
            return Fail("cancel panel coordinate unavailable", Codes.TargetNotFound);

        _input.Click(at.X, at.Y, "right");

        RunSnapshot after = WaitFor(before, s => s.Ok && s.Screen != "hand_select", ChangeTimeoutMs, out bool closed);
        return new ActionOutcome
        {
            Ok = closed,
            Status = closed ? "canceled" : "applied_but_unverified",
            Code = closed ? null : Codes.VerifyFailed,
            ClickedAt = at,
            ScreenBefore = before.Screen,
            ScreenAfter = after.Ok ? after.Screen : null,
            Reason = closed ? null : "hand selection did not close after cancel click",
            RetryAfterMs = closed ? null : PollMs,
            SnapshotAfter = after,
            InputSent = true,
        };
    }

    /// <summary>手牌选择是否发生了推进：已选集合变化（含"换掉一张"），或该模式已结束。</summary>
    private static bool HandSelectionMoved(RunSnapshot before, RunSnapshot after)
    {
        if (!after.Ok)
            return false;
        if (after.Screen != "hand_select")
            return true;
        if (after.HandSelect is not { } hs)
            return false;
        List<ulong> prev = before.HandSelect?.SelectedUids ?? new List<ulong>();
        return hs.SelectedUids.Count != prev.Count || hs.SelectedUids.Except(prev).Any();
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
            // 等"该卡进入可视区"这个声明条件，不再固定 sleep 赌滚动动画时长。
            RunSnapshot next = WaitFor(snap, s => CardIsVisible(s, index), 1200, out _);
            if (!next.Ok || next.Screen != "card_select")
                return null;
            snap = next;
        }
        return null;
    }

    private static bool CardIsVisible(RunSnapshot s, int index)
        => s.CardSelect?.Cards.FirstOrDefault(c => c.Index == index) is { Visible: true, Screen: not null };

    // ---- 三选一遗物 / 终局 ---------------------------------------------

    /// <summary>relic:&lt;i&gt;：点第 i 个遗物 holder，等该屏关闭。</summary>
    public ActionOutcome SelectRelic(int index)
    {
        RunSnapshot before = _run.ReadRun();
        if (!before.Ok)
            return Fail($"run read failed: {before.Error}", Codes.StateReadFailed);
        if (before.Screen != "relic_select")
            return Fail($"not on relic selection screen (screen={before.Screen})", Codes.NotOnScreen);

        RelicChoiceInfo? relic = before.RelicSelect?.Relics.FirstOrDefault(r => r.Index == index);
        if (relic is null)
            return Fail($"relic {index} out of range (count={before.RelicSelect?.Relics.Count ?? 0})");
        if (relic.Screen is null)
            return Fail($"relic {index} has no clickable coordinate");

        ScreenPoint at = relic.Screen;
        _input.Click(at.X, at.Y);
        RunSnapshot after = WaitFor(before, s => Expected.RelicSelectClosed.Holds(before, s), ChangeTimeoutMs, out bool done);
        return done
            ? Completed(at, before, after, "selected")
            : Unverified(at, before, after, $"declared transition '{Expected.RelicSelectClosed.Name}' not observed");
    }

    /// <summary>relic:skip：点 "SkipButton" 跳过三选一。</summary>
    public ActionOutcome SkipRelic()
    {
        RunSnapshot before = _run.ReadRun();
        if (!before.Ok)
            return Fail($"run read failed: {before.Error}", Codes.StateReadFailed);
        if (before.Screen != "relic_select")
            return Fail($"not on relic selection screen (screen={before.Screen})", Codes.NotOnScreen);

        ScreenPoint? at = before.RelicSelect?.SkipScreen;
        if (at is null)
            return Fail("relic skip button coordinate unavailable");

        _input.Click(at.X, at.Y);
        RunSnapshot after = WaitFor(before, s => Expected.RelicSelectClosed.Holds(before, s), ChangeTimeoutMs, out bool done);
        return done
            ? Completed(at, before, after, "skipped")
            : Unverified(at, before, after, $"declared transition '{Expected.RelicSelectClosed.Name}' not observed");
    }

    /// <summary>game_over:continue|view_run|main_menu：点对应按钮（按钮未启用时直接 not_ready，不发输入）。</summary>
    public ActionOutcome GameOverAction(string verb)
    {
        RunSnapshot before = _run.ReadRun();
        if (!before.Ok)
            return Fail($"run read failed: {before.Error}", Codes.StateReadFailed);
        if (before.Screen != "game_over")
            return Fail($"not on game over screen (screen={before.Screen})", Codes.NotOnScreen, "stale_choice");

        GameOverPayload? p = before.GameOver;
        if (p is null)
            return Fail("game over payload unavailable", null, "not_ready");
        if (!p.CanPress(verb))
            return Fail($"game_over '{verb}' is not ready (enabled=false; the screen is still animating)",
                null, "not_ready");

        ScreenPoint at = verb switch
        {
            "continue" => p.ContinueScreen!,
            "view_run" => p.ViewRunScreen!,
            _ => p.MainMenuScreen!,
        };

        _input.Click(at.X, at.Y);
        Transition expected = Expected.GameOverHandled(verb);
        RunSnapshot after = WaitFor(before, s => expected.Holds(before, s), 6000, out bool applied);
        return applied
            ? Completed(at, before, after, verb == "main_menu" ? "returned_to_menu" : "clicked")
            : Unverified(at, before, after, $"declared transition '{expected.Name}' not observed after click");
    }

    // ---- 局内：暂停 / 弹窗 / 退出到主菜单 -----------------------------------

    /// <summary>pause:&lt;button&gt;：点暂停菜单按钮（resume/settings/compendium/give_up/disconnect/save_and_quit/back）。</summary>
    public ActionOutcome PauseAction(string buttonId)
    {
        RunSnapshot before = _run.ReadRun();
        if (!before.Ok)
            return Fail($"run read failed: {before.Error}", Codes.StateReadFailed);
        if (before.Screen != "pause")
            return Fail($"not on pause menu (screen={before.Screen})", Codes.NotOnScreen, "stale_choice");

        MenuButtonInfo? button = before.Pause?.Buttons.FirstOrDefault(b => b.Id == buttonId);
        if (button is null)
            return Fail($"pause button '{buttonId}' is not available"
                        + $" (have: {string.Join(",", before.Pause?.Buttons.Select(b => b.Id) ?? Array.Empty<string>())})",
                null, "stale_choice");
        if (!button.Visible || button.Screen is null)
            return Fail($"pause button '{buttonId}' is not clickable", null, "not_ready");
        if (!button.Enabled)
            return Fail($"pause button '{buttonId}' is disabled", null, "not_ready");

        // 只有"放弃本局"会弹确认框，其余都是离开暂停屏。
        Transition expected = buttonId == "give_up" ? Expected.AbandonConfirmOpened : Expected.PauseLeft;
        ScreenPoint at = button.Screen;
        _input.Click(at.X, at.Y);
        return VerifyChange(before, at, "clicked", expected);
    }

    /// <summary>modal:yes|no：点通用确认弹窗的确认/取消。</summary>
    public ActionOutcome ModalAction(bool yes)
    {
        RunSnapshot before = _run.ReadRun();
        if (!before.Ok)
            return Fail($"run read failed: {before.Error}", Codes.StateReadFailed);
        if (before.Screen != "modal")
            return Fail($"not on a modal screen (screen={before.Screen})", Codes.NotOnScreen, "stale_choice");

        ScreenPoint? at = yes ? before.Modal?.Yes : before.Modal?.No;
        if (at is null)
            return Fail($"modal has no '{(yes ? "yes" : "no")}' button", null, "not_ready");

        _input.Click(at.X, at.Y);
        return VerifyChange(before, at, yes ? "confirmed" : "cancelled", Expected.ModalClosed);
    }

    /// <summary>
    /// quit:main_menu —— 一句调用走完"局内 → 主菜单"（放弃本局）：
    /// ESC 打开暂停 → give_up → 确认弹窗 yes → 局终屏 → main menu。
    /// 每一步都复用原子动作 + 声明转换（含"按钮 enabled 才点"），不 sleep、不盲点。
    /// </summary>
    public ActionOutcome QuitToMainMenu()
    {
        RunSnapshot before = _run.ReadRun();
        if (!before.Ok)
            return Fail($"run read failed: {before.Error}", Codes.StateReadFailed);
        if (before.Screen.StartsWith("menu", StringComparison.Ordinal))
            return new ActionOutcome { Ok = true, Status = "already_in_menu", ScreenAfter = before.Screen };

        ScreenPoint? lastAt = null;

        // 1) 暂停菜单（局终屏不需要暂停，直接走第 4 步；已经开着就跳过）
        RunSnapshot curb = before;
        if (curb.Screen is not ("pause" or "game_over"))
        {
            _input.PressKey("Escape");
            curb = WaitFor(before, s => s.Screen is "pause" or "modal" || s.Screen.StartsWith("menu"),
                4000, out bool paused);
            if (!paused)
                return Unverified(lastAt ?? new ScreenPoint(), before, curb, "pause menu did not open after Escape");
        }

        // 2) 放弃本局 → 确认弹窗
        if (curb.Screen == "pause")
        {
            ActionOutcome giveUp = PauseAction("give_up");
            if (!giveUp.Ok)
                return giveUp with { ScreenBefore = before.Screen };
            lastAt = giveUp.ClickedAt;
            curb = giveUp.SnapshotAfter ?? _run.ReadRun();
        }

        // 3) 确认弹窗 yes
        if (curb.Screen == "modal")
        {
            ActionOutcome confirmed = ModalAction(true);
            if (!confirmed.Ok)
                return confirmed with { ScreenBefore = before.Screen };
            lastAt = confirmed.ClickedAt;
            curb = confirmed.SnapshotAfter ?? _run.ReadRun();
        }

        // 4) 局终屏 → 主菜单：等按钮真的 enable（不再用固定 sleep 赌淡入时长）
        if (curb.Screen == "game_over")
        {
            RunSnapshot ready = WaitFor(curb,
                s => s.Screen != "game_over" || s.GameOver is { MainMenuEnabled: true }, 8000, out bool enabled);
            if (enabled && ready.Screen == "game_over" && ready.GameOver is { MainMenuEnabled: true })
            {
                ActionOutcome back = GameOverAction("main_menu");
                if (!back.Ok)
                    return back with { ScreenBefore = before.Screen };
                lastAt = back.ClickedAt;
                curb = back.SnapshotAfter ?? _run.ReadRun();
            }
            else if (ready.Screen == "game_over")
            {
                return new ActionOutcome
                {
                    Ok = false, Status = "not_ready", Reason = "game over main-menu button not enabled yet",
                    RetryAfterMs = PollMs, ScreenBefore = before.Screen, ScreenAfter = ready.Screen,
                };
            }
        }

        RunSnapshot end = WaitFor(curb, s => s.Screen.StartsWith("menu", StringComparison.Ordinal), 15000, out bool atMenu);
        return atMenu
            ? Completed(lastAt ?? new ScreenPoint(), before, end, "at_main_menu")
            : Unverified(lastAt ?? new ScreenPoint(), before, end, "did not reach main menu");
    }

    // ---- 主菜单 / 角色选择 ---------------------------------------------------

    /// <summary>
    /// menu:&lt;button&gt;：点主菜单族里的一颗语义按钮（continue/abandon/singleplayer/multiplayer/settings/
    /// standard/daily/dread/blitz/custom/back/confirm/patch_notes_back/modal_yes/modal_no）。
    /// </summary>
    public ActionOutcome MenuAction(string buttonId)
    {
        RunSnapshot before = _run.ReadRun();
        if (!before.Ok)
            return Fail($"run read failed: {before.Error}", Codes.StateReadFailed);
        if (before.Menu is null)
            return Fail($"not on a main menu screen (screen={before.Screen})", Codes.NotOnScreen);

        MenuButtonInfo? button = before.Menu.Buttons.FirstOrDefault(b => b.Id == buttonId);
        if (button is null)
            return Fail($"menu button '{buttonId}' is not available on layer '{before.Menu.Layer}'"
                        + $" (have: {string.Join(",", before.Menu.Buttons.Select(b => b.Id))})", null, "stale_choice");
        if (!button.Visible)
            return Fail($"menu button '{buttonId}' is hidden in the current state", null, "not_ready");
        if (!button.Enabled)
            return Fail($"menu button '{buttonId}' is disabled", null, "not_ready");
        if (button.Screen is null)
            return Fail($"menu button '{buttonId}' has no clickable coordinate", null, "not_ready");

        // 每颗按钮声明自己的预期转换（"变了任何一点"不算成功——那正是误点"每日挑战"却没被发现的原因）。
        Transition expected = buttonId switch
        {
            "continue" => Expected.MenuLeft,
            "abandon" => Expected.MenuModalOpened,
            "singleplayer" => Expected.MenuLayerIs("singleplayer"),
            "standard" => Expected.CharacterSelectOpened,
            "back" => Expected.MenuBackFrom(before.Menu.Layer),
            "patch_notes_back" => Expected.ScreenIs("menu"),
            "modal_yes" or "modal_no" => Expected.MenuLayerTypeChanged,
            "multiplayer" or "settings" or "daily" or "blitz" or "dread" or "custom" => Expected.MenuLayerTypeChanged,
            _ => ThrowUnknownMenuButton(buttonId),
        };

        ScreenPoint at = button.Screen;
        _input.Click(at.X, at.Y);

        // continue 会载入存档（最长几秒），其余（子菜单切换/弹窗）很快。
        int timeout = buttonId == "continue" ? 20000 : ChangeTimeoutMs;
        RunSnapshot after = WaitFor(before, s => expected.Holds(before, s), timeout, out bool applied);
        return applied
            ? Completed(at, before, after, "clicked")
            : Unverified(at, before, after, $"declared transition '{expected.Name}' not observed after click");
    }

    private static Transition ThrowUnknownMenuButton(string buttonId) =>
        throw new ArgumentOutOfRangeException(nameof(buttonId), buttonId, "no declared transition for menu button");

    /// <summary>char:&lt;index&gt;：选第 index 个角色。锁定角色也可点（游戏会禁用 Embark）。</summary>
    public ActionOutcome SelectCharacter(int index)
    {
        RunSnapshot before = _run.ReadRun();
        if (!before.Ok)
            return Fail($"run read failed: {before.Error}", Codes.StateReadFailed);
        if (before.Screen != "menu.character_select")
            return Fail($"not on character select screen (screen={before.Screen})", Codes.NotOnScreen);

        MenuCharacterInfo? character = before.Menu?.Characters.FirstOrDefault(c => c.Index == index);
        if (character is null)
            return Fail($"character {index} out of range (count={before.Menu?.Characters.Count ?? 0})");
        if (character.Screen is null)
            return Fail($"character {index} ({character.Id}) has no clickable coordinate");

        ScreenPoint at = character.Screen;
        _input.Click(at.X, at.Y);
        return VerifyChange(before, at, character.Selected ? "deselected" : "selected",
            Expected.CharacterSelectionChanged(index, character.Id));
    }

    /// <summary>char:confirm：点 Embark 开局（等离开主菜单族）。</summary>
    public ActionOutcome ConfirmCharacter()
    {
        RunSnapshot before = _run.ReadRun();
        if (!before.Ok)
            return Fail($"run read failed: {before.Error}", Codes.StateReadFailed);
        if (before.Screen != "menu.character_select")
            return Fail($"not on character select screen (screen={before.Screen})", Codes.NotOnScreen);

        MenuButtonInfo? embark = before.Menu?.Buttons.FirstOrDefault(b => b.Id == "confirm");
        if (embark is null || embark.Screen is null)
            return Fail("embark button coordinate unavailable", null, "not_ready");
        if (!before.Menu!.CanConfirm)
            return Fail($"embark is disabled (selected={before.Menu.SelectedCharacter ?? "none"})", null, "not_ready");

        ScreenPoint at = embark.Screen;
        _input.Click(at.X, at.Y);

        RunSnapshot after = WaitFor(before, s => Expected.RunStarted.Holds(before, s), 20000, out bool started);
        return started
            ? Completed(at, before, after, "started")
            : Unverified(at, before, after, $"declared transition '{Expected.RunStarted.Name}' not observed");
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
            return Fail($"run read failed: {before.Error}", Codes.StateReadFailed);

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
            SnapshotAfter = after,
            InputSent = true,
        };

    private ActionOutcome Unverified(ScreenPoint at, RunSnapshot before, RunSnapshot after, string reason)
        => new()
        {
            Ok = false,
            Status = "applied_but_unverified",
            Code = Codes.VerifyFailed,
            ClickedAt = at,
            ScreenBefore = before.Screen,
            ScreenAfter = after.Ok ? after.Screen : null,
            Reason = reason,
            RetryAfterMs = PollMs,
            SnapshotAfter = after,
            InputSent = true,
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

    // ---- 轮询与验证 ---------------------------------------------------------

    /// <summary>
    /// 点击后的验证：必须观测到该动作**声明**的转换（<paramref name="expected"/>）才算成功。
    /// 不再用"任何差异都算成功"的通用指纹——那会把点错按钮误判为成功。
    /// </summary>
    private ActionOutcome VerifyChange(RunSnapshot before, ScreenPoint at, string status, Transition expected)
    {
        RunSnapshot after = WaitFor(before, s => expected.Holds(before, s), ChangeTimeoutMs, out bool applied);
        return new ActionOutcome
        {
            Ok = applied,
            Status = applied ? status : "applied_but_unverified",
            ClickedAt = at,
            ScreenBefore = before.Screen,
            ScreenAfter = after.Ok ? after.Screen : null,
            Reason = applied ? null : $"declared transition '{expected.Name}' not observed after click",
            RetryAfterMs = applied ? null : PollMs,
            SnapshotAfter = after,
            InputSent = true,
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

    /// <summary>多点流程里的中间步失败（已发过输入）：与实例版同一形状，避免出现契约外的 status。</summary>
    private static ActionOutcome Unverified(ScreenPoint at, string screen, RunSnapshot last, string reason) => new()
    {
        Ok = false,
        Status = "applied_but_unverified",
        Code = Codes.VerifyFailed,
        ClickedAt = at,
        ScreenBefore = screen,
        ScreenAfter = last.Ok ? last.Screen : null,
        Reason = reason,
        RetryAfterMs = PollMs,
        SnapshotAfter = last,
        InputSent = true,
    };

    private static ActionOutcome Fail(string reason, string? code = null, string status = "failed") =>
        ActionOutcome.Fail(reason, status, code);
}
