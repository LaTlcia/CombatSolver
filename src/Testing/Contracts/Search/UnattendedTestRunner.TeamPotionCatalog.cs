using CombatSolver.Engine.Common;
using MegaCrit.Sts2.Core.Combat.History.Entries;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Potions;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Potions;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.ValueProps;
using CombatSolver.Engine.InCombat.Simulation;

namespace CombatSolver;

internal sealed partial class UnattendedTestRunner
{
    private void AssertTeamPotionCatalog(CombatState state)
    {
        var owner = state.Players[0];
        var ally = state.Players[1].Creature;
        var enemy = state.Enemies.Single();
        var rows = new Dictionary<TargetType, int>();
        var ids = new Dictionary<TargetType, List<string>>();
        int usable = 0, automatic = 0, excluded = 0, checks = 0;
        foreach (var model in ModelDb.AllPotions.Where(p => p.GetType().Assembly == typeof(PotionModel).Assembly))
        {
            var potion = InjectPotionForTest(owner, model.Id.Entry);
            try
            {
                var rule = TeamPotionRules.Capture(potion);
                if (potion.IsMock || potion.Id.Entry == "DEPRECATED_POTION")
                {
                    if (rule != null) throw new InvalidOperationException($"Non-playable item included: {model.Id}.");
                    excluded++;
                    continue;
                }
                if (rule == null) throw new InvalidOperationException($"Missing native item: {model.Id}.");
                if (rule.Usage == PotionUsage.Automatic) automatic++; else usable++;
                rows[rule.Target] = rows.GetValueOrDefault(rule.Target) + 1;
                if (!ids.TryGetValue(rule.Target, out var group)) ids.Add(rule.Target, group = []);
                group.Add(model.Id.Entry);
                foreach (Creature? target in new Creature?[] { owner.Creature, ally, enemy, null })
                {
                    bool native = potion.Usage != PotionUsage.Automatic && potion.PassesCustomUsabilityCheck
                        && potion.IsValidTarget(target);
                    bool Allows(int ownerHp, int targetHp) => TeamPotionRules.CanUse(rule, ownerHp,
                        owner.Creature.CombatId!.Value, target?.CombatId, targetHp, target?.IsPlayer == true, target == enemy);
                    if (native != Allows(owner.Creature.CurrentHp, target?.CurrentHp ?? 0) || Allows(0, target?.CurrentHp ?? 0))
                        throw new InvalidOperationException($"Invalid owner/target eligibility for {model.Id}, {target?.CombatId}.");
                    checks += 2;
                    if (target == null) continue;
                    int hp = target.CurrentHp;
                    try
                    {
                        target.SetCurrentHpInternal(0);
                        if (potion.IsValidTarget(target) || Allows(owner.Creature.CurrentHp, target.CurrentHp))
                            throw new InvalidOperationException($"Dead creature accepted for {model.Id}, {target.CombatId}.");
                        checks++;
                    }
                    finally { target.SetCurrentHpInternal(hp); }
                }
            }
            finally { potion.Discard(); }
        }
        if (usable != 66 || automatic != 1 || excluded != 2 || rows.GetValueOrDefault(TargetType.AnyPlayer) != 54
            || rows.GetValueOrDefault(TargetType.AnyEnemy) != 8 || rows.GetValueOrDefault(TargetType.AllEnemies) != 4)
            throw new InvalidOperationException("Native potion registry changed; inspect the new models and target groups.");
        foreach (var (type, group) in ids) _completedChecks.Add($"TeamPotionIds:{type}:{string.Join(',', group)}");
        _completedChecks.Add($"TeamPotionCatalog:nativeManual={usable}:automatic={automatic}:excluded={excluded}:ownerAndTargetChecks={checks}");
    }

    private async Task AssertTeamPotionEffectsAsync(ScenarioContext scenario, string cases)
    {
        var state = scenario.CombatState;
        string Baseline(CombatState combat)
            => string.Join("|", combat.Players.Select(p => Serialize(CaptureActual(combat, p, combat.Enemies.Single(), false))));
        string fresh = Baseline(state);
        var failures = new List<string>();
        string[] models = cases.Split('~');
        for (int index = 0; index < models.Length; index++)
        {
            string id = models[index];
            if (index > 0)
            {
                await _host.ReturnToMainMenu();
                if (RunManager.Instance.IsInProgress) throw new InvalidOperationException("Previous team run still active.");
                var previous = state;
                scenario = await _scenarioBuilder.BuildTeamAdviceAsync(scenario.Character, scenario.Encounter);
                state = scenario.CombatState;
                if (ReferenceEquals(previous, state) || ReferenceEquals(previous.RunState, state.RunState) || fresh != Baseline(state))
                    throw new InvalidOperationException($"New test run did not reproduce team baseline before {id}.");
            }
            if (models.Length == 1)
            {
                await AssertTeamPotionEffectAsync(state, id);
                return;
            }
            try { await AssertTeamPotionEffectAsync(state, id); _completedChecks.Add($"TeamCasePassed:{id}"); }
            catch (Exception failure)
            {
                failures.Add(id);
                _completedChecks.Add($"TeamCaseFailed:{id}:{failure}");
            }
        }
        if (failures.Count > 0) throw new InvalidOperationException($"Potion differential failed: {string.Join(',', failures)}.");
    }

