using System.Diagnostics;
using System.Globalization;
using MegaCrit.Sts2.Core.Combat;

namespace CombatSolver;

internal static partial class TeamAdviceSession
{
    // Only validated routes belong here. The native journal cursor refers to capture time,
    // which may be many seconds before a search or a peer's validation finishes.
    private static TeamVerifiedRoute? _localRoute;
    private static TeamActionJournal? _journal;
    private static long _rootPosition;
    private const string ConsumedStatus = "原建议已执行完毕";
    private static (string Battle, long Position)? _consumedNotice;
    private static CancellationTokenSource? _continuationStop;
    // Successive jobs may still read the same old simulator while its cancellation unwinds.
    private static readonly SemaphoreSlim ReplayLane = new(1, 1);
    internal static long FullSearchStarts { get; private set; }
    internal static long ContinuationHits { get; private set; }
    internal static string LastContinuationMode { get; private set; } = "";
    internal static int LastContinuationAttempts { get; private set; }

    private static void RetainLocal(TeamDecisionRoot root, long position, TeamSearchResult result)
    {
        Retain(result);
        if (result.Verdict == Api.CombatVerdict.ProvenUnwinnable) _localRoute = null;
        else if (ReferenceEquals(_result, result) && result.Members.Length != 0)
            _localRoute = new(root, position, result, null);
        RefreshExport();
    }

    private static TeamAdviceEnvelope ToEnvelope(TeamSearchResult result, TeamAdviceEnvelope envelope)
        => envelope with
        {
            Version = result.Actions is [{ Kind: "Choice" }, ..] ? TeamAdviceProtocol.PendingVersion : TeamAdviceProtocol.Version,
            Receipt = result.Actions is [{ Kind: "Choice" }, ..] ? envelope.Receipt : null,
            Actions = result.Actions.Select(a => new TeamAdviceAction(a.ActorId, a.Kind switch {
                "Card" => "PlayCard", "Potion" => "UsePotion", "End" => "EndTurn", "Choice" => "Choice",
                _ => throw new InvalidOperationException(a.Kind) }, a.ItemId,
                a.TargetId?.ToString(CultureInfo.InvariantCulture) ?? "", a.Slot, a.Choices)).ToArray(),
            Won = result.Won, Terminal = result.Terminal,
            Costs = result.Members.Select(TeamAdvicePlayerCost.FromOutcome).ToArray()
        };

    private static void CancelContinuation()
    {
        _continuationStop?.Cancel();
        _continuationStop = null;
    }

    // Undo applies only to this seat's own latest ready in the same round. Other seats'
    // intervening plays remain part of the evidence delivered to the fixed-route replay.
    private static TeamObservedAction[]? NetActions(TeamDecisionRoot original, TeamObservedAction[]? events)
    {
        if (events == null || !events.Any(e => e.Action.Kind == "UndoEnd")) return events;
        var settled = new List<TeamObservedAction>(events.Length);
        foreach (var item in events)
        {
            if (item.Action.Kind != "UndoEnd") { settled.Add(item); continue; }
            int ended = settled.FindLastIndex(e => e.Round == item.Round && e.Action.ActorId == item.Action.ActorId
                && e.Action.Kind == "End");
            if (ended >= 0) settled.RemoveAt(ended);
            // A route originally calculated with an already-ready player has no earlier End.
            // The replay will regenerate the required ready actions from the actual current seats.
            else if (original.NativeRoot?.RoundNumber == item.Round &&
                original.Seats.Any(s => s.Id == item.Action.ActorId && s.Ready)) settled.Add(item);
            else return null;
        }
        return settled.ToArray();
    }

