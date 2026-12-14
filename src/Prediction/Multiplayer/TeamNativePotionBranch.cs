using System.Security.Cryptography;
using System.Text;
using CombatSolver.Engine.Common;
using CombatSolver.Engine.InCombat.Simulation;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Potions;

namespace CombatSolver;

[Flags]
internal enum TeamBoundaryKind
{
    None = 0, UnsupportedSemantic = 1, ChoiceSamplingLimited = 2, InterleavingConflict = 4,
    BudgetExhausted = 8, ReplayMismatch = 16
}

// Main-thread capture; descendants contain shadow state and immutable identity handles.
internal sealed partial class TeamNativePotionBranch
{
    private readonly SolverDisplayNames _names;
    private static readonly TeamSearchOptions DefaultOptions = new();
    private TeamSearchOptions _options = DefaultOptions;
    private TeamActionCache? _cache;
    private bool _sampled, _hotParent;
    private IReadOnlySet<ulong> _ready;
    private ulong[] _extraPlayers = [];
    internal bool LastActionAdvancedPhase { get; private set; }
    internal bool AtExtraTurnStart { get; private set; }
    internal string? RoundBoundaryReason { get; private set; }
    internal int RoundNumber => Combat.RoundNumber;
    internal CombatTerminalOutcome? TerminalOutcome => Simulator.TerminalStamp?.Outcome;
    internal ulong[] EndingPlayers() => Combat.Players.Where(p => CanAct(p)).Select(p => p.NetId).ToArray();
    internal bool WasReady(ulong actor) => _ready.Contains(actor);
    internal bool SamePlayerPhase(TeamNativePotionBranch other)
        => RoundNumber == other.RoundNumber && _extraPlayers.Order().SequenceEqual(other._extraPlayers.Order()) &&
            Combat.Players.All(p => other.Combat.Players.FirstOrDefault(s => s.NetId == p.NetId) is { } peer &&
                Combat.GetPlayerTurnNumber(p) == other.Combat.GetPlayerTurnNumber(peer));

    internal IReadOnlyList<PredictedCard> Hand(ulong actor) => Combat.Players.FirstOrDefault(p => p.NetId == actor) is { } seat
        ? Simulator.State.GetPlayerCombatState(seat).Hand.Cards : [];

    internal bool CanAct(Player p) => Hp(p.Creature) > 0 &&
        !_ready.Contains(p.NetId) && (_extraPlayers.Length == 0 || _extraPlayers.Contains(p.NetId));
    private readonly Dictionary<(ulong, int), TeamPotionRule> _rootRules;
    private readonly HashSet<uint> _deaths;
    internal CombatPredictionSimulator Simulator { get; }
    private SimulatedCombatState Combat => (SimulatedCombatState)Simulator.State.CombatState;
    internal TeamBoundaryKind Limits { get; private set; }
    internal bool HasUnresolvedSuccessors => Limits != TeamBoundaryKind.None;
    internal void BeginExpansion()
    {
        Limits = TeamBoundaryKind.None;
        RoundBoundaryReason = null;
    }
    private void Reject(string? reason, TeamBoundaryKind kind = TeamBoundaryKind.UnsupportedSemantic)
    {
        Limits |= kind;
        RoundBoundaryReason ??= reason;
    }
    internal IReadOnlyList<PlanCardChoice> LastRoundChoices { get; private set; } = [];
    internal IReadOnlyList<PlanCardChoice> LastPotionChoices { get; private set; } = [];

    private TeamNativePotionBranch(CombatPredictionSimulator simulator, SolverDisplayNames names,
        IReadOnlySet<ulong> ready, Dictionary<(ulong, int), TeamPotionRule> rules, HashSet<uint> deaths)
        => (Simulator, _names, _ready, _rootRules, _deaths) = (simulator, names, ready, rules, deaths);

