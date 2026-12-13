using System.Security.Cryptography;
using System.Text;

namespace CombatSolver;

internal sealed partial class SolvedRouteCache
{
    private string? BridgeIdentity { get; init; }
    private string? PlayScope { get; init; }
    private bool IsSetup { get; init; }

    // Session-local only. Never retain live forecast references across a rewind.
    private sealed record PlayEntry(string Scope, string Digest, byte[] Plan);
    private static readonly List<PlayEntry> Plays = [];
    private const int IndexByteLimit = 16 * 1024 * 1024;
    private static string Digest(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private bool EligiblePlay(SolverResult result) => !IsSetup && PlayScope != null &&
        result is { ComparisonRootState.Length: > 0, TurnSetupChoices.Count: 0, TurnSetupPlayState: null,
            CompleteVictoryCost: not null, OnlyDeathRoutesFound: false, Snapshot.HasRisk: false };

    private void IndexPlay(SolverResult result, byte[] data)
    {
        if (data.Length > IndexByteLimit) return;
        var entry = new PlayEntry(PlayScope!, Digest(result.ComparisonRootState!), data);
        lock (Plays)
        {
            Plays.RemoveAll(old => old.Scope == entry.Scope && old.Digest == entry.Digest);
            Plays.Add(entry);
            int bytes = Plays.Sum(p => p.Plan.Length);
            while (Plays.Count > MaximumEntries || bytes > IndexByteLimit)
            {
                bytes -= Plays[0].Plan.Length;
                Plays.RemoveAt(0);
            }
        }
    }

    internal SolverResult? TryBridge(CombatRootSnapshot root, SolverDisplayNames names, BattleDamageSnapshot damage,
        SearchPolicySnapshot policy, CancellationToken token)
    {
        if (!IsSetup || !policy.IncludeTurnSetup || BridgeIdentity == null || PlayScope == null ||
            CaptureVictoryScope(BridgeIdentity, policy with { IncludeTurnSetup = false }, damage) != PlayScope)
            return null;
        PlayEntry[] index;
        lock (Plays) index = Plays.Where(e => e.Scope == PlayScope).ToArray();
        if (index.Length == 0) return null;
        var probe = new CombatBeamSolver(root, names, damage, policy, token, searchProfile: policy.Profile);
        SolverResult? best = null;
        foreach (var receipt in probe.SettledOpenings())
        {
            token.ThrowIfCancellationRequested();
            string digest = Digest(receipt.Play.StateText);
            if (Array.Find(index, e => e.Digest == digest) is not { } hit) continue;
            var play = DeserializeRoute(hit.Plan, root.Forecast);
            if (play.ComparisonRootState != receipt.Play.StateText) continue;
            try
            {
                var replayed = WorkerPortfolio.VerifyBridgedVictory(root, names, damage, policy, play, receipt, token);
                if (replayed.Snapshot.HasRisk) continue;
                best = best == null ? replayed : SolverResult.SelectVictory(replayed, best);
            }
            catch (InvalidDataException error)
            {
                lock (Plays) Plays.Remove(hit);
                policy.Diagnostics.Info($"[CombatSolver/Test] SETUP_BRIDGE_REJECTED state={digest} reason={error.Message}");
            }
        }
        if (best != null) best.WasRestoredFromCache = best.VerifiedSetupBridge = true;
        return best;
    }
}
