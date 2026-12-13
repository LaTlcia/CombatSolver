using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;

namespace CombatSolver;

// The session supplies already-validated local and received routes. Both presentations
// share the normal combat overlay. Acceptance changes the local route source.
internal static class TeamAdvicePanel
{
    internal static void Update(NGame host, CombatState combat, string? boundary, string status,
        TeamSearchResult? result, ulong sender, TeamAdviceEnvelope? received, bool ready, ulong[] peers)
        => SolverOverlay.ShowTeamAdvice(host, combat, boundary, status, result, sender, received, ready, peers);

    internal static void Close() => SolverOverlay.CloseTeamAdvice();
}

internal static partial class SolverOverlay
{
    private sealed record TeamHudView(CombatState Combat, string? Boundary, string Status, TeamSearchResult? Result,
        ulong Sender, TeamAdviceEnvelope? Received, bool Ready, bool Searching, bool Disabled, string Language,
        TeamSearchResult? Active, TeamOfferId? Source, IReadOnlyList<TeamOfferView> Offers,
        bool Auto, string AutoStatus, bool BetterLocal, TeamAdviceSession.ShareNotice? Share,
        TeamVerifiedRoute? Displayed, bool CanPin, bool Quick, int WaitSeconds);
    private static TeamHudView? _teamView;
    private static VBoxContainer? _teamRoutes;
    private static HFlowContainer? _teamShareButtons;
    private static Button? _teamAutoButton, _teamUseLocal, _teamExecuteNow;
    private static ulong[] _teamPeers = [];

    internal static void ShowTeamAdvice(NGame host, CombatState combat, string? boundary, string status,
        TeamSearchResult? result, ulong sender, TeamAdviceEnvelope? received, bool ready, ulong[] peers)
    {
        var next = new TeamHudView(combat, boundary, status, result, sender, received, ready,
            TeamAdviceSession.IsSearching, SolverController.SolverDisabled, LocManager.Instance.Language,
            TeamAdviceSession.ActiveResult, TeamAdviceSession.ActiveOfferId, TeamAdviceSession.PendingOffers,
            TeamAdviceSession.LocalAutoEnabled, TeamAdviceSession.LocalAutoStatus, TeamAdviceSession.BetterLocalAvailable,
            TeamAdviceSession.LastShareNotice, TeamAdviceSession.DisplayedSource, TeamAdviceSession.CanExecuteDisplayedLocal,
            SolverSettings.Current.QuickThinking, TeamAdviceSession.LocalWaitSeconds);
        var previous = _teamView;
        bool samePeers = _teamPeers.SequenceEqual(peers);
        bool needsLayer = _layer == null || !GodotObject.IsInstanceValid(_layer);
        if (next == previous && samePeers && !needsLayer)
        {
            // The game can change a slot on the same combat object while the route is empty.
            // The open editor compares its own slot/owner signature before rebuilding controls.
            if (_potionStrategyPanel?.IsVisibleInTree() == true) _potionStrategyPanel.Refresh(combat, false);
            return;
        }
        _teamView = next;
        _teamPeers = peers;
        if (previous == null)
        {
            _lastSnapshot = _searchBestSnapshot = null;
            _lastMessageText = null;
            _growthStrategyVisible = _relicStrategyVisible = false;
            _presentation = SolverOverlayPresentation.Ready;
        }
        EnsureCreated(host);
        if (needsLayer || previous == null || previous.Language != next.Language || previous.Combat != combat ||
            !ReferenceEquals(previous.Result?.Actions, result?.Actions) || previous.Result?.Boundary != result?.Boundary ||
            previous.Source != next.Source || previous.Active != next.Active || previous.Ready != next.Ready ||
            !ReferenceEquals(previous.Offers, next.Offers) || previous.Received != received || previous.Result?.Won != result?.Won || previous.Result?.Terminal != result?.Terminal)
        {
            RenderTeamAdvice(next);
        }
        else
        {
            UpdateTeamStatus(next);
            RefreshTeamControls();
            if (!samePeers) BuildTeamShareButtons(next);
        }
        ShowLayer();
    }