    internal static TeamNativePotionBranch Capture(CombatState state)
    {
        var root = CombatRootSnapshot.CaptureTeam(state);
        var rules = new Dictionary<(ulong, int), TeamPotionRule>();
        foreach (var p in state.Players)
            for (int slot = 0; slot < p.PotionSlots.Count; slot++)
                if (p.PotionSlots[slot] is { } potion && TeamPotionRules.Capture(potion) is { } rule)
                    rules.Add((p.NetId, slot), rule);
        return new(root.ForkSimulator(), SolverDisplayNames.Capture(state),
            state.Players.Where(CombatManager.Instance.IsPlayerReadyToEndTurn).Select(p => p.NetId).ToHashSet(), rules, [])
        {
            _extraPlayers = CombatManager.Instance.PlayersTakingExtraTurn.Select(p => p.NetId).ToArray()
        };
    }

    // Search descendants fork before changing game state. Metadata written by enumerators
    // (partial coverage, rejection reason and hot-parent status) stays local to each view.
    internal TeamNativePotionBranch FreshSearchView()
    {
        var view = (TeamNativePotionBranch)MemberwiseClone();
        view.BeginExpansion();
        view._sampled = view._hotParent = false;
        return view;
    }

    internal TeamNativePotionBranch ForSearch(TeamSearchOptions options, TeamActionCache? cache)
    {
        // Callers can search the same frozen root concurrently. Fork its simulator once so
        // that lazy engine caches as well as coverage and cache statistics are lane-local.
        var root = new TeamNativePotionBranch(Simulator.Fork(), _names, _ready, _rootRules, new(_deaths))
        {
            _extraPlayers = _extraPlayers, _options = options, _cache = cache, _sampled = true
        };
        cache?.RecordFork();
        return root;
    }

    private TeamNativePotionBranch Fork()
    {
        _cache?.RecordFork();
        return new(Simulator.Fork(), _names, _ready, _rootRules, new(_deaths))
        {
            _extraPlayers = _extraPlayers, _options = _options, _cache = _cache
        };
    }
    private int Hp(Creature c) => Simulator.State.GetCreature(c).CurrentHp;
    internal bool ExplicitlyUsed(TeamPotionDirective rule) => Combat.PotionUses.Any(use =>
        !use.Automatic && rule.Matches(use.OwnerId, use.Slot, use.PotionId));

    internal TeamPotionDirective[] AvailableBottles => Combat.Players.SelectMany(p =>
        Enumerable.Range(0, Combat.PotionSlotCount(p)).Where(slot =>
            Combat.GetPotionAtSlot(p, slot) is { } bottle && TeamPotionRules.IsPlayableNative(bottle))
            .Select(slot => new TeamPotionDirective(p.NetId, slot, Combat.GetPotionAtSlot(p, slot)!.Id.Entry, SolverPotionDirective.Smart))).ToArray();

    internal PotionModel? BottleAt(ulong owner, int slot) => Combat.GetPotionAtSlot(Combat.Players.Single(p => p.NetId == owner), slot);

    internal string BeltIdentity => string.Join(";", Combat.Players.OrderBy(p => p.NetId)
        .Select(p => p.NetId + ":" + string.Join(",", Enumerable.Range(0, Combat.PotionSlotCount(p))
            .Select(slot => Combat.GetPotionAtSlot(p, slot)?.Id.Entry ?? "-"))));

    internal string ExitResources => string.Join(";", Combat.Players.OrderBy(p => p.NetId)
        .Select(p => $"{p.NetId}:{Hp(p.Creature)}:{Combat.GetPlayerGold(p)}"));

    internal int EnemyHp => Combat.Enemies.Sum(Hp);
    internal int EffectiveEnemyHp => Combat.KnownEnemies.Sum(enemy =>
        Combat.EffectiveEnemyHp(enemy, Simulator.State.GetCreature(enemy)));
    internal bool SmallHand => Combat.Players.Sum(p => Simulator.State.GetPlayerCombatState(p).Hand.Cards.Count) <= 8;
    internal bool CanExhaust => !Simulator.HasRisk && !Combat.HasPendingChoice &&
        ((ICombatPredictionExecutionContinuationState)Combat).CanSealExecutionPrefix &&
        Combat.RootRunModSubscriberCount == 0 && Combat.RootCombatModSubscriberCount == 0 && !Combat.RootHasBaseLibCardModifiers;
    internal HopperTheftForecast? HopperForecast => ((SimulatedCombatState)Simulator.State.CombatState).HopperForecast;
    internal TeamNativePotionBranch ForkForProof() => Fork();
    internal int? HopperAllowance => HopperForecast != null ? _options.HopperRecoveryHpAllowance : null;
    internal bool Won => TerminalOutcome == CombatTerminalOutcome.Victory;
    internal TeamMemberOutcome[] Members() => Combat.Players.OrderBy(p => p.NetId)
        .Select(p => new TeamMemberOutcome(p.NetId, Hp(p.Creature), Combat.GetCumulativeHpLost(p.Creature),
            Combat.PotionUses.Where(u => u.OwnerId == p.NetId).Select(u => u.PotionId).ToArray(), Combat.GetDirectKillHpLost(p.Creature),
            Combat.GetRecoveredHp(p.Creature))).ToArray();

