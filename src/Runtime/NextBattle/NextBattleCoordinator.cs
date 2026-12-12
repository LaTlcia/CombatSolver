using System.Text.Json;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Runs;

namespace CombatSolver;

internal static class NextBattleCoordinator
{
    private sealed class Batch(MapPreviewRequest root, CancellationToken owner)
    {
        internal readonly MapPreviewRequest Root = root;
        internal readonly CancellationTokenSource Stop = CancellationTokenSource.CreateLinkedTokenSource(owner);
        internal readonly Dictionary<string, NextBattleRow> Rows = new(StringComparer.Ordinal);
        internal readonly Dictionary<string, Cached> RowVictories = new(StringComparer.Ordinal);
        internal string? Condition => Root.RestAtRoot ? "rest_heal" : Root.CombatOrigin == null ? null : "current_route";
        internal WinCost? CurrentWin;
        internal int Jobs;
        internal bool Stopped;
    }

    private sealed record CacheKey(string VictoryScope, string CombatRoot, string? Condition, string? Encounter);

    // Each loss comes with the full worker packet that witnessed it. A second packet is only
    // necessary if the selected route's own packet lacks the best opposite outcome.
    private sealed record Cached(CacheKey Key, byte[] Route, WinCost Cost, int? RecoveryLoss, int? EscapeLoss,
        byte[]? SecondaryRoute = null)
    {
        internal Cached Merge(Cached incoming)
        {
            if (Key != incoming.Key) throw new InvalidOperationException("Different preview branches cannot share witnesses.");
            var selected = Cost.CompareTo(incoming.Cost) <= 0 ? this : incoming;
            var other = ReferenceEquals(selected, this) ? incoming : this;
            bool needsRecovery = selected.Cost.LostCardPenalty.HasValue;
            var previous = needsRecovery ? selected.RecoveryLoss : selected.EscapeLoss;
            var alternative = needsRecovery ? other.RecoveryLoss : other.EscapeLoss;
            if (!SolverResult.ImprovesHopperLoss(alternative, previous)) return selected;
            bool sameOutcome = selected.Cost.LostCardPenalty.HasValue == other.Cost.LostCardPenalty.HasValue;
            var packet = sameOutcome && other.SecondaryRoute != null ? other.SecondaryRoute : other.Route;
            return needsRecovery ? selected with { RecoveryLoss = alternative, SecondaryRoute = packet }
                : selected with { EscapeLoss = alternative, SecondaryRoute = packet };
        }
    }
    private static readonly object Gate = new();
    private static readonly List<Cached> Routes = [];
    private static RunState? _run;
    private static long _nextCapture, _version;
    private static Batch? _batch;
    private static int _invalidCombat;
    private static NextBattleView _view = new(0, []);
    internal static NextBattleView View => Volatile.Read(ref _view);

    internal static void Tick()
    {
        var run = RunManager.Instance.DebugOnlyGetState();
        bool enabled = SolverSettings.Current.EnableNextBattlePreview && !SolverController.SolverDisabled;
        if (!ReferenceEquals(run, _run) || !enabled)
        {
            lock (Gate)
            {
                if (!ReferenceEquals(run, _run)) { Routes.Clear(); _run = run; }
                StopLocked();
            }
            _nextCapture = 0;
            if (run == null || !enabled) return;
        }
        if (run == null) return;
        lock (Gate)
            if (_batch?.Stop.IsCancellationRequested == true) StopLocked();
        var map = NMapScreen.Instance;
        if (CombatManager.Instance.IsInProgress || map is not { IsOpen: true, IsTravelEnabled: true, IsTraveling: false } &&
            !MapDecisionCapture.CanPreviewRest(run))
        {
            lock (Gate)
                if (_batch is { Root.CombatOrigin: null }) StopLocked();
            _nextCapture = 0;
            return;
        }
        long now = Environment.TickCount64;
        if (now < _nextCapture) return;
        _nextCapture = now + 1500;
        try
        {
            var capture = MapDecisionCapture.Capture(run, map);
            lock (Gate)
            {
                if (capture == null) { StopLocked(); return; }
                if (_batch?.Root.RootToken == capture.Value.Request.RootToken) return;
                Begin(capture.Value.Request, capture.Value.Exits, CancellationToken.None);
            }
        }
        catch (Exception error) when (error is InvalidOperationException or NotSupportedException or JsonException)
        {
            lock (Gate) StopLocked();
            _nextCapture = now + 5000;
            Entry.Logger.Warn($"[CombatSolver/Preview] map_capture_failed type={error.GetType().Name}");
        }
    }

