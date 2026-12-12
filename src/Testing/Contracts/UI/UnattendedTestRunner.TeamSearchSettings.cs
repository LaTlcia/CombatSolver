using Godot;
using MegaCrit.Sts2.Core.Localization;

namespace CombatSolver;

internal sealed partial class UnattendedTestRunner
{
    private void AssertTeamSearchSettings()
    {
        var original = SolverSettings.Current;
        string language = LocManager.Instance.Language;
        var defaults = TeamSearchOptions.Default;
        var legacy = SolverSettings.DeserializeForTesting("""{"performanceMigrationVersion":246,"performancePreset":"High"}""");
        if (SolverSettings.ResolveTeamSearchOptions(legacy) != defaults)
            throw new InvalidOperationException("Existing settings without team limits must retain the old search limits.");
        var preset = SolverSettings.ApplyPerformancePreset(original, SolverPerformancePreset.High);
        try
        {
            foreach (string locale in new[] { "zhs", "zht", "eng" })
            {
                LocManager.Instance.SetLanguage(locale);
                SolverSettings.ApplyForTesting(preset);
                var panel = new SolverSettingsPanel();
                _host.AddChild(panel);
                try
                {
                    if (!panel.OpenPerformancePage()) throw new InvalidOperationException("Cannot open performance settings.");
                    var advanced = (Control)panel.FindChild("AdvancedSearchParameters", owned: false)!;
                    var toggle = advanced.GetParent().GetChild<Button>(advanced.GetIndex() - 1);
                    toggle.EmitSignal(Button.SignalName.Pressed);
                    if (!advanced.Visible) throw new InvalidOperationException("Cannot expand team settings.");
                    LineEdit Input(string name) => (LineEdit)advanced.FindChild(name, owned: false)!;
                    var phases = Input("TeamSearchPhasesInput");
                    var actions = Input("TeamSearchActionsInput");
                    var width = Input("TeamSearchChoiceWidthInput");
                    if (!width.TooltipText.Contains(locale == "eng" ? "choice outcomes" : "选择结果"))
                        throw new InvalidOperationException($"Missing team search explanation for {locale}.");
                    phases.Text = "96";
                    actions.Text = "512";
                    width.Text = "32";
                    if (!panel.CommitPending() || !advanced.Visible
                        || SolverSettings.ResolvePerformanceValues(SolverSettings.Current) != SolverSettings.ResolvePerformanceValues(preset))
                        throw new InvalidOperationException("Team edits changed the solo budget or collapsed the editor.");
                    var expected = defaults with
                    {
                        MaxPhases = 96, MaxActionsPerSeat = 512, ChoiceWidth = 32,
                        MaxPileChoices = 28, MaxHandChoices = 36,
                    };
                    SolverSettings.Load();
                    panel.Reload();
                    if (phases.Text != "96" || actions.Text != "512" || width.Text != "32"
                        || SolverSettings.ResolveTeamSearchOptions(SolverSettings.Current) != expected)
                        throw new InvalidOperationException("Saved multiplayer options changed on reload.");
                    var workerSettings = SolverSettings.CaptureSerializedSettings();
                    SolverSettings.ApplyForTesting(legacy);
                    SolverSettings.RestoreWorkerSettings(workerSettings, original.PotionPolicy);
                    if (SolverSettings.ResolveTeamSearchOptions(SolverSettings.Current) != expected)
                        throw new InvalidOperationException("Worker settings changed the team options.");
                    foreach (var (input, invalid) in new[] { (phases, "97"), (actions, "0"), (width, "33") })
                    {
                        input.Text = invalid;
                        if (panel.CommitPending() || SolverSettings.ResolveTeamSearchOptions(SolverSettings.Current) != expected)
                            throw new InvalidOperationException("An invalid team search limit was accepted.");
                        panel.Reload();
                    }
                    phases.Text = actions.Text = width.Text = "1";
                    if (!panel.CommitPending() || SolverSettings.ResolveTeamSearchOptions(SolverSettings.Current)
                        != (expected with { MaxPhases = 1, MaxActionsPerSeat = 1, ChoiceWidth = 1 }))
                        throw new InvalidOperationException("Minimum team search limits failed.");
                    var pile = Input("SearchPileChoiceLimitInput");
                    var hand = Input("SearchHandChoiceLimitInput");
                    pile.Text = "7";
                    hand.Text = "99";
                    if (!panel.CommitPending()
                        || SolverSettings.ResolveTeamSearchOptions(SolverSettings.Current) is not { MaxPileChoices: 7, MaxHandChoices: 99 }
                        || SolverSettings.ResolvePerformanceValues(SolverSettings.Current).Profile is not
                            { MaxPileChoiceBranchesPerAction: 7, MaxHandChoiceBranchesPerAction: 99 }
                        || SolverSettings.ResolvePerformancePreset(SolverSettings.Current) != SolverPerformancePreset.Custom)
                        throw new InvalidOperationException("Shared card choice limits failed to update the solo and team profiles.");
                    _completedChecks.Add($"TeamSettings:{locale}:default24/128/3:limits:roundTrip:worker:soloPreserved:sharedChoices");
                }
                finally { panel.Free(); }
            }
        }
        finally
        {
            LocManager.Instance.SetLanguage(language);
            SolverSettings.Update(original);
        }
    }
}
