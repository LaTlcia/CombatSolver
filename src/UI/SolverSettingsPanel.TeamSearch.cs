using Godot;

namespace CombatSolver;

internal sealed partial class SolverSettingsPanel
{
    private void AddSharedCardChoiceLimits(GridContainer grid)
    {
        AddIntRow(grid, SolverText.Get("牌堆选牌候选上限"),
            data => SolverSettings.ResolveTeamSearchOptions(data).MaxPileChoices,
            (data, value) => SolverSettings.ApplyPerformancePreset(data, SolverPerformancePreset.Custom)
                with { SearchMaxPileChoiceBranchesPerAction = value }, 1, 100,
            SolverText.Get("单人和多人共用。每次从牌堆选牌时，最多生成多少组候选。多人搜索会从中再按选牌采样宽度取样。"))
            .Name = "SearchPileChoiceLimitInput";
        AddIntRow(grid, SolverText.Get("手牌选牌候选上限"),
            data => SolverSettings.ResolveTeamSearchOptions(data).MaxHandChoices,
            (data, value) => SolverSettings.ApplyPerformancePreset(data, SolverPerformancePreset.Custom)
                with { SearchMaxHandChoiceBranchesPerAction = value }, 1, 100,
            SolverText.Get("单人和多人共用。每次从手牌选牌时，最多生成多少组候选。多人搜索会从中再按选牌采样宽度取样。"))
            .Name = "SearchHandChoiceLimitInput";
    }

    private void AddTeamSearchSettings(VBoxContainer advanced)
    {
        var grid = CreateSettingsGrid();
        AddIntRow(grid, SolverText.Get("最多推进阶段数"),
            data => SolverSettings.ResolveTeamSearchOptions(data).MaxPhases,
            (data, value) => data with { TeamSearchMaxPhases = value }, 1, TeamSearchOptions.PhaseLimit,
            SolverText.Get("每条路线最多推进多少次团队回合，额外回合也计一次。默认 24。"))
            .Name = "TeamSearchPhasesInput";
        AddIntRow(grid, SolverText.Get("每席动作额度"),
            data => SolverSettings.ResolveTeamSearchOptions(data).MaxActionsPerSeat,
            (data, value) => data with { TeamSearchMaxActionsPerSeat = value }, 1, TeamSearchOptions.ActionsPerSeatLimit,
            SolverText.Get("每条路线的总步数上限等于这个值乘以队伍人数。全队共享步数，一次集体结束回合计一步。默认每席 128。"))
            .Name = "TeamSearchActionsInput";
        AddIntRow(grid, SolverText.Get("选牌采样宽度"),
            data => SolverSettings.ResolveTeamSearchOptions(data).ChoiceWidth,
            (data, value) => data with { TeamSearchChoiceWidth = value }, 1, TeamSearchOptions.ChoiceWidthLimit,
            SolverText.Get("每次选牌、一次行动或回合交接最多抽取多少种选择结果。默认 3。实际数量受合法选项和候选池上限约束。"))
            .Name = "TeamSearchChoiceWidthInput";
        AddSettingsSection(advanced, SolverText.Get("多人战斗搜索"),
            SolverText.Get("这些上限仅用于多人路线。调高可探索更长的牌序或更多选牌结果，各条路线仍共用本次搜索预算。"), grid);
    }
}
