using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Combat.History.Entries;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.MonsterMoves.MonsterMoveStateMachine;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace CombatSolver;

internal sealed partial class UnattendedTestRunner
{
    private async Task AssertHopperForecastAsync(CombatState state)
    {
        if (_request.ScenarioId.EndsWith("-EMPTY", StringComparison.Ordinal))
        {
            var player = state.Players.Single();
            await CardPileCmd.RemoveFromCombat(player.PlayerCombatState!.AllCards.ToArray(), skipVisuals: true);
            await NextFrameAsync();
            var pos = HopperForecastSession.Current(state);
            if (pos?.EndNow is not { Attempted: true, Cards.Length: 0 } || pos.Actual.Attempted)
                throw new InvalidOperationException("Empty theft was not distinguished from the initial root.");
            string different = SolverOverlay.DescribeHopper(state, pos, HopperTheftForecast.Before, true);
            if (!different.Contains(SolverText.Get("没有可偷的牌")) || !different.Contains(SolverText.Get("不会偷牌")))
                throw new InvalidOperationException("An empty attempt was merged with preventing theft.");
            RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(new EndPlayerTurnAction(player, player.PlayerCombatState.TurnNumber));
            while (!CombatManager.Instance.History.Entries.OfType<MonsterPerformedMoveEntry>().Any(e => e.Move.Id == "THIEVERY_MOVE"))
            {
                EnsureWithinDeadline();
                await NextFrameAsync();
            }
            var actual = HopperTheftForecast.Capture(state);
            if (actual is not { Attempted: true, Cards.Length: 0 } ||
                SolverOverlay.DescribeHopper(state, new(actual, null, null), null, false) != SolverText.Get("草蜢未偷到牌"))
                throw new InvalidOperationException("Native empty theft not identified from performed move.");
            _completedChecks.Add("HopperEmptyTheft:AttemptedVsNever:NativePerformedMove");
            return;
        }
        bool play = _request.ScenarioId.EndsWith("-PLAY", StringComparison.Ordinal);
        foreach (var p in state.Players)
            await InjectCardAsync(state, p, new() { CardId = "SHOCKWAVE", Pile = "Hand", TreatAsDeckCard = true, UpgradeLevels = 1 });
        await NextFrameAsync();
        var root = ContinuationStamp.CaptureLive(state).StateText;
        var now = HopperForecastSession.Current(state) ?? throw new InvalidOperationException("No stable hopper root.");
        var first = now.EndNow;
        if (first?.Cards.Length != state.Players.Count ||
            first.Cards.Any(c => c.CardId != "SHOCKWAVE" || c.Upgrade != 1 || c.DeckSlot == null))
            throw new InvalidOperationException($"Wrong end-now forecast: {System.Text.Json.JsonSerializer.Serialize(now with { SoloRoot = null })}");
        if (!SolverOverlay.DescribeHopper(state, now, null, false).Contains(SolverText.Get("偷牌预测待定")))
            throw new InvalidOperationException("Missing pending recommendation.");
        if (_request.ScenarioId.EndsWith("-ROUTE", StringComparison.Ordinal))
        {
            var policy = SolverController.CaptureSearchPolicy(SolverSettings.Capture(), state, includeTurnSetup: false, theftPolicy: null);
            policy = policy with { FixedBudget = true, BudgetOverrideMilliseconds = 6000,
                Profile = policy.Profile with { MaxExpandedNodes = 2500, SoftTimeBudgetMilliseconds = 6000 } };
            var frozen = CombatRootSnapshot.Capture(state);
            var names = SolverDisplayNames.Capture(state);
            var damage = BattleDamageTracker.Observe(state);
            var result = await Task.Run(() => CombatSearchCoordinator.Solve(frozen, names, damage, policy, default, null));
            var view = SolverOverlaySnapshot.Capture(result, false);
            if (view.HopperRoot != root || view.HopperForecast == null || !view.HopperForecast.Attempted && !view.HopperResolved)
                throw new InvalidOperationException($"Unresolved production route: risk={result.Snapshot.HasRisk}, forecast={view.HopperForecast}, rootMatch={view.HopperRoot == root}");
            SolverOverlay.ShowResult(_host, view);
            SolverOverlay.RefreshHopperForecast();
            string expectedLabel = SolverOverlay.DescribeHopper(state, now, view.HopperForecast, view.HopperResolved);
            if (_host.FindChild("HopperTheftForecast", owned: false) is not Label { Visible: true } label || label.Text != expectedLabel)
                throw new InvalidOperationException($"Hopper overlay did not show the selected solver route: {expectedLabel}");
            _completedChecks.Add("HopperPrimarySolve:MatchingRoot:NativeHUD:" + expectedLabel.Replace("\n", " / "));
        }
        var players = state.Players.ToArray();
        var steps = new List<TeamAction>();
        var actor = players[0];
        var card = actor.PlayerCombatState!.Hand.Cards.Single(c => c.Id.Entry == "SHOCKWAVE");
        if (play) steps.Add(new(actor.NetId, "Card", card.Id.Entry, null, actor.PlayerCombatState.Hand.Cards.ToList().IndexOf(card)));
        HopperTheftForecast? route = null;
        if (players.Length > 1)
        {
            var frozen = TeamDecisionRoot.Capture(state);
            var ends = frozen.NativeRoot!.EndingPlayers();
            steps.AddRange(ends.Select(id => new TeamAction(id, "End", "", null)));
            if (!TeamPotionSearch.TryReplayDetailed(frozen, steps, out _, out _, out _, default, f => route = f))
                throw new InvalidOperationException("Team recommendation replay rejected.");
            if (route == null || (route.Cards[0].CardId == first.Cards[0].CardId) == play)
                throw new InvalidOperationException("Team route failed to distinguish playing the exhausting card.");
        }
        if (players.Length > 1)
        {
            string language = LocManager.Instance.Language;
            try
            {
                LocManager.Instance.SetLanguage("eng");
                var text = SolverOverlay.DescribeHopper(state, now, route, false);
                if (!text.Contains("P1 ") || !text.Contains("P2 ") || !text.Contains("Deck #") ||
                    !text.Contains(play ? "Recommended route" : "Both lines"))
                    throw new InvalidOperationException("Missing localized team owner or forecast: " + text);
                _completedChecks.Add("HopperEnglishTeam:" + text.Replace("\n", " / "));
            }
            finally { LocManager.Instance.SetLanguage(language); }
        }
        if (ContinuationStamp.CaptureLive(state).StateText != root) throw new InvalidOperationException("Forecast mutated native root.");
        if (play)
        {
            var action = new PlayCardAction(card, null);
            RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(action);
            await action.CompletionTask;
            if (action.Exception != null) throw action.Exception;
            await NextFrameAsync();
        }
        var expected = route ?? (play ? LiveEndTurnRiskEvaluator.Evaluate(state, []).HopperForecast : first);
        if (expected?.Cards.Length != players.Length || (expected.Cards[0].CardId == "SHOCKWAVE") == play)
            throw new InvalidOperationException("Wrong expected native draw.");
        var shown = SolverOverlay.DescribeHopper(state, now, expected, true);
        if (!shown.Contains(SolverText.Get(play ? "按推荐路线" : "两种走法")))
            throw new InvalidOperationException("Missing distinct/merged forecast line: " + shown);
        foreach (var p in players)
            RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(new EndPlayerTurnAction(p, p.PlayerCombatState!.TurnNumber));
        while (state.Enemies.Single().Powers.OfType<SwipePower>().Count(s => s.StolenCard != null) < players.Length)
        {
            EnsureWithinDeadline();
            await NextFrameAsync();
        }
        var stolen = state.Enemies.Single().Powers.OfType<SwipePower>().Select(s => s.StolenCard!).ToArray();
        if (stolen.Length != players.Length || expected.Cards.Any(pred => !stolen.Any(c => c.Owner.NetId == pred.Seat &&
            c.Id.Entry == pred.CardId && c.CurrentUpgradeLevel == pred.Upgrade)))
            throw new InvalidOperationException("Native SwipePower differs from forecast: " + string.Join(",", stolen.Select(c => c.Id.Entry)));
        var recorded = HopperTheftForecast.Capture(state);
        if (recorded == null || !recorded.Attempted || recorded.Cards.Any(c => c.Stage != TheftStage.Stolen) ||
            !SolverOverlay.DescribeHopper(state, new(recorded, null, null), null, false).Contains(SolverText.Get("草蜢已偷走")))
            throw new InvalidOperationException("Live theft was displayed as a prediction.");
        _completedChecks.Add($"HopperForecast:{players.Length}Seats:play={play}:sameNativeRoot:matchedNativeSwipe={string.Join(',', stolen.Select(c => c.Id.Entry))}");
        string caseName = _request.ScenarioId.Split('-')[^1];
        if (caseName is "REWARD" or "SKIP" or "ESCAPE")
            await AssertHopperRewardAsync(state, stolen, caseName);
    }

