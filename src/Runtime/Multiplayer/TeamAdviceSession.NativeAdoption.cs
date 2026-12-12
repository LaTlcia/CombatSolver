namespace CombatSolver;

// A peer shares proposed actions only. Victory evidence is issued by this machine.
internal static partial class TeamAdviceSession
{
    private static CancellationTokenSource? _adoptedProof;

    private static void CancelAdoptedProof()
    {
        _adoptedProof?.Cancel();
        _adoptedProof = null;
    }

    internal static TeamCombatExit? MatchingReceipt(string root, TeamAction[] actions, IEnumerable<TeamCombatExit> exits)
        => exits.FirstOrDefault(e => e.Root == root && TeamPotionSearch.SameRoute(actions, e.Actions));

    private static void VerifyAdoptedVictory()
    {
        CancelAdoptedProof();
        if (CurrentExecutionSource is not { Peer: not null, Result.Won: true, Result.Terminal: true } selected ||
            _combat == null) return;
        if (!TeamPotionPolicy.AllowsResult(CapturePotionDirectives(), selected.Result.Actions, true))
        {
            Publish(selected, null, 0, "adopted_route_outside_potion_policy");
            return;
        }
        var root = selected.Root.Fingerprint;
        var actions = selected.Result.Actions;
        if (MatchingReceipt(root, actions, _result?.NativeExits ?? []) is { } local)
        {
            Publish(selected, local, 0);
            return;
        }
        var archive = TeamWorkerPortfolio.CaptureAsync(_combat, selected.Root);
        var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        _adoptedProof = stop;
        _ = Task.Run(async () =>
        {
            TeamCombatExit? receipt = null;
            int submitted = 0;
            try
            {
                if (await archive.WaitAsync(stop.Token).ConfigureAwait(false) is { } request)
                {
                    submitted = 1;
                    receipt = await TeamWorkerPortfolio.VerifyAsync(request, actions, stop.Token, TimeSpan.FromSeconds(19));
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (Exception error) { Entry.Logger.Warn($"Adopted team victory replay unavailable: {error.GetType().Name}"); }
            finally
            {
                SolverDispatcher.Post(() =>
                {
                    if (ReferenceEquals(_adoptedProof, stop))
                    {
                        _adoptedProof = null;
                        if (ReferenceEquals(CurrentExecutionSource, selected) && selected.IsAt(_root, _rootPosition) &&
                            TeamPotionPolicy.AllowsResult(CapturePotionDirectives(), actions, true))
                            Publish(selected, receipt, submitted, submitted == 0 ? "native_root_unavailable" : "native_victory_unverified");
                    }
                    stop.Dispose();
                });
            }
        });
    }

    private static void Publish(TeamVerifiedRoute selected, TeamCombatExit? receipt, int submitted, string unresolved = "native_victory_unverified")
    {
        var result = selected.Result with
        {
            NativeCandidatesSubmitted = submitted,
            NativeExits = receipt == null ? [] : [receipt],
            Verdict = receipt == null ? Api.CombatVerdict.Unknown : Api.CombatVerdict.Winnable,
            Proof = receipt == null ? null : "adopted-route-local-native-combat-won",
            NativeVerificationBoundary = receipt == null ? unresolved : null
        };
        Inbox.Update(selected, selected with { Result = result });
        _elapsed = 1;
        RefreshExport();
    }
}
