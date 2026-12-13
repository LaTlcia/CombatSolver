using System.Diagnostics;
using System.Text.Json;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Multiplayer.Replay;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Runs;

namespace CombatSolver;

internal sealed record TeamWorkerRequest(Guid RequestId, byte[] TeamReplay, ulong Seat, string BattleId, string Root,
    string Encounter, int Round, byte[] Settings, Guid GameModuleId, Guid SolverModuleId,
    int Nodes = 0, int TimeMs = 0, int Seed = 0, long DeadlineTimestamp = 0,
    TeamSearchOptions? Options = null, TeamAction[]? Incumbent = null, int SeedCount = SearchSeedSequence.BlockSize, TeamAction[]? VerifyActions = null,
    TeamPendingReceipt? Pending = null);
internal sealed record TeamWorkerCandidate(string BattleId, string Root, TeamSearchResult Result);
internal sealed record TeamExitReceipt(Guid RequestId, string BattleId, TeamCombatExit Exit);

internal readonly record struct TeamWorkerUsage(int Started, int Transitions, int UnreportedQuota = 0, int Active = 0,
    TeamExplorationStats Exploration = default);

internal static class TeamWorkerPortfolio
{
    // The native replay writer exposes only a save-to-file API which anonymizes participant IDs.
    // Copy its recorded inputs at the stable decision point before returning to the game.
    private static readonly System.Reflection.FieldInfo? Replay = AccessTools.Field(typeof(CombatReplayWriter), "_replay");

    // Synchronous entry for native contracts. The game starts packing without waiting for it.
    internal static TeamWorkerRequest? Capture(CombatState state, TeamDecisionRoot root) => Freeze(state, root)?.Invoke();

    internal static async Task<TeamWorkerRequest?> CaptureAsync(CombatState state, TeamDecisionRoot root)
    {
        try
        {
            if (Freeze(state, root) is not { } pack) return null;
            return await Task.Run(pack).ConfigureAwait(false);
        }
        catch (Exception error) when (error is InvalidOperationException or IndexOutOfRangeException or JsonException or NotSupportedException)
        {
            Entry.Logger.Warn($"[CombatSolver/Workers] team_root_unavailable error={error.GetType().Name}");
            return null;
        }
    }

    private static Func<TeamWorkerRequest?>? Freeze(CombatState state, TeamDecisionRoot root)
    {
        if (root.Boundary != null || state.Encounter == null ||
            root.Pending != null && !TeamPendingDecision.Verify(state, root) ||
            RunManager.Instance.CombatReplayWriter is not { IsRecordingReplay: true } recorder ||
            Replay?.GetValue(recorder) is not CombatReplay live || LocalContext.GetMe(state) is not { } local)
            return null;
        // RecordInitialState owns the pre-room save. Subsequent actions append network
        // values to events, so detach the list at this exact decision position.
        var compact = new CombatReplay
        {
            version = live.version, gitCommit = live.gitCommit, modelIdHash = live.modelIdHash,
            choiceIds = [.. live.choiceIds], rewardIds = [.. live.rewardIds], nextActionId = live.nextActionId,
            nextHookId = live.nextHookId, nextChecksumId = live.nextChecksumId,
            serializableRun = live.serializableRun, events = live.events.ConvertAll(static item =>
            {
                if (item.playerChoiceResult is { } choice)
                {
                    choice.canonicalCards = choice.canonicalCards?.ToList();
                    choice.combatCards = choice.combatCards?.ToList();
                    choice.deckCards = choice.deckCards?.ToList();
                    choice.mutableCards = choice.mutableCards?.ToList();
                    choice.indexes = choice.indexes?.ToList();
                    item.playerChoiceResult = choice;
                }
                return item;
            })
        };
        var captured = new TeamWorkerRequest(Guid.NewGuid(), [], local.NetId,
            root.BattleId, root.Fingerprint, state.Encounter.Id.Entry, state.RoundNumber, SolverSettings.CaptureSerializedSettings(),
            typeof(CombatState).Module.ModuleVersionId, typeof(TeamWorkerRequest).Module.ModuleVersionId, Pending: root.Pending);
        return () =>
        {
            if (!WorkerProcess.Available) return null;
            var writer = new PacketWriter { WarnOnGrow = false };
            writer.Write(compact);
            writer.ZeroByteRemainder();
            return captured with { TeamReplay = writer.Buffer.AsSpan(0, writer.BytePosition).ToArray() };
        };
    }