    private async Task AssertTeamPotionEffectAsync(CombatState state, string scenario)
    {
        var saves = MegaCrit.Sts2.Core.Saves.SaveManager.Instance;
        if (!saves.SeenFtue("shuffle_ftue")) saves.MarkFtueAsComplete("shuffle_ftue");
        bool self = scenario.EndsWith("-SELF", StringComparison.Ordinal);
        bool nested = scenario.StartsWith("NESTED_", StringComparison.Ordinal);
        bool skip = scenario.StartsWith("SKIP_", StringComparison.Ordinal);
        string id = self ? scenario[..^5] : scenario;
        if (nested) id = id["NESTED_".Length..];
        if (skip) id = id["SKIP_".Length..];
        var owner = state.Players[0];
        var ally = state.Players[1];
        var enemy = state.Enemies.Single();
        owner.Creature.SetCurrentHpInternal(owner.Creature.MaxHp - 12);
        ally.Creature.SetCurrentHpInternal(ally.Creature.MaxHp - 17);
        var potion = InjectPotionForTest(owner, id);
        var target = potion.TargetType switch
        {
            TargetType.AnyPlayer => self ? owner.Creature : ally.Creature,
            TargetType.Self => owner.Creature,
            TargetType.AnyEnemy => enemy,
            TargetType.AllEnemies => null,
            _ => throw new InvalidOperationException($"Unsupported native combat target: {potion.TargetType}.")
        };
        if (target?.Player is {} recipient)
        {
            // Ensure draw/discard/exhaust selectors and autoplay operate on actual cards.
            await InjectCardAsync(state, recipient, new() { CardId = nested ? "HEADBUTT" : "DEFEND_IRONCLAD", Pile = "Draw", Count = 3 });
            await InjectCardAsync(state, recipient, new() { CardId = "STRIKE_IRONCLAD", Pile = "Discard" });
            await InjectCardAsync(state, recipient, new() { CardId = "BASH", Pile = "Exhaust" });
            if (nested) await InjectCardAsync(state, recipient, new() { CardId = "DEFEND_IRONCLAD", Pile = "Discard" });
            if (id == "ESSENCE_OF_DARKNESS")
                await OrbCmd.AddSlots(recipient, 2);
        }
        bool checkCreator = potion is AttackPotion or ColorlessPotion or PowerPotion or SkillPotion
            or CosmicConcoction or OrobicAcid or PotOfGhouls;
        List<CardModel> damageWitnesses = [];
        if (checkCreator)
            foreach (var player in state.Players)
                damageWitnesses.Add((await InjectCardAsync(state, player,
                    new() { CardId = "SUPERMASSIVE", Pile = "Exhaust" })).Single());
        var before = state.Players.Select(p => CaptureActual(state, p, enemy, includeSoloContinuation: false)).ToArray();
        var replayRoot = skip ? TeamDecisionRoot.Capture(state) : null;
        var root = replayRoot?.NativeRoot ?? TeamNativePotionBranch.Capture(state);
        int slot = owner.GetPotionSlotIndex(potion);
        IReadOnlyList<PlanCardChoice> actualChoices = [];
        MoveStateSnapshot[] predicted;
        var generatedStart = CombatManager.Instance.History.Entries.Count();
        var predictedGenerated = Array.Empty<(ulong? Creator, ulong Owner, string Card)>();
        decimal[] predictedDamage = [];
        using (SimulationNotificationIsolation.Enter())
        {
            var branch = root;
            if (potion.Usage == PotionUsage.Automatic)
            {
                branch.Simulator.Damage(owner.Creature, owner.Creature.CurrentHp + 10,
                    ValueProp.Unblockable | ValueProp.Unpowered, enemy);
            }
            else
            {
                // Inspect real production candidates; a receipt alone does not show that a potion is searchable.
                var step = branch.Successors(CancellationToken.None).First(pair => pair.Action.Kind == "Potion"
                    && pair.Action.ActorId == owner.NetId && pair.Action.Slot == slot && pair.Action.TargetId == target?.CombatId
                    && (!PotionChoiceSupport.RequiresChoice(potion) || (skip
                        ? pair.Action.Choices is [var skipToken] && skipToken == (target?.Player == ally ? $"@{ally.NetId}:skip#0" : "skip#0")
                        : pair.Branch.LastPotionChoices.Any(c => c.Cards.Count > 0))));
                branch = step.Branch;
                actualChoices = branch.LastPotionChoices;
                if (skip)
                {
                    TeamAction[] line = [step.Action, ..branch.EndingPlayers().Select(pid => new TeamAction(pid, "End", "", null))];
                    if (actualChoices.Count != 1 || actualChoices[0].Cards.Count != 0 ||
                        !TeamPotionSearch.TryReplay(replayRoot!, line, out var outcomes) ||
                        !outcomes.Single(m => m.PlayerId == owner.NetId).PotionsUsed.SequenceEqual([id]))
                        throw new InvalidOperationException("Optional empty choice was not retained during full team replay.");
                    _completedChecks.Add("TeamPotionSkip:export=skip#0:fullTeamReplay");
                }
                if (nested && !actualChoices.Any(c => c.Cards.Count > 0))
                    throw new InvalidOperationException("Autoplay did not offer a nested discard-pile choice.");
            }
            if (checkCreator)
            {
                predictedGenerated = branch.Simulator.History.OfType<CombatPredictionCardGeneratedEntry>()
                    .Select(e => (e.Creator?.NetId, e.Card.Owner.NetId, e.Card.Id)).ToArray();
                predictedDamage = state.Players.Select(p => CalculateSupermassive(branch.Simulator,
                    PredictedCard.Create(ModelDb.Card<Supermassive>(), p))).ToArray();
            }
            predicted = state.Players.Select(p => CaptureSimulated(branch.Simulator,
                (SimulatedCombatState)branch.Simulator.State.CombatState, p, enemy, includeSoloContinuation: false)).ToArray();
        }
        for (int i = 0; i < state.Players.Count; i++)
            AssertSnapshotEqual(before[i], CaptureActual(state, state.Players[i], enemy, false), "TeamPotionRootIsolation", id);
        if (potion.Usage == PotionUsage.Automatic)
            await CreatureCmd.Damage(new BlockingPlayerChoiceContext(), owner.Creature, owner.Creature.CurrentHp + 10,
                ValueProp.Unblockable | ValueProp.Unpowered, enemy, null, null);
        else
        {
            var manager = RunManager.Instance;
            var ownSelector = new PlannedCardSelector(actualChoices.Where(c => (c.Chooser ?? owner.NetId) == owner.NetId).ToArray());
            var allySelector = new PlannedCardSelector(actualChoices.Where(c => c.Chooser == ally.NetId).ToArray());
            using var ownSelections = manager.CardSelectorStack.PushSelector(owner, ownSelector);
            using var allySelections = manager.CardSelectorStack.PushSelector(ally, allySelector);
            potion.EnqueueManualUse(target);
            while (owner.GetPotionAtSlotIndex(slot) == potion) { EnsureWithinDeadline(); await NextFrameAsync(); }
            await manager.ActionExecutor.FinishedExecutingActions();
        }
        if (owner.GetPotionAtSlotIndex(slot) == potion) throw new InvalidOperationException($"Original potion still in slot: {id}.");
        for (int i = 0; i < state.Players.Count; i++)
            AssertSnapshotEqual(predicted[i], CaptureActual(state, state.Players[i], enemy, false), $"TeamPotionSeat{i}", id);
        if (checkCreator)
        {
            var events = CombatManager.Instance.History.Entries.Skip(generatedStart).OfType<CardGeneratedEntry>()
                .Select(e => (e.Creator?.NetId, e.Card.Owner.NetId, e.Card.Id.Entry)).ToArray();
            var damage = damageWitnesses.Select(card => card.DynamicVars.CalculatedDamage.Calculate(enemy)).ToArray();
            if (!events.SequenceEqual(predictedGenerated) || !damage.SequenceEqual(predictedDamage))
                throw new InvalidOperationException($"Generated history or Supermassive mismatch for {id}: " +
                    $"native=[{string.Join(", ", events)}], damage={string.Join("/", damage)}; " +
                    $"forecast=[{string.Join(", ", predictedGenerated)}], damage={string.Join("/", predictedDamage)}.");
            _completedChecks.Add($"TeamPotionCreator:{id}:events={string.Join(", ", events)}:supermassive={string.Join("/", damage)}");
        }
        if (!skip && id is ("ASHWATER" or "GAMBLERS_BREW") && target?.Player is {} cardOwner
            && before[state.Players.ToList().IndexOf(cardOwner)].PlayerOrderedPiles == NormalizeActualOrderedPiles(cardOwner))
            throw new InvalidOperationException($"Selected {id} did not change the target player's piles.");
        if (skip && before[1].PlayerOrderedPiles != NormalizeActualOrderedPiles(ally))
            throw new InvalidOperationException("An explicit skipped choice changed the native target piles.");
        string chosen = string.Join(",", actualChoices.SelectMany(c => c.Cards).Select(c => c.CardId));
        _completedChecks.Add($"TeamPotionEffect:{id}:choices={chosen}:target={target?.CombatId}:slot={slot}:bothSeats:piles:powers:resources:rng");
    }
}
