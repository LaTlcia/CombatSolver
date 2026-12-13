using Steamworks;

namespace CombatSolver;

internal static partial class TeamAdviceSession
{
    internal sealed record ShareNotice(string Message, string? Code = null);
    internal static ShareNotice? LastShareNotice { get; private set; }
    private static ulong _shareRecipient;
    private sealed record DeferredSuffix(string Instance, WeakReference<TeamSearchResult> Selected);
    private static DeferredSuffix? _deferredSuffix;

    // A v4 peer never receives an unanswered prompt. The share intent belongs
    // to exactly one selected route, peer instance and verified handoff.
    private static void SendSettledSuffix(TeamVerifiedRoute selected, TeamDecisionRoot current, TeamSearchResult? suffix)
    {
        if (_deferredSuffix is not { } request || !request.Selected.TryGetTarget(out var target) ||
            !ReferenceEquals(target, selected.Result)) return;
        _deferredSuffix = null;
        if (suffix == null || current.Pending != null || current != _root || _combat == null ||
            _transport?.LegacyInstance(_shareRecipient) != request.Instance)
        {
            ReportShare(_sequence, "suffix", "root_changed", "发送已取消，战斗状态已改变", failure: true);
            return;
        }
        SendVerified(_sequence, _shareRecipient, suffix, null);
    }

    private static void CancelShare(string reason, string message)
    {
        if (reason != "root_changed") _deferredSuffix = null;
        if (_shareStop == null) return;
        var stop = _shareStop;
        _shareStop = null;
        stop.Cancel();
        ReportShare(_sequence, "prefix", reason, message, failure: true);
    }

    private static void ReportShare(long seq, string phase, string reason, string message,
        string? code = null, bool failure = false, string? detail = null)
    {
        if (_sequence == seq) LastShareNotice = new(message, code);
        TeamShareLog.Write($"seq={seq} phase={phase} reason={reason} result={code ?? "n/a"} detail={detail ?? "-"}", failure);
    }

    private static void ShowSendResult(long seq, string phase, TeamAdviceTransport.SendResult outcome)
    {
        var message = outcome.Status switch
        {
            TeamAdviceTransport.SendStatus.Sent => phase == "prefix" ? "已提交首回合建议" : "已提交路线建议",
            TeamAdviceTransport.SendStatus.RoomUnavailable => "发送失败，当前联机房间不可用",
            TeamAdviceTransport.SendStatus.InvalidRecipient => "发送失败，接收席位无效",
            TeamAdviceTransport.SendStatus.PeerLeft => "发送失败，目标队友已离开房间",
            TeamAdviceTransport.SendStatus.PeerNotReady => "发送失败，队友的路线分享通道尚未就绪",
            TeamAdviceTransport.SendStatus.InvalidRoute => "发送失败，路线数据未通过校验",
            TeamAdviceTransport.SendStatus.FrameTooLarge => "当前回合超出建议传输范围",
            TeamAdviceTransport.SendStatus.SteamRejected => outcome.SteamResult switch
            {
                EResult.k_EResultNoConnection => "发送失败，Steam 消息通道没有连接",
                EResult.k_EResultLimitExceeded => "发送失败，Steam 消息队列已达上限",
                EResult.k_EResultInvalidParam => "发送失败，Steam 拒绝了消息参数",
                EResult.k_EResultInvalidState => "发送失败，Steam 消息会话的状态不允许发送",
                _ => "Steam 未接受路线发送请求"
            },
            TeamAdviceTransport.SendStatus.SessionFailed => "Steam 路线消息连接中断",
            TeamAdviceTransport.SendStatus.SocketFailure => "本地测试通道发送失败",
            _ => throw new ArgumentOutOfRangeException(nameof(outcome))
        };
        string? code = outcome.SteamResult is { } result ? $"{result} ({(int)result})" : null;
        if (outcome.EndReason is { } end && end != 0) code = code == null ? $"Steam end reason {end}" : $"{code}, end reason {end}";
        ReportShare(seq, phase, outcome.Status.ToString(), message, code,
            outcome.Status != TeamAdviceTransport.SendStatus.Sent, outcome.Detail);
    }

    private static void ShareSessionFailed(ulong peer, long seq, TeamAdviceTransport.SendResult outcome)
    {
        if (seq == _sequence && peer == _shareRecipient) ShowSendResult(seq, "session", outcome);
    }

