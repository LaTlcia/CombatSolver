using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using CombatSolver.Api;

namespace CombatSolver;

// One foreground root owns this object and its cancellation. All verifier work uses the same
// wall-clock deadline and the existing shared process/CPU admission; it never drives the live game.
internal sealed class CombatAnalysisSession
{
    private static CombatAnalysisSession? current;
    private readonly object gate = new();
    private readonly SemaphoreSlim verifier = new(1, 1);
    private readonly Task<WorkerRequest?> origin;
    private readonly CancellationToken lifetime;
    private readonly long deadline;
    private readonly string rootToken;
    private readonly string potionPolicy;
    private readonly string[] directives;
    private readonly Dictionary<string, CombatExit> exits = new(StringComparer.Ordinal);
    private readonly HashSet<string> submitted = new(StringComparer.Ordinal);
    private bool provenLoss, conflict, limited, triedConservingPotion;
    private readonly PotionStrategySnapshot potionStrategy;
    private readonly bool mayOmitPotion;
    private readonly bool compareHopperExits;
    private int pending;
    private string? boundary = "search_in_progress";
    internal VictoryExitCandidates Candidates { get; }

    internal CombatAnalysisSession(string root, SearchPolicySnapshot policy, Task<WorkerRequest?> origin, CancellationToken lifetime)
    {
        rootToken = root;
        potionPolicy = policy.PotionPolicy.ToString();
        potionStrategy = policy.PotionStrategy;
        compareHopperExits = policy.HopperRecoveryHpAllowance.HasValue;
        mayOmitPotion = policy.PotionPolicy != SolverPotionPolicy.RequireAtLeastOne;
        directives = policy.PotionStrategy.Directives.Select(d => $"{d.Slot}:{d.PotionId}:{d.Directive}").ToArray();
        this.origin = origin;
        this.lifetime = lifetime;
        int ms = policy.BudgetOverrideMilliseconds ?? policy.Profile.SoftTimeBudgetMilliseconds;
        deadline = Stopwatch.GetTimestamp() + (long)Math.Ceiling(ms * (Stopwatch.Frequency / 1000d));
        Candidates = new(candidate => Offer(candidate, finalSelection: false));
        Volatile.Write(ref current, this);
    }

    internal static void Retire() => Interlocked.Exchange(ref current, null);
    private CombatVerdict Verdict => conflict ? CombatVerdict.Unknown : exits.Count > 0 ? CombatVerdict.Winnable :
        provenLoss ? CombatVerdict.ProvenUnwinnable : CombatVerdict.Unknown;

    internal static (CombatVerdict Verdict, string? Boundary)? DisplayStatus()
    {
        if (Volatile.Read(ref current) is not { } session) return null;
        lock (session.gate) return session.IsCurrent ? (session.Verdict, session.boundary) : null;
    }

    internal static CombatAnalysis? Latest()
    {
        if (Volatile.Read(ref current) is not { } session) return null;
        lock (session.gate)
            return session.IsCurrent ? new(session.rootToken, session.Verdict, session.boundary,
                session.exits.Values.Select(e => e.Copy()).ToArray())
            {
                PotionPolicy = session.potionPolicy, PotionDirectives = (string[])session.directives.Clone(),
                CandidatesSubmitted = session.submitted.Count, CandidateLimitReached = session.limited || session.Candidates.LimitReached,
            } : null;
    }

    internal static CombatExit? Find(string root, string id)
    {
        if (Volatile.Read(ref current) is not { } session || session.rootToken != root || id == null) return null;
        lock (session.gate)
            return session.IsCurrent && session.exits.TryGetValue(id, out var exit) ? exit.Copy() : null;
    }

