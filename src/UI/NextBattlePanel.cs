using Godot;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;

namespace CombatSolver;

// Owned by the run host, independently of the current-combat overlay and its reset.
internal sealed partial class NextBattlePanel : CanvasLayer
{
    private static NextBattlePanel? _current;
    private readonly PanelContainer _panel = new() { MouseFilter = Control.MouseFilterEnum.Ignore };
    private readonly ScrollContainer _scroll = new()
    {
        HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
        VerticalScrollMode = ScrollContainer.ScrollMode.Auto,
    };
    private Button _toggle = null!;
    private readonly VBoxContainer _rows = new()
    {
        Name = "NextBattleRows",
        SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        MouseFilter = Control.MouseFilterEnum.Ignore,
    };
    private NextBattleView? _view;
    private NextBattleRow[] _rendered = [];
    private bool _expanded = true;
    private bool _lightTheme;

    internal static void Update(NGame host, NextBattleView view)
    {
        if (_current != null && !GodotObject.IsInstanceValid(_current)) _current = null;
        if (_current != null && _current.GetParent() != host)
        {
            _current.Hide();
            _current.QueueFree();
            _current = null;
        }
        if (view.Rows.Length == 0)
        {
            if (_current?._view != null)
            {
                _current.Hide();
                _current._view = null;
                _current.RenderRows([]);
            }
            return;
        }
        if (_current == null)
        {
            _current = new NextBattlePanel { Name = "CombatSolverNextBattle", Layer = 119 };
            host.AddChild(_current);
        }
        bool restyle = _current._view == null || _current._lightTheme != SolverUiTokens.IsLightTheme;
        if (!restyle && _current._view?.Version == view.Version) return;
        _current._view = view;
        _current.Show();
        _current.Refresh(restyle);
    }