    // Caller supplies an already-verified full victory. No access to game nodes from this thread.
    internal static void OfferCombat(WorkerRequest origin, SolverResult victory, CancellationToken token)
    {
        if (!SolverSettings.Current.EnableNextBattlePreview || token.IsCancellationRequested ||
            victory.CompleteVictoryCost is not { } cost) return;
        lock (Gate)
            if (!MayPublish()) return;
        byte[] route = SolvedRouteCache.SerializeRoute(victory);
        var request = new MapPreviewRequest(Guid.NewGuid(), origin.GameModuleId, origin.SolverModuleId,
            $"{origin.RequestId:N}/{cost.Loss}/{cost.KillTurn}/{cost.Potions}/{cost.LostCardPenalty}", [], [], origin.Settings, origin.Seed, origin.Nodes, origin.TimeMs)
            { CombatOrigin = origin, WinningRoute = route, PotionPolicy = origin.PotionPolicy };
        lock (Gate)
        {
            if (MayPublish())
                Begin(request, [Array.Empty<PreviewMapStep>()], token).CurrentWin = cost;
        }

        bool MayPublish()
        {
            if (origin.Generation <= _invalidCombat || token.IsCancellationRequested) return false;
            if (_batch?.Root.CombatOrigin is not { } previous) return true;
            return origin.Generation > previous.Generation || origin.Generation == previous.Generation &&
                (_batch.CurrentWin is not { } last || cost.CompareTo(last) < 0);
        }
    }

    internal static void ClearCombat()
    {
        lock (Gate)
        {
            _invalidCombat = Math.Max(_invalidCombat, WorkerRequest.LatestGeneration);
            if (_batch?.Root.CombatOrigin != null) StopLocked();
        }
    }

    internal static void Reset()
    {
        lock (Gate) { StopLocked(); Routes.Clear(); _run = null; }
    }

    private static Batch Begin(MapPreviewRequest root, PreviewMapStep[][] paths, CancellationToken token)
    {
        StopLocked();
        var batch = _batch = new Batch(root, token);
        foreach (var path in paths) Enqueue(batch, path);
        Publish(batch);
        return batch;
    }

    private static void StopLocked()
    {
        if (_batch is not { } batch) return;
        _batch = null;
        batch.Stopped = true;
        _ = batch.Stop.CancelAsync();
        if (batch.Jobs == 0) batch.Stop.Dispose();
        Volatile.Write(ref _view, new(++_version, []));
    }

    private static void Publish(Batch batch)
    {
        if (ReferenceEquals(batch, _batch))
            Volatile.Write(ref _view, new(++_version, batch.Rows.Values.ToArray()));
    }

    private static void Enqueue(Batch batch, PreviewMapStep[] path)
    {
        string label = path.Length == 0 ? "…" : string.Join(" → ", path.Select(s => $"{s.Row + 1}·{s.Col + 1}"));
        if (!batch.Rows.TryAdd(label, new(label, "queued", null, null, null, batch.Condition))) return;
        batch.Jobs++;
        _ = Task.Run(() => ExploreAsync(batch, path, label));
    }

