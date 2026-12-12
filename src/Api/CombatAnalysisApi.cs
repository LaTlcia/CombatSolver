namespace CombatSolver.Api;

public static class CombatAnalysisApi
{
    /// <summary>Returns the latest active single-player root. Repeated reads never initiate a search or change the live game.</summary>
    public static CombatAnalysis? GetLatestAnalysis() => CombatAnalysisSession.Latest();

    /// <summary>Exports this client's current team root, verdict and verified post-combat exits as UTF-8 JSON.</summary>
    public static byte[] ExportTeamAnalysis() => TeamAdviceSession.ExportNativeExits();

    public static bool TryGetExit(string rootToken, string exitId, out CombatExit? exit)
    {
        exit = CombatAnalysisSession.Find(rootToken, exitId);
        return exit != null;
    }
}
