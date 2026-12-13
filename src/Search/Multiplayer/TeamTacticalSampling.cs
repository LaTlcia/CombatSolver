using CombatSolver.Engine.Common;
using CombatSolver.Engine.InCombat.Simulation;

namespace CombatSolver;

// Lane-local. All seats' iterators interleave, so a prior is keyed by the
// physical action and the beneficiary, never by the most recent seat.
internal sealed class TeamTacticalSampling(bool widen, TeamPotionDirective[] forced) : ITeamSampling
{
    private int _visit;
    private TeamNativePotionBranch? _parent;
    private float[]? _state;
    private readonly Dictionary<ulong, List<TeamPlay>> _plays = new();
    private Dictionary<(ulong Actor, string Kind, int? Slot, uint? Target), float>? _priors;
    private readonly Dictionary<IReadOnlyList<PlanCardToken>, float> _scores = new(ReferenceEqualityComparer.Instance);
    internal int PolicyRows { get; private set; }
    internal int ActionsDeferred { get; private set; }
    internal int ChoiceRows { get; private set; }
    internal int ChoicesDeferred { get; private set; }

    internal void Begin(int visit)
    {
        _visit = visit;
        _priors?.Clear();
    }

    internal float Prior(TeamAction action) =>
        _priors is { Count: > 0 }
            ? _priors.GetValueOrDefault((action.ActorId, action.Kind, action.Slot, action.TargetId)) : 0;

    public List<TeamPlay> BeginSeat(ulong actor)
    {
        if (!_plays.TryGetValue(actor, out var plays)) _plays.Add(actor, plays = new(12));
        else plays.Clear();
        return plays;
    }

    public int Rank(TeamNativePotionBranch branch, List<TeamPlay> plays)
    {
        // Count legal slot/target pairs per seat. Keep every small-batch
        // action in native order with neutral bias. Its choices still use Select.
        if (plays.Count < CombatPolicyGuidance.MinimumActions) return plays.Count;

        // All iterators at this parent share the same frozen simulator.
        // Refresh just the seat-specific projection, never a prior or a roll.
        _state ??= new float[CombatPolicyFeatures.StateWidth];
        var actor = plays[0].Actor;
        if (!ReferenceEquals(branch, _parent))
        {
            CombatPolicyFeatures.WriteState(branch.Simulator, actor, _state);
            _parent = branch;
        }
        else if (branch.Simulator.State.Players.Count > 1)
            CombatPolicyFeatures.WriteSeat(branch.Simulator, actor, _state);
        int keep = CombatPolicyGuidance.RankTeam(branch, plays, _visit, widen, forced, _state);
        PolicyRows += plays.Count;
        ActionsDeferred += plays.Count - keep;
        _priors ??= new(keep);
        for (int i = 0; i < keep; i++)
        {
            var action = plays[i].Action;
            _priors[(action.ActorId, action.Kind, action.Slot, action.TargetId)] = CombatPolicyGuidance.Bias(plays[i].Prior);
        }
        return keep;
    }

    public IReadOnlyList<PlanCardChoice>? Select(CombatPredictionSimulator simulator, ulong chooser,
        CardChoiceSpec spec, SolverDisplayNames names, TeamSearchOptions options)
    {
        var choices = CombatChoiceGuidance.SelectTeam(simulator, chooser, spec, names, options, _visit, _scores, out int offered);
        if (choices != null)
        {
            ChoiceRows += offered;
            ChoicesDeferred += Math.Max(0, offered - choices.Count);
        }
        return choices;
    }
}
