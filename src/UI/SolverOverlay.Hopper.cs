using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Models;

namespace CombatSolver;

internal static partial class SolverOverlay
{
    private static Label? _hopperForecastLabel;
    private static (HopperForecastSession.Position Position, HopperTheftForecast? Route, bool Resolved, string Language)? _hopperDisplay;

    private static void AddHopperForecast(VBoxContainer layout)
    {
        _hopperForecastLabel = CreateTextLabel(string.Empty, SolverUiTokens.Type.Body, TextPrimary);
        _hopperForecastLabel.Name = "HopperTheftForecast";
        _hopperForecastLabel.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        _hopperForecastLabel.Visible = false;
        layout.AddChild(_hopperForecastLabel);
        _hopperDisplay = null;
    }

    internal static void RefreshHopperForecast()
    {
        var manager = CombatManager.Instance;
        var state = manager.IsInProgress && !SolverController.SolverDisabled ? manager.DebugOnlyGetState() : null;
        if (_hopperForecastLabel == null || !GodotObject.IsInstanceValid(_hopperForecastLabel))
        {
            if (state == null) HopperForecastSession.Current(null);
            return;
        }
        var position = HopperForecastSession.Current(state);
        if (state == null || position == null)
        {
            _hopperForecastLabel.Visible = false;
            _hopperDisplay = null;
            return;
        }
        var team = state.Players.Count > 1 ? TeamAdviceSession.ActiveResult : null;
        var solo = position.SoloRoot != null && _lastSnapshot?.HopperRoot == position.SoloRoot ? _lastSnapshot : null;
        var planned = team?.HopperForecast ?? solo?.HopperForecast;
        bool resolved = team?.Terminal ?? solo?.HopperResolved ?? false;
        var next = (position, planned, resolved, LocManager.Instance.Language);
        if (_hopperDisplay.HasValue && _hopperDisplay.Value == next) return;
        _hopperDisplay = next;
        _hopperForecastLabel.Text = DescribeHopper(state, position, planned, resolved);
        _hopperForecastLabel.Visible = true;
    }

    internal static string DescribeHopper(CombatState state, HopperForecastSession.Position current, HopperTheftForecast? route, bool resolved)
    {
        string Line(string key, string text) => SolverText.Get(key) + " · " + text;
        string Card(HopperCard card)
        {
            string title = SolverUiModelNames.Card(card.CardId, card.Upgrade, card.CardId);
            if (card.Enchantment != null)
            {
                var enchantment = ModelDb.GetByIdOrNull<EnchantmentModel>(new("ENCHANTMENT", card.Enchantment));
                title += $" ({enchantment?.Title.GetFormattedText() ?? card.Enchantment} {card.EnchantmentAmount})";
            }
            if (card.DeckSlot is { } slot) title += " " + SolverText.Format($"牌组序号 #{slot + 1}");
            return (state.Players.Count > 1 ? SeatName(state, card.Seat) : SolverText.Get("你")) + " · " + title;
        }
        string Who(HopperTheftForecast? forecast, bool isResolved)
        {
            if (forecast?.Cards.Length > 0) return string.Join(" / ", forecast.Cards.Select(Card));
            if (forecast?.Attempted == true) return SolverText.Get("没有可偷的牌");
            return SolverText.Get(forecast != null && isResolved ? "不会偷牌" : "偷牌预测待定");
        }
        bool actual = current.Actual.Attempted;
        var first = actual ? current.Actual : current.EndNow;
        string firstText = Who(first, true);
        bool same = !actual && first != null && route != null && first.Attempted == route.Attempted && (route.Attempted || resolved) &&
            first.Cards.Select(c => c with { Stage = TheftStage.Predicted })
                .SequenceEqual(route.Cards.Select(c => c with { Stage = TheftStage.Predicted }));
        List<string> lines = [actual && current.Actual.Cards.Length == 0 ? SolverText.Get("草蜢未偷到牌") :
            Line(actual ? "草蜢已偷走" : same ? "两种走法" : "现在结束回合", firstText)];
        if (route != null)
        {
            var stages = route.Cards.Select(c => c.Stage).Distinct().ToArray();
            string? outcome = stages.Length == 1 ? stages[0] switch
            {
                TheftStage.AvailableAsReward => SolverText.Get("可在奖励中领回"),
                TheftStage.EscapedWithCard => SolverText.Get("已随草蜢逃走"),
                _ => null,
            } : null;
            if (same || actual)
            {
                if (outcome != null) lines.Add(Line("按推荐路线", outcome));
            }
            else lines.Add(Line("按推荐路线", Who(route, resolved) + (outcome == null ? "" : " · " + outcome)));
        }
        else if (!actual) lines.Add(Line("按推荐路线", SolverText.Get("偷牌预测待定")));
        return string.Join("\n", lines);
    }
}
