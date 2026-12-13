using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;

namespace CombatSolver;

internal sealed partial class UnattendedTestRunner
{
    private async Task AssertFirstDrawOrderAsync(CombatState state)
    {
        var player = state.Players[0];
        await ClearPlayerPilesAsync(player);
        await InjectCardAsync(state, player, new() { CardId = "STRIKE_IRONCLAD", Pile = "Draw", Count = 4 });
        await InjectCardAsync(state, player, new() { CardId = "DEFEND_IRONCLAD", Pile = "Draw", EnchantmentId = "IMBUED" });
        await InjectCardAsync(state, player, new() { CardId = "STRIKE_IRONCLAD", Pile = "Draw", Count = 4 });
        var root = TeamDecisionRoot.Capture(state);
        using (SimulationNotificationIsolation.Enter())
        {
            var parent = root.NativeRoot!.Simulator;
            var original = parent.State.GetPlayerCombatState(player).DrawPile.Cards.ToArray();
            foreach (bool first in new[] { true, false })
            {
                var fork = parent.Fork();
                var shadow = (SimulatedCombatState)fork.State.CombatState;
                var seat = fork.State.GetPlayerCombatState(player);
                if (!first) shadow.AdvancePlayerTurn(player);
                var cards = seat.DrawPile.Cards.ToArray();
                var bottom = cards.Single(c => c.Preview.Enchantment?.ShouldStartAtBottomOfDrawPile == true);
                var ordinary = cards.Where(c => c != bottom).ToArray();
                var innate = ordinary.Skip(1).Take(6).ToArray();
                foreach (var card in innate.Append(bottom)) card.MutablePreview.AddKeyword(CardKeyword.Innate);
                shadow.BeginActionChoices([]);
                try
                {
                    shadow.SetActionChoiceTiming(PlanChoiceTiming.PlayerTurnStart);
                    if (!CombatBeamSolver.ContinueTeamSetup(fork, shadow, player,
                        new TeamTurnStartResponses(new HashSet<uint>()), TeamResumePoint.BeforeHand))
                        throw new InvalidOperationException("The draw fixture opened an unexpected prompt.");
                }
                finally { shadow.EndActionChoices(); }
                var expectedHand = first ? innate.Reverse() : cards.Take(CombatManager.baseHandDrawCount);
                var expectedDraw = first ? ordinary.Except(innate).Append(bottom) : cards.Skip(CombatManager.baseHandDrawCount);
                if (!seat.Hand.Cards.SequenceEqual(expectedHand) || !seat.DrawPile.Cards.SequenceEqual(expectedDraw))
                    throw new InvalidOperationException($"Unexpected opening order on turn {shadow.GetPlayerTurnNumber(player)}.");
            }
            if (!original.SequenceEqual(parent.State.GetPlayerCombatState(player).DrawPile.Cards)
                || original.Any(c => c.Preview.LocalKeywords.Contains(CardKeyword.Innate)))
                throw new InvalidOperationException("First draw ordering mutated the parent pile.");
        }
        if (TeamDecisionRoot.Capture(state).Fingerprint != root.Fingerprint)
            throw new InvalidOperationException("Draw-order probe changed the original team.");
        _completedChecks.Add("TeamFirstDraw:innate=6:reversed:bottomWins:nextTurn=5:parentIntact");
    }
}
