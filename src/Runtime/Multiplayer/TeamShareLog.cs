using Godot;

namespace CombatSolver;

internal static class TeamShareLog
{
    internal static void Write(string details, bool failure = false)
    {
        if (Entry.Logger == null) return;
        string line = $"[CombatSolver/TeamShare] {details}";
        if (failure) Entry.Logger.Warn(line);
        else Entry.Logger.Info(line);
        // The journal batches disk writes. The game log also exposes these few events during a live room test.
        GD.Print($"{DateTimeOffset.Now:O} {line}");
    }
}