    private async Task AssertHopperRewardAsync(CombatState state, CardModel[] stolen, string outcome)
    {
        var hopper = state.Enemies.Single();
        var monster = hopper.Monster!;
        var room = (CombatRoom)state.RunState.CurrentRoom!;
        while (state.RoundNumber < 2 || state.CurrentSide != CombatSide.Player || monster.IsPerformingMove)
        {
            EnsureWithinDeadline();
            await NextFrameAsync();
        }
        var cards = stolen.Select(c => c.DeckVersion!).ToArray();
        if (cards.Any(c => c.Owner.Deck.Cards.Contains(c)))
            throw new InvalidOperationException("Stolen permanent card still in deck before settlement.");
        if (state.RunState.CurrentMapPointHistoryEntry == null)
            state.RunState.AppendToMapPointHistory(MapPointType.Monster, RoomType.Monster, room.Encounter.Id);
        bool escape = outcome == "ESCAPE";
        if (escape)
        {
            var escapeMove = (MoveState)monster.MoveStateMachine!.States["ESCAPE_MOVE"];
            monster.SetMoveImmediate(escapeMove, forceTransition: true);
            await monster.PerformMove();
            if (!state.EscapedCreatures.Contains(hopper))
                throw new InvalidOperationException("Native ESCAPE_MOVE did not register the escaped hopper.");
        }
        else await CreatureCmd.Kill(hopper);
        if (CombatManager.Instance.IsInProgress) await CombatManager.Instance.CheckWinCondition();
        if (CombatManager.Instance.IsInProgress)
            throw new InvalidOperationException("The native fight did not settle after the hopper left.");

        foreach (var card in cards)
        {
            var player = card.Owner;
            var offered = new RewardsSet(player).WithRewardsFromRoom(room).Rewards.OfType<SpecialCardReward>().ToArray();
            if (escape)
            {
                if (offered.Length != 0 || player.Deck.Cards.Contains(card))
                    throw new InvalidOperationException("Escape unexpectedly offered or returned stolen permanent card.");
                _completedChecks.Add($"HopperReward:P{state.Players.ToList().IndexOf(player) + 1}:Escape:NoCardOffered:AbsentFromDeck");
                continue;
            }
            if (offered.Length != 1 || offered[0].Player != player || !ReferenceEquals(offered[0]._card, card) ||
                player.Deck.Cards.Contains(card))
                throw new InvalidOperationException("Native reward missing, wrong physical deck card, or restored before claiming.");
            bool take = outcome == "REWARD" && player == state.Players[0];
            if (take)
            {
                if (!await offered[0].SelectUnsynchronized() || player.Deck.Cards.Count(c => ReferenceEquals(c, card)) != 1)
                    throw new InvalidOperationException("Claim did not restore the exact permanent card once.");
            }
            else
            {
                var history = state.RunState.CurrentMapPointHistoryEntry!.GetEntry(player.NetId).CardChoices;
                int before = history.Count;
                offered[0].OnSkipped();
                if (player.Deck.Cards.Contains(card) || history.Count != before + 1 || history[^1].wasPicked ||
                    !Equals(history[^1].Card.Id, card.Id))
                    throw new InvalidOperationException("Skipping failed to record the skipped card or returned it to the permanent deck.");
            }
            _completedChecks.Add($"HopperReward:P{state.Players.ToList().IndexOf(player) + 1}:OwnerExact:OfferedOnce:" +
                (take ? "ClaimedExactDeckCard" : "Skipped:AbsentFromDeck"));
        }
    }
}
