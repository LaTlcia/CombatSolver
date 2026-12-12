using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Runs;

namespace CombatSolver;

internal sealed partial class UnattendedTestRunner
{
    private async Task AssertTeamEndgameAsync(CombatState state)
    {
        var root = TeamDecisionRoot.Capture(state);
        var check = TeamDecisionRoot.Capture(state);
        var archive = TeamWorkerPortfolio.Capture(state, root) ?? throw new InvalidOperationException("No four-seat native replay root.");
        var profile = SolverSearchProfile.Default with { MaxExpandedNodes = 9000, SoftTimeBudgetMilliseconds = 8000 };
        TeamSearchResult? published = null;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var settings = SolverSettings.Current;
        SolverSettings.ApplyForTesting(settings with { BackgroundMode = BackgroundSearchMode.Off, SearchThreads = 1 });
        try
        {
            await Task.Run(() => TeamSearchSession.RunAsync(root, check, archive, profile, TeamSearchOptions.Default, null,
                r => published = r, () => {}, stop.Token));
            using var occupied = await SearchWorkScheduler.AcquireAsync(SearchWorkKind.ForegroundCombat, stop.Token);
            var wait = System.Diagnostics.Stopwatch.StartNew();
            var expired = await TeamWorkerPortfolio.VerifyAsync(archive, [], stop.Token, TimeSpan.FromMilliseconds(60));
            if (expired != null || wait.Elapsed > TimeSpan.FromSeconds(1))
                throw new InvalidOperationException("Waiting for a native worker failed to honor the common deadline.");
            _completedChecks.Add("TeamReplayDeadline:busySingleLaneConsumesOriginalBudget");
        }
        finally { SolverSettings.ApplyForTesting(settings); }
        if (published is not { Verdict: Api.CombatVerdict.Winnable, NativeExits.Length: > 0 } ||
            published.NativeExits[0].Seats.Length != 4 || published.NativeExits[0].Root != root.Fingerprint ||
            TeamDecisionRoot.Capture(state).Fingerprint != root.Fingerprint)
            throw new InvalidOperationException($"Four-seat normal search returned {published?.Verdict}, won={published?.Won}, boundary={published?.Boundary}, exits={published?.NativeExits.Length}.");
        _completedChecks.Add("FourSeats:normalTeamSearch:isolatedNativeCombatWon:originalRootUntouched");

        if (!published.NativeExits.Any(e => e.Seats[1].Potions[0] == "BLOCK_POTION") ||
            !published.NativeExits.Any(e => e.Seats[1].Potions[0] == null) ||
            published.NativeExits.Any(e => e.KillRound <= 0 || e.Seats.Any(p => p.KillHp <= 0 || p.SettledHp < p.KillHp)))
            throw new InvalidOperationException($"Four-seat search did not publish distinct keep/spend receipts: {published.NativeExits.Length}.");
        _completedChecks.Add("FourSeats:normalSmartPolicy:keepOrSpendSecondSeat:bothNativeExits");
        var keeps = published.NativeExits.First(e => e.Seats[1].Potions[0] != null);
        var spends = published.NativeExits.First(e => e.Seats[1].Potions[0] == null);
        if (TeamAdviceSession.MatchingReceipt(root.Fingerprint, keeps.Actions, [spends]) != null ||
            TeamAdviceSession.MatchingReceipt("other-root", keeps.Actions, [keeps]) != null ||
            TeamAdviceSession.MatchingReceipt(root.Fingerprint, keeps.Actions, [spends, keeps]) != keeps)
            throw new InvalidOperationException("Peer evidence crossed a route or root boundary.");
        _completedChecks.Add("AdoptedRoute:localReceiptMatchesExactRootAndAllActions");
        var protectedPolicy = TeamSearchOptions.Default with { PotionDirectives =
            [new(state.Players[1].NetId, 0, "BLOCK_POTION", SolverPotionDirective.Disabled)] };
        var restricted = TeamSearchSession.RestrictRetained(published, root.Fingerprint, protectedPolicy);
        var stale = TeamSearchSession.RestrictRetained(published, "other-root", protectedPolicy);
        if (restricted.Verdict != Api.CombatVerdict.Winnable || restricted.NativeExits.Length == 0 ||
            restricted.NativeExits.Any(e => e.Seats[1].Potions[0] != "BLOCK_POTION") ||
            stale.Verdict != Api.CombatVerdict.Unknown || stale.NativeExits.Length != 0 || stale.Proof != null)
            throw new InvalidOperationException("Retained native exits crossed a root or potion-policy boundary.");
        _completedChecks.Add("RetainedReceipts:newPolicyFiltersExits:staleRootLosesVerdict");
        await AssertTeamClosedLossAsync(state, profile, stop.Token);
    }

