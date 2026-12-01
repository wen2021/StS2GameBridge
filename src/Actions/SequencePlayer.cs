using System.Text.Json;

namespace GameBridge;

// ============================================================================
// 批量顺序出牌（docs/bridge-state-api.md §3）。
// 核心原则：不预测、只重读 —— 每步执行前重新读快照，uid>card>slot 解析，
// 执行后重读验证；uid 消失（变形/消耗）记 gone，不盲打。
//
// 执行侧抽象成 ISequenceExecutor（选牌/点坐标/Down/结束回合/取消），
// 生产用 GameActionsExecutor 包装 GameActions+InputSender（沿用前台安全阀），
// 测试注入记录调用的假实现，绝不触碰活体游戏。
// ============================================================================

/// <summary>一步执行所需的最小输入动作集。坐标为客户区像素。</summary>
public interface ISequenceExecutor
{
    /// <summary>数字键选牌（0 基手牌序号）。</summary>
    void SelectCard(int slot);
    /// <summary>在客户区坐标点击（点敌人目标）。</summary>
    void ClickAt(int x, int y);
    /// <summary>放出选中的无目标/self 牌。</summary>
    void ReleaseCard();
    /// <summary>按 E 结束回合。</summary>
    void EndTurn();
    /// <summary>按 Escape 取消（清理悬停选牌状态）。</summary>
    void Cancel();
}

/// <summary>
/// 生产适配器：把执行抽象落到已验证的 GameActions/InputSender 链路。
///
/// 出牌释放的实测机制（v0.114.0 反编译 + 活体验证）：
/// - 数字键选牌后，游戏按「最近输入设备」建 NMouseCardPlay（鼠标模式）或 NControllerCardPlay（手柄/键盘模式）。
/// - 鼠标模式下 AnyEnemy 牌：点敌人即打出（SingleCreatureTargeting，ClickMouseToTarget）。
/// - 鼠标模式下 Self/None/AllEnemies 牌：卡跟随鼠标，**鼠标在出牌区（虚拟 Y&lt;910）按下左键**才打出
///   （MultiCreatureTargeting 等 _isLeftMouseDown）；按 Down 无效。
/// - 键盘模式下 Self 牌要按 Space（select）确认。
/// 对策：选牌前先动一下鼠标强制切到鼠标模式（统一走鼠标路径），
/// 无目标牌把鼠标移到出牌区安全点（画面中上）再点一下。
/// </summary>
public sealed class GameActionsExecutor : ISequenceExecutor
{
    private readonly GameActions _actions;
    private readonly InputSender _input;
    private readonly GameWindow _window;

    public GameActionsExecutor(GameActions actions, InputSender input, GameWindow window)
    {
        _actions = actions;
        _input = input;
        _window = window;
    }

    /// <summary>出牌区安全点：画面水平中央、高度 40%（虚拟 Y≈432 &lt; 910，远离手牌与敌人）。</summary>
    private (int X, int Y) PlayZonePoint()
    {
        var r = _window.ClientRect;
        return (r.Width / 2, r.Height * 2 / 5);
    }

    public void SelectCard(int slot)
    {
        // 先动鼠标：强制鼠标模式，避免落入键盘模式（Self 牌释放方式不同）。
        var (x, y) = PlayZonePoint();
        _input.MoveMouse(x, y);
        _actions.SelectCard(slot);
    }

    public void ClickAt(int x, int y) => _input.Click(x, y);

    public void ReleaseCard()
    {
        // 鼠标模式 MultiCreatureTargeting：鼠标在出牌区按下左键即完成释放。
        var (x, y) = PlayZonePoint();
        _input.MoveMouse(x, y);
        Thread.Sleep(60);
        _input.Click(x, y);
    }

    public void EndTurn() => _actions.EndTurn();

    public void Cancel()
    {
        // 清理悬停选牌用右键（NMouseCardPlay 右键=CancelPlayCard）。
        // 不能用 Escape：无选牌时 Escape 会打开暂停菜单，吞掉后续所有输入。
        var (x, y) = PlayZonePoint();
        _input.Click(x, y, "right");
    }
}

/// <summary>play-sequence 请求体。</summary>
public sealed record SequenceRequest
{
    public List<SequenceStep> Steps { get; init; } = new();
    /// <summary>每步执行后的等待（给动画/抽牌留时间）。</summary>
    public int StepDelayMs { get; init; } = 450;
    /// <summary>skipped/failed/gone 时是否中止后续步骤。</summary>
    public bool StopOnFail { get; init; } = true;
    /// <summary>只解析不执行（不发任何输入）。</summary>
    public bool DryRun { get; init; }
}