    private static void RenderTeamAdvice(TeamHudView view)
    {
        SetMessageContent("");
        SetReviewText("");
        SetSearchLimitHint(null);
        SetPerformanceHintVisible(false);
        foreach (var hint in new Control?[] { _theftPolicyControls, _bossHpStrategyHintButton, _feedbackBanner })
            if (hint != null) hint.Visible = false;

        var routes = _teamRoutes!;
        foreach (var child in routes.GetChildren()) { routes.RemoveChild(child); child.QueueFree(); }
        routes.Visible = true;
        if (view.Active is { Members.Length: > 0 } active)
        {
            string heading = view.Source is { } source
                ? SolverText.Get("已采纳") + " · " + SeatName(view.Combat, source.Sender)
                : SolverText.Get("若全队依序行动");
            AddTeamRoute(routes, view.Combat, heading, active.Won, active.Terminal,
                active.Actions.Select(a => new TeamAdviceAction(a.ActorId, a.Kind, a.ItemId,
                    a.TargetId?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "", a.Slot, a.Choices)),
                active.Members.Select(TeamAdvicePlayerCost.FromOutcome), view.Displayed,
                active.NativeExits.Any(e => TeamPotionSearch.SameRoute(active.Actions, e.Actions)));
        }
        foreach (var offer in view.Offers)
        {
            var peer = offer.Advice;
            var controls = new HFlowContainer();
            controls.AddChild(CreateTextLabel(SolverText.Get("队友建议") + " · " + SeatName(view.Combat, offer.Id.Sender),
                SolverUiTokens.Type.Body, Accent));
            var accept = CreateButton(SolverText.Get("采纳"), false);
            accept.Name = $"TeamAcceptAdvice{offer.Id.Sender}";
            accept.Disabled = view.Disabled || !view.Ready;
            accept.Pressed += () => TeamAdviceSession.TryAdopt(offer.Id, peer.Root);
            var reject = CreateButton(SolverText.Get("拒绝"), false);
            reject.Name = $"TeamRejectAdvice{offer.Id.Sender}";
            reject.Pressed += () => TeamAdviceSession.TryReject(offer.Id);
            controls.AddChild(accept);
            controls.AddChild(reject);
            routes.AddChild(controls);
            AddTeamRoute(routes, view.Combat, "", peer.Won, peer.Terminal, peer.Actions, peer.Costs, offer.Verified);
        }

        _routeScroll!.Visible = routes.GetChildCount() != 0;
        _routeOutcomePanel!.Visible = true;
        _routeHeadingRow!.Visible = true;
        _routeHeadingLabel!.Visible = true;
        _routeHeadingLabel.Text = SolverText.Get("团队战斗建议");
        foreach (var label in new Control?[] { _deathOutcomeLabel, _rewardOutcomeLabel, _usedPotionOutcomeLabel,
            _potionOutcomeLabel, _stolenResourceOutcomeLabel, _hopperCostsLabel, _hpRecoveredOutcomeLabel, _strategyOutcomeRow })
            if (label != null) label.Visible = false;
        var cost = view.Active?.Members.Sum(m => m.HpLost);
        _hpOutcomeLabel!.Visible = cost.HasValue;
        _hpOutcomeLabel.Text = cost.HasValue ? SolverText.Format($"掉血 {cost.Value}") : "";
        _hpOutcomeLabel.AddThemeColorOverride("font_color", cost == 0 ? Success : Warning);
        UpdateTeamStatus(view);
        BuildTeamShareButtons(view);
        ApplyContentVisibility();
        QueueResponsiveLayout();
    }

    private static void UpdateTeamStatus(TeamHudView view)
    {
        string status = view.AutoStatus.Length == 0 ? view.Status : view.AutoStatus;
        string caption = SolverText.Get(status.Length == 0 ? "团队战斗建议" : status);
        if (status == "等待队友行动" && view.Active?.Actions.FirstOrDefault() is { } step)
            caption += " · " + SeatName(view.Combat, step.ActorId);
        SetStatus(caption, Accent, view.WaitSeconds > 0 ? SolverText.Format($"最多再等 {view.WaitSeconds} 秒") : "");
        var evidence = view.Active ?? (view.Source == null ? view.Result : null);
        string? verdict = evidence?.Verdict switch
        {
            Api.CombatVerdict.Winnable => SolverText.Format($"可赢 · 原生战后出口 {evidence.NativeExits.Length} 个"),
            Api.CombatVerdict.ProvenUnwinnable => SolverText.Get("不可赢 · 已精确排除所有团队胜路"),
            _ when evidence != null => SolverText.Get("整场判定：未知"),
            _ => null
        };
        string? boundary = view.Boundary ?? evidence?.Boundary;
        string text = boundary != null ? SolverText.Get(evidence is { Members.Length: > 0 } ? "当前路线边界" : "当前预测边界")
                + " · " + DescribeTeamBoundary(boundary)
            : view.Active is not { Members.Length: > 0 } && view.Offers.Count == 0
                ? SolverText.Get("手动计算后可查看全队出牌顺序和预计战损。") : "";
        if (verdict != null) text = text.Length == 0 ? verdict : verdict + " · " + text;
        if (evidence is { } team && HopperCostText.Format(team.HopperRoutes?.Recovery?.Loss,
                team.HopperRoutes?.Escape?.Loss) is { } costs)
            text = text.Length == 0 ? costs : text + " · " + costs;
        if (view.Result is { Exploration: var stats } && stats != default)
        {
            var counts = new List<string>(5);
            if (stats.UnsupportedSemantic > 0) counts.Add(SolverText.Format($"效果未实现 {stats.UnsupportedSemantic}"));
            if (stats.ChoiceSamplingLimited > 0) counts.Add(SolverText.Format($"选牌采样受限 {stats.ChoiceSamplingLimited}"));
            if (stats.InterleavingConflict > 0) counts.Add(SolverText.Format($"多席顺序未定 {stats.InterleavingConflict}"));
            if (stats.BudgetExhausted > 0) counts.Add(SolverText.Format($"预算用尽 {stats.BudgetExhausted}"));
            if (stats.ReplayMismatch > 0) counts.Add(SolverText.Format($"重放不一致 {stats.ReplayMismatch}"));
            if (text.Length > 0) text += "\n";
            text += SolverText.Get("本机探索统计") + " · " + string.Join(" · ", counts);
        }
        if (view.Share is { } share)
        {
            string message = SolverText.Get(share.Message);
            if (share.Code != null) message += " · " + share.Code;
            text = text.Length == 0 ? message : text + "\n" + message;
        }
        _summaryText!.Text = text;
        _summaryText.Visible = text.Length != 0;
    }

