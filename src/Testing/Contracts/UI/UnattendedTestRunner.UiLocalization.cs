using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Godot;
using CombatSolver.Engine.InCombat.Simulation;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Orbs;
using MegaCrit.Sts2.Core.Models.Powers;

namespace CombatSolver;

internal sealed partial class UnattendedTestRunner
{
    private void AssertDingyDaggerNames(CombatState combat)
    {
        string language = LocManager.Instance.Language;
        try
        {
            foreach (string locale in new[] { "zhs", "eng" })
            {
                LocManager.Instance.SetLanguage(locale);
                SolverDisplayNames names = SolverDisplayNames.Capture(combat);
                var dagger = (DingyDagger)ModelDb.Card<DingyDagger>().ToMutable();
                foreach (int level in new[] { 0, 1, 2, 3, 5, 6, 7, 100000000, 999999999 })
                {
                    dagger.CurrentUpgradeLevel = level;
                    string native = dagger.Title;
                    if (names.Card(dagger) != native || SolverUiModelNames.Card(dagger.Id.Entry, level, "") != native)
                        throw new InvalidOperationException($"Dingy Dagger title differs: {locale}/{level}.");
                }
                string frozen = names.Card(dagger);
                LocManager.Instance.SetLanguage(locale == "eng" ? "zhs" : "eng");
                if (names.Card(dagger) != frozen)
                    throw new InvalidOperationException("Frozen dagger names read the live language.");
            }
        }
        finally { LocManager.Instance.SetLanguage(language); }
        _completedChecks.Add("DingyDaggerNames:CanonicalCapture:NativeThresholds:LargeUpgradeLevels:EnglishChinese:FrozenLanguage");
    }

    private async Task AssertLoopDisplayAsync(bool english)
    {
        PlanAction targeted = new(PlanActionKind.PlayCard, 1, CardId: "STRIKE_IRONCLAD",
            TargetIndex: 0, TargetCombatId: 10, TargetName: "Enemy");
        SolverOverlayActionSnapshot targetDisplay = SolverOverlaySnapshot.CaptureAction(targeted, []);
        SolverOverlayActionSnapshot otherCopy = SolverOverlaySnapshot.CaptureAction(
            targeted with { CardOccurrence = 1, TargetIndex = 2 }, []);
        SolverOverlayActionSnapshot otherTarget = SolverOverlaySnapshot.CaptureAction(
            targeted with { TargetCombatId = 11 }, []);
        if (!targetDisplay.HasSamePresentation(otherCopy)
            || targetDisplay.HasSamePresentation(otherTarget)
            || CombatBeamSolver.BuildCycleActionKey(targeted)
                == CombatBeamSolver.BuildCycleActionKey(targeted with { CardOccurrence = 1 }))
            throw new InvalidOperationException("Loop display must ignore physical copy indexes and retain target identity without changing search keys.");
        SolverOverlayActionSnapshot a = SolverOverlaySnapshot.CaptureAction(
            new PlanAction(PlanActionKind.PlayCard, 1, CardId: "IMPATIENCE"), []);
        SolverOverlayActionSnapshot b = SolverOverlaySnapshot.CaptureAction(
            new PlanAction(PlanActionKind.PlayCard, 1, CardId: "FINESSE", ReplayCount: 2), []);
        SolverOverlayTurnSnapshot turn = new(1, [],
            Enumerable.Range(0, 40).Select(i => i % 2 == 0 ? a : b)
                .Append(a with { Kills = ["Enemy"] }).ToArray(), null, 5, 0, 0, 0, true);
        SolverRouteRow row = new(0);
        // Team route rows are populated before the overlay attaches them.
        row.Populate(turn);
        _host.AddChild(row);
        try
        {
            if (row.DeploymentActionCount != 41 || row.ActionFlow.GetChildCount() != 2)
                throw new InvalidOperationException("Loop folding lost executable indexes or kill suffix.");
            var group = (SolverLoopGroup)row.ActionFlow.GetChild(0);
            var actions = group.Actions;
            Label count = group.BadgeLabel;
            if (actions.GetChildCount() != 3 || actions.GetChild(-1) != group.Badge || !count.Text.Contains("20")
                || !group.TooltipText.Contains(english ? "Repeat" : "重复"))
                throw new InvalidOperationException("Loop badge localization failed.");
            foreach (int index in new[] { 0, 1, 2, 37, 38, 39 })
            {
                row.SetDeploymentProgress(index, index);
                row.SettleDeploymentMotionForTesting();
                if (((CanvasItem)actions.GetChild(index % 2)).Modulate
                    != SolverUiTokens.Palette.ActiveActionModulate)
                    throw new InvalidOperationException("Repeated action highlight lost its modulo mapping.");
            }
            row.SetDeploymentProgress(40, 40);
            row.SettleDeploymentMotionForTesting();
            if (((CanvasItem)actions.GetChild(0)).Modulate != SolverUiTokens.Palette.CompletedActionModulate
                || ((CanvasItem)actions.GetChild(1)).Modulate != SolverUiTokens.Palette.CompletedActionModulate
                || group.Badge.Modulate != SolverUiTokens.Palette.CompletedActionModulate
                || ((CanvasItem)row.ActionFlow.GetChild(1)).Modulate != SolverUiTokens.Palette.ActiveActionModulate)
                throw new InvalidOperationException("Loop completion or suffix highlight failed.");
            row.SetDeploymentProgress(41, null);
            if (!SolverRouteRow.ExerciseDeploymentPacingForTesting())
                throw new InvalidOperationException("Deployment highlight pacing does not follow the step interval.");
            ulong id = row.ActionFlow.GetChild(0).GetInstanceId();
            row.Populate(turn with { Actions = turn.Actions.ToArray() });
            if (id != row.ActionFlow.GetChild(0).GetInstanceId()
                || actions.GetChildren().Cast<CanvasItem>().Any(pill => pill.Modulate != Colors.White))
                throw new InvalidOperationException("Folded row reuse failed.");
            // Exercise wide -> narrow -> wide on live Godot containers: the enclosing
            // frame must resize with the flow, without separating the count or clipping actions.
            foreach (bool narrow in new[] { false, true, false })
            {
                row.Size = new Vector2(narrow ? row.GetCombinedMinimumSize().X : 1400, 0);
                for (int frame = 0; frame < 6; frame++)
                    await _host.ToSignal(_host.GetTree(), SceneTree.SignalName.ProcessFrame);
                Control first = actions.GetChild<Control>(0);
                Control second = actions.GetChild<Control>(1);
                bool wrapped = second.Position.Y > first.Position.Y;
                if (wrapped != narrow
                    || !group.GetGlobalRect().Encloses(first.GetGlobalRect())
                    || !group.GetGlobalRect().Encloses(second.GetGlobalRect())
                    || !group.GetGlobalRect().Encloses(count.GetGlobalRect())
                    || group.Size.X > row.ActionFlow.Size.X + 1)
                    throw new InvalidOperationException($"Loop group layout failed: narrow={narrow}, wrapped={wrapped}, group={group.Size}, flow={row.ActionFlow.Size}.");
                if (!narrow && (group.Size.X >= row.ActionFlow.Size.X - 1
                    || group.Size.Y > Mathf.Max(first.Size.Y, second.Size.Y) + 5
                    || count.GlobalPosition.X < second.GetGlobalRect().End.X
                    || row.ActionFlow.GetChild<Control>(1).Position.Y > group.Position.Y + 1))
                    throw new InvalidOperationException($"Loop group should fit content on one line with its suffix: group={group.Size}, flow={row.ActionFlow.Size}.");
            }
            _completedChecks.Add($"LoopDisplay:{(english ? "eng" : "zh")}:41Actions:2OuterControls:CompactInlineCount:EnclosedPeriod:WideNarrowWide:ReplayCount:KillSuffix:Deployment:Reuse");
        }
        finally { row.Free(); }
    }

