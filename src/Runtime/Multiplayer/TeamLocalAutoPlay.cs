using System.Diagnostics;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Runs;

namespace CombatSolver;

// A native request can outlive an auto toggle or a route switch. Keep its receipt
// outstanding independently of the selected source until the game settles it.
internal sealed class TeamLocalAutoPlay
{
    private sealed record Submission(TeamAction Action, long Position, long Started);
    private readonly TeamNativeActionDriver _driver = new();
    private Submission? _issued;
    private TeamSearchResult? _preparedRoute;
    private string? _preparedRoot;
    private long _preparedGeneration, _preparedPosition;
    private long? _observed;
    internal bool Enabled { get; private set; }
    internal string Status { get; private set; } = "";
    internal bool HasUnconfirmedSubmission => _issued != null;
    internal bool HasBoundChoices => _driver.BindingStarted && _driver.HasPendingChoices;
    internal bool HasOutstandingPlayback => _issued != null || _preparedRoute != null;

    internal void SetEnabled(bool enabled)
    {
        if (Enabled == enabled) return;
        Enabled = enabled;
        Status = enabled ? "等待核验团队路线" : "";
        _observed = null;
        if (_issued == null && !HasBoundChoices) ForgetPreparation();
    }

    internal void Reset()
    {
        _issued = null;
        _observed = null;
        Enabled = false;
        Status = "";
        ForgetPreparation();
    }

    private void ForgetPreparation()
    {
        _preparedRoute = null;
        _preparedRoot = null;
        _driver.Clear();
    }

    internal void Pause(string reason)
    {
        Enabled = false;
        Status = reason;
        ForgetPreparation();
        Entry.Logger.Info($"[CombatSolver/TeamAuto] paused: {reason}");
    }

    internal void Tick(CombatState combat, TeamDecisionRoot? root, long position, TeamSearchResult? active,
        bool waiting, bool allowConsumables, long generation, TeamActionJournal? journal)
    {
        if (journal == null || !Enabled && !HasOutstandingPlayback) return;
        var local = LocalContext.GetMe(combat);
        if (local == null) return;
        long cursor = journal.Position;
        if (_observed is long seen && seen != cursor && Enabled)
        {
            var actions = journal.Since(seen);
            if (actions == null || actions.Any(e => e.Action.ActorId == local.NetId && e.Action.Kind == "UndoEnd"))
            {
                _observed = cursor;
                Pause("本席自动已暂停，请确认当前回合");
                return;
            }
        }
        _observed = cursor;
        if (Enabled && _driver.ChoiceFailure is { } failure)
        {
            Pause(failure);
            return;
        }
        if (_issued is { } sent)
        {
            var receipts = cursor != sent.Position ? journal.Since(sent.Position) : null;
            if (receipts?.Any(e => e.Action.ActorId == sent.Action.ActorId && e.Action.Kind == sent.Action.Kind &&
                e.Action.ItemId == sent.Action.ItemId && e.Action.TargetId == sent.Action.TargetId &&
                (sent.Action.Kind != "Potion" || e.Action.Slot == sent.Action.Slot)) == true)
                _issued = null;
            else
            {
                if (Enabled && !journal.HasPending && RunManager.Instance.ActionExecutor.CurrentlyRunningAction == null &&
                    Stopwatch.GetElapsedTime(sent.Started) > TimeSpan.FromSeconds(12))
                    Pause("未收到本席动作的结算回执，请手动确认");
                return;
            }
        }
        if (!Enabled)
        {
            if (!HasBoundChoices) ForgetPreparation();
            return;
        }
        if (HasBoundChoices)
        {
            Status = "等待本次选牌结算";
            return;
        }
        if (!local.Creature.IsAlive) { Pause("本席已倒下，自动执行已暂停"); return; }
        bool prompt = root?.Pending != null && TeamPendingDecision.IsCurrent(combat);
        if (combat.CurrentSide != CombatSide.Player || root == null || root.Boundary != null || position != cursor ||
            !prompt && (root.Pending != null || root.Seats.All(s => s.Ready) || journal.HasPending ||
                RunManager.Instance.ActionExecutor.CurrentlyRunningAction != null ||
                !RunManager.Instance.ActionExecutor.FinishedExecutingActions().IsCompletedSuccessfully))
        {
            Status = "等待团队行动结算";
            return;
        }
        if (waiting || active?.Actions is not { Length: > 0 } actionsLeft)
        {
            if (waiting) Status = "等待核验团队路线";
            else Pause("没有可继续执行的团队路线");
            return;
        }
        if (!allowConsumables) { Pause("路线与本机药水设置冲突，自动执行已暂停"); return; }
        var head = actionsLeft[0];
        if (prompt != (head.Kind == "Choice")) { Pause("选牌路线未能核验"); return; }
        try
        {
            bool changed = !ReferenceEquals(active, _preparedRoute) || generation != _preparedGeneration ||
                root.Fingerprint != _preparedRoot || position != _preparedPosition;
            if (!changed && head.ActorId != local.NetId) return;
            if (head.ActorId == local.NetId && !journal.VerifyBeforeSubmit(root, cursor))
            {
                ForgetPreparation();
                Status = "等待核验团队路线";
                return;
            }
            if (changed)
            {
                ForgetPreparation();
                if (_driver.Prepare(combat, local, head, active, root) is { } reason) { Pause(reason); return; }
                _preparedRoute = active;
                _preparedRoot = root.Fingerprint;
                _preparedGeneration = generation;
                _preparedPosition = position;
            }
            if (head.ActorId != local.NetId)
            {
                Status = "等待队友行动";
                return;
            }

            // Latch before dispatch. Even if native code throws after enqueueing, the
            // same step cannot be retried by a later frame or an immediate toggle.
            _issued = new(head, cursor, Stopwatch.GetTimestamp());
            if (_driver.Submit(combat, local, head) is { } invalid)
            {
                _issued = null; // Driver rejected the request before issuing native input.
                Pause(invalid);
                return;
            }
            Status = "等待本席动作结算";
            Entry.Logger.Info($"[CombatSolver/TeamAuto] submit battle={root.BattleId} generation={generation} " +
                $"cursor={cursor} seat={local.NetId} action={head.Kind} item={head.ItemId}");
        }
        catch (Exception error)
        {
            Entry.Logger.Warn($"[CombatSolver/TeamAuto] native input failed: {error}");
            Pause("本席动作未能确认，请手动继续");
        }
    }
}
