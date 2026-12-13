namespace CombatSolver;

internal sealed partial class UnattendedTestRunner
{
    private static void AssertTeamPendingReceipt(TeamDecisionRoot root, TeamAction[] route, ulong chooser,
        TeamNativePotionBranch expected)
    {
        var screen = new NativeChoiceRequest(1, NativeChoiceSurfaceKind.ChooseCard,
            root.NativeRoot!.Simulator.State.Players.Single(p => p.NetId == chooser), [], [], 0, 1, true, false, false, "");
        if (screen.RequiredCount != 1 || (screen with { CanSkip = true }).RequiredCount != 0 ||
            (screen with { Surface = NativeChoiceSurfaceKind.SimpleGrid }).RequiredCount != 0)
            throw new InvalidOperationException("Skipped answer does not match the native prompt.");
        var keys = root.NativeRoot!.Hand(chooser).Select(CardChoiceSupport.ChoiceCardKey).ToArray();
        var prompt = new TeamPendingReceipt(chooser, 17, TeamDecisionRoot.Digest(keys), root.Fingerprint,
            keys, 0, keys.Length, "", route[0] with { Choices = null }, root.Fingerprint, [chooser]);
        var pending = root.Bind(prompt);
        var choice = new TeamAction(chooser, "Choice", prompt.Prompt, null, Choices: route[0].Choices);
        TeamAction[] actions = [choice, .. route[1..]];
        var plans = new TeamChoiceTokens(pending.Fingerprint);
        if (!TeamPotionSearch.TryReplayDetailed(pending, actions, out var members, out var won, out var terminal, plans: plans)
            || plans.SettledPrompt != expected.PlayDigest())
            throw new InvalidOperationException("Pending potion diverged from its uninterrupted path.");
        bool CanAnswer(TeamPendingReceipt request, TeamAction action) =>
            root.NativeRoot.PendingSuccessors(request, default, action).Any();
        if (CanAnswer(prompt with { Options = keys.Reverse().ToArray() }, choice) ||
            CanAnswer(prompt, choice with { Choices = null }) || CanAnswer(prompt, choice with { ActorId = route[0].ActorId }))
            throw new InvalidOperationException("Choice accepted a different physical panel, empty answer or wrong seat.");

        var wire = new TeamAdviceEnvelope(TeamAdviceProtocol.PendingVersion, root.BattleId, prompt.Prompt, 1,
            chooser, [new(chooser, "Choice", prompt.Prompt, "", Choices: choice.Choices)], "",
            members.Select(TeamAdvicePlayerCost.FromOutcome).ToArray(),
            Receipt: new(chooser, prompt.ChoiceId, root.Fingerprint, plans.SettledPrompt));
        var ids = members.Select(m => m.PlayerId).ToArray();
        var bytes = TeamAdviceProtocol.Encode(wire, "a", "b", ids);
        if (bytes == null || TeamAdviceProtocol.Decode(bytes, "a", "b", chooser, ids, root.BattleId, prompt.Prompt)
                is not { } decoded || !TeamAdviceProtocol.Accepts(pending, decoded) ||
            TeamAdviceProtocol.Accepts(root, decoded) ||
            TeamAdviceProtocol.Accepts(pending, wire with { Receipt = wire.Receipt! with { ChoiceId = 18 } }) ||
            TeamAdviceProtocol.Encode(wire with { Version = TeamAdviceProtocol.Version }, "a", "b", ids) != null)
            throw new InvalidOperationException("Invalid choice wire protocol negotiation.");
        TeamSearchResult previous = new(actions, members, null, false, won, actions.Length)
            { PreparedChoices = plans, Terminal = terminal };
        TeamObservedAction[] observed = [new(choice with { Choices = null }, null, expected.RoundNumber)];
        var settled = root.AfterPrompt(expected);
        if (TeamRouteContinuation.TryResume(pending, settled, previous, observed, new(), default, out var mode, out _) is not { } tail ||
            mode != "settled_choice" || !tail.Actions.SequenceEqual(route.Skip(1)) ||
            TeamRouteContinuation.TryResume(pending, root, previous, observed, new(), default, out _, out _) != null)
            throw new InvalidOperationException("Prompt handoff did not require an exact settled board.");
    }
}