    internal IEnumerable<(TeamAction Action, TeamNativePotionBranch Branch)> Successors(
        CancellationToken token, TeamAction? expected = null, ulong? actorFilter = null)
        => ActionSuccessors(token, expected, actorFilter, null);

    internal IEnumerable<(TeamAction Action, TeamNativePotionBranch Branch)> SampleActions(
        CancellationToken token, ulong actor, Random random, ITeamSampling? sampling = null)
        => ActionSuccessors(token, null, actor, random, sampling);

    private IEnumerable<(TeamAction Action, TeamNativePotionBranch Branch)> ActionSuccessors(
        CancellationToken token, TeamAction? expected, ulong? actorFilter, Random? random, ITeamSampling? sampling = null)
    {
        using var isolation = SimulationNotificationIsolation.Enter();
        if (Simulator.IsOverOrEnding) yield break;
        var plays = actorFilter is { } actor ? sampling?.BeginSeat(actor) : null;
        foreach (Player p in Combat.Players)
        {
            token.ThrowIfCancellationRequested();
            if (!CanAct(p) || (actorFilter.HasValue && actorFilter != p.NetId) ||
                (expected != null && expected.ActorId != p.NetId)) continue;
            for (int slot = 0; slot < Combat.PotionSlotCount(p); slot++)
            {
                var potion = Combat.GetPotionAtSlot(p, slot);
                if (potion == null || !TeamPotionRules.IsPlayableNative(potion) || (expected != null && (expected.Kind != "Potion" ||
                    expected.ItemId != potion.Id.Entry || expected.Slot != slot))) continue;
                if (_options.PotionDirectives.Length != 0 && _options.PotionDirectives.Any(d =>
                    d.Directive == SolverPotionDirective.Disabled && d.Matches(p.NetId, slot, potion.Id.Entry))) continue;
                var rule = _rootRules.GetValueOrDefault((p.NetId, slot));
                if (rule?.Id != potion.Id.Entry)
                {
                    // An Entropic Brew result is already branch owned. Its target and timing are native metadata.
                    rule = potion is FoulPotion
                        ? new(potion.Id.Entry, potion.Usage, TargetType.AllEnemies, true)
                        : new(potion.Id.Entry, potion.Usage, potion.TargetType, true);
                }
                foreach (Creature? target in Targets(p, rule.Target))
                {
                    if (expected != null && expected.TargetId != target?.CombatId) continue;
                    if (!TeamPotionRules.CanUse(rule, Hp(p.Creature), p.Creature.CombatId!.Value,
                        target?.CombatId, target == null ? 0 : Hp(target), target?.Player != null,
                        target != null && Combat.Enemies.Contains(target))) continue;
                    var action = new TeamAction(p.NetId, "Potion", potion.Id.Entry, target?.CombatId, slot);
                    if (plays != null) { plays.Add(new(p, target, action)); continue; }
                    foreach (var path in ApplyWithChoices(p, target, action, expected, token, random)) yield return path;
                }
            }
            if (expected != null && expected.Kind != "Card") continue;
            var hand = Simulator.State.GetPlayerCombatState(p).Hand.Cards;
            for (int slot = 0; slot < hand.Count; slot++)
            {
                token.ThrowIfCancellationRequested();
                PredictedCard card = hand[slot];
                if (expected != null && (expected.ItemId != card.Preview.Id.Entry || expected.Slot != slot)) continue;
                if (!Combat.CanPlayCard(Simulator, card, out int energy, out int stars)) continue;
                foreach (var target in Targets(p, Simulator.GetTargetType(card)))
                {
                    if (expected != null && expected.TargetId != target?.CombatId) continue;
                    var action = new TeamAction(p.NetId, "Card", card.Preview.Id.Entry, target?.CombatId, slot);
                    if (plays != null) { plays.Add(new(p, target, action, energy, stars)); continue; }
                    foreach (var successor in ApplyWithChoices(p, target, action, expected, token, random))
                        yield return successor;
                }
            }
        }
        if (plays is not { Count: > 0 }) yield break;
        int kept = sampling!.Rank(this, plays);
        if (kept < plays.Count) Limits |= TeamBoundaryKind.ChoiceSamplingLimited;
        for (int i = 0; i < kept; i++)
        {
            var play = plays[i];
            foreach (var path in ApplyWithChoices(play.Actor, play.Target, play.Action, expected, token, random, sampling))
                yield return path;
        }
    }