    private static string DescribeTeamBoundary(string text)
    {
        foreach (var prefix in new[] { "尚未覆盖手牌 ", "尚未覆盖药水 " })
            if (text.StartsWith(prefix, StringComparison.Ordinal))
                return SolverText.Get(prefix.TrimEnd()) + " " + text[prefix.Length..];
        return SolverText.Get(text);
    }

    private static void RefreshTeamControls()
    {
        if (_teamView is not { } view || _actionBar == null) return;
        _recalculateButton!.Text = SolverText.Get(view.Result != null ? "重新计算" : "计算团队路线");
        _recalculateButton.Disabled = view.Disabled || !view.Ready || view.Boundary != null;
        _stopSearchButton!.Text = SolverText.Get("停止计算");
        _stopSearchButton.Disabled = !view.Searching;
        _solverEnabledButton!.Text = SolverText.Get(view.Disabled ? "求解器：关" : "求解器：开");
        _actionBar.Refresh(new(_collapsed, view.Searching, false, false, false, Team: true));
        if (_teamAutoButton == null)
        {
            _teamAutoButton = CreateButton("", false);
            _teamAutoButton.Name = "TeamAutoToggle";
            _teamAutoButton.Pressed += () => TeamAdviceSession.SetLocalAutoPlay(!TeamAdviceSession.LocalAutoEnabled);
            _actionBar.AddTeamSharing(_teamAutoButton);
            _teamExecuteNow = CreateButton(SolverText.Get("立即执行"), false);
            _teamExecuteNow.Name = "TeamExecuteNow";
            _teamExecuteNow.Pressed += () =>
            {
                if (_teamView is { CanPin: true, Displayed: { } shown })
                    TeamAdviceSession.ExecuteDisplayedLocal(shown);
            };
            _actionBar.AddTeamSharing(_teamExecuteNow);
            _teamUseLocal = CreateButton("", false);
            _teamUseLocal.Name = "TeamUseLocalRoute";
            _teamUseLocal.Pressed += TeamAdviceSession.UseLocalRoute;
            _actionBar.AddTeamSharing(_teamUseLocal);
        }
        _teamAutoButton.Visible = true;
        _teamAutoButton.Disabled = view.Disabled || (!view.Auto && !view.Ready);
        _teamAutoButton.Text = SolverText.Get(view.Auto ? "暂停本席自动" : "自动执行我的步骤")
            + " · " + SolverText.Get(view.Quick ? "快速思考" : "深度思考");
        _teamExecuteNow!.Visible = !view.Quick && view.CanPin && view.Displayed?.Result.Actions.Length > 0;
        _teamExecuteNow.Disabled = view.Disabled || !view.Ready;
        _teamExecuteNow.Text = SolverText.Get("立即执行");
        bool newerLocal = view.BetterLocal;
        _teamUseLocal!.Text = SolverText.Get(newerLocal ? "采用本机更优路线" : "使用本机路线");
        _teamUseLocal.Visible = view.Source != null || newerLocal;
        _teamUseLocal.Disabled = view.Disabled || !view.Ready;
        _potionStrategyButton!.Disabled = false;
        _potionStrategyPanel?.Refresh(view.Combat, false);
        if (_teamShareButtons != null)
            _teamShareButtons.Visible = !view.Disabled && view.Active is { Members.Length: > 0 } && _teamPeers.Length > 0;
    }

