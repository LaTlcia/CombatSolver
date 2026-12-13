using Godot;

namespace CombatSolver;

internal sealed partial class SolverSettingsPanel
{
    private void AddSearchResourceSettings(GridContainer grid)
    {
        int processors = System.Environment.ProcessorCount;
        var threads = AddIntRow(grid, SolverText.Get("最多同时搜索线程"),
            SolverSettings.ResolveSearchThreadLimit, (data, count) => data with { SearchThreads = count },
            1, processors, SolverText.Format($"本机可选 1–{processors}。当前战斗、后台优化和下一战预览共用这些线程，求解子进程共用 8 GB 内存。"));

        threads.Name = "SearchThreadLimitInput";
        CheckButton quick = CreateToggle();
        quick.Name = "QuickThinkingToggle";
        AddBasicRow(grid, SolverText.Get("快速思考"), quick,
            SolverText.Get("开启后按原节奏自动执行。关闭后，单人和本席自动执行会在本次预算内继续尝试降损。可随时立即执行当前路线。"));
        _reloadInputs.Add(data => quick.SetPressedNoSignal(data.QuickThinking));
        quick.Toggled += enabled =>
        {
            if (_loading) return;
            SolverSettings.Update(SolverSettings.Current with { QuickThinking = enabled });
            SolverOverlay.RefreshControls();
        };
        OptionButton mode = CreateOptionInput(215);
        mode.Name = "BackgroundSearchModeInput";
        mode.AddItem(SolverText.Get("关闭"), (int)BackgroundSearchMode.Off);
        mode.AddItem(SolverText.Get("用本次剩余额度"), (int)BackgroundSearchMode.RemainingBudget);
        mode.AddItem(SolverText.Get("局面未变时持续"), (int)BackgroundSearchMode.WhileStateUnchanged);
        AddBasicRow(grid, SolverText.Get("胜路后台优化"), mode,
            SolverText.Get("找到胜路后即可采用，后台保留当前最佳路线。单人优先减少战损，其次提早击杀。多人依次比较倒下人数、团队累计掉血、耗药数和击杀回合。"));

        LineEdit seconds = CreateOptionalDoubleInput(0, data => data.BackgroundTimeLimitSeconds,
            (data, value) => data with { BackgroundTimeLimitSeconds = value }, 0.1, 86400);
        seconds.Name = "BackgroundSearchSecondsInput";
        seconds.PlaceholderText = SolverText.Get("不限");
        AddBasicRow(grid, SolverText.Get("持续优化时限（秒）"), seconds,
            SolverText.Get("适用于“局面未变时持续”。留空可持续到局面变化，或输入 0.1–86400 秒。"));
        _reloadInputs.Add(data =>
        {
            mode.Selected = mode.GetItemIndex((int)data.BackgroundMode);
            seconds.Editable = data.BackgroundMode == BackgroundSearchMode.WhileStateUnchanged;
        });
        mode.ItemSelected += index =>
        {
            if (_loading) return;
            var selected = (BackgroundSearchMode)mode.GetItemId((int)index);
            SolverSettings.Update(SolverSettings.Current with { BackgroundMode = selected });
            seconds.Editable = selected == BackgroundSearchMode.WhileStateUnchanged;
            if (!seconds.Editable)
                seconds.Text = SolverSettings.Current.BackgroundTimeLimitSeconds is { } saved
                    ? SolverSettings.FormatSeconds(saved) : string.Empty;
        };

        CheckButton preview = CreateToggle();
        preview.Name = "NextBattlePreviewToggle";
        AddBasicRow(grid, SolverText.Get("下一战预览"), preview,
            SolverText.Get("按可走路线预测第一场战斗。涉及奖励或其他选择时，预览会列出成立条件。"));
        _reloadInputs.Add(data => preview.SetPressedNoSignal(data.EnableNextBattlePreview));
        preview.Toggled += enabled =>
        {
            if (!_loading) SolverSettings.Update(SolverSettings.Current with { EnableNextBattlePreview = enabled });
        };
    }

    private bool SearchResourceControlsMatchSettings(SolverSettingsData settings)
        => _performancePage.FindChild("SearchThreadLimitInput", owned: false) is LineEdit threads
           && int.TryParse(threads.Text, out int count) && count == SolverSettings.ResolveSearchThreadLimit(settings)
           && _performancePage.FindChild("QuickThinkingToggle", owned: false) is CheckButton quick
           && quick.ButtonPressed == settings.QuickThinking
           && _performancePage.FindChild("BackgroundSearchModeInput", owned: false) is OptionButton mode
           && mode.GetItemId(mode.Selected) == (int)settings.BackgroundMode
           && _performancePage.FindChild("BackgroundSearchSecondsInput", owned: false) is LineEdit seconds
           && seconds.Editable == (settings.BackgroundMode == BackgroundSearchMode.WhileStateUnchanged)
           && _performancePage.FindChild("NextBattlePreviewToggle", owned: false) is CheckButton preview
           && preview.ButtonPressed == settings.EnableNextBattlePreview;
}
