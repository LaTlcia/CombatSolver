using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;

namespace CombatSolver;

internal sealed partial class UnattendedTestRunner
{
    private async Task AssertTeamAutomationInboxAsync(CombatState combat)
    {
        var root = TeamDecisionRoot.Capture(combat, captureBranch: false);
        var inbox = new TeamAdviceInbox();
        const long position = 4;
        TeamVerifiedRoute Offer(ulong sender, long sequence)
        {
            var envelope = new TeamAdviceEnvelope(TeamAdviceProtocol.Version, root.BattleId, root.Fingerprint, sequence,
                1, [], "", []);
            return new(root, position, new([], [], null, false, false, 0), new(sender, envelope));
        }

        // Transport authenticates each sender; the book owns selection, per-sender replacement and race arbitration.
        var first = Offer(2, 1);
        var other = Offer(3, 1);
        var third = Offer(4, 1);
        var replacement = Offer(2, 2);
        inbox.Receive(first);
        inbox.Receive(other);
        inbox.Receive(third);
        if (inbox.Active != null || inbox.Pending.Count() != 3 ||
            inbox.TryAdopt(first.Id, root with { Fingerprint = "stale" }, position) ||
            inbox.TryAdopt(first.Id, root, position + 1) || !inbox.TryAdopt(first.Id, root, position))
            throw new InvalidOperationException("Team adoption failed current root and journal checks");
        inbox.Receive(replacement);
        if (!ReferenceEquals(inbox.Active, first) || inbox.TryReject(first.Id) ||
            !inbox.TryReject(other.Id) || inbox.TryReject(other.Id))
            throw new InvalidOperationException("A pending or rejected offer changed the active route");
        inbox.Update(other, other); // A continuation queued before rejection must not restore the rejected offer.
        var next = replacement with { Position = position + 1 };
        inbox.Update(replacement, next);
        if (inbox.Owns(other) || inbox.Owns(replacement) || !inbox.Owns(next) ||
            !inbox.TryAdopt(replacement.Id, root, next.Position) || !ReferenceEquals(inbox.Active, next))
            throw new InvalidOperationException("Stale continuation changed a superseding offer");
        inbox.Update(first, first);
        inbox.Update(next, null);
        if (inbox.Active != null || inbox.ActiveId != next.Id || !inbox.Pending.Contains(third))
            throw new InvalidOperationException("An exhausted selected route implicitly switched sources");
        inbox.UseLocal();
        if (inbox.ActiveId != null || !inbox.TryAdopt(third.Id, root, position))
            throw new InvalidOperationException("Switching back to local cleared unrelated offers");
        inbox.Clear();
        if (inbox.ActiveId != null || inbox.Pending.Any())
            throw new InvalidOperationException("Offers crossed combat lifetimes");
        _completedChecks.Add("TeamLocalAuto:inbox:threeSenders:verifiedRootAndPosition:rejectLateResume:sameSenderReoffer:consumedPrefix:backToLocal:reset");
        var local = LocalContext.GetMe(combat) ?? throw new InvalidOperationException("Missing local seat.");
        await ClearPlayerPilesAsync(local);
        SetEnergy(local, 3);
        for (int index = 0; index < 2; index++)
            await InjectCardAsync(combat, local, new() { CardId = "DEFEND_IRONCLAD", Pile = "Hand" });
        using var journal = new TeamActionJournal(combat);
        var stable = journal.Decision(true)!;
        for (int frame = 0; frame < 600; frame++)
        {
            journal.AdvanceTime(1.0 / 240);
            if (!ReferenceEquals(stable, journal.Decision(true))) throw new InvalidOperationException("Idle capture repeated.");
        }
        journal.MarkDirty();
        journal.MarkDirty();
        if (journal.Decision(false) != null || journal.Captures != 1 || journal.Decision(true) == null || journal.Captures != 2)
            throw new InvalidOperationException("Busy or coalesced generation captured at the wrong time.");
        journal.AdvanceTime(5);
        var frozen = journal.Decision(true)!.Freeze(combat);
        var verification = await Task.Run(frozen.ForkForVerification);
        int hp = local.Creature.CurrentHp;
        verification.NativeRoot!.Simulator.State.GetCreature(local.Creature).CurrentHp = hp - 1;
        if (journal.Captures != 3 || frozen.NativeRoot!.Simulator.State.GetCreature(local.Creature).CurrentHp != hp ||
            local.Creature.CurrentHp != hp || journal.VerifyBeforeSubmit(frozen with { Fingerprint = "stale" }, 0) || !journal.Dirty)
            throw new InvalidOperationException("Fallback, isolated replay or stale input rejection failed.");
        _completedChecks.Add("TeamDecision:600IdleReads=1Capture:coalescedEvents:fallback:isolatedVerification:rejectStale");
        var auto = new TeamLocalAutoPlay();
        try
        {
            for (int index = 0; index < 2; index++)
            {
                var current = journal.Decision(true)!.Freeze(combat);
                var card = local.PlayerCombatState!.Hand.Cards[0];
                if (!card.CanPlayTargeting(null) || card.CanPlayTargeting(local.Creature))
                    throw new InvalidOperationException("Expected native untargeted input for Self card.");
                var edge = current.NativeRoot!.Successors(default, actorFilter: local.NetId)
                    .First(e => e.Action.Kind == "Card" && e.Action.Slot == 0);
                var action = edge.Action;
                if (action.TargetId != local.Creature.CombatId)
                    throw new InvalidOperationException("The team route did not identify the owner of the self effect.");
                if (index == 0)
                {
                    var wrong = action with { TargetId = combat.Players.First(p => p != local).Creature.CombatId };
                    var driver = new TeamNativeActionDriver();
                    try
                    {
                        if (driver.Prepare(combat, local, wrong, new([wrong], [], null, false, false, 0), current) == null && driver.Submit(combat, local, wrong) == null)
                            throw new InvalidOperationException("A Self card accepted a different player as its recipient.");
                    }
                    finally { driver.Clear(); }
                }
                var route = new TeamSearchResult([action], edge.Branch.Members(), null, false, false, 0);
                long cursor = journal.Position;
                if (index == 1)
                {
                    var peer = Offer(2, 5) with { Root = current, Position = cursor, Result = route };
                    inbox.Receive(peer);
                    if (!inbox.TryAdopt(peer.Id, current, cursor)) throw new InvalidOperationException("Cannot adopt test route.");
                    route = inbox.Active!.Result;
                }
                int block = local.Creature.Block;
                auto.SetEnabled(true);
                auto.Tick(combat, current, cursor, null, true, true, index + 1, journal);
                if (!auto.Enabled || auto.HasUnconfirmedSubmission || journal.Position != cursor)
                    throw new InvalidOperationException("A waiting preview submitted an action or disabled local automation.");
                auto.Tick(combat, current, cursor, route, false, true, index + 1, journal);
                if (!auto.Enabled || !auto.HasUnconfirmedSubmission)
                    throw new InvalidOperationException($"Native Self card submission failed: {auto.Status}");
                // A delayed publication cannot replace the issued action. Turning the toggle off
                // also leaves the receipt live until the original journal entry arrives.
                auto.Tick(combat, current, cursor, null, true, true, index + 2, journal);
                auto.SetEnabled(false);
                if (journal.Position == cursor && !auto.HasUnconfirmedSubmission)
                    throw new InvalidOperationException("A wait or toggle discarded the pending submission.");
                while (journal.Position == cursor) { EnsureWithinDeadline(); await NextFrameAsync(); }
                auto.Tick(combat, null, cursor, null, false, true, index + 1, journal);
                if (!journal.Dirty || auto.HasUnconfirmedSubmission || local.Creature.Block <= block ||
                    journal.Since(cursor) is not [var settled] || settled.Action != action)
                    throw new InvalidOperationException("Self card did not settle once against its original owner.");
            }
        }
        finally { auto.Reset(); }
        _completedChecks.Add("TeamLocalAuto:localAndAdopted:SelfCard:ownerInPlan:nullNativeTarget:exactReceipt:wrongSeatRejected");
        _completedChecks.Add("TeamLocalAuto:unpublishedWhileWaiting:lateGeneration:togglePreservesReceipt");
    }
}