    private async Task AssertTeamClosedLossAsync(CombatState state, SolverSearchProfile profile, CancellationToken token)
    {
        var owner = state.Players[1];
        owner.DiscardPotionInternal(owner.Potions.Single(), silent: true);
        foreach (var player in state.Players) { player.Creature.SetCurrentHpInternal(1); SetEnergy(player, 0); }
        var attacker = state.Players[0];
        var strike = attacker.PlayerCombatState!.Hand.Cards.Single(c => c.Id.Entry == "STRIKE_IRONCLAD");
        strike.ClearEnchantmentInternal();
        SetEnergy(attacker, 1);
        var dying = TeamDecisionRoot.Capture(state);
        if (dying.FixedEndgame is not {MustWinNow: true} model || state.Enemies.Sum(e => e.CurrentHp) <= model.Attacks.Sum(s => s.Damage))
            throw new InvalidOperationException($"Expected closed Burn fixture: reviewed={dying.ReviewedEndgame}; canExhaust={dying.NativeRoot?.CanExhaust}; host={ExactEndgameHost.IsReviewed(state,state.Players.SelectMany(p=>p.PlayerCombatState!.AllCards))}; health={PredictionHealthCallbackAudit.Capture(state,exactEndgame:true)}; cards={PredictionCardCallbackAudit.Capture(state.Players.SelectMany(p=>p.PlayerCombatState!.AllCards),exactEndgame:true)} " + string.Join(',', state.IterateHookListeners().Select(m => m.GetType().Name)));
        TeamSearchResult? loss = null;
        await Task.Run(() => TeamSearchSession.RunAsync(dying, dying, null, profile, TeamSearchOptions.Default, null,
            r => loss = r, () => {}, token));
        if (loss?.Verdict != Api.CombatVerdict.ProvenUnwinnable || loss.NativeExits.Length != 0)
            throw new InvalidOperationException("A fully enumerated no-clear root with lethal Burns was not certified.");
        _completedChecks.Add("FourSeats:allEndOrdersLethal:fullyEnumeratedLoss");
        var full = TeamEndgameProof.Explore(dying.NativeRoot!, 64, default, () => false);
        if (!full.Complete || full.Route != null || full.Nodes < 2)
            throw new InvalidOperationException($"Fully enumerated four-seat loss expected; got {full}.");
        if (TeamEndgameProof.Explore(dying.NativeRoot!, 0, default, () => false).Complete)
            throw new InvalidOperationException("Exhausted work falsely certified loss.");
        _completedChecks.Add("TeamExhaustive:allLegalMoves:teamDefeat:budgetUnknown");

        var two = new TeamFixedEndgame([10, 11], [5, 7],
            [new(1, 0, "S", 4), new(2, 0, "S", 3), new(1, 1, "S", 5)], true);
        var allocation = TeamEndgameProof.Solve(two, 100, () => false);
        if (allocation is not { Complete: true, Route.Length: 3 } ||
            !allocation.Route.Select(a => a.TargetId).SequenceEqual(new uint?[] { 11, 11, 10 }) ||
            allocation.Route[2].Slot != 0 || TeamEndgameProof.Solve(two with {Hp = [6,6]}, 100, () => false) is not {Complete:true, Route:null} ||
            TeamEndgameProof.Solve(two, 0, () => false).Complete)
            throw new InvalidOperationException("Joint subset assignment, hand slots, budget or impossible split failed.");
        _completedChecks.Add("TeamBitset:twoOwners:targetWitness:nonpartition:budgetUnknown");
        // Take the stronger of the two legal continuations. Omitting the strike also loses.
        var nativeStrike = new PlayCardAction(strike, state.Enemies[0]);
        RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(nativeStrike);
        await nativeStrike.CompletionTask;
        if (nativeStrike.Exception != null || state.Enemies[0].IsDead)
            throw new InvalidOperationException("The strongest legal nonterminal action did not execute.");
        foreach (var seat in state.Players)
            RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(new EndPlayerTurnAction(seat, seat.PlayerCombatState!.TurnNumber));
        while (state.Players.Any(p => p.Creature.IsAlive))
        {
            EnsureWithinDeadline();
            await NextFrameAsync();
        }
        if (state.Enemies.All(e => e.IsDead)) throw new InvalidOperationException("Native team defeat fixture cleared the encounter.");
        _completedChecks.Add("FourSeats:forcedEnd:realNativePartyWipe");
    }
}
