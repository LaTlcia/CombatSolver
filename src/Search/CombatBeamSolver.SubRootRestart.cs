using System.Diagnostics;

namespace CombatSolver;

internal sealed partial class CombatBeamSolver
{
    // This is an additional proposal generator. Its private ILS tree cannot
    // close a proof or publish an incumbent on behalf of the original root.
    private sealed class SubRootRestart(CombatBeamSolver solver, SearchNode entry, IlsOptions options,
        Stopwatch clock, IlsOpeningPool pool, SearchPolicySnapshot source)
    {
        private int _round, _nextCheck, _wins, _lastImprovement;
        private long _elapsed, _work;
        private SearchNode? _best;
        private OpeningFamily? _lastFamily;
        internal int Count => _round;
        internal string Summary => $"subroots={_round} subroot_wins={_wins} subroot_last={_lastFamily} " +
            $"subroot_work={_work} subroot_ms={_elapsed}";

        internal void Probe(int attempts, int restarts, Func<bool> stop, Action<SearchNode> observe)
        {
            int transitions = solver._run.TransitionCount;
            if (transitions < _nextCheck || attempts < 2 || _round >= 6 || _round + restarts + 1 >= source.IlsSeedCount)
                return;
            if (!ReferenceEquals(_best, solver._lossFirstBest))
            {
                _best = solver._lossFirstBest;
                _lastImprovement = transitions;
            }
            var lane = source.LocalLane;
            if (!pool.PrivateSetup && lane != null && lane.Index == pool.Producer && lane.LaneCount > 2 && restarts == 0) return;
            bool worker = options.TacticalPreference.HasValue;
            int budget = solver._profile.SoftTimeBudgetMilliseconds;
            bool urgent = pool.Pressure && lane?.Index == 1 && _round == 0;
            int quiet = _best != null ? 24_576 : urgent ? 1024 : worker ? 8192 : 12_288;
            if (transitions - _lastImprovement < quiet || stop()) return;
            _nextCheck = transitions + 1024;
            // Ordinary wins get their own damage-turn repair. A second solver
            // is for stalled rescue or a demonstrated phase/pressure window.
            if (_best != null && !pool.Pressure) return;
            if (_best != null && !IlsJointTrack.ExpensiveWin(entry, _best, solver.VictoryValue(_best))) return;
            int remaining = budget - (int)clock.ElapsedMilliseconds;
            // Once a win exists, keep the bulk of this lane for preserving
            // health and removing optional potions from its verified route.
            int allowance = budget / (_best == null ? 2 : 6) - (int)_elapsed;
            if (remaining < 250 || allowance <= 0) return;

            // Different roles start on different turn/family combinations,
            // then rotate to a new objective when the next slice stays quiet.
            int cycle = _round + (lane?.Index ?? 1) - 1;
            var target = (OpeningFamily)(cycle % 4);
            var receipt = worker && _round == 0 && options.TacticalSeed != null
                ? options.TacticalSeed : pool.TakeRestart(cycle, target);
            if (receipt == null) return;
            _lastFamily = receipt.Family;
            int seed = SearchSeedSequence.Advance(options.Seed, source.IlsSeedCount - ++_round);
            int ms = Math.Min(remaining / 2, Math.Min(2200, allowance));
            var role = _round == 1 ? IlsRole.Primary : target switch
            {
                OpeningFamily.Guard => IlsRole.Rescue,
                OpeningFamily.Cycle => IlsRole.Conserve,
                _ => IlsRole.Explore
            };
            long started = clock.ElapsedMilliseconds;
            try
            {
                var result = solver.SolveReceipt(receipt, options, role, seed, ms);
                if (stop() || !result.CompleteVictoryCost.HasValue) return;
                if (solver.ImportRestartVictory(entry, result, stop, observe)) _wins++;
            }
            finally
            {
                _elapsed += clock.ElapsedMilliseconds - started;
                _work += solver._run.TransitionCount - transitions;
                _lastImprovement = solver._run.TransitionCount;
            }
        }
    }