/// <summary>单步：uid/card/slot 三选一（优先级 uid>card>slot），或 endTurn。</summary>
public sealed record SequenceStep
{
    public ulong? Uid { get; init; }
    public string? Card { get; init; }
    public int? Slot { get; init; }
    /// <summary>整数=敌人 slot；"lowest-hp"/"highest-hp"/"first"/"none"。缺省按卡牌 target 推断。</summary>
    public JsonElement? Target { get; init; }
    public bool EndTurn { get; init; }
}

/// <summary>单步结果。status: played | skipped | failed | gone | dry-run | ended。</summary>
public sealed record StepResult
{
    public int Step { get; init; }
    public string Status { get; init; } = "";
    public ulong? Uid { get; init; }
    public string? Card { get; init; }
    public int? EnergyBefore { get; init; }
    public int? EnergyAfter { get; init; }
    public string? Reason { get; init; }
    /// <summary>可判别的失败码（见 <see cref="Codes"/>）；成功或未归类时为 null。</summary>
    public string? Code { get; init; }
    /// <summary>该步是否真的发过输入（点击/按键）。由生产端声明，不从 status 反推。</summary>
    public bool InputSent { get; init; }
}

/// <summary>play-sequence 响应。ok=所有步骤都成功执行（played/ended/dry-run）且未中止。</summary>
public sealed record SequenceResult
{
    public bool Ok { get; init; }
    public string? Error { get; init; }
    public List<StepResult> Results { get; init; } = new();
    public CombatSnapshot? FinalState { get; init; }
}

public sealed class SequencePlayer
{
    private readonly IStateReader _reader;
    private readonly ISequenceExecutor _executor;
    private readonly Action<int> _sleep;

    /// <summary>选牌后到点击/Down 的等待（目标界面出现）。</summary>
    public int SelectToPlayDelayMs { get; init; } = 450;
    /// <summary>endTurn 步等待"轮次前进且进入 Play 阶段"的超时。
    /// 实测单场小怪：敌人回合约 4.8s + 新回合 Start 约 1.4s ≈ 6.2s，故留到 10s；
    /// 判据本身是状态机（phase==3），这里只是防无限等待的兜底。</summary>
    public int EndTurnTimeoutMs { get; init; } = 10000;
    /// <summary>endTurn 轮询间隔。</summary>
    public int PollIntervalMs { get; init; } = 150;

    /// <param name="sleep">等待注入（测试用假等待，避免真实延时）。</param>
    public SequencePlayer(IStateReader reader, ISequenceExecutor executor, Action<int>? sleep = null)
    {
        _reader = reader;
        _executor = executor;
        _sleep = sleep ?? (ms => Thread.Sleep(ms));
    }

    public SequenceResult Play(SequenceRequest request)
    {
        var results = new List<StepResult>();
        var seenUids = new HashSet<ulong>();

        var snap = _reader.Read();
        if (!snap.Ok)
        {
            // 契约：快照 Ok=false 时直接拒绝执行，不发任何输入。
            return new SequenceResult { Ok = false, Error = "state read failed: " + (snap.Error ?? "unknown"), FinalState = snap };
        }
        Track(seenUids, snap);

        int stepDelay = Math.Max(0, request.StepDelayMs);
        bool aborted = false;

        for (int i = 0; i < request.Steps.Count; i++)
        {
            if (i > 0)
            {
                snap = _reader.Read();
                if (!snap.Ok)
                {
                    results.Add(new StepResult { Step = i, Status = "failed", Reason = "state read failed: " + (snap.Error ?? "unknown") });
                    aborted = true;
                    break;
                }
                Track(seenUids, snap);
            }

            var step = request.Steps[i];
            var r = step.EndTurn
                ? DoEndTurn(i, snap, request)
                : DoPlayStep(i, step, snap, request, seenUids, stepDelay);
            results.Add(r);
            BridgeLog.Write($"[seq] step={i} status={r.Status} card={r.Card} uid={r.Uid} "
                            + $"energy={r.EnergyBefore}->{r.EnergyAfter} reason={r.Reason}");

            bool bad = r.Status is "failed" or "skipped" or "gone";
            if (bad && request.StopOnFail && !request.DryRun)
            {
                aborted = true;
                break;
            }
        }

        var final = _reader.Read();
        if (final.Ok)
        {
            Track(seenUids, final);
        }

        bool ok = !aborted
                  && results.Count == request.Steps.Count
                  && results.All(r => r.Status is "played" or "ended" or "dry-run");
        return new SequenceResult
        {
            Ok = ok,
            Error = ok ? null : (aborted ? "sequence aborted (stopOnFail)" : "one or more steps did not play"),
            Results = results,
            FinalState = final.Ok ? final : snap,
        };
    }