    private static void BuildTeamShareButtons(TeamHudView view)
    {
        if (_teamShareButtons == null)
        {
            _teamShareButtons = new HFlowContainer { Name = "TeamShareButtons" };
            _actionBar!.AddTeamSharing(_teamShareButtons);
        }
        if (_teamShareButtons.GetChildren().OfType<Button>().Select(button => button.Text)
            .SequenceEqual(_teamPeers.Select(id => SolverText.Get("分享给") + " " + SeatName(view.Combat, id))))
        {
            RefreshTeamControls();
            return;
        }
        foreach (var child in _teamShareButtons.GetChildren()) { _teamShareButtons.RemoveChild(child); child.QueueFree(); }
        foreach (ulong id in _teamPeers)
        {
            Button button = CreateButton(SolverText.Get("分享给") + " " + SeatName(view.Combat, id), false);
            button.Name = $"ShareTeamAdvice{id}";
            button.Pressed += () => TeamAdviceSession.Share(id);
            _teamShareButtons.AddChild(button);
        }
        RefreshTeamControls();
    }

    internal static void CloseTeamAdvice()
    {
        if (_teamView == null) return;
        _teamView = null;
        _teamPeers = [];
        _settingsVisible = _potionStrategyVisible = false;
        if (_layer == null || !GodotObject.IsInstanceValid(_layer)) return;
        _teamRoutes!.Visible = false;
        foreach (var child in _teamRoutes.GetChildren()) { _teamRoutes.RemoveChild(child); child.QueueFree(); }
        if (_teamShareButtons != null) _teamShareButtons.Visible = false;
        if (_teamAutoButton != null) _teamAutoButton.Visible = false;
        if (_teamExecuteNow != null) _teamExecuteNow.Visible = false;
        if (_teamUseLocal != null) _teamUseLocal.Visible = false;
        _routeScroll!.Visible = true;
        Hide();
        ApplyContentVisibility();
        MarkInitializationPending();
    }

    private static string SeatName(CombatState combat, ulong id)
    {
        var player = combat.Players.FirstOrDefault(p => p.NetId == id);
        return player == null ? "?" : $"P{combat.Players.ToList().IndexOf(player) + 1} {player.Character.Title.GetFormattedText()}" +
            (player == LocalContext.GetMe(combat) ? SolverText.Get("（你）") : "");
    }

    private static void AddTeamRoute(VBoxContainer routes, CombatState combat, string heading, bool won, bool terminal,
        IEnumerable<TeamAdviceAction> actions, IEnumerable<TeamAdvicePlayerCost> costs, TeamVerifiedRoute? verified, bool nativeWon = false)
    {
        routes.AddChild(CreateTextLabel((heading.Length == 0 ? "" : heading + " · ") + (won ? nativeWon ? SolverText.Get("整场胜利") : SolverText.Get("预测胜路") :
            terminal ? SolverText.Get("此路线落败") : SolverText.Get("已验证的部分路线")), SolverUiTokens.Type.Body, won ? Success : Accent));
        foreach (var cost in costs)
        {
            string bottles = cost.Potions.Length == 0 ? "0" :
                string.Join(", ", cost.Potions.Select(id => ModelDb.AllPotions.FirstOrDefault(p => p.Id.Entry == id)?.Title.GetFormattedText() ?? id));
            string directLoss = cost.DirectKillHpLost > 0 ? SolverText.Format($"（含即死损失 {cost.DirectKillHpLost}）") : "";
            string life = cost.HpAfter == 0 ? SolverText.Get("阵亡") : SolverText.Format($"剩余生命 {cost.HpAfter}");
            string text = SeatName(combat, cost.Player) + " · " + SolverText.Format($"预计再掉血 {cost.HpLoss}") + directLoss +
                " · " + life + " · " + SolverText.Get("耗药") + " " + bottles;
            var label = CreateTextLabel(text, SolverUiTokens.Type.Caption, TextPrimary);
            label.AutowrapMode = TextServer.AutowrapMode.WordSmart;
            routes.AddChild(label);
        }
        var group = new List<SolverOverlayActionSnapshot>();
        bool previousEnd = false;
        int first = 1;
        void Flush()
        {
            if (group.Count == 0) return;
            var row = new SolverRouteRow(first - 1, showOutcome: false);
            row.TurnLabel.Text = $"#{first}–{first + group.Count - 1}";
            row.Populate(new(0, [], group.ToArray(), null, null, 0, 0, 0, false));
            routes.AddChild(row);
            first += group.Count;
            group.Clear();
        }
        foreach (var action in actions)
        {
            bool end = action.Kind is "End" or "EndTurn";
            if (previousEnd && !end) Flush();
            var plans = action.Kind == "Choice" && verified != null
                ? verified.Result.PreparedChoices?.Read(verified.Root, verified.Result.Actions, first - 1 + group.Count) : null;
            group.Add(TeamActionPill(combat, action, plans));
            previousEnd = end;
        }
        Flush();
    }