    private IEnumerable<Creature?> Targets(Player actor, TargetType type)
    {
        if (type == TargetType.AnyEnemy)
        {
            foreach (var enemy in Combat.Enemies)
                if (Simulator.State.IsHittable(enemy)) yield return enemy;
        }
        else if (type is TargetType.AnyPlayer or TargetType.AnyAlly)
        {
            foreach (var member in Combat.Players)
                if (Hp(member.Creature) > 0 && (type != TargetType.AnyAlly || actor != member))
                    yield return member.Creature;
        }
        else if (type == TargetType.Self) yield return actor.Creature;
        else yield return null;
    }

    private sealed record Selection(PlanCardChoice? PotionChoice, PlanCardChoice[] Nested, Pause? Seed = null,
        int PrimaryIndex = 0);

    private IEnumerable<(TeamAction, TeamNativePotionBranch)> ApplyWithChoices(Player actor, Creature? target,
        TeamAction action, TeamAction? expected, CancellationToken token, Random? random,
        ITeamSampling? sampling = null, TeamPendingReceipt? receipt = null)
    {
        // An action owns one DFS frontier. Only a fully unwound program can replace
        // ordinary replay; unsupported frames keep the original complete action path.
        token.ThrowIfCancellationRequested();
        bool memoize = random != null && _hotParent && _cache?.Enabled == true;
        if (memoize && _cache!.TryGet(this, action, out var cached))
        {
            yield return (action, cached);
            yield break;
        }
        var frontier = new Stack<Selection>();
        frontier.Push(new(null, []));
        int emitted = 0;
        while ((random == null || emitted < _options.ChoiceWidth) && frontier.TryPop(out var selection))
        {
            token.ThrowIfCancellationRequested();
            TeamNativePotionBranch child;
            PredictionExecutionContinuation? copied = null;
            if (selection.Seed is { } seed)
            {
                var answer = seed.Potion == null ? selection.Nested[^1] : selection.PotionChoice!;
                child = seed.Fork(answer, out copied);
            }
            else
            {
                _cache?.RecordStart();
                child = Fork();
            }
            bool capture = copied == null && child.Simulator.BeginExecutionContinuationCapture();
            var cursor = child.Combat.BeginActionChoices(selection.Seed == null ? selection.Nested
                : copied == null ? Array.Empty<PlanCardChoice>() : [selection.Nested[^1]]);
            CardChoiceSpec? primarySpec = null;
            PotionChoiceFrame? prepared = null;
            int primaryIndex = selection.PrimaryIndex;
            bool completed;
            try
            {
                if (copied != null)
                {
                    completed = child.Simulator.ResumeExecutionContinuation(copied);
                    if (completed)
                        completed = (action.Kind == "Potion" || CorePowerSupport.ApplyEnemyDeathPowers(child.Simulator,
                            child.Combat, child.Combat.KnownEnemies, child._deaths)) && child.Settle(actor);
                }
                else if (selection.Seed?.Potion is { } frame)
                    completed = child.CompletePotion(actor, target, frame, selection.PotionChoice);
                else if (action.Kind == "Potion")
                    completed = child.ApplyPotion(actor, action.Slot!.Value, target, selection.PotionChoice,
                        cursor, out primaryIndex, out primarySpec, out prepared);
                else
                    completed = child.ApplyCard(actor, action.Slot!.Value, target);
            }
            finally
            {
                child.Combat.EndActionChoices();
                if (capture) child.Simulator.EndExecutionContinuationCapture();
            }

            int group = selection.Nested.Length + (selection.PotionChoice == null ? 0 : 1);
            int offset = expected == null ? 0 : selection.Nested.Sum(row => Math.Max(1, row.Cards.Count)) +
                (selection.PotionChoice == null ? 0 : Math.Max(1, selection.PotionChoice.Cards.Count));
            var wanted = expected == null ? null : expected.Choices ?? [];
            if (primarySpec != null)
            {
                ulong owner = target?.Player?.NetId ?? actor.NetId;
                var prompt = new TurnStartChoiceRequest(string.Empty, primarySpec.Effect, primarySpec.SourcePile,
                    primarySpec.MinCount, primarySpec, primarySpec.ContextId) { Chooser = owner };
                var pause = child.CaptureActionPause(action, group, prompt, prepared);
                if (receipt != null && (pause == null || group == 0 && !MatchesPanel(receipt, prompt))) continue;
                foreach (var option in ChoicesFor(primarySpec, random, wanted, offset, group, owner == actor.NetId ? null : owner,
                    sampling, child.Simulator, owner).Reverse())
                {
                    var choice = option with { Chooser = owner };
                    frontier.Push(selection with { PotionChoice = choice, Seed = pause, PrimaryIndex = primaryIndex });
                }
                continue;
            }
            if (child.Combat.PendingTurnStartChoice is { Spec: { } spec } request)
            {
                var pause = child.CaptureActionPause(action, group, request, null);
                if (receipt != null && (pause == null || group == 0 && !MatchesPanel(receipt, request))) continue;
                foreach (var option in ChoicesFor(spec, random, wanted, offset, group, request.Chooser == actor.NetId ? null : request.Chooser,
                    sampling, child.Simulator, request.Chooser ?? actor.NetId).Reverse())
                {
                    var choice = option with { SourceId = request.SourceId, ContextId = request.ContextId,
                        Timing = request.Timing, Chooser = request.Chooser };
                    frontier.Push(selection with { Nested = [..selection.Nested, choice], Seed = pause, PrimaryIndex = primaryIndex });
                }
                continue;
            }
            if (!completed)
            {
                Reject(child.RoundBoundaryReason);
                continue;
            }
            var decisions = selection.Nested.ToList();
            if (selection.PotionChoice != null) decisions.Insert(primaryIndex, selection.PotionChoice);
            string[]? selected = decisions.Count == 0 ? null : decisions.SelectMany((choice, group) => EncodeChoices(choice, group, choice.Chooser == actor.NetId ? null : choice.Chooser)).ToArray();
            child.LastPotionChoices = decisions;
            bool changedReady = child.ReadyRequestedPlayers();
            if (!changedReady || child.Simulator.TerminalStamp.HasValue || child.EndingPlayers().Length > 0)
            {
                if (expected == null || (expected.Choices ?? []).SequenceEqual(selected ?? []))
                {
                    if (memoize && decisions.Count == 0 && !changedReady)
                        _cache!.Remember(this, action, child);
                    emitted++;
                    yield return (action with { Choices = selected }, child);
                }
                continue;
            }
            int actionTokens = selected?.Length ?? 0;
            if (expected != null && !(selected ?? []).SequenceEqual((expected.Choices ?? []).Take(actionTokens))) continue;
            var endTokens = expected == null ? null : (expected.Choices ?? []).Skip(actionTokens).ToArray();
            foreach (var (roundChoices, result) in child.RoundSuccessors(token, endTokens, random, _options.ChoiceWidth - emitted, sampling))
            {
                result.LastActionAdvancedPhase = true;
                result.LastPotionChoices = decisions;
                string[]? combined = roundChoices == null ? selected : [..(selected ?? []), ..roundChoices];
                emitted++;
                yield return (action with { Choices = combined }, result);
            }
            Limits |= child.Limits;
            RoundBoundaryReason ??= child.RoundBoundaryReason;
        }
        if (frontier.Count > 0) Limits |= TeamBoundaryKind.ChoiceSamplingLimited;
    }