    internal static async Task<TeamCombatExit?> VerifyAsync(TeamWorkerRequest template, TeamAction[] actions,
        CancellationToken token, TimeSpan budget)
    {
        if (budget <= TimeSpan.Zero || !WorkerProcess.Available) return null;
        var deadline = Stopwatch.GetTimestamp() + (long)(budget.TotalSeconds * Stopwatch.Frequency);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        stop.CancelAfter(budget);
        SearchWorkLease cpu;
        try { cpu = await SearchWorkScheduler.AcquireAsync(SearchWorkKind.RefineCurrentCombat, stop.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return null; }
        var remaining = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), deadline);
        if (remaining <= TimeSpan.Zero || stop.IsCancellationRequested) { cpu.Dispose(); return null; }
        var request = template with { RequestId = Guid.NewGuid(), VerifyActions = actions, Nodes = 1,
            TimeMs = Math.Max(1, (int)Math.Min(int.MaxValue, remaining.TotalMilliseconds)), DeadlineTimestamp = deadline };
        TeamCombatExit? verified = null;
        if (!WorkerProcess.TryStartTeam(request, cpu, bytes =>
            {
                var receipt = JsonSerializer.Deserialize<TeamExitReceipt>(bytes);
                if (receipt?.RequestId == request.RequestId && receipt.BattleId == request.BattleId &&
                    receipt.Exit is { } exit && exit.Root == request.Root && exit.SerializedRun.Length > 0 &&
                    exit.Seats.Length is >= 2 and <= 4 && TeamPotionSearch.SameRoute(actions, exit.Actions))
                    verified = exit;
            }, out var worker)) return null;
        using (worker) await worker!.Completion.ConfigureAwait(false);
        return verified;
    }

    internal static Task<TeamWorkerUsage> RunAsync(TeamWorkerRequest? template, int lanes, int nodes,
        TimeSpan timeBudget, int seed, Action<TeamSearchResult> onCandidate, CancellationToken token)
    {
        var seeds = new SearchSeedSequence(seed);
        seeds.Reserve(); // The caller's local lane owns the first block.
        return Start(template, lanes, nodes, timeBudget, seeds, onCandidate, token).Completion;
    }

    // Admission is synchronous so an unstarted worker's whole quota stays available locally.
    internal static (int Started, Task<TeamWorkerUsage> Completion) Start(TeamWorkerRequest? template, int lanes,
        int nodes, TimeSpan timeBudget, SearchSeedSequence seeds, Action<TeamSearchResult> onCandidate,
        CancellationToken token, WorkerActivity? activity = null)
    {
        if (template == null || lanes <= 0 || nodes <= 0 || timeBudget.TotalMilliseconds <= WorkerPortfolio.MinimumWorkerWindowMs)
            return (0, Task.FromResult(default(TeamWorkerUsage)));
        int timeMs = checked((int)Math.Ceiling(timeBudget.TotalMilliseconds));
        long deadline = Stopwatch.GetTimestamp() + (long)(timeBudget.TotalSeconds * Stopwatch.Frequency);
        var sessions = new List<IWorkerSession>();
        // Each lane reports cumulative counters with improvements. Count only its latest sample.
        var samples = new TeamExplorationStats[lanes];
        activity ??= new WorkerActivity("team-workers");
        try
        {
            for (int i = 0; i < lanes; i++)
            {
                var request = template with { RequestId = Guid.NewGuid(), Nodes = nodes, TimeMs = timeMs,
                    Options = template.Pending == null ? template.Options :
                        (template.Options ?? TeamSearchOptions.Default) with { OpeningRole = (IlsRole)(1 + i % 3) },
                    Seed = seeds.Reserve(), SeedCount = SearchSeedSequence.BlockSize, DeadlineTimestamp = deadline };
                int lane = i;
                var trace = activity.Request();
                if (!WorkerProcess.TryStartTeam(request, token, bytes => Offer(lane, trace, bytes), out var session, trace)) continue;
                sessions.Add(session!);
            }
            return (sessions.Count, Finish());
        }
        catch
        {
            foreach (var session in sessions) session.Dispose();
            throw;
        }

        async Task<TeamWorkerUsage> Finish()
        {
            try
            {
                await Task.WhenAll(sessions.Select(s => s.Completion)).ConfigureAwait(false);
                int known = 0, unknown = 0;
                foreach (var session in sessions)
                {
                    if (session.TotalTransitions is { } count) known += (int)Math.Clamp(count, 0, nodes);
                    else unknown += nodes; // The child was admitted but may have exhausted its quota before DONE.
                }
                return new(sessions.Count, known, unknown, sessions.Count(s => s.TotalTransitions is > 0),
                    samples.Aggregate(default(TeamExplorationStats), (sum, lane) => sum + lane));
            }
            finally { foreach (var session in sessions) session.Dispose(); }
        }

        void Offer(int lane, WorkerTrace trace, byte[] bytes)
        {
            var candidate = JsonSerializer.Deserialize<TeamWorkerCandidate>(bytes);
            if (candidate?.BattleId == template.BattleId && candidate.Root == template.Root &&
                candidate.Result is { Members.Length: >= 2 and <= 4 })
            {
                samples[lane] = candidate.Result.Exploration;
                onCandidate(candidate.Result with { MarkImproved = trace.Contributed });
            }
        }
    }
}