    private SolverResult SolveReceipt(IlsOpeningPool.Seed receipt, IlsOptions options, IlsRole role, int seed, int ms)
    {
        int reserved = _run.Expanded;
        int capacity = _profile.MaxExpandedNodes - reserved;
        var profile = _profile with { MaxExpandedNodes = capacity, SoftTimeBudgetMilliseconds = ms };
        CombatBeamSolver? nested = null;
        int RemainingLimit()
        {
            int limit = policy.PrimaryIlsNodeLimit?.Invoke() ?? _profile.MaxExpandedNodes;
            if (limit == 0) return 0;
            if (policy.LocalLane is { } lane)
                limit = Math.Min(limit, lane.LimitFor(reserved + nested!._run.Expanded,
                    _run.TransitionCount + nested._run.TransitionCount));
            return Math.Max(0, limit - reserved);
        }

        var childPolicy = policy with
        {
            Profile = profile, BudgetOverrideMilliseconds = ms, MaxDegreeOfParallelism = 1,
            LocalLane = null, PrimaryIlsNodeLimit = RemainingLimit,
            // The parent owns the timing, allocations and cancellation ledger.
            RequestWorkTotals = null, ReplayWork = _simulatedActionWork,
            Interaction = null, PrimaryIncumbents = null, VictoryExits = null, PortfolioTelemetry = null,
            IlsSeeds = null, IlsSeedCount = 1,
            Ils = options with
            {
                Seed = seed, Role = role, RestartPrefix = receipt, RestartAfterDeath = false,
                TacticalSeed = null, OpeningObserver = null, TacticalPreference = null,
                ActionBudget = (int)Math.Min(int.MaxValue, _simulatedActionWork!.Total + 30_000)
            }
        };
        // Synchronous child on this lane: Replay still forks a fresh simulator
        // from the immutable lane root. A second admission fork buys no isolation.
        nested = new(root, displayNames, battleDamage, childPolicy, cancellationToken,
            searchProfile: profile, fixedPrefixActions: receipt.Actions, resetFixedPrefixSchedulingBaseline: true) { RequiredSetup = _focusedSetup };
        try { return nested.Solve(); }
        finally
        {
            _run.Expanded += nested._run.Expanded;
            _run.TransitionCount += nested._run.TransitionCount;
            _run.ChoiceBranchesEvaluated += nested._run.ChoiceBranchesEvaluated;
        }
    }

    private void CheckRestartPrefix(SearchNode[] starts, IlsOpeningPool.Seed expected)
    {
        if (starts is not [var end] || end.IsTerminal || end.HasPredictionRisk ||
            end.Turn != expected.Actions[^1].Turn + 1 || end.StateKey != expected.State ||
            end.PotionCount != expected.Potions || end.PotionStrategicCost != expected.Price ||
            end.Snapshot.CumulativePlayerHpLost != expected.HpLost ||
            CaptureDiagnosticContinuation(end.Snapshot) != expected.Stamp)
            throw new InvalidOperationException("Independent restart did not reproduce the tactical boundary.");
    }

    private bool ImportRestartVictory(SearchNode start, SolverResult result, Func<bool> stop, Action<SearchNode> observe)
    {
        var node = RefreshReleasedFallback(start);
        try
        {
            foreach (var action in result.BestNode.Actions)
            {
                if (stop()) return false;
                var next = ReplayOmissionStep(node, action)
                    ?? throw new InvalidOperationException("Independent restart lost a legal action.");
                node.Snapshot.ReleaseSimulator();
                node = next;
            }
            if (!EligibleLossWin(node) || node.StateKey != result.TerminalKey ||
                VictoryValue(node) != result.VictoryValue)
                throw new InvalidOperationException("Independent restart changed terminal state or resources.");
            observe(node);
            return true;
        }
        finally { node.Snapshot.ReleaseSimulator(); }
    }
}
