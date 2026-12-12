namespace CombatSolver;

internal sealed record TeamVictoryCandidate(TeamAction[] Actions, TeamMemberOutcome[] Members, string Belt, string Resources);
internal sealed record TeamExitSeat(ulong Player, int KillHp, int SettledHp, int SettledMaxHp, string?[] Potions,
    int DamageHpLost, int DirectKillHpLost, int HpRecovered);
internal sealed record TeamCombatExit(string Root, string Id, int KillRound, TeamAction[] Actions, TeamExitSeat[] Seats, byte[] SerializedRun);

internal sealed class TeamExitCandidates
{
    internal const int Limit = 12;
    private readonly Dictionary<(string Belt, string Resources), TeamVictoryCandidate> _found = [];
    internal TeamVictoryCandidate[] All
    {
        get
        {
            var belts = _found.Values.GroupBy(c => c.Belt).ToArray();
            // Give different per-seat belts the first verification slots, then other HP/gold profiles.
            return belts.Select(g => g.First()).Concat(belts.SelectMany(g => g.Skip(1))).ToArray();
        }
    }

    internal bool CanOffer(string belt, string resources)
    {
        if (_found.ContainsKey((belt, resources))) return false;
        return _found.Count < Limit || _found.Keys.All(k => k.Belt != belt) &&
            _found.Keys.GroupBy(k => k.Belt).Any(g => g.Count() > 1);
    }

    internal void Offer(TeamVictoryCandidate candidate)
    {
        if (!CanOffer(candidate.Belt, candidate.Resources)) return;
        if (_found.Count >= Limit)
        {
            var duplicateBelt = _found.Keys.GroupBy(k => k.Belt).OrderByDescending(g => g.Count()).First();
            _found.Remove(duplicateBelt.Last());
        }
        _found.Add((candidate.Belt, candidate.Resources), candidate);
    }
}
