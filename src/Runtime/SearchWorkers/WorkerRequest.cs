using System.Text;
using System.Text.Json;
using MegaCrit.Sts2.Core.Combat;

namespace CombatSolver;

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