    internal static SolverOverlayActionSnapshot TeamActionPill(CombatState combat, TeamAdviceAction action,
        IReadOnlyList<PlanCardChoice>? plans)
    {
        if (action.Kind == "Choice")
        {
            // Item identifies the prompt in the protocol. Only show seat and physical selections.
            string heading = SeatName(combat, action.Actor) + " · " + SolverText.Get("选牌");
            string selected = plans is { Count: > 0 } ? string.Join(" → ", plans.Select(plan =>
                (plan.Chooser is { } chooser && chooser != action.Actor ? SeatName(combat, chooser) + " " : "") +
                (plan.Cards.Count == 0 ? SolverText.Get("跳过选牌") : string.Join(", ", plan.Cards.Select(card =>
                    SolverUiModelNames.Card(card.CardId, card.UpgradeLevel, card.Title)))))) :
                SolverText.Format($"选择 {action.Choices?.Length ?? 0} 项");
            return new(heading, "", selected, [], [], heading + " · " + selected, SolverOverlayActionVisualKind.Other, 0);
        }
        bool potion = action.Kind is "Potion" or "UsePotion";
        bool end = action.Kind is "End" or "EndTurn";
        var card = end || potion ? null : ModelDb.AllCards.FirstOrDefault(c => c.Id.Entry == action.Item);
        string title = end ? SolverText.Get("结束回合") : potion
            ? ModelDb.AllPotions.FirstOrDefault(p => p.Id.Entry == action.Item)?.Title.GetFormattedText() ?? action.Item
            : card?.Title ?? action.Item;
        if (potion && action.Slot is int slot) title += SolverText.Format($"（药槽 {slot + 1}）");
        title = SeatName(combat, action.Actor) + " · " + title;
        string target = action.Target;
        if (uint.TryParse(target, out var id))
        {
            var enemy = combat.Enemies.FirstOrDefault(e => e.CombatId == id);
            var ally = combat.Players.FirstOrDefault(p => p.Creature.CombatId == id);
            if (enemy?.Monster is { } monster) target = $"{monster.Title.GetFormattedText()} #{combat.Enemies.ToList().IndexOf(enemy) + 1}";
            else if (ally != null) target = SeatName(combat, ally.NetId);
        }
        string? choices = action.Choices is { Length: > 0 } tokens ?
            string.Join(" → ", tokens.Select(token => TeamChoiceName(combat, token, action.Actor))) : null;
        var kind = potion ? SolverOverlayActionVisualKind.Potion : card?.Type switch
        {
            CardType.Attack => SolverOverlayActionVisualKind.Attack,
            CardType.Skill => SolverOverlayActionVisualKind.Skill,
            CardType.Power => SolverOverlayActionVisualKind.Power,
            _ => SolverOverlayActionVisualKind.Other,
        };
        string detail = title + (target.Length == 0 ? "" : " → " + target) + (choices == null ? "" : " · " + choices);
        return new(title, target, choices, [], [], detail, kind, 0);
    }

    private static string TeamChoiceName(CombatState combat, string token, ulong actor)
    {
        int colon = token.StartsWith('@') ? token.IndexOf(':') : -1;
        if (colon > 1 && ulong.TryParse(token.AsSpan(1, colon - 1), out var chooser))
        {
            actor = chooser;
            token = token[(colon + 1)..];
        }
        string name = token;
        int plus = token.IndexOf('+');
        int suffix = token.IndexOf('#', plus + 1);
        if (token.StartsWith("skip#", StringComparison.Ordinal)) name = SolverText.Get("跳过选牌");
        else if (plus > 0 && suffix > plus && int.TryParse(token.AsSpan(plus + 1, suffix - plus - 1), out int upgrade))
        {
            name = ModelDb.AllCards.FirstOrDefault(c => c.Id.Entry == token[..plus])?.Title ?? token[..plus];
            if (upgrade > 0) name += upgrade == 1 ? "+" : $"+{upgrade}";
        }
        return SeatName(combat, actor) + " " + SolverText.Get("选牌") + " " + name;
    }
}