    private bool IsCurrent => !lifetime.IsCancellationRequested && ReferenceEquals(Volatile.Read(ref current), this);
    private int Remaining => (int)Math.Clamp(Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), deadline).TotalMilliseconds, 0, int.MaxValue);

    internal void Complete(SolverResult result)
    {
        if (result.CompleteVictoryCost.HasValue && !result.Snapshot.HasRisk)
        {
            Offer(VictoryExitCandidate.FromResult(result), finalSelection: true);
            if (compareHopperExits && result.HopperAlternative is { CompleteVictoryCost: not null } alternate)
                Submit(VictoryExitCandidate.FromResult(alternate), finalSelection: true);
            if (result.TurnSetupChoices.Count != 0) Candidates.FlushOpenings();
        }
        lock (gate)
        {
            if (!IsCurrent) return;
            if (result.ExhaustiveNoVictory && !result.WasRestoredFromCache && result.ReusedFromTurn == null)
            {
                provenLoss = true;
                conflict = exits.Count > 0;
                boundary = conflict ? "inconsistent_evidence" : "complete_action_space";
            }
            else if (boundary == "search_in_progress") boundary = "no_verified_victory";
        }
    }

    private void Offer(VictoryExitCandidate candidate, bool finalSelection)
    {
        Submit(candidate, finalSelection);
        if (!mayOmitPotion) return;
        lock (gate)
        {
            if (!IsCurrent || triedConservingPotion || Remaining <= 0) return;
            var optional = candidate.Actions.FirstOrDefault(a => a.Kind == PlanActionKind.UsePotion
                && potionStrategy.Resolve(a.PotionSlot, a.PotionId) == SolverPotionDirective.Smart);
            if (optional == null) return;
            triedConservingPotion = true;
            // A proposed omission has no predicted terminal HP. The worker must execute the entire
            // concrete suffix and report a real victory before this alternative becomes an exit.
            Submit(candidate with { KillHp = null, Actions = candidate.Actions.Where(a => !ReferenceEquals(a, optional)).ToArray() }, finalSelection: false);
        }
    }

    private void Submit(VictoryExitCandidate candidate, bool finalSelection)
    {
        lock (gate)
        {
            if (!IsCurrent) return;
            if (Remaining <= 0)
            {
                if (Verdict == CombatVerdict.Unknown) boundary = "verification_timeout";
                return;
            }
            byte[] encoded = JsonSerializer.SerializeToUtf8Bytes(candidate);
            string key = Convert.ToHexString(SHA256.HashData(encoded));
            if (submitted.Contains(key)) return;
            // Reserve both final witnesses when comparing card recovery against escape.
            int reserved = compareHopperExits ? 2 : 1;
            int capacity = VictoryExitCandidates.Limit - (finalSelection ? 0 : reserved);
            if (submitted.Count >= capacity) { limited = true; return; }
            submitted.Add(key);
            pending++;
            if (Verdict == CombatVerdict.Unknown) boundary = "native_replay_pending";
        }
        _ = Task.Run(() => Verify(candidate));
    }

    private async Task Verify(VictoryExitCandidate candidate)
    {
        string? failure = null;
        string? diagnostic = null;
        bool admitted = false;
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            budget.CancelAfter(Remaining);
            var token = budget.Token;
            await verifier.WaitAsync(token).ConfigureAwait(false);
            admitted = true;
            var root = await origin.WaitAsync(token).ConfigureAwait(false);
            if (root == null) { failure = "native_root_unavailable"; diagnostic = "missing_recording"; return; }
            var lease = await SearchWorkScheduler.AcquireAsync(SearchWorkKind.RefineCurrentCombat, token).ConfigureAwait(false);
            var request = new MapPreviewRequest(Guid.NewGuid(), root.GameModuleId, root.SolverModuleId, rootToken,
                [], [], root.Settings, root.Seed, root.Nodes, Remaining)
                { CombatOrigin = root, VerifyExit = candidate, PotionPolicy = root.PotionPolicy };
            NativeExitResponse? receipt = null;
            if (!WorkerProcess.TryStartPreview(request, lease, bytes =>
                Volatile.Write(ref receipt, JsonSerializer.Deserialize<NativeExitResponse>(bytes)), out var worker))
            { failure = "worker_unavailable"; diagnostic = "worker_start_failed"; return; }

            using (worker)
            {
                await worker!.Completion.ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                var response = Volatile.Read(ref receipt);
                if (response == null)
                {
                    failure = worker.BudgetExpired || Remaining == 0 ? "verification_timeout" : "native_replay_unsupported";
                    diagnostic = worker.RetiredForMemory ? "worker_memory_limit" : "missing_receipt";
                    return;
                }
                if (response.RootToken != rootToken || response.RequestId != request.RequestId)
                { failure = "native_replay_mismatch"; diagnostic = "receipt_identity"; return; }
                var exit = response.Exit;
                if (exit == null)
                {
                    failure = response.Boundary ?? "native_replay_mismatch";
                    diagnostic = response.Diagnostic ?? "missing_exit";
                    return;
                }
                if (exit.RootToken != rootToken || exit.GameModuleId != root.GameModuleId || exit.SolverModuleId != root.SolverModuleId
                    || exit.Replay.Length == 0 || exit.SettledRun.Length == 0)
                { failure = "native_replay_mismatch"; diagnostic = "exit_identity_or_payload"; return; }
                if ((candidate.KillHp.HasValue && exit.KillHp != candidate.KillHp) || exit.KillHp <= 0
                    || exit.KillTurn != candidate.KillTurn || exit.SettledHp <= 0)
                {
                    failure = "native_replay_mismatch";
                    diagnostic = $"terminal turn={exit.KillTurn} hp={exit.KillHp} settledHp={exit.SettledHp}";
                    return;
                }
                lock (gate)
                {
                    if (!IsCurrent) return;
                    exits.TryAdd(exit.Id, exit);
                    conflict = provenLoss;
                    boundary = conflict ? "inconsistent_evidence" : null;
                }
            }
        }
        catch (OperationCanceledException) { failure = "verification_timeout"; diagnostic = "budget_cancelled"; }
        catch (Exception error) when (error is not (AccessViolationException or OutOfMemoryException))
        {
            failure = "native_replay_unsupported";
            diagnostic = WorkerProcess.DescribeFailure(error);
        }
        finally
        {
            if (admitted) verifier.Release();
            lock (gate)
            {
                pending--;
                if (IsCurrent && !conflict && !provenLoss && exits.Count == 0 && pending == 0 && failure != null) boundary = failure;
            }
            if (failure != null && IsCurrent)
                Entry.Logger?.Warn($"[CombatSolver/Analysis] verification_failed boundary={failure} turn={candidate.KillTurn} hp={candidate.KillHp} reason={diagnostic}");
        }
    }
}

internal sealed record NativeExitResponse(Guid RequestId, string RootToken, CombatExit? Exit, string? Boundary, string? Diagnostic = null);
