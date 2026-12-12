using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace CombatSolver;

internal sealed partial class MapGrowthPanel : CanvasLayer
{
    private static MapGrowthPanel? _current;
    private SolverGrowthStrategyPanel? _panel;

    internal static void Update(NGame host)
    {
        bool visible = RunManager.Instance.DebugOnlyGetState() is { } run && !CombatManager.Instance.IsInProgress
            && (NMapScreen.Instance?.IsOpen == true || run.CurrentRoom is RestSiteRoom);
        if (_current != null && !GodotObject.IsInstanceValid(_current)) _current = null;
        if (_current == null && visible)
        {
            _current = new MapGrowthPanel { Name = "CombatSolverMapGrowth", Layer = 118 };
            host.AddChild(_current);
        }
        if (_current == null || _current.Visible == visible) return;
        _current.Visible = visible;
        if (!visible) _current._panel?.Hide();
    }

    public override void _Ready()
    {
        var button = SolverUiTokens.CreateButton(SolverText.Get("成长"), SolverButtonStyle.Secondary);
        button.Name = "MapGrowthButton";
        AddChild(button);
        button.Position = new Vector2(16, 88);
        button.Pressed += () =>
        {
            if (_panel == null)
            {
                _panel = new SolverGrowthStrategyPanel();
                AddChild(_panel);
                _panel.CloseRequested += _panel.Hide;
                _panel.PolicyChanged += value => SolverSettings.Update(SolverSettings.Current with { GrowthBudgets = value });
                _panel.BrightestFlameLimitChanged += value => Save(SolverSettings.Current with { BrightestFlameMaxHpLossLimit = value });
                _panel.IgnoreLongTermRewardsChanged += value => Save(SolverSettings.Current with { IgnoreLongTermRewards = value });
            }
            _panel.Visible = !_panel.Visible;
            if (!_panel.Visible) return;
            _panel.Position = new Vector2(16, button.Position.Y + button.Size.Y + 4);
            _panel.Size = new Vector2(SolverGrowthStrategyPanel.PreferredWidth,
                Math.Clamp(GetViewport().GetVisibleRect().Size.Y - _panel.Position.Y - 16, 200, 580));
            _panel.Refresh(false);
        };
    }

    private void Save(SolverSettingsData data)
    {
        SolverSettings.Update(data);
        _panel?.Refresh(false);
    }

    public override void _ExitTree()
    {
        if (ReferenceEquals(_current, this)) _current = null;
    }
}