    private static async Task ExploreAsync(Batch batch, PreviewMapStep[] path, string label)
    {
        var token = batch.Stop.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                var cpu = await SearchWorkScheduler.AcquireAsync(SearchWorkKind.PreviewNextCombat, token).ConfigureAwait(false);
                CancellationToken laneToken = cpu.Token;
                var request = batch.Root with { RequestId = Guid.NewGuid(), Path = path };
                if (!WorkerProcess.TryStartPreview(request, cpu, bytes => Receive(batch, path, label, bytes), out var worker))
                {
                    if (!WorkerProcess.Available) { Status(batch, label, "unsupported"); return; }
                    await Task.Delay(1000, token).ConfigureAwait(false);
                    continue;
                }
                Status(batch, label, "running", onlyIfQueued: true);
                using (worker) await worker!.Completion.ConfigureAwait(false);
                if ((laneToken.IsCancellationRequested || worker.RetiredForMemory) && !token.IsCancellationRequested)
                {
                    lock (Gate)
                        if (batch.Rows[label].Status != "running") return;
                    Status(batch, label, "queued");
                    if (worker.RetiredForMemory) await Task.Delay(1000, token).ConfigureAwait(false);
                    continue;
                }
                lock (Gate)
                    if (batch.Rows[label].Status == "running") Status(batch, label, worker.BudgetExpired ? "unresolved" : "unsupported");
                return;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or JsonException or InvalidOperationException or NotSupportedException)
        {
            Status(batch, label, "unsupported");
            Entry.Logger.Warn($"[CombatSolver/Preview] branch_failure type={error.GetType().Name}");
        }
        finally
        {
            lock (Gate)
                if (--batch.Jobs == 0 && batch.Stopped) batch.Stop.Dispose();
        }
    }

    private static void Status(Batch batch, string label, string status, bool onlyIfQueued = false)
    {
        lock (Gate)
        {
            if (!ReferenceEquals(batch, _batch) || batch.Stop.IsCancellationRequested) return;
            var row = batch.Rows[label];
            if (onlyIfQueued && row.Status != "queued") return;
            batch.Rows[label] = row with { Status = status };
            Publish(batch);
        }
    }

    private static void Receive(Batch batch, PreviewMapStep[] path, string label, byte[] bytes)
    {
        var result = JsonSerializer.Deserialize<MapPreviewResult>(bytes) ?? throw new InvalidDataException("Empty preview result");
        lock (Gate)
        {
            if (!ReferenceEquals(batch, _batch) || batch.Stop.IsCancellationRequested || result.RootToken != batch.Root.RootToken) return;
            if (result.Status == "victory" && (result.Loss is null || result.KillTurn is null)) return;
            var priorRow = batch.Rows[label];
            if (priorRow.Status == "victory" && result.Status != "victory") return;
            var condition = result.Condition ?? batch.Condition;
            if (result.Diagnostic != null)
                Entry.Logger?.Warn($"[CombatSolver/Preview] branch_failed status={result.Status} condition={condition} reason={result.Diagnostic}");
            var cost = new WinCost(result.Loss.GetValueOrDefault(), result.KillTurn.GetValueOrDefault(), result.Potions)
                { LostCardPenalty = result.LostCardPenalty };
            Cached? cache = null;
            if (result is { Status: "victory", VictoryScope: { } scope, CombatRoot: { } combatRoot, VictoryRoute: { Length: > 0 } route })
            {
                var key = new CacheKey(scope, combatRoot, condition, result.EncounterId);
                cache = new(key, route, cost, result.HopperRecoveryLoss, result.HopperEscapeLoss);
                batch.RowVictories.TryGetValue(label, out var previous);
                if (previous?.Key == key) cache = previous.Merge(cache);
                var known = Routes.Find(r => r.Key == key);
                if (known != null) cache = known.Merge(cache);
                if (!ReferenceEquals(cache, known))
                {
                    if (known != null) Routes.Remove(known);
                    Routes.Add(cache);
                    if (Routes.Count > 32) Routes.RemoveAt(0);
                }
                cost = cache.Cost;
            }
            if (priorRow is { Status: "victory", Loss: int previousLoss, KillTurn: int previousTurn })
            {
                var priorCost = new WinCost(previousLoss, previousTurn, priorRow.Potions) { LostCardPenalty = priorRow.LostCardPenalty };
                int order = priorCost.CompareTo(cost);
                bool enriches = cache != null && batch.RowVictories.TryGetValue(label, out var prior) && prior.Key == cache.Key &&
                    (SolverResult.ImprovesHopperLoss(cache.RecoveryLoss, priorRow.HopperRecoveryLoss) ||
                     SolverResult.ImprovesHopperLoss(cache.EscapeLoss, priorRow.HopperEscapeLoss));
                if (order < 0 || order == 0 && !enriches) return;
            }
            if (cache == null) batch.RowVictories.Remove(label);
            else batch.RowVictories[label] = cache;
            batch.Rows[label] = new(label, result.Status, result.EncounterId, result.Loss.HasValue ? cost.Loss : null,
                result.KillTurn.HasValue ? cost.KillTurn : null, condition)
            {
                Potions = cost.Potions, LostCardPenalty = cost.LostCardPenalty,
                HopperRecoveryLoss = cache?.RecoveryLoss, HopperEscapeLoss = cache?.EscapeLoss,
            };
            if (result.Continuations is { } next)
                foreach (var branch in next)
                    if (branch.Length > path.Length && branch.Take(path.Length).SequenceEqual(path))
                        Enqueue(batch, branch);
            Publish(batch);
        }
    }

    internal static SolverResult? TryReplayPreview(CombatRootSnapshot root, SolverDisplayNames names, BattleDamageSnapshot damage,
        SearchPolicySnapshot policy, CancellationToken token)
    {
        lock (Gate)
            if (Routes.Count == 0) return null;
        string scope = SolvedRouteCache.CaptureVictoryScope(root.ContinuationStamp.StateText, policy, damage);
        Cached? found;
        lock (Gate)
        {
            found = Routes.Where(r => r.Key.VictoryScope == scope && r.Key.CombatRoot == root.ContinuationStamp.StateText)
                .MinBy(r => r.Cost);
            if (found == null) return null;
        }
        SolverResult selected;
        try { selected = WorkerPortfolio.ReplayVictory(root, names, damage, policy, found.Route, token); }
        catch (Exception error) when (error is InvalidOperationException or InvalidDataException or NotSupportedException or JsonException)
        {
            lock (Gate) Routes.Remove(found);
            policy.Diagnostics.Info($"[CombatSolver/Preview] live_replay_rejected error={error.GetType().Name}");
            return null;
        }
        if (found.SecondaryRoute == null) return selected;
        try
        {
            var other = WorkerPortfolio.ReplayVictory(root, names, damage, policy, found.SecondaryRoute, token);
            return SolverResult.SelectVictory(other, selected);
        }
        catch (Exception error) when (error is InvalidOperationException or InvalidDataException or NotSupportedException or JsonException)
        {
            // Retain the independently replayed main plan and its own verified evidence.
            lock (Gate)
            {
                int index = Routes.IndexOf(found);
                if (index >= 0) Routes[index] = found with { SecondaryRoute = null,
                    RecoveryLoss = selected.HopperRecoveryLoss, EscapeLoss = selected.HopperEscapeLoss };
            }
            policy.Diagnostics.Info($"[CombatSolver/Preview] alternate_replay_rejected error={error.GetType().Name}");
            return selected;
        }
    }
}