    private void AssertNextBattleRows(NextBattleRow victory)
    {
        NextBattleView previous = NextBattleCoordinator.View;
        var first = victory with { Status = "queued", Loss = null, KillTurn = null };
        var other = first with { Path = "8·5", Status = "choice", Condition = "reward_choice" };
        try
        {
            NextBattlePanel.Update(_host, new NextBattleView(-1, [first, other]));
            var panel = _host.GetNode<CanvasLayer>("CombatSolverNextBattle");
            var rows = (VBoxContainer)panel.FindChild("NextBattleRows", owned: false)!;
            if (!panel.Visible || rows.GetChildCount() != 2)
                throw new InvalidOperationException("Expected both preview branches.");
            var toggle = (Button)panel.FindChild("NextBattleToggle", owned: false)!;
            toggle.EmitSignal(BaseButton.SignalName.Pressed);
            if (rows.IsVisibleInTree() || !toggle.IsVisibleInTree())
                throw new InvalidOperationException("Collapse should leave only the header.");
            toggle.EmitSignal(BaseButton.SignalName.Pressed);
            if (!rows.IsVisibleInTree()) throw new InvalidOperationException("Expand lost the branch rows.");
            Node unchanged = rows.GetChild(1);
            NextBattlePanel.Update(_host, new NextBattleView(-2, [victory, other]));
            var changed = rows.GetChild(0).GetChild<Label>(1);
            if (changed.Text != NextBattlePanel.DescribeResult(victory) || rows.GetChild(1) != unchanged)
                throw new InvalidOperationException("A branch update affected another preview or lost the winning result.");
            NextBattlePanel.Update(_host, new NextBattleView(-3, []));
            if (panel.Visible || rows.GetChildCount() != 0)
                throw new InvalidOperationException("Reset retained stale preview rows.");
        }
        finally { NextBattlePanel.Update(_host, previous); }
    }