    private StepResult DoPlayStep(int index, SequenceStep step, CombatSnapshot snap, SequenceRequest request, HashSet<ulong> seenUids, int stepDelay)
    {
        int? energyBefore = snap.Player?.Energy;

        StepResult Fail(string status, string reason, CardSnapshot? card = null) => new()
        {
            Step = index,
            Status = status,
            Uid = card?.Uid ?? step.Uid,
            Card = card?.Id ?? step.Card,
            EnergyBefore = energyBefore,
            Reason = reason,
        };

        if (!snap.InCombat)
        {
            return Fail("skipped", "not in combat");
        }

        // 怪物回合不出牌：点牌只会触发悬停/无效操作，且容易把下一回合的牌序打乱。
        if (!snap.PlayerTurn)
        {
            return Fail("skipped", "not player turn (enemy acting): refuse to play card");
        }

        // ---- 选卡：uid 精确 > card id 首个匹配 > slot 当前序号 ----
        CardSnapshot? card;
        if (step.Uid.HasValue)
        {
            card = snap.Hand.FirstOrDefault(c => c.Uid == step.Uid.Value);
            if (card == null)
            {
                return seenUids.Contains(step.Uid.Value)
                    ? Fail("gone", $"uid {step.Uid.Value} left hand before this step (transformed/exhausted)")
                    : Fail("skipped", $"uid {step.Uid.Value} not in hand");
            }
        }
        else if (!string.IsNullOrEmpty(step.Card))
        {
            card = snap.Hand.FirstOrDefault(c => string.Equals(c.Id, step.Card, StringComparison.OrdinalIgnoreCase));
            if (card == null)
            {
                return Fail("skipped", $"card id '{step.Card}' not in hand");
            }
        }
        else if (step.Slot.HasValue)
        {
            card = snap.Hand.FirstOrDefault(c => c.Slot == step.Slot.Value);
            if (card == null)
            {
                return Fail("skipped", $"slot {step.Slot.Value} out of range (hand size {snap.Hand.Count})");
            }
        }
        else
        {
            return Fail("failed", "step has no selector (uid/card/slot) and endTurn is false");
        }

        // ---- 可行性 ----
        if (!card.Playable)
        {
            return new StepResult
            {
                Step = index,
                Status = "skipped",
                Code = Codes.CardUnplayable,
                Uid = card.Uid,
                Card = card.Id,
                EnergyBefore = energyBefore,
                Reason = $"not playable ({card.PlayableReason ?? "unknown"}: "
                         + $"currentCost={card.CurrentCost}, energy={energyBefore?.ToString() ?? "?"})",
            };
        }

        // ---- 目标解析 ----
        string? targetSpec = ParseTarget(step.Target);
        if (targetSpec == "invalid")
        {
            return Fail("failed", $"invalid target: {step.Target}", card);
        }

        bool useClick = false;
        EnemySnapshot? enemy = null;
        if (card.Target != "none" && targetSpec != "none")
        {
            // 需要点目标：显式 target，或 enemy 牌缺省取第一个活敌人。
            string? spec = targetSpec ?? (card.Target == "enemy" ? "first" : null);
            if (spec != null)
            {
                var alive = snap.Enemies.Where(e => e.Alive).OrderBy(e => e.Slot).ToList();
                enemy = ResolveEnemy(alive, spec);
                if (enemy == null)
                {
                    return Fail("skipped", $"target '{spec}' resolved to no alive enemy", card);
                }
                if (enemy.Screen == null)
                {
                    return Fail("failed", $"enemy slot {enemy.Slot} ({enemy.Id}) has no screen coords (screenSource={enemy.ScreenSource ?? "null"})", card);
                }
                useClick = true;
            }
        }

        string targetDesc = useClick
            ? $"enemy slot {enemy!.Slot} ({enemy.Id}) at ({enemy.Screen!.X},{enemy.Screen.Y})"
            : "Down (no target)";

        if (request.DryRun)
        {
            return new StepResult
            {
                Step = index,
                Status = "dry-run",
                Uid = card.Uid,
                Card = card.Id,
                EnergyBefore = energyBefore,
                Reason = $"would play slot {card.Slot} -> {targetDesc}",
            };
        }

        // ---- 执行：选牌 → 等目标界面 → 点敌人 / Down ----
        try
        {
            _executor.SelectCard(card.Slot);
            _sleep(SelectToPlayDelayMs);
            if (useClick)
            {
                // 选牌后没有进入瞄准态 = 游戏没接受这次选牌（运行时费用/禁打判定），
                // 继续点敌人只会空点一次再被 verify 判失败；这里直接止损并给可判别错误码。
                // 只对单目标牌做探针：NTargetManager.StartTargeting 仅支持 IsSingleTarget()
                // （群体牌 target=all 不会进入瞄准态，探针会误判）。
                bool singleTarget = card.Target is "enemy" or "ally";
                if (singleTarget)
                {
                    CombatSnapshot probe = _reader.Read();
                    if (probe.Ok && probe.InCombat && probe.TargetingKnown && !probe.Targeting
                        && probe.Hand.Any(c => c.Uid == card.Uid)
                        && probe.Player?.Energy == energyBefore)
                    {
                        TryCancel();
                        return new StepResult
                        {
                            Step = index,
                            Status = "failed",
                            Code = Codes.CardUnplayable,
                            Uid = card.Uid,
                            Card = card.Id,
                            EnergyBefore = energyBefore,
                            EnergyAfter = probe.Player?.Energy,
                            Reason = "card was not selected (no targeting after select): "
                                     + $"currentCost={card.CurrentCost}, energy={energyBefore?.ToString() ?? "?"}",
                            InputSent = true,
                        };
                    }
                }
                _executor.ClickAt(enemy!.Screen!.X, enemy.Screen.Y);
            }
            else
            {
                _executor.ReleaseCard();
            }
        }
        catch (Exception e)
        {
            // 输入安全阀拒绝（切不到前台/窗口丢失）：记 failed，尝试清理后按 stopOnFail 处理。
            TryCancel();
            return new StepResult
            {
                Step = index,
                Status = "failed",
                Code = (e as InputRejectedException)?.Code,
                Uid = card.Uid,
                Card = card.Id,
                EnergyBefore = energyBefore,
                Reason = "input rejected: " + e.Message,
            };
        }

        _sleep(stepDelay);

        // ---- 验证：重读，uid 离手 / 能量下降 / 目标掉血 ----
        var after = _reader.Read();
        if (!after.Ok)
        {
            TryCancel();
            return new StepResult
            {
                Step = index,
                Status = "failed",
                Uid = card.Uid,
                Card = card.Id,
                EnergyBefore = energyBefore,
                Reason = "verify read failed: " + (after.Error ?? "unknown"),
                InputSent = true,
            };
        }
        Track(seenUids, after);

        int? energyAfter = after.Player?.Energy;
        bool leftHand = after.Hand.All(c => c.Uid != card.Uid);
        bool energyDropped = energyBefore.HasValue && energyAfter.HasValue && energyAfter.Value < energyBefore.Value;
        bool enemyHurt = false;
        if (useClick)
        {
            var e2 = after.Enemies.FirstOrDefault(e => e.Uid == enemy!.Uid);
            enemyHurt = e2 == null || !e2.Alive || e2.Hp < enemy!.Hp;
        }

        if (leftHand || energyDropped || enemyHurt)
        {
            return new StepResult
            {
                Step = index,
                Status = "played",
                Uid = card.Uid,
                Card = card.Id,
                EnergyBefore = energyBefore,
                EnergyAfter = energyAfter,
                InputSent = true,
            };
        }

        // 验证失败：先 Escape 清理可能的悬停选牌状态。
        TryCancel();
        return new StepResult
        {
            Step = index,
            Status = "failed",
            Code = Codes.VerifyFailed,
            Uid = card.Uid,
            Card = card.Id,
            EnergyBefore = energyBefore,
            EnergyAfter = energyAfter,
            Reason = "verify failed: card still in hand, energy unchanged" + (useClick ? ", target hp unchanged" : ""),
            InputSent = true,
        };
    }

