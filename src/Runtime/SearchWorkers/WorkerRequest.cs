using System.Text;
using System.Text.Json;
using MegaCrit.Sts2.Core.Combat;

namespace CombatSolver;

internal enum WorkerTactic { Independent, EngineCycle, TempoRescue }

// Captured at the native decision surface, before the game is allowed to move.
internal sealed record WorkerRequest(Guid RequestId, int Generation, RecordedCombatOrigin Origin,
    RecordedCombatEvent[] Events, string EncounterId, string RootState, string[] PlayableActions,
    bool IncludeTurnSetup, byte[] Settings, BattleDamageSnapshot Damage, SolverTheftPolicy? TheftPolicy,
    int Seed, int Nodes, int TimeMs, Guid GameModuleId, Guid SolverModuleId)
{
    private static int _generation;
    internal static int LatestGeneration => Volatile.Read(ref _generation);
    // Stopwatch ticks use the same monotonic clock in the game and its local children.
    public long DeadlineTimestamp { get; init; }
    public int IlsSeedCount { get; init; } = int.MaxValue;
    // The legacy potion mode is session-only and is omitted from the settings file.
    public SolverPotionPolicy PotionPolicy { get; init; } = SolverPotionPolicy.Smart;
    public WorkerTactic Tactic { get; init; }
    public IlsOpeningPool.Seed? TacticalSeed { get; init; }
    internal bool WarmOnly { get; init; }
    internal int AvoidProcessId { get; init; }
    internal int PrefixTurn => TacticalSeed is { } start ? start.Actions[^1].Turn + 1 : 0;
    internal string PrefixReceipt => TacticalSeed is { } start
        ? $"PREFIX {RequestId} {PrefixTurn} {start.State.First:X16}{start.State.Second:X16}"
        : throw new InvalidDataException("No tactical prefix in this request.");

    // One already-frozen witness per process. An outsize optional witness
    // leaves that worker its own independent search from the verified root.
    internal static bool CanTransfer(IlsOpeningPool.Seed seed) =>
        !seed.Actions.IsDefault && seed.Actions.Length is > 0 and <= 96 &&
        seed.Stamp?.StateText is { Length: > 0 and <= 262144 } &&
        seed.Actions[^1].Turn is >= 1 and <= 3;

    internal IlsOptions ResolveIls()
    {
        var options = CombatSearchCoordinator.AdaptiveIls with { Seed = Seed };
        options = Tactic switch
        {
            WorkerTactic.Independent => options,
            WorkerTactic.EngineCycle => options with { Role = IlsRole.Conserve, TacticalPreference = OpeningFamily.Cycle },
            WorkerTactic.TempoRescue => options with { Role = IlsRole.Rescue, TacticalPreference = OpeningFamily.Tempo,
                Features = options.Features & ~IlsFeatures.Widen },
            _ => throw new InvalidDataException("Unknown worker tactic.")
        };
        if (TacticalSeed is not { } seed) return options;
        if (Tactic == WorkerTactic.Independent || IncludeTurnSetup || !CanTransfer(seed) ||
            !Enum.IsDefined(seed.Family) || seed.HpLost < 0 || seed.Potions < 0)
            throw new InvalidDataException("Invalid tactical witness.");
        int turn = 1;
        foreach (var action in seed.Actions)
        {
            if (action.Turn != turn || !Enum.IsDefined(action.Kind) ||
                action.NestedChoicesBeforePrimary < 0 || action.NestedChoicesBeforePrimary > (action.NestedChoices?.Count ?? 0))
                throw new InvalidDataException("Discontinuous tactical prefix.");
            if (action.Kind == PlanActionKind.EndTurn || action.EndsPlayerTurn) turn++;
        }
        if (PrefixTurn != turn) throw new InvalidDataException("Tactical prefix does not end at a turn boundary.");
        // The JSON decoder creates mutable lists for choice interfaces. Freeze
        // those again before running the ordinary local prefix verifier.
        return options with { TacticalSeed = seed with { Actions = IlsOpeningPool.Freeze(seed.Actions) } };
    }

    internal static string[] CapturePlayable(CombatState combat)
    {
        var targets = combat.Creatures.ToArray();
        return combat.Players.Single().PlayerCombatState!.Hand.Cards.Select(card =>
        {
            var text = new StringBuilder(CardChoiceSupport.ChoiceCardKey(card));
            text.Append("|none=").Append(card.CanPlayTargeting(null));
            foreach (var target in targets)
                text.Append('|').Append(target.CombatId).Append('=').Append(card.CanPlayTargeting(target));
            return text.ToString();
        }).ToArray();
    }

    internal static async Task<WorkerRequest?> CaptureAsync(CombatState combat, CombatRootSnapshot root,
        SearchPolicySnapshot policy, BattleDamageSnapshot damage, int childCount)
    {
        int budgetMs = policy.BudgetOverrideMilliseconds ?? policy.Profile.SoftTimeBudgetMilliseconds;
        if (Entry.IsPreCombatWorker
            || policy.VerifyIncrementalSearch
            || policy.MeasurePhasePerformance || combat.Players.Count != 1 || combat.Encounter == null
            || CombatReplayRecording.Pending is not { IncompleteReason: null } recording)
            return null;
        try
        {
            string encounter = combat.Encounter.Id.Entry;
            string[] playable = CapturePlayable(combat);
            byte[] settings = SolverSettings.CaptureSerializedSettings();
            int generation = Interlocked.Increment(ref _generation);
            RecordedCombatArchive archive = await recording.CaptureAsync().ConfigureAwait(false);
            if (archive.IncompleteReason != null) return null;
            return await Task.Run(() => Decode(archive)).ConfigureAwait(false);

            WorkerRequest? Decode(RecordedCombatArchive frozen)
            {
                if (!WorkerProcess.Available) return null;
                using var lines = new StringReader(Encoding.UTF8.GetString(frozen.Events.JsonLines));
                List<RecordedCombatEvent> events = [];
                while (lines.ReadLine() is { } line)
                    events.Add(JsonSerializer.Deserialize<RecordedCombatEvent>(line)
                        ?? throw new JsonException("Missing combat event."));
                if (events.Count != frozen.Events.EventCount) return null;
                return new WorkerRequest(Guid.NewGuid(), generation, frozen.Origin, events.ToArray(), encounter,
                    root.ContinuationStamp.StateText, playable, policy.IncludeTurnSetup, settings, damage,
                    policy.TheftPolicy, policy.Ils!.Seed, policy.Profile.MaxExpandedNodes,
                    budgetMs,
                    typeof(CombatState).Module.ModuleVersionId, typeof(WorkerRequest).Module.ModuleVersionId)
                    { PotionPolicy = policy.PotionPolicy };
            }
        }
        // A card hook or archive failure may prevent worker capture; the primary root is already intact.
        catch (Exception error) when (error is not (OperationCanceledException or OutOfMemoryException or AccessViolationException))
        {
            Entry.Logger.Warn($"[CombatSolver/Workers] root_unavailable error={error.GetType().Name}");
            return null;
        }
    }
}