    private async Task AssertNextBattlePreviewAsync()
    {
        string originalLanguage = LocManager.Instance.Language;
        try
        {
            foreach (string language in new[] { "eng", "zhs", "zht" })
            {
                LocManager.Instance.SetLanguage(language);
                await _host.ToSignal(_host.GetTree(), SceneTree.SignalName.ProcessFrame);
                string rest = NextBattlePanel.DescribeConditions("rest_heal");
                if (rest != (language == "eng" ? "Assumes resting at the campfire" : "假设在营火休息"))
                    throw new InvalidOperationException($"Missing rest-site condition for {language}");
                if (SolverText.Get("能否获胜：未知") != (language == "eng" ? "Victory unknown" : "能否获胜：未知"))
                    throw new InvalidOperationException($"Missing unknown verdict for {language}");
                var victory = new NextBattleRow("8·4", "victory", null, 1, 3, "rest_heal");
                AssertNextBattleRows(victory);
                _completedChecks.Add($"NextBattle:{language}:OpenCollapseExpand:BranchUpdate:Hide");
            }
        }
        finally { LocManager.Instance.SetLanguage(originalLanguage); }
        SolverOverlay.Show(_host, string.Empty);
        var settings = (SolverSettingsPanel)_host.FindChild("SolverSettingsPanel", owned: false)!;
        settings.Reload();
        if (!SolverSettings.OnlineFeaturesEnabled)
        {
            var labels = settings.FindChildren("*", "Label", recursive: true, owned: false).OfType<Label>()
                .Select(label => label.Text).ToHashSet();
            if (_host.FindChild("FeedbackBanner", owned: false) != null
                || settings.FindChild("BugReportsTab", owned: false) != null
                || settings.FindChild("BugReportSettingsPage", owned: false) != null
                || labels.Contains(SolverText.Get("在线统计"))
                || !labels.Contains(SolverText.Get("本地日志"))
                || settings.UploadProgressConfiguredForTesting
                || !settings.ExerciseSettingsTabSwitchingForTesting())
                throw new InvalidOperationException("Offline settings exposed feedback controls or lost the local diagnostics section.");
            _completedChecks.Add("LocalOnly:NoFeedbackTab:NoUploadControl:NoOnlineStatistics:LocalLogSettings");
        }
        var threads = (LineEdit)_host.FindChild("SearchThreadLimitInput", owned: false)!;
        var mode = (OptionButton)_host.FindChild("BackgroundSearchModeInput", owned: false)!;
        var seconds = (LineEdit)_host.FindChild("BackgroundSearchSecondsInput", owned: false)!;
        var preview = (CheckButton)_host.FindChild("NextBattlePreviewToggle", owned: false)!;
        SolverSettingsData original = SolverSettings.Current;
        try
        {
            threads.Text = "1";
            threads.EmitSignal(LineEdit.SignalName.TextSubmitted, threads.Text);
            mode.Select(mode.GetItemIndex((int)BackgroundSearchMode.RemainingBudget));
            mode.EmitSignal(OptionButton.SignalName.ItemSelected, mode.Selected);
            if (seconds.Editable || SolverSettings.Current.BackgroundMode != BackgroundSearchMode.RemainingBudget)
                throw new InvalidOperationException("Remaining-budget optimization should use the foreground deadline.");
            mode.Select(mode.GetItemIndex((int)BackgroundSearchMode.WhileStateUnchanged));
            mode.EmitSignal(OptionButton.SignalName.ItemSelected, mode.Selected);
            seconds.Text = "2.5";
            seconds.EmitSignal(LineEdit.SignalName.TextSubmitted, seconds.Text);
            preview.ButtonPressed = !original.EnableNextBattlePreview;
            settings.Reload();
            if (SolverSettings.SearchThreadLimit != 1 || !seconds.Editable
                || SolverSettings.Current.BackgroundTimeLimitSeconds != 2.5
                || seconds.Text != "2.5" || threads.Text != "1"
                || SolverSettings.Current.EnableNextBattlePreview == original.EnableNextBattlePreview)
                throw new InvalidOperationException("Resource control signals did not update the runtime settings.");
            _completedChecks.Add("SearchResources:HardwareLimit:Modes:Seconds:PreviewToggle");
        }
        finally { SolverSettings.Update(original); }
    }

    private void AssertCombatVerdictBadge(string language)
    {
        const string unknown = "能否获胜：未知", pending = "可赢（原生复核中）", simulated = "可赢（模拟胜路）";
        const string optimizing = "可赢（继续寻优中）", optimizingHint = "已找到模拟胜路，正在剩余预算内继续寻找更低战损方案";
        const string unsupported = "进程内模拟已找到胜路；当前含扩展模组或状态暂不支持跨进程原生复核";
        var badge = new Label();
        void Check(string? boundary, string label, string? detail = null, Api.CombatVerdict verdict = Api.CombatVerdict.Unknown)
        {
            SolverOverlay.RenderCombatVerdict(badge, (verdict, boundary));
            if (badge.Text != SolverText.Get(label) || badge.TooltipText != SolverText.Get(detail ?? label))
                throw new InvalidOperationException($"Verdict badge {language}/{verdict}/{boundary}: {badge.Text} / {badge.TooltipText}");
        }

        try
        {
            var win = SolverOverlaySnapshot.CaptureCurrentTurn(new(1, 4,
                [new(PlanActionKind.PlayCard, 4, CardId: "STRIKE_IRONCLAD")], 0, 0, 6, 0, true));
            var progress = new SolverProgress(4, 4, 0, 1, 1, 1, 10, 1, 0, 1, "");
            SolverOverlay.ShowSearching(_host, 4, false, 0);
            Check("search_in_progress", unknown);
            Check("native_replay_pending", unknown, "等待同根原生回放");
            SolverOverlay.ShowResult(_host, win);
            Check("native_replay_unsupported", simulated, unsupported);
            Check("native_root_unavailable", simulated, "缺少原生复核所需的战斗起点");
            Check("worker_unavailable", simulated, "原生复核进程暂不可用");
            Check("verification_timeout", simulated, "原生复核超时");
            Check("native_replay_mismatch", unknown, "回放证据不一致");
            Check("inconsistent_evidence", unknown, "回放证据不一致");
            Check("no_verified_victory", unknown, "本次预算内没有已验证胜路");
            Check(null, "可赢（原生复核）", verdict: Api.CombatVerdict.Winnable);
            Check("complete_action_space", "已证当前策略下无胜路", "已验证当前策略允许的所有行动", Api.CombatVerdict.ProvenUnwinnable);

            // Until the first new candidate arrives the previous route is still displayed.
            SolverOverlay.ShowProgress(progress, false, 0);
            Check("search_in_progress", optimizing, optimizingHint);
            Check("native_replay_pending", pending, "等待同根原生回放");
            foreach (var rejected in new[] { win with { HasRisk = true }, win with { OnlyDeathRoutesFound = true },
                win with { Turns = [win.Turns[0] with { CombatEnded = false }] } })
            {
                SolverOverlay.ShowProgress(progress, false, 0, rejected);
                Check("search_in_progress", unknown);
                Check("native_replay_pending", unknown, "等待同根原生回放");
                Check("native_replay_unsupported", unknown, "当前状态暂不支持原生复核");
            }
            SolverOverlay.ShowProgress(progress, false, 0, win);
            Check("search_in_progress", optimizing, optimizingHint);
            if (language == "eng" && (badge.Text != "Winnable (optimizing)"
                || badge.TooltipText != "The simulation found a winning route. The solver is using the remaining search budget to look for one that costs less HP."))
                throw new InvalidOperationException("Missing English optimization status.");
            Check("native_replay_pending", pending, "等待同根原生回放");
            Check("native_replay_mismatch", unknown, "回放证据不一致");
            SolverOverlay.Show(_host, "");
            Check("native_replay_unsupported", unknown, "当前状态暂不支持原生复核");
            _completedChecks.Add($"CombatVerdictBadge:{language}:Ready:Searching:Optimizing:Pending:Simulated:Conflicts:Risk:Death:Partial:Cleared");
        }
        finally { badge.Free(); }
    }