    private StepResult DoEndTurn(int index, CombatSnapshot snap, SequenceRequest request)
    {
        int roundBefore = snap.Turn;
        bool wasPlayerTurn = snap.PlayerTurn;
        int? energyBefore = snap.Player?.Energy;

        if (request.DryRun)
        {
            return new StepResult { Step = index, Status = "dry-run", EnergyBefore = energyBefore, Reason = "would end turn (press E)" };
        }

        // 只有玩家回合才能按 E。否则按键会落进怪物回合：等怪物回合结束→玩家回合开始时
        // PlayerTurn 翻转会被误判成"结束回合成功"（复盘发现的 bug：把怪物回合当自己回合）。
        if (!wasPlayerTurn)
        {
            return new StepResult
            {
                Step = index,
                Status = "skipped",
                EnergyBefore = energyBefore,
                Reason = "not player turn (enemy acting): refuse to press end turn",
            };
        }

        try
        {
            _executor.EndTurn();
        }
        catch (Exception e)
        {
            return new StepResult { Step = index, Status = "failed", EnergyBefore = energyBefore, Reason = "input rejected: " + e.Message };
        }

        int polls = Math.Max(1, EndTurnTimeoutMs / Math.Max(1, PollIntervalMs));
        bool sawEnemyTurn = false;
        for (int i = 0; i < polls; i++)
        {
            _sleep(PollIntervalMs);
            var s = _reader.Read();
            if (!s.Ok)
            {
                continue; // 瞬时读失败不打断等待。
            }
            if (!s.InCombat)
            {
                // 结束回合后战斗直接结束（例如持续伤害击杀），视为成功。
                return new StepResult
                {
                    Step = index,
                    Status = "ended",
                    EnergyBefore = energyBefore,
                    EnergyAfter = s.Player?.Energy,
                    InputSent = true,
                };
            }
            // 多人：按 E 只是把自己加进 PlayersReadyToEndTurn，轮次要等所有玩家都结束后才推进，
            // 所以这里不能用"轮次前进"验证，否则每回合都会误报 10 秒超时。
            if (s.LocalEndTurnReady && s.PlayerCount > 1)
            {
                return new StepResult
                {
                    Step = index,
                    Status = "ended",
                    EnergyBefore = energyBefore,
                    EnergyAfter = s.Player?.Energy,
                    Reason = "waiting for other players",
                    InputSent = true,
                };
            }
            if (!s.PlayerTurn)
            {
                sawEnemyTurn = true;
                continue;
            }
            // 判定标准：轮次号前进，并且进入 Play 阶段（PlayerTurnPhase=3）。
            // 这是游戏自己的状态机，比"手牌非空"或"等固定时间"都可靠：
            // 实测新回合 phase=1(Start) 时手牌可能已经 5 张，只有 phase=3 才真正可操作。
            if (s.Turn > roundBefore && s.Phase == 3)
            {
                return new StepResult
                {
                    Step = index,
                    Status = "ended",
                    EnergyBefore = energyBefore,
                    EnergyAfter = s.Player?.Energy,
                    InputSent = true,
                };
            }
        }

        TryCancel();
        return new StepResult
        {
            Step = index,
            Status = "failed",
            EnergyBefore = energyBefore,
            Reason = $"end turn timeout ({EndTurnTimeoutMs}ms): round still {roundBefore}"
                     + (sawEnemyTurn ? " or Play phase not reached yet" : " (no reaction to end turn key)"),
            InputSent = true,
        };
    }

