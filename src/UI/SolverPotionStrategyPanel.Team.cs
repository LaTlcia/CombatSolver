using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Players;

namespace CombatSolver;

internal sealed partial class SolverPotionStrategyPanel
{
    private HBoxContainer _seats = null!;
    private Label _ownerName = null!;
    private CombatState? _teamCombat;
    private Player? _selectedOwner;
    private bool _teamControlsDisabled;

    private void AddTeamSeatControls(VBoxContainer layout)
    {
        _seats = new HBoxContainer { Name = "TeamPotionSeats", Visible = false };
        _seats.AddThemeConstantOverride("separation", SolverUiTokens.Spacing.Xs);
        layout.AddChild(_seats);
        _ownerName = SolverUiTokens.CreateLabel("", SolverUiTokens.Type.Body, SolverUiTokens.Palette.TextPrimary);
        _ownerName.Name = "TeamPotionOwner";
        _ownerName.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        _ownerName.Visible = false;
        layout.AddChild(_ownerName);
    }

    private Player? RefreshPotionOwner(CombatState? state, bool controlsDisabled)
    {
        bool team = state?.Players.Count > 1;
        _seats.Visible = _ownerName.Visible = team;
        if (!team)
        {
            _teamCombat = null;
            _selectedOwner = null;
            return state == null ? null : LocalContext.GetMe(state);
        }
        var combat = state!;
        _teamControlsDisabled = controlsDisabled;
        if (_teamCombat != combat || _seats.GetChildCount() != combat.Players.Count)
        {
            _teamCombat = combat;
            _selectedOwner = LocalContext.GetMe(combat) ?? combat.Players[0];
            foreach (Node child in _seats.GetChildren())
            {
                _seats.RemoveChild(child);
                child.QueueFree();
            }
            for (int i = 0; i < combat.Players.Count; i++)
            {
                int seat = i;
                var tab = SolverUiTokens.CreateButton($"P{seat + 1}", SolverButtonStyle.Secondary);
                tab.Name = $"TeamPotionSeat{seat + 1}";
                tab.SizeFlagsHorizontal = SizeFlags.ExpandFill;
                tab.ToggleMode = true;
                tab.Pressed += () =>
                {
                    if (_teamCombat != combat) return;
                    _selectedOwner = combat.Players[seat];
                    Refresh(combat, _teamControlsDisabled);
                };
                _seats.AddChild(tab);
            }
        }
        var local = LocalContext.GetMe(combat);
        for (int i = 0; i < combat.Players.Count; i++)
        {
            var player = combat.Players[i];
            var tab = _seats.GetChild<Button>(i);
            string title = $"P{i + 1} {player.Character.Title.GetFormattedText()}";
            if (player == local) title += SolverText.Get("（你）");
            if (player.Creature.CurrentHp <= 0) title += " · " + SolverText.Get("已倒下");
            if (tab.TooltipText != title) tab.TooltipText = title;
            bool selected = player == _selectedOwner;
            if (tab.ButtonPressed != selected) tab.SetPressedNoSignal(selected);
            if (selected && _ownerName.Text != title) _ownerName.Text = title;
        }
        return _selectedOwner;
    }
}