    internal static IReadOnlyDictionary<string, string> AssertCatalogPlaceholders()
    {
        using Stream stream = typeof(SolverText).Assembly.GetManifestResourceStream("CombatSolver.UI.English.json")!;
        var catalog = JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!;
        foreach ((string source, string english) in catalog)
        {
            CompositeFormat original = CompositeFormat.Parse(source);
            CompositeFormat translated = CompositeFormat.Parse(english);
            string[] Fields(string value) => Regex.Matches(value, @"\{\d+(?:,[^}:]+)?(?::[^}]+)?\}")
                .Select(match => match.Value).Order().ToArray();
            if (original.MinimumArgumentCount != translated.MinimumArgumentCount
                || !Fields(source).SequenceEqual(Fields(english)))
                throw new InvalidOperationException($"Localization placeholders differ: {source}");
        }
        return catalog;
    }

    internal static void AssertThinkingLocalization(CombatState combat, string language)
    {
        bool english = language == "eng";
        if (LocManager.Instance.Language != language ||
            SolverText.Get("快速思考") != (english ? "Quick Thinking" : "快速思考") ||
            SolverText.Get("深度思考") != (english ? "Deep Thinking" : "深度思考") ||
            SolverText.Get("立即执行") != (english ? "Execute Now" : "立即执行") ||
            SolverText.Format($"最多再等 {45} 秒") != (english ? "Up to 45 s left" : "最多再等 45 秒"))
            throw new InvalidOperationException($"Incorrect thinking mode or countdown in {language}.");
        foreach (string status in new[] { "正在寻找胜路", "已有胜路，继续降损", "等待原生复核", "等待队友行动",
            "等待全员存活的胜路", "尚未找到已核验的胜路" })
        {
            string translated = SolverText.Get(status);
            if (string.IsNullOrWhiteSpace(translated) || (english ? translated == status : translated != status))
                throw new InvalidOperationException($"Missing {language} status for {status}.");
        }
        const string hash = "E20D02774B422B0BFED8F106F312E52BDB18B6A997ABA3304D8CAB6D53C1CA11";
        var actor = combat.Players[0].NetId;
        var prompt = new TeamAdviceAction(actor, "Choice", hash, "", Choices: ["opaque-token"]);
        var selected = new PlanCardToken("STRIKE_IRONCLAD", 1, "physical", 0, 0, "stale title");
        var card = new PlanCardChoice(PlanChoiceEffect.Discard, PileType.Hand, [selected]);
        var pills = new[]
        {
            SolverOverlay.TeamActionPill(combat, prompt, null),
            SolverOverlay.TeamActionPill(combat, prompt, [card with { Cards = [] }]),
            SolverOverlay.TeamActionPill(combat, prompt, [card]),
        };
        if (pills[0].ChoiceText != (english ? "Select 1" : "选择 1 项") ||
            pills[1].ChoiceText != SolverText.Get("跳过选牌") ||
            pills[2].ChoiceText != SolverUiModelNames.Card("STRIKE_IRONCLAD", 1, "missing card") ||
            pills.Any(p => !p.Title.Contains("P1") || !p.Title.Contains(SolverText.Get("选牌"))
                || p.Tooltip.Contains(hash) || p.Tooltip.Contains("opaque-token") || p.Tooltip.Contains("stale title")))
            throw new InvalidOperationException($"Pending choice leaked a protocol token or used the wrong locale: {language}.");
    }