    private void TryCancel()
    {
        try
        {
            _executor.Cancel();
        }
        catch
        {
            // 清理失败不掩盖原始错误。
        }
    }

    private static void Track(HashSet<ulong> seen, CombatSnapshot snap)
    {
        foreach (var c in snap.Hand)
        {
            seen.Add(c.Uid);
        }
    }

    /// <summary>解析 target JSON 值；null=未提供，"invalid"=无法识别。</summary>
    private static string? ParseTarget(JsonElement? target)
    {
        if (target is not { } t || t.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }
        if (t.ValueKind == JsonValueKind.Number && t.TryGetInt32(out int slot))
        {
            return "slot:" + slot;
        }
        if (t.ValueKind == JsonValueKind.String)
        {
            var s = t.GetString()!.Trim().ToLowerInvariant();
            if (s is "lowest-hp" or "highest-hp" or "first" or "none")
            {
                return s;
            }
            if (int.TryParse(s, out int n))
            {
                return "slot:" + n;
            }
        }
        return "invalid";
    }

    private static EnemySnapshot? ResolveEnemy(List<EnemySnapshot> alive, string spec)
    {
        if (alive.Count == 0)
        {
            return null;
        }
        if (spec.StartsWith("slot:", StringComparison.Ordinal))
        {
            int slot = int.Parse(spec[5..]);
            return alive.FirstOrDefault(e => e.Slot == slot);
        }
        return spec switch
        {
            "lowest-hp" => alive.OrderBy(e => e.Hp).ThenBy(e => e.Slot).First(),
            "highest-hp" => alive.OrderByDescending(e => e.Hp).ThenBy(e => e.Slot).First(),
            "first" => alive[0],
            _ => null,
        };
    }
}
