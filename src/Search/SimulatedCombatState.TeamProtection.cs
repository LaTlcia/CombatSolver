using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Models.Powers;

namespace CombatSolver;

internal sealed partial class SimulatedCombatState
{
    // Each Covered instance retains its applier. Multiple copies can cover a teammate only once.
    internal Creature[] CoveredBy(Creature protector) => EffectivePowers().OfType<CoveredPower>()
        .Where(p => p.Amount > 0 && p.Applier == protector)
        .Select(p => p.Owner).Distinct().ToArray();

    private void ApplyCovered(CoveredPower covered, Creature protector)
    {
        ((StringVar)covered.DynamicVars["Applier"]).StringValue = _playerNames[protector.Player!];
        if (GetAmount<InterceptPower>(protector) <= 0)
            Apply<InterceptPower>(protector, 1, covered.Owner);
        RefreshIntercept(protector);
    }

    private void RefreshIntercept(Creature protector)
    {
        if (GetPower<InterceptPower>(protector) is not { Amount: > 0 } intercept) return;
        var recipients = CoveredBy(protector);
        if (recipients.Length == 0)
        {
            SetPowerAmount(intercept, 0);
            return;
        }
        var writable = (InterceptPower)GetMutablePowerInstance(intercept);
        var names = recipients.Select(c => _playerNames[c.Player!]).ToArray();
        ((StringVar)writable.DynamicVars["Covering"]).StringValue = names.Length == 1
            ? names[0] : string.Join(", ", names[..^1]) + ", and " + names[^1];
    }
}