    private async Task AssertUiLocalizationAsync(CombatState combat)
    {
        var catalog = AssertCatalogPlaceholders();
        string language = LocManager.Instance.Language;
        try
        {
            await AssertCardLanguageRoundTripAsync();
            foreach (string target in new[] { "eng", "zhs", "zht" })
            {
                LocManager.Instance.SetLanguage(target);
                await _host.ToSignal(_host.GetTree(), SceneTree.SignalName.ProcessFrame);
                bool english = target == "eng";
                AssertThinkingLocalization(combat, target);
                _completedChecks.Add($"QuickThinking:{target}:Mode:Countdown:PendingChoice");
                AssertCombatVerdictBadge(target);
                var preview = new NextBattleRow("8·4", "victory", null, 1, 3, "current_route|skip_rewards");
                if (NextBattlePanel.DescribeResult(preview) != (english ? "1 HP lost, win on turn 3" : "战损 1，第 3 回合击杀")
                    || NextBattlePanel.DescribeConditions("native_replay_unsupported") != (english
                        ? "Native verification unavailable for this state" : "当前状态暂不支持原生复核")
                    || NextBattlePanel.DescribeConditions("route_mismatch") != (english
                        ? "The combat or map state has changed" : "战斗或地图状态已变化")
                    || NextBattlePanel.DescribeConditions(preview.Condition) != (english
                        ? "Assumes the current winning route · Assumes optional rewards are skipped"
                        : "按当前胜路结算 · 假设跳过可选奖励"))
                    throw new InvalidOperationException($"Next battle preview localization failed for {target}.");
                AssertNextBattleRows(preview);
                _completedChecks.Add($"NextBattle:{target}:LossTurnAndConditions:BranchUpdates:HiddenOnReset");
                var displayNames = SolverDisplayNames.Capture(combat);
                CombatRootSnapshot nameRoot = CombatRootSnapshot.Capture(combat);
                using (SimulationNotificationIsolation.Enter())
                {
                    CombatPredictionSimulator simulator = nameRoot.ForkSimulator();
                    var simulated = (SimulatedCombatState)simulator.State.CombatState;
                    bool positionedSpawn = combat.Encounter?.Slots.Contains("wriggler1") == true;
                    var spawned = Enumerable.Range(1, 4).Reverse().Select(number =>
                        MonsterSpawnSupport.Spawn<MegaCrit.Sts2.Core.Models.Monsters.Wriggler>(
                            simulator, simulated, combat.Enemies[0], slot: positionedSpawn ? $"wriggler{number}" : null)).ToArray();
                    string[] names = spawned.Select(creature => displayNames.Creature(creature, simulated.KnownEnemies)).ToArray();
                    var child = simulator.Fork();
                    var childCombat = (SimulatedCombatState)child.State.CombatState;
                    if (names.Distinct(StringComparer.Ordinal).Count() != 4
                        || spawned.Where((creature, index) =>
                            names[index] != displayNames.Creature(
                                childCombat.KnownEnemies.Single(enemy => enemy.CombatId == creature.CombatId), childCombat.KnownEnemies)
                            || !names[index].Contains(english ? "from left" : "左起")).Any())
                        throw new InvalidOperationException("Spawned targets must retain left-to-right labels across Fork.");
                    if (positionedSpawn)
                    {
                        var scene = (Control)typeof(MegaCrit.Sts2.Core.Nodes.Rooms.NCombatRoom)
                            .GetProperty("EncounterSlots", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                            .GetValue(MegaCrit.Sts2.Core.Nodes.Rooms.NCombatRoom.Instance)!;
                        var ordered = spawned.OrderBy(creature => scene.GetNode<Marker2D>(creature.SlotName!).GlobalPosition.X).ToArray();
                        for (int index = 0; index < ordered.Length; index++)
                        {
                            string expected = english ? $"#{index + 1} from left" : $"左起{index + 1}";
                            if (!displayNames.Creature(ordered[index], simulated.KnownEnemies).Contains(expected))
                                throw new InvalidOperationException("Spawn label order differs from native slot coordinates.");
                        }
                        simulated.RemoveCreature(ordered[0]);
                        if (spawned.Where((creature, index) => names[index] != displayNames.Creature(creature, simulated.KnownEnemies)).Any())
                            throw new InvalidOperationException("Removing a defeated enemy renumbered the remaining targets.");
                    }
                    _completedChecks.Add($"SpawnedEntityIdentity:{target}:FourWrigglers:LeftToRight:NativeSlots={positionedSpawn}:ForkStable:DeathStable");
                }
                if (combat.Enemies.Select(displayNames.Creature).Distinct().Count() != combat.Enemies.Count)
                    throw new InvalidOperationException("Enemy display names are ambiguous.");
                var plainShiv = SolverOverlaySnapshot.CaptureAction(new PlanAction(PlanActionKind.PlayCard, 1, CardId: "SHIV"), []);
                var inkyShiv = SolverOverlaySnapshot.CaptureAction(new PlanAction(PlanActionKind.PlayCard, 1, CardId: "SHIV", CardEnchantmentId: "INKY"), []);
                if (plainShiv.Title == inkyShiv.Title || !inkyShiv.Tooltip.Contains(ModelDb.Enchantment<MegaCrit.Sts2.Core.Models.Enchantments.Inky>().Title.GetFormattedText()))
                    throw new InvalidOperationException("Inky Shiv lost its enchantment display.");
                _completedChecks.Add($"EntityIdentity:{target}:DistinctEnemies={combat.Enemies.Count}:PlainAndInkyShiv");
                var counters = RelicCounterPolicy.Add(default, new(RelicCounterId.HappyFlower, 2, 2, 0, 3), 2);
                counters = RelicCounterPolicy.Add(counters, new(RelicCounterId.PenNib, 7, 7, 0, 10), 4);
                string outcome = SolverStrategyOutcomeText.Format(counters, new GrowthValues(TheHunt: 1, Feed: 2), true)!;
                string incomplete = SolverStrategyOutcomeText.Format(counters, default, false)!;
                if (!outcome.Contains(english ? "Counters aligned:" : "已卡：")
                    || !outcome.Contains(ModelDb.Relic<MegaCrit.Sts2.Core.Models.Relics.HappyFlower>().Title.GetFormattedText() + " 2")
                    || !outcome.Contains(ModelDb.Relic<MegaCrit.Sts2.Core.Models.Relics.PenNib>().Title.GetFormattedText() + (english ? " 7, actual 4" : " 7 实际 4"))
                    || !outcome.Contains(english ? "Targets unmet:" : "未达标：")
                    || !outcome.Contains(ModelDb.Card<TheHunt>().Title)
                    || !outcome.Contains(ModelDb.Card<Feed>().Title + " ×2")
                    || incomplete.Contains(english ? "Counters aligned:" : "已卡：")
                    || SolverStrategyOutcomeText.Format(default, default, true) != null)
                    throw new InvalidOperationException("Strategy outcome omitted achieved/unmet targets or marked partial counters complete.");
                var entries = SolverStrategyOutcomeText.Capture(counters, new GrowthValues(TheHunt: 1), true);
                if (entries.Count != 3 || !entries[0].Satisfied || entries[1].Satisfied || !entries[2].Satisfied
                    || outcome.Contains(english ? "Projected outcome" : "预计路线结果"))
                    throw new InvalidOperationException("Strategy outcome status colors or heading removal changed.");
                _completedChecks.Add($"StrategyOutcome:{target}:AlignedAndUnmet:GrowthCounts:PartialRoute:EmptyHidden");
                await AssertActionAnnotationLocalizationAsync(combat, english);
                AssertLiveTurnStartChoicePreview(english);
                await AssertLoopDisplayAsync(english);
                foreach ((string source, string translated) in catalog)
                {
                    if (SolverText.Get(source) != (english ? translated : source))
                        throw new InvalidOperationException($"Wrong locale selection: {target}/{source}");
                }
                string untouched = "玩家{0}[b]STRIKE[/b]";
                if (SolverText.Format($"联系QQ：{untouched}（可在“求解器设置”里修改）")
                    != (english ? $"QQ: {untouched} (change in Solver Settings)" : $"联系QQ：{untouched}（可在“求解器设置”里修改）"))
                    throw new InvalidOperationException("Localization changed inserted text.");
                string expectedNumber = (1.25).ToString("F1", CultureInfo.CurrentCulture);
                if (SolverText.Format($"已用 {1.25:F1} s") != (english ? $"Elapsed {expectedNumber} s" : $"已用 {expectedNumber} s"))
                    throw new InvalidOperationException("Localization changed numeric formatting.");

                Control harness = new() { Size = new Vector2(820, 900) };
                _host.AddChild(harness);
                try
                {
                    foreach (Func<Control> createPanel in new Func<Control>[]
                    {
                        () => new SolverPotionStrategyPanel(),
                        () => new SolverGrowthStrategyPanel(),
                        () => new SolverRelicStrategyPanel(),
                    })
                    {
                        Control panel = createPanel();
                        harness.AddChild(panel);
                        Button? close = panel.FindChild("CloseStrategyPanel", recursive: true, owned: false) as Button;
                        if (close?.Text != (english ? "Collapse" : "收起"))
                            throw new InvalidOperationException($"Strategy panel collapse localization failed: {target}/{panel.Name}.");
                    }
                    _completedChecks.Add($"StrategyPanels:{target}:Potion:Growth:Relic:Collapse");
                    SolverSettingsPanel settings = new();
                    harness.AddChild(settings);
                    settings.Reload();
                    if (!settings.SettingsTabsConfiguredForTesting || settings.UploadProgressConfiguredForTesting != SolverSettings.OnlineFeaturesEnabled
                        || !settings.PotionRewardPredictionConfiguredForTesting
                        || !settings.ExerciseSettingsTabSwitchingForTesting())
                        throw new InvalidOperationException($"Settings localization failed: {target}");
                    if (SolverSettings.OnlineFeaturesEnabled)
                    {
                        BugReportUploadDialog dialog = new("");
                        harness.AddChild(dialog);
                        if (!dialog.ExerciseResponsiveBoundsForTesting() || !settings.ExerciseUploadCompletionTransitionForTesting())
                            throw new InvalidOperationException($"Upload controls failed: {target}");
                    }
                    if (english)
                        AssertEnglishControls(harness);
                }
                finally { harness.Free(); }

                SolverOverlay.ShowSearching(_host, 3, false, 0);
                if (SolverOverlay.RouteHeadingForTesting != (english ? "Current candidate (unverified)" : "求解器当前考虑（尚未验证）")
                    || SolverOverlay.AdoptRouteButtonTextForTesting != (english ? "Use candidate" : "采用当前路线"))
                    throw new InvalidOperationException($"Dynamic overlay localization failed: {target}");
                SolverOverlay.ShowSearching(_host, 3, false, 0,
                    new PotionRewardOutlook(0.4f, true, false)
                    {
                        Enabled = true,
                        Forecast = PotionRewardForecast.Drop,
                        ForecastPotionId = "SWIFT_POTION",
                    });
                if (SolverOverlay.RewardOutcomeTextForTesting?.StartsWith(
                        english ? "Expected drop: " : "预计掉落：", StringComparison.Ordinal) != true)
                    throw new InvalidOperationException($"Searching reward forecast missing: {target}");
                SolverOverlay.ShowSearching(_host, 3, false, 0,
                    new PotionRewardOutlook(0.4f, true, false)
                    {
                        Enabled = true,
                        Forecast = PotionRewardForecast.NoDrop,
                    });
                if (SolverOverlay.RewardOutcomeTextForTesting != (english
                        ? "No potion drop expected" : "预计不掉落药水"))
                    throw new InvalidOperationException($"Searching no-drop forecast missing: {target}");
                SolverOverlay.ShowSearching(_host, 3, false, 0);
                if (SolverOverlay.RewardOutcomeTextForTesting != null)
                    throw new InvalidOperationException($"Disabled reward forecast remained visible: {target}");
                if (!SolverOverlay.ExerciseGuidanceHintsForTesting())
                    throw new InvalidOperationException($"Guidance banner localization or dismissal failed: {target}");
                string failure = SolverController.FormatSearchFailureForTesting(new InvalidOperationException(untouched), true);
                if (!failure.Contains(english ? "Search failed" : "计算失败", StringComparison.Ordinal)
                    || failure.Contains(SolverUiTokens.ParallelSearchFailureInstruction, StringComparison.Ordinal) != SolverSettings.OnlineFeaturesEnabled)
                    throw new InvalidOperationException($"Failure instructions are not localized: {target}");
                _completedChecks.Add($"UiLocalization:{target}:Catalog{catalog.Count}:Settings:UploadPolicy:DynamicStatus:FailureInstructions");
            }
        }
        finally
        {
            LocManager.Instance.SetLanguage(language);
            SolverOverlay.Hide();
        }
    }

    private void AssertLiveTurnStartChoicePreview(bool english)
    {
        PlanCardChoice powerChoice = new(PlanChoiceEffect.Discard, PileType.Hand, [], "TOOLS_OF_THE_TRADE_POWER");
        PlanCardChoice relicChoice = new(PlanChoiceEffect.Exhaust, PileType.Hand, [], "TOASTY_MITTENS");
        PlanAction[] actions =
        [
            new(PlanActionKind.EndTurn, 1, TurnStartChoices: [powerChoice]),
            new(PlanActionKind.EndTurn, 2, TurnStartChoices: [relicChoice]),
            new(PlanActionKind.EndTurn, 3),
        ];
        SolverFrontierTurn[] turns =
        [
            new(1, [actions[0]], 0, 0, 0, 0, false)
            {
                TurnStartChoices = SolverFrontierTurn.ChoicesForTurn(1, 1, [relicChoice], actions),
            },
            new(2, [actions[1]], 0, 0, 0, 0, false)
            {
                TurnStartChoices = SolverFrontierTurn.ChoicesForTurn(2, 1, [relicChoice], actions),
            },
            new(3, [actions[2]], 0, 0, 0, 0, false)
            {
                TurnStartChoices = SolverFrontierTurn.ChoicesForTurn(3, 1, [relicChoice], actions),
            },
        ];
        SolverSpeculativeRoutePreview route = new(1, 1, 0, 0, false, false, false, turns);
        SolverOverlayTurnSnapshot[] shown = SolverOverlaySnapshot.CaptureSpeculativeRoute(route).Turns.ToArray();
        if (!shown[0].TurnStartChoices.Any(choice => choice.Contains(
                ModelDb.Relic<MegaCrit.Sts2.Core.Models.Relics.ToastyMittens>().Title.GetFormattedText(), StringComparison.Ordinal))
            || !shown[1].TurnStartChoices.Any(choice => choice.Contains(
                ModelDb.Power<ToolsOfTheTradePower>().Title.GetFormattedText(), StringComparison.Ordinal))
            || !shown[2].TurnStartChoices.Any(choice => choice.Contains(
                ModelDb.Relic<MegaCrit.Sts2.Core.Models.Relics.ToastyMittens>().Title.GetFormattedText(), StringComparison.Ordinal)))
        {
            throw new InvalidOperationException($"Live route omitted turn-start power/relic choice: {string.Join('|', shown.SelectMany(turn => turn.TurnStartChoices))}");
        }
        SolverCurrentTurnPreview current = new(1, 1, [actions[0]], 0, 0, 0, 0, false, turns)
        {
            TurnStartChoices = [relicChoice],
        };
        if (!SolverOverlaySnapshot.CaptureCurrentTurn(current).Turns[0].TurnStartChoices.SequenceEqual(
                shown[0].TurnStartChoices)
            || SolverOverlaySnapshot.CaptureSpeculativeRoute(route with
            {
                Turns = [turns[0], turns[1] with { TurnStartChoices = [] }, turns[2]],
            }).Turns[1].TurnStartChoices.Count != 0)
        {
            throw new InvalidOperationException("Live frontier or switched candidate kept stale turn-start choices.");
        }
        _completedChecks.Add($"LiveTurnStartChoicePreview:{(english ? "eng" : "zhs/zht")}:Power:Relic");
    }

    private async Task AssertActionAnnotationLocalizationAsync(CombatState combat, bool english)
    {
        SolverDisplayNames names = SolverDisplayNames.Capture(combat);
        var sources = new[]
        {
            (CombatDamageSource.For(CombatDamageSourceKind.Poison), ModelDb.Power<PoisonPower>().Title.GetFormattedText()),
            (CombatDamageSource.For(CombatDamageSourceKind.Thorns), ModelDb.Power<ThornsPower>().Title.GetFormattedText()),
            (CombatDamageSource.For(CombatDamageSourceKind.Power, nameof(DoomPower)), ModelDb.Power<DoomPower>().Title.GetFormattedText()),
            (CombatDamageSource.For(CombatDamageSourceKind.Power, ModelDb.Power<DoomPower>().Id.Entry), ModelDb.Power<DoomPower>().Title.GetFormattedText()),
            (CombatDamageSource.For(CombatDamageSourceKind.Orb, nameof(LightningOrb)), ModelDb.Orb<LightningOrb>().Title.GetFormattedText()),
            (CombatDamageSource.For(CombatDamageSourceKind.MonsterMove), english ? "Enemy move" : "敌方行动"),
            (CombatDamageSource.Unknown, english ? "Unknown effect" : "未知效果"),
        };
        string language = LocManager.Instance.Language;
        try
        {
            LocManager.Instance.SetLanguage(english ? "zhs" : "eng");
            foreach (var (source, expected) in sources)
                if (await Task.Run(() => names.DamageSource(source)) != expected)
                    throw new InvalidOperationException("Damage-source names were not captured before worker execution.");
        }
        finally { LocManager.Instance.SetLanguage(language); }

        var effects = new (string Source, string English)[]
        {
            ("：格挡+3", ": Block +3"), ("：格挡-1", ": Block -1"), ("：格挡×1.5", ": Block ×1.5"),
            ("：抽1", ": Draw 1"), ("：敏捷+2", ": Dexterity +2"), ("：能量+1", ": Energy +1"),
            ("：伤害4", ": Damage 4"), ("：伤害+4", ": Damage +4"), ("：伤害×2", ": Damage ×2"),
            ("：全体伤害3", ": Damage to all 3"), ("：力量+1", ": Strength +1"),
            ("：力量+1 敏捷+2", ": Strength +1 Dexterity +2"),
            ("：手牌0费", ": Hand costs 0"), ("：复制到手牌", ": Copy to hand"), ("：升级", ": Upgrade"),
            ("：本张免费", ": Free card"),
            ("：额外回合", ": Extra turn"), ("：复活", ": Revive"), ("×2", "×2"), ("", ""),
            ("第三方：力量宝珠", "第三方：力量宝珠"),
        };
        foreach (var (source, translated) in effects)
        {
            if (SolverRelicEffectText.Format(source) != (english ? translated : source))
                throw new InvalidOperationException($"Relic effect translation failed: {source}");
        }
        PlanCardChoice skip = new(PlanChoiceEffect.Discard, PileType.Hand, []);
        PlanCardChoice choose = skip with { Cards = [new("STRIKE_IRONCLAD", 0, "", 0, 0, "Strike")] };
        PlanAction action = new(PlanActionKind.UsePotion, 1, PotionTitle: "Potion", TargetName: "Enemy",
            Choice: skip, NestedChoices: [choose], NestedChoicesBeforePrimary: 1,
            RelicEffects: [new("TEST_RELIC", "Relic", "：力量+1 敏捷+2")]);
        string kill = $"Enemy（{names.DamageSource(CombatDamageSource.For(CombatDamageSourceKind.Poison))}）";
        SolverOverlayActionSnapshot snapshot = SolverOverlaySnapshot.CaptureAction(action, [kill]);
        if (snapshot.RelicLabels.Single() != "Relic" + (english ? ": Strength +1 Dexterity +2" : "：力量+1 敏捷+2")
            || snapshot.ChoiceText != (english ? $"Choose {ModelDb.Card<StrikeIronclad>().Title} / Skip choice" : $"选 {ModelDb.Card<StrikeIronclad>().Title} / 不选")
            || !snapshot.Tooltip.Contains(snapshot.RelicLabels[0], StringComparison.Ordinal)
            || !snapshot.Tooltip.Contains(english ? "(Potion)" : "（药水）", StringComparison.Ordinal)
            || snapshot.Kills.Single() != kill)
            throw new InvalidOperationException("Secondary capsule labels and tooltips disagree.");
        _completedChecks.Add($"ActionAnnotations:{language}:CapturedDamageSources:{effects.Length}RelicFormats:NestedChoices:Tooltip");
    }

    private async Task AssertCardLanguageRoundTripAsync()
    {
        LocManager.Instance.SetLanguage("eng");
        CardModel upgraded = ModelDb.Card<StrikeIronclad>().ToMutable();
        upgraded.UpgradeInternal();
        upgraded.FinalizeUpgradeInternal();
        PlanAction plan = new(PlanActionKind.PlayCard, 1, CardId: upgraded.Id.Entry,
            CardTitle: upgraded.Title, CardUpgradeLevel: 1,
            Choice: new PlanCardChoice(PlanChoiceEffect.Discard, PileType.Hand,
                [new(upgraded.Id.Entry, 1, "unchanged", 0, 0, upgraded.Title)]));
        string serialized = JsonSerializer.Serialize(plan);
        PlanAction restored = JsonSerializer.Deserialize<PlanAction>(serialized)!;
        SolverOverlayActionSnapshot englishSnapshot = SolverOverlaySnapshot.CaptureAction(restored, []);
        Control pill = SolverActionPill.Create(englishSnapshot);
        int subscriptions = SolverLocaleRefresh.SubscriptionCountForTesting;
        int replans = SolverController.UnexpectedReplanCount;
        bool searching = SolverController.IsSearching;
        _host.AddChild(pill);
        try
        {
            foreach (string language in new[] { "zhs", "eng", "zhs" })
            {
                LocManager.Instance.SetLanguage(language);
                await _host.ToSignal(_host.GetTree(), SceneTree.SignalName.ProcessFrame);
                await _host.ToSignal(_host.GetTree(), SceneTree.SignalName.ProcessFrame);
                string expected = upgraded.Title;
                Label title = (Label)pill.GetChild(0).GetChild(1);
                if (title.Text != expected || !pill.TooltipText.Contains(expected, StringComparison.Ordinal)
                    || !SolverActionTextIdentity.Refresh(englishSnapshot).ChoiceText!.Contains(expected, StringComparison.Ordinal)
                    || SolverOverlaySnapshot.CaptureAction(restored, []).Title != expected)
                    throw new InvalidOperationException($"Retained or restored card name stayed in the previous language: {language}");
                if (restored.CardTitle != plan.CardTitle || restored.CardUpgradeLevel != 1
                    || JsonSerializer.Serialize(restored) != serialized)
                    throw new InvalidOperationException("Locale refresh mutated the saved plan.");
            }
            if (SolverController.UnexpectedReplanCount != replans || SolverController.IsSearching != searching)
                throw new InvalidOperationException("Locale refresh changed search state.");
        }
        finally { pill.Free(); }
        if (SolverLocaleRefresh.SubscriptionCountForTesting != subscriptions)
            throw new InvalidOperationException("Freed pill retained a locale subscription.");
        _completedChecks.Add("CardLocaleRoundTrip:EnglishSnapshot:ChineseEnglishChinese:Upgrade:Choice:SerializedPlan:LivePill:SubscriptionCleanup:NoReplan");
    }

    private static void AssertEnglishControls(Node node)
    {
        static void Check(string text)
        {
            if (text.Any(character => character is >= '\u4e00' and <= '\u9fff'))
                throw new InvalidOperationException($"Untranslated English control: {text}");
        }
        if (node is Control control) Check(control.TooltipText);
        if (node is Label label) Check(label.Text);
        if (node is Button button) Check(button.Text);
        if (node is LineEdit input) Check(input.PlaceholderText);
        if (node is OptionButton options)
            for (int index = 0; index < options.ItemCount; index++) Check(options.GetItemText(index));
        foreach (Node child in node.GetChildren()) AssertEnglishControls(child);
    }
}
