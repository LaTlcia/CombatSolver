using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Potions;
using MegaCrit.Sts2.Core.Models;

namespace CombatSolver;

internal static partial class TeamAdviceSession
{
    // Only the main thread holds native bottle identities. Workers receive immutable slot descriptors.
    private static readonly Dictionary<(ulong Actor, int Slot), (PotionModel Bottle, SolverPotionDirective Directive)> _potions = [];
    private static bool _restartForPotions;

    private static Player? PotionOwner(ulong actor) => _combat?.Players.FirstOrDefault(p => p.NetId == actor);

    private static PotionModel? BottleAt(Player? owner, int slot) =>
        owner != null && slot >= 0 && slot < owner.PotionSlots.Count ? owner.GetPotionAtSlotIndex(slot) : null;

    private static bool Configurable(PotionModel bottle) =>
        TeamPotionRules.IsPlayableNative(bottle) && bottle.Usage != PotionUsage.Automatic;

    internal static SolverPotionDirective ResolvePotionDirective(ulong actor, int slot, string id)
        => _potions.TryGetValue((actor, slot), out var saved) && saved.Bottle.Id.Entry == id
            && ReferenceEquals(saved.Bottle, BottleAt(PotionOwner(actor), slot))
            ? saved.Directive : SolverPotionDirective.Smart;

    internal static void SetPotionDirective(ulong actor, int slot, string id, SolverPotionDirective directive)
    {
        var owner = PotionOwner(actor);
        if (!IsCurrent() || owner?.Creature.IsAlive != true || BottleAt(owner, slot) is not { } bottle
            || !Configurable(bottle) || bottle.Id.Entry != id || !Enum.IsDefined(directive)) return;
        if (ApplyDirective(actor, slot, bottle, directive)) PotionPlanChanged();
    }

    internal static void SetPotionPreset(ulong actor, PotionStrategyPreset preset)
    {
        var owner = PotionOwner(actor);
        if (!IsCurrent() || owner?.Creature.IsAlive != true) return;
        bool changed = false;
        for (int slot = 0; slot < owner.PotionSlots.Count; slot++)
        {
            if (BottleAt(owner, slot) is not { } bottle || !Configurable(bottle)) continue;
            var directive = preset switch
            {
                PotionStrategyPreset.AllSmart => SolverPotionDirective.Smart,
                PotionStrategyPreset.AllForced => SolverPotionDirective.Force,
                PotionStrategyPreset.AllProtected => SolverPotionDirective.Disabled,
                PotionStrategyPreset.OnlyForced => ResolvePotionDirective(actor, slot, bottle.Id.Entry)
                    == SolverPotionDirective.Force ? SolverPotionDirective.Force : SolverPotionDirective.Disabled,
                _ => throw new ArgumentOutOfRangeException(nameof(preset)),
            };
            changed |= ApplyDirective(actor, slot, bottle, directive);
        }
        if (changed) PotionPlanChanged();
    }

    private static bool ApplyDirective(ulong actor, int slot, PotionModel bottle, SolverPotionDirective directive)
    {
        if (ResolvePotionDirective(actor, slot, bottle.Id.Entry) == directive) return false;
        if (directive == SolverPotionDirective.Smart) _potions.Remove((actor, slot));
        else _potions[(actor, slot)] = (bottle, directive);
        return true;
    }

    private static TeamPotionDirective[] CapturePotionDirectives() =>
        _potions.Where(row => PotionOwner(row.Key.Actor) is { Creature.IsAlive: true } owner
            && ReferenceEquals(row.Value.Bottle, BottleAt(owner, row.Key.Slot)))
            .Select(row => new TeamPotionDirective(row.Key.Actor, row.Key.Slot,
                row.Value.Bottle.Id.Entry, row.Value.Directive)).ToArray();

    private static void PotionPlanChanged()
    {
        _policyRoute = null;
        // Invalidate in-flight callbacks immediately; group edits before starting the next batch.
        _restartForPotions |= _pending != null;
        _pending?.Cancel();
        _pending = null;
        CancelShare("potion_policy_changed", "发送已取消，药水策略已改变");
        CancelContinuation();
        if (_result != null)
        {
            bool valid = _result.Members.Length > 0
                && TeamPotionPolicy.AllowsResult(CapturePotionDirectives(), _result.Actions, _result.Terminal);
            // Relaxing a forced-use rule can lower the minimum potion cost. Re-prove the optimum.
            var exits = valid ? _result.NativeExits.Where(e => TeamPotionPolicy.AllowsResult(CapturePotionDirectives(), e.Actions, true)).ToArray() : [];
            _result = valid ? _result with { Complete = false, NativeExits = exits,
                Verdict = exits.Length == 0 ? Api.CombatVerdict.Unknown : Api.CombatVerdict.Winnable,
                Proof = exits.Length == 0 ? null : _result.Proof } : null;
            if (_result?.HopperRoutes != null)
                _result = TeamSearchSession.RestrictRetained(_result, _root?.Fingerprint ?? "",
                    SolverSettings.ResolveTeamSearchOptions(SolverSettings.Current) with { PotionDirectives = CapturePotionDirectives() });
            if (_localRoute != null) _localRoute = valid ? _localRoute with { Result = _result! } : null;
        }
        if (_combat != null && _root is { Boundary: null } stable) ResumeRoutes(_combat, stable);
        if (Inbox.ActiveId != null) VerifyAdoptedVictory();
        RefreshExport();
        _status = "团队药水策略已更新";
        _elapsed = 1;
    }
}