    private bool ApplyCard(Player actor, int slot, Creature? target)
    {
        var card = Simulator.State.GetPlayerCombatState(actor).Hand.Cards[slot];
        var plannedTarget = target?.Player == actor && Simulator.GetTargetType(card) == TargetType.Self ? null : target;
        using (Combat.BeginCardExecutionScope(_deaths))
            if (!Simulator.ManualPlay(card, plannedTarget, out _)) return false;
        return CorePowerSupport.ApplyEnemyDeathPowers(Simulator, Combat, Combat.KnownEnemies, _deaths) && Settle(actor);
    }

    private bool ApplyPotion(Player actor, int slot, Creature? target, PlanCardChoice? primary,
        TurnStartChoiceCursor cursor, out int primaryIndex, out CardChoiceSpec? primarySpec, out PotionChoiceFrame? prepared)
    {
        prepared = null;
        primaryIndex = 0;
        primarySpec = null;
        var potion = Combat.GetPotionAtSlot(actor, slot)!;
        int history = Simulator.History.Entries.Count;
        if (!PotionOnUseSupport.CanSearch(potion) || !PotionExecutionSupport.Prepare(Simulator, Combat, potion, slot, target))
        {
            Simulator.RejectExecutionContinuation();
            return false;
        }
        primaryIndex = cursor.ConsumedExplicitChoiceCount;
        if (primary == null && PotionChoiceSupport.RequiresChoice(potion))
        {
            prepared = new(potion, history, Simulator.ShuffleEventCount);
            primarySpec = PotionChoiceSupport.GetSpec(Simulator, potion, target?.Player);
            return false;
        }
        return CompletePotion(actor, target, new(potion, history, Simulator.ShuffleEventCount), primary);
    }