    public override void _Ready()
    {
        AddChild(_panel);
        _panel.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.TopRight);
        var column = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        _panel.AddChild(column);
        _toggle = SolverUiTokens.CreateButton(string.Empty, SolverButtonStyle.Secondary);
        _toggle.Name = "NextBattleToggle";
        column.AddChild(_toggle);
        _toggle.Pressed += () =>
        {
            _expanded = !_expanded;
            Refresh(restyle: false);
        };
        column.AddChild(_scroll);
        SolverLocaleRefresh.Bind(_rows, () => Refresh(restyle: true));
        _scroll.AddChild(_rows);
        GetViewport().SizeChanged += Resize;
    }

    public override void _ExitTree()
    {
        GetViewport().SizeChanged -= Resize;
        if (ReferenceEquals(_current, this)) _current = null;
    }

    private void Refresh(bool restyle)
    {
        if (_view == null) return;
        if (restyle)
        {
            _lightTheme = SolverUiTokens.IsLightTheme;
            _panel.AddThemeStyleboxOverride("panel", SolverUiTokens.CreateBox(
                SolverUiTokens.Palette.Background, SolverUiTokens.Palette.Border));
            SolverUiTokens.ApplyButtonStyle(_toggle, SolverButtonStyle.Secondary);
            _rendered = [];
        }
        _toggle.Text = $"{SolverText.Get("下一战")}  {(_expanded ? "▴" : "▾")}";
        _toggle.TooltipText = SolverText.Get("路径以楼层和列标识。点击展开或收起。");
        _scroll.Visible = _expanded;
        if (_expanded) RenderRows(_view.Rows);
        Resize();
    }

    private void RenderRows(NextBattleRow[] rows)
    {
        for (int i = _rows.GetChildCount() - 1; i >= rows.Length; i--)
        {
            Node obsolete = _rows.GetChild(i);
            _rows.RemoveChild(obsolete);
            obsolete.QueueFree();
        }
        for (int i = 0; i < rows.Length; i++)
        {
            NextBattleRow row = rows[i];
            if (i < _rendered.Length && _rendered[i] == row) continue;
            if (i < _rows.GetChildCount())
            {
                Node previous = _rows.GetChild(i);
                _rows.RemoveChild(previous);
                previous.QueueFree();
            }
            var group = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
            _rows.AddChild(group);
            _rows.MoveChild(group, i);
            string? encounter = row.EncounterId == null ? null
                : ModelDb.AllEncounters.FirstOrDefault(entry => entry.Id.Entry == row.EncounterId)?.Title.GetFormattedText() ?? row.EncounterId;
            string summary = DescribeResult(row);
            AddLine(group, row.Path, SolverUiTokens.Type.Caption, SolverUiTokens.Palette.TextMuted);
            AddLine(group, encounter == null ? summary : encounter + " · " + summary,
                SolverUiTokens.Type.Body, SolverUiTokens.Palette.TextPrimary);
            if (DescribeConditions(row.Condition) is { Length: > 0 } condition)
                AddLine(group, condition, SolverUiTokens.Type.Caption, SolverUiTokens.Palette.TextSecondary);
        }
        _rendered = rows;
    }

    private static void AddLine(VBoxContainer group, string text, int size, Color color)
    {
        Label label = SolverUiTokens.CreateLabel(text, size, color);
        label.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        group.AddChild(label);
    }

    private void Resize()
    {
        if (_view == null) return;
        Vector2 viewport = GetViewport().GetVisibleRect().Size;
        float width = Math.Min(Math.Max(248, viewport.X * 0.22f), Math.Min(400, Math.Max(1, viewport.X - 28)));
        _panel.OffsetLeft = -width - 14;
        _panel.OffsetRight = -14;
        _panel.OffsetTop = 88;
        float preferred = _view.Rows.Sum(row => string.IsNullOrEmpty(row.Condition) ? 56 : 82);
        _scroll.CustomMinimumSize = new Vector2(0, Math.Min(preferred, viewport.Y * 0.34f));
        _panel.OffsetBottom = _panel.OffsetTop;
    }

    internal static string DescribeResult(NextBattleRow row) => row.Status switch
    {
        "queued" => SolverText.Get("等待计算"),
        "running" => SolverText.Get("计算中"),
        "victory" when row.Loss is int loss && row.KillTurn is int turn
            => SolverText.Format($"战损 {loss}，第 {turn} 回合击杀"),
        "victory" => SolverText.Get("已找到胜路"),
        "unresolved" => SolverText.Get("预算内未找到胜路"),
        "dead" => SolverText.Get("本次路线会死亡"),
        "choice" => SolverText.Get("等待局外选择"),
        "branches" => SolverText.Get("前方路线分叉"),
        "end" => SolverText.Get("已到路线终点"),
        _ => SolverText.Get("当前无法预测"),
    };

    internal static string DescribeConditions(string? conditions)
    {
        if (string.IsNullOrEmpty(conditions)) return string.Empty;
        var descriptions = conditions.Split('|', StringSplitOptions.RemoveEmptyEntries).Distinct().Select(code => code switch
        {
            "skip_shop" => SolverText.Get("假设不在商店交易"),
            "skip_rewards" => SolverText.Get("假设跳过可选奖励"),
            "reward_choice" => SolverText.Get("需要先选择必领奖励"),
            "rest_choice" => SolverText.Get("需要营火选择"),
            "rest_heal" => SolverText.Get("假设在营火休息"),
            "event_choice" => SolverText.Get("需要事件选择"),
            "treasure_choice" => SolverText.Get("需要宝箱选择"),
            "current_route" => SolverText.Get("按当前胜路结算"),
            "end_act" => SolverText.Get("已到本幕终点"),
            "route_mismatch" => SolverText.Get("战斗或地图状态已变化"),
            "native_replay_unsupported" => SolverText.Get("当前状态暂不支持原生复核"),
            "map_locked" => SolverText.Get("当前房间还有待完成的选择"),
            _ => SolverText.Get("需要重新确定预览条件"),
        });
        return string.Join(" · ", descriptions);
    }
}