    internal static void Share(ulong peer)
    {
        CancelShare("replaced", "之前的发送已被新的请求替代");
        var seq = ++_sequence;
        _shareRecipient = peer;
        if (SolverController.SolverDisabled || _combat == null || !IsCurrent())
        {
            ReportShare(seq, "full", "combat_inactive", "发送失败，当前没有可分享的战斗", failure: true);
            return;
        }
        RefreshRoot(_combat);
        var sharing = ActiveResult;
        if (_root == null || sharing == null || sharing.Members.Length == 0)
        {
            ReportShare(seq, "full", "no_current_route", "发送失败，请等待当前局面的路线核验完成", failure: true);
            return;
        }
        if (_transport == null)
        {
            ShowSendResult(seq, "full", new(TeamAdviceTransport.SendStatus.RoomUnavailable));
            return;
        }
        TeamChoiceReceipt? receipt = null;
        if (_root.Pending is { } prompt)
        {
            if (sharing.PreparedChoices?.SettledPrompt is not { } after)
            {
                ShowSendResult(seq, "pending", new(TeamAdviceTransport.SendStatus.PeerNotReady));
                return;
            }
            if (_transport.LegacyInstance(peer) is { } instance)
            {
                _deferredSuffix = new(instance, new(sharing));
                ReportShare(seq, "pending", "v4_waiting_for_play", "等待本次选牌结算");
                return;
            }
            receipt = new(prompt.Actor, prompt.ChoiceId, prompt.Before, after);
        }
        SendVerified(seq, peer, sharing, receipt);
    }

    private static void SendVerified(long seq, ulong peer, TeamSearchResult sharing, TeamChoiceReceipt? receipt)
    {
        if (_root == null || _transport == null || _combat == null) return;
        var advice = ToEnvelope(sharing, new(TeamAdviceProtocol.Version, _root.BattleId, _root.Fingerprint,
            seq, peer, [], "", [], Receipt: receipt));
        var sent = _transport.SendAdvice(advice);
        if (sent.Status != TeamAdviceTransport.SendStatus.FrameTooLarge || sharing.Actions.Length <= 1)
        {
            ShowSendResult(seq, "full", sent);
            return;
        }
        ReportShare(seq, "full", "frame_too_large", "正在核验可分享的回合");
        var snapshot = CaptureForSimulation(_combat);
        if (snapshot == null || snapshot.Fingerprint != advice.Root)
        {
            ReportShare(seq, "prefix", "snapshot_changed", "发送已取消，战斗状态已改变", failure: true);
            return;
        }
        var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(
            SolverSettings.ResolvePerformanceValues(SolverSettings.Current).Profile.SoftTimeBudgetMilliseconds));
        _shareStop = stop;
        _ = ShareFirstPhase(snapshot, sharing.Actions, advice, stop);
    }

    private static async Task ShareFirstPhase(TeamDecisionRoot snapshot, TeamAction[] actions,
        TeamAdviceEnvelope advice, CancellationTokenSource stop)
    {
        TeamAdviceEnvelope? prefix = null;
        string reason = "prefix_unverifiable";
        try
        {
            prefix = await Task.Run(() =>
            {
                if (!TeamPotionSearch.TryReplayFirstPhase(snapshot.ForkForVerification(), actions, out var costs, out int consumed, stop.Token) ||
                    consumed < 1 || consumed >= actions.Length) return null;
                return advice with { Actions = advice.Actions[..consumed], Won = false, Terminal = false,
                    Costs = costs.Select(TeamAdvicePlayerCost.FromOutcome).ToArray() };
            }, stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception error) { reason = "prefix_exception_" + error.GetType().Name; }
        finally
        {
            SolverDispatcher.Post(() =>
            {
                try
                {
                    if (!ReferenceEquals(_shareStop, stop)) return;
                    if (_combat != null && IsCurrent()) RefreshRoot(_combat);
                    if (!ReferenceEquals(_shareStop, stop)) return;
                    _shareStop = null;
                    if (stop.IsCancellationRequested)
                        ReportShare(advice.Sequence, "prefix", "timeout", "分享首回合超时，请重新发送", failure: true);
                    else if (!IsCurrent() || _root?.Fingerprint != advice.Root)
                        ReportShare(advice.Sequence, "prefix", "snapshot_changed", "发送已取消，战斗状态已改变", failure: true);
                    else if (prefix == null)
                        ReportShare(advice.Sequence, "prefix", reason, "发送失败，无法核验可单独分享的首回合", failure: true);
                    else ShowSendResult(advice.Sequence, "prefix", _transport?.SendAdvice(prefix) ??
                        new TeamAdviceTransport.SendResult(TeamAdviceTransport.SendStatus.RoomUnavailable));
                }
                finally { stop.Dispose(); }
            });
        }
    }
}