    private static void ResumeRoutes(CombatState state, TeamDecisionRoot stable)
    {
        if (_journal == null) return;
        var candidates = new List<(TeamVerifiedRoute Selected, TeamVerifiedRoute Origin, TeamObservedAction[]? Events)>();
        var sources = new[] { Inbox.Active, _pinnedLocal, ReferenceEquals(_pinnedLocal, _localRoute) ? null : _localRoute };
        foreach (var saved in sources.Concat(Inbox.Pending))
            if (saved != null && saved.Root.BattleId == stable.BattleId &&
                (!saved.IsAt(stable, _rootPosition) || ReferenceEquals(saved, _localRoute) && _result == null))
            {
                var origin = saved;
                var events = _journal.Since(saved.Position);
                if (saved.BeforeReady != null && events?.Any(e => e.Action.Kind == "UndoEnd") == true)
                {
                    origin = saved.BeforeReady;
                    events = _journal.Since(origin.Position);
                }
                candidates.Add((saved, origin, NetActions(origin.Root, events)));
            }
        if (candidates.Count == 0) return;
        var current = CaptureForSimulation(state);
        if (current == null || current.Fingerprint != stable.Fingerprint || current.Boundary != null) return;
        var settings = SolverSettings.Current;
        var options = SolverSettings.ResolveTeamSearchOptions(settings);
        var localOptions = options with { PotionDirectives = CapturePotionDirectives() };
        var profile = SolverSettings.ResolvePerformanceValues(settings).Profile;
        var budget = TimeSpan.FromMilliseconds(profile.SoftTimeBudgetMilliseconds);
        bool partialReady = state.Players.Any(p => p.Creature.IsAlive && CombatManager.Instance.IsPlayerReadyToEndTurn(p));
        long position = _rootPosition;
        var stop = new CancellationTokenSource(budget);
        _continuationStop = stop;
        _status = "正在核验剩余团队路线";
        var clock = Stopwatch.StartNew();
        _ = Task.Run(async () =>
        {
            bool entered = false;
            try
            {
                await ReplayLane.WaitAsync(stop.Token).ConfigureAwait(false);
                entered = true;
                using var cpu = await SearchWorkScheduler.AcquireAsync(SearchWorkKind.ForegroundCombat, stop.Token).ConfigureAwait(false);
                int nodes = profile.MaxExpandedNodes;
                for (int i = 0; i < candidates.Count && nodes > 0; i++)
                {
                    var (saved, origin, observed) = candidates[i];
                    int left = candidates.Count - i;
                    int allowance = (int)(((long)nodes + left - 1) / left);
                    var rules = saved.Peer == null ? localOptions : options;
                    var start = clock.Elapsed;
                    var available = budget - start;
                    if (available <= TimeSpan.Zero) break;
                    using var part = CancellationTokenSource.CreateLinkedTokenSource(cpu.Token);
                    part.CancelAfter(TimeSpan.FromTicks(available.Ticks / (candidates.Count - i)));
                    string mode = "history";
                    int attempts = 0;
                    TeamSearchResult? result = null;
                    try
                    {
                        if (observed != null)
                            result = TeamRouteContinuation.TryResume(origin.Root, current, origin.Result, observed,
                                rules, part.Token, out mode, out attempts, allowance);
                    }
                    catch (OperationCanceledException) when (part.IsCancellationRequested) { mode = "budget"; }
                    if (cpu.Token.IsCancellationRequested) break;
                    nodes -= result == null ? allowance : Math.Clamp(result.Transitions, 0, allowance);
                    double elapsed = (clock.Elapsed - start).TotalMilliseconds;
                    SolverDispatcher.Post(() =>
                    {
                        if (_continuationStop != stop || _journal?.Position != position ||
                            _root?.Fingerprint != current.Fingerprint || !IsCurrent()) return;
                        // A user can explicitly start a fresh ILS here. A verified local continuation still
                        // competes against that result; a newly received peer message has its own provenance.
                        bool pinned = ReferenceEquals(saved, _pinnedLocal);
                        bool local = ReferenceEquals(saved, _localRoute);
                        if (saved.Peer != null ? !Inbox.Owns(saved) : !pinned && !local) return;
                        if (origin.Root.Pending != null) SendSettledSuffix(saved, current, result);
                        LastContinuationMode = mode;
                        LastContinuationAttempts = attempts;
                        Entry.Logger.Info($"[CombatSolver/TeamContinuation] source={saved.Peer?.Sender.ToString() ?? "local"} " +
                            $"mode={mode} attempts={attempts} elapsedMs={elapsed:F0} actions={result?.Actions.Length} transitions={result?.Transitions}");
                        if (result != null)
                        {
                            ContinuationHits++;
                            // Keep only the anchor from before this group's first partial End.
                            // It can restore an actor's skipped actions if that actor cancels ready.
                            TeamVerifiedRoute? before = null;
                            if (partialReady)
                            {
                                int? round = current.NativeRoot?.RoundNumber;
                                if (origin.Root.NativeRoot?.RoundNumber == round) before = origin.BeforeReady;
                                if (before == null && observed?.Any(e => e.Round == round && e.Action.Kind == "End") == true)
                                    before = origin;
                            }
                            if (saved.Peer is { } peer)
                            {
                                var envelope = ToEnvelope(result, peer.Advice with { Root = current.Fingerprint });
                                Inbox.Update(saved, new(current, position, result, new(peer.Sender, envelope), before));
                                UpdateOfferViews();
                            }
                            else
                            {
                                if (local)
                                {
                                    RetainLocal(current, position, result);
                                    if (before != null && ReferenceEquals(_result, result))
                                        _localRoute = _localRoute! with { BeforeReady = before };
                                }
                                if (pinned)
                                    _pinnedLocal = local && ReferenceEquals(_result, result) ? _localRoute :
                                        new(current, position, result, null, before);
                            }
                        }
                        else if (mode == "consumed")
                        {
                            if (pinned) _pinnedLocal = null;
                            if (local) _localRoute = null;
                            if (saved.Peer != null) { Inbox.Update(saved, null); UpdateOfferViews(); }
                            if ((saved.Peer != null ? saved.Id == Inbox.ActiveId : Inbox.ActiveId == null && (_localPinChosen ? pinned : local)) ||
                                _localRoute == null && Inbox.Active == null && !Inbox.Pending.Any() && _pending == null)
                            {
                                _consumedNotice = (current.BattleId, position);
                                _status = ConsumedStatus;
                            }
                        }
                    });
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (Exception error)
            {
                SolverDispatcher.Post(() => Entry.Logger.Warn($"Team route continuation failed: {error}"));
            }
            finally
            {
                if (entered) ReplayLane.Release();
                SolverDispatcher.Post(() =>
                {
                    if (_continuationStop == stop)
                    {
                        _continuationStop = null;
                        if (_pending == null)
                            _status = ActiveResult?.Members.Length > 0 ? "剩余团队路线已核验"
                                : _consumedNotice.HasValue ? ConsumedStatus
                                : _received != null ? "剩余团队路线已核验"
                                : "当前局面未能接回原路线，可重新计算。";
                    }
                    stop.Dispose();
                });
            }
        });
    }
}