    private bool CompletePotion(Player actor, Creature? target, PotionChoiceFrame frame, PlanCardChoice? primary)
    {
        using (Combat.BeginCardExecutionScope(_deaths))
            if (!PotionExecutionSupport.Complete(Simulator, Combat, frame.Potion, target, primary, frame.HistoryStart, _deaths))
                return false;
        return Settle(actor);
    }

    private static string[] EncodeChoices(PlanCardChoice choice, int group, ulong? chooser)
    {
        string prefix = chooser.HasValue ? FormattableString.Invariant($"@{chooser}:") : string.Empty;
        return choice.Cards.Count == 0
            ? [prefix + FormattableString.Invariant($"skip#{group}")]
            : choice.Cards.Select(card => prefix + ChoiceToken(card, group)).ToArray();
    }

    private static string ChoiceToken(PlanCardToken card, int group)
    {
        string state = FormattableString.Invariant($"{group}:{card.OptionOccurrence}:{card.StateKey}");
        string digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(state)));
        return FormattableString.Invariant($"{card.CardId}+{card.UpgradeLevel}#{card.SourceOccurrence}:{digest}");
    }

    private bool ReadyRequestedPlayers()
    {
        if (!Combat.PlayerTurnEndRequested) return false;
        // A single-seat fork records the request only on the phase flag.
        // Consume it before forking the round transition, exactly as for a party.
        if (Combat.Players.Count == 1) _ready = new HashSet<ulong> { Combat.Players[0].NetId };
        else if (Combat.RequestedTeamTurnEnds is { Count: > 0 } requested)
            _ready = _ready.Concat(requested).ToHashSet();
        else throw new InvalidOperationException("Team end-turn request has no owner.");
        Combat.ConsumePlayerTurnEndRequest();
        return true;
    }

    private bool Settle(Player p)
    {
        if (!CombatBeamSolver.SettleReplayActionBoundary(Simulator, Combat)) return false;
        if (Combat.HasRevivedRootPlayer(Simulator))
        {
            RoundBoundaryReason = "初始倒地队员已复活，需要重新捕获该席的能力、遗物及其监听器";
            return false;
        }
        Simulator.CheckWinCondition(Combat.GetPlayerTurnNumber(p));
        RoundBoundaryReason = TeamRoundTransition.ValidateSettledBoundary(Simulator);
        return RoundBoundaryReason == null;
    }

    internal TeamNativePotionBranch? EndRound() => EndRoundSuccessors(default, []).FirstOrDefault().Branch;

    internal IEnumerable<(string[]? Choices, TeamNativePotionBranch Branch)> EndRoundSuccessors(
        CancellationToken token, IReadOnlyList<string>? expectedChoices = null)
        => RoundSuccessors(token, expectedChoices, null);

    internal IEnumerable<(string[]? Choices, TeamNativePotionBranch Branch)> SampleEndRound(
        CancellationToken token, Random random, ITeamSampling? sampling = null)
    {
        // Candidates() requests the phase edges once for every physical parent expansion.
        // Most parents are expanded only once. Avoid filling the cache with cold siblings.
        _hotParent = _sampled;
        _sampled = true;
        return RoundSuccessors(token, null, random, _options.ChoiceWidth, sampling);
    }

    internal delegate void PendingObserver(CombatPredictionSimulator sim, Player player,
        TurnStartChoiceRequest request, IReadOnlyList<PlanCardChoice> choices);

    private IEnumerable<(string[]? Choices, TeamNativePotionBranch Branch)> RoundSuccessors(
        CancellationToken token, IReadOnlyList<string>? expectedChoices, Random? random, int remaining = int.MaxValue,
        ITeamSampling? sampling = null, Pause? opening = null, ulong? firstSeat = null,
        PendingObserver? observe = null)
    {
        using var isolation = SimulationNotificationIsolation.Enter();
        if (random == null) RoundBoundaryReason = null;
        if (Simulator.TerminalStamp.HasValue)
        {
            if (TeamRoundTransition.ValidateSettledBoundary(Simulator) is { } gap) Reject(gap);
            else if (expectedChoices is not { Count: > 0 }) yield return (null, this);
            yield break;
        }
        var pending = new Stack<(PlanCardChoice[] Choices, string[] Tokens, Pause? Seed)>();
        if (opening == null) pending.Push(([], [], null));
        else
        {
            var request = opening.Responses.Single(r => r.Request.Chooser == firstSeat).Request;
            var options = ChoicesFor(request.Spec!, null, expectedChoices, 0, 0, firstSeat,
                null, Simulator, firstSeat!.Value);
            if (expectedChoices == null)
                observe?.Invoke(Simulator, Combat.Players.Single(s => s.NetId == firstSeat), request, options);
            foreach (var option in options.Reverse())
            {
                var answer = option with { SourceId = request.SourceId, ContextId = request.ContextId,
                    Timing = request.Timing, Chooser = firstSeat };
                pending.Push(([answer], EncodeChoices(answer, 0, firstSeat), opening));
            }
        }
        while (pending.TryPop(out var path))
        {
            token.ThrowIfCancellationRequested();
            TeamNativePotionBranch child;
            TeamRoundTransition.Progress? progress = path.Seed?.Round;
            bool resumed = true;
            int consumed = 0;
            if (path.Seed is { } seed)
            {
                var answer = path.Choices[seed.Prefix];
                child = seed.Fork(answer, out var copied);
                // A later solo opening prompt can lack its own continuation. Replay
                // its suffix on the original side of the shared start-of-turn barrier.
                bool soloOpening = seed.Round?.FirstStarting != null && child.Combat.Players.Count == 1;
                var cursor = soloOpening && path.Choices.Length > seed.Prefix + 1
                    ? child.Combat.BeginActionChoices(new TurnStartChoiceCursor(path.Choices[seed.Prefix..]) { ValidateSelections = true })
                    : child.Combat.BeginActionChoices([answer]);
                try { resumed = child.Simulator.ResumeExecutionContinuation(copied!); }
                finally { child.Combat.EndActionChoices(); }
                if (soloOpening && !resumed) cursor.AssertConsumed();
                consumed = soloOpening ? path.Choices.Length : seed.Prefix + 1;
            }
            else
            {
                _cache?.RecordStart();
                child = Fork();
                child._ready = System.Collections.Frozen.FrozenSet<ulong>.Empty;
            }
            // A resumed opening can auto-play a turn-ending card after its last
            // reply. Record the new seat locks before Advance starts a fresh
            // continuation capture. No ready flags carry over from the old turn.
            if (resumed && progress?.FirstStarting != null) child.ReadyRequestedPlayers();
            ulong[] nextExtra = [];
            string? reason = resumed
                ? TeamRoundTransition.Advance(child.Simulator, child.Combat, child._deaths, child._extraPlayers,
                    consumed == 0 ? path.Choices : path.Choices[consumed..], progress, out nextExtra, out progress)
                : child.Combat.PendingTurnStartChoice?.TeamSetupConflict ?? "多人回合恢复未完成";
            if (reason != null)
            {
                var request = child.Combat.PendingTurnStartChoice;
                // Enemy-triggered single-player prompts bypass the seat queue
                // and may omit their sole chooser. Never infer a multiplayer seat.
                if (request is { Timing: PlanChoiceTiming.EnemyTurn, Chooser: null, Spec: not null, TeamSetupConflict: null }
                    && child.Combat.Players.Count == 1)
                    request = request with { Chooser = child.Combat.Players[0].NetId };
                if (request?.Chooser == null || request.Spec == null || request.TeamSetupConflict != null)
                {
                    Reject(reason, request?.TeamSetupConflict != null
                        ? TeamBoundaryKind.InterleavingConflict : TeamBoundaryKind.UnsupportedSemantic);
                    continue;
                }
                Pause? next;
                TeamPendingResponse[] responses;
                if (progress != null && child.CaptureRoundPause(progress, path.Choices.Length) is { } captured)
                {
                    next = captured;
                    responses = captured.Responses.ToArray();
                    if (random != null) random.Shuffle(responses);
                }
                else if (TeamTurnStartResponses.CanReplaySolo(child.Combat, request)
                    && (path.Seed != null || child.Combat.LastActionChoicesConsumed == path.Choices.Length))
                {
                    // Keep the last valid opening pause when a resumed seat
                    // asks again. End-of-turn and enemy replies own other phases.
                    next = !resumed && progress?.FirstStarting != null
                        && request.Timing == PlanChoiceTiming.PlayerTurnStart ? path.Seed : null;
                    responses = [new(request, TeamResumePoint.SoloReplay, null)];
                }
                else if (request.Timing == PlanChoiceTiming.EnemyTurn)
                {
                    // Enemy choices have no seat-parallel barrier. Replay only the suffix
                    // from the latest completed AutoPostPlay response when available.
                    next = path.Seed;
                    responses = [new(request, TeamResumePoint.Enemy, null)];
                }
                else
                {
                    Reject($"{reason} · {request.Timing}/{request.SourceId}/{request.Effect} 席位 {request.Chooser} 缺少可恢复执行帧");
                    continue;
                }
                foreach (var response in responses.Reverse())
                {
                    var prompt = response.Request;
                    ulong owner = prompt.Chooser!.Value;
                    int group = path.Choices.Length;
                    foreach (var option in ChoicesFor(prompt.Spec!, random, expectedChoices, path.Tokens.Length, group, owner,
                        sampling, child.Simulator, owner).Reverse())
                    {
                        var choice = option with { SourceId = prompt.SourceId, ContextId = prompt.ContextId,
                            Timing = prompt.Timing, Chooser = owner };
                        var tokens = EncodeChoices(choice, group, owner);
                        pending.Push(([..path.Choices, choice], [..path.Tokens, ..tokens], next));
                    }
                }
                continue;
            }
            if (child.Combat.HasRevivedRootPlayer(child.Simulator))
            {
                Reject("初始倒地队员已复活，需要重新捕获该席的能力、遗物及其监听器");
                continue;
            }
            if (expectedChoices != null && !expectedChoices.SequenceEqual(path.Tokens)) continue;
            child.LastRoundChoices = path.Choices;
            child._extraPlayers = nextExtra;
            child.AtExtraTurnStart = nextExtra.Length != 0;
            child.ReadyRequestedPlayers();
            if (child._ready.Count != 0 && !child.TerminalOutcome.HasValue && child.EndingPlayers().Length == 0)
            {
                Reject("所有队员在开场自动结束回合");
                continue;
            }
            bool last = random != null && --remaining == 0;
            if (last && pending.Count != 0) Limits |= TeamBoundaryKind.ChoiceSamplingLimited;
            yield return (path.Tokens.Length == 0 ? null : path.Tokens, child);
            if (last) yield break;
        }
    }
}
