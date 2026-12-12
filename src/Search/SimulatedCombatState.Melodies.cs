using System.Numerics;
using System.Text;
using CombatSolver.Engine.Common;
using CombatSolver.Engine.InCombat.Simulation;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Combat.History.Entries;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;

namespace CombatSolver;

internal sealed partial class SimulatedCombatState
{
    private Dictionary<Player, MelodyState>? _melodies;
    internal static readonly CardTag[] MelodyTags = [CardTag.Wah, CardTag.Cho, CardTag.Ki];
    private const int AllMelodies = 0b111;

    // AfterCardPlayed sees the melodies as of *this* play, even if a nested autoplay
    // has since gained or cleared melodies. Keep that snapshot until its hooks finish.
    private readonly record struct MelodyPlay(PredictedCard Card, CardPlay Play, int FirstTags, int? Completion);
    private sealed class MelodyState
    {
        public int Held;
        public int Resets;
        public readonly List<MelodyPlay> Active = [];

        public MelodyState Fork(PredictionForkContext context)
        {
            var copy = new MelodyState { Held = Held, Resets = Resets };
            foreach (var item in Active)
            {
                CombatPredictionSimulator.PrepareExecutionCardPlay(item.Card, item.Play, context);
                copy.Active.Add(item with { Card = context.RequireRemap(item.Card), Play = context.RequireRemap(item.Play) });
            }
            return copy;
        }
    }

    private static int MelodyMask(CardPlay play)
    {
        int mask = 0;
        for (int i = 0; i < MelodyTags.Length; i++)
            if (play.Card.Tags.Contains(MelodyTags[i])) mask |= 1 << i;
        return mask;
    }

    private static MelodyState? CaptureLiveMelodies(Player player, CombatState combat)
    {
        MelodyState? state = null;
        foreach (var entry in CombatManager.Instance.History.Entries)
        {
            if (entry is MelodiesLostEntry && entry.Actor == player.Creature && entry.HappenedThisTurn(combat))
            {
                state ??= new MelodyState();
                state.Held = 0;
                state.Resets++;
            }
            else if (entry is CardPlayStartedEntry started && started.CardPlay.Player == player && entry.HappenedThisTurn(combat))
            {
                int tags = MelodyMask(started.CardPlay);
                if (tags != 0) (state ??= new MelodyState()).Held |= tags;
            }
        }
        return state;
    }

    private void CaptureMelodies(CombatState combat)
    {
        foreach (var player in combat.Players)
            if (CaptureLiveMelodies(player, combat) is { } state)
                (_melodies ??= [])[player] = state;
    }

    private MelodyState GetMelodyState(Player player)
    {
        _melodies ??= [];
        if (!_melodies.TryGetValue(player, out var state)) _melodies.Add(player, state = new());
        return state;
    }

    private void RecordMelodyStarted(PredictedCard card, CardPlay play)
    {
        int tags = MelodyMask(play);
        var state = _melodies?.GetValueOrDefault(play.Player);
        if (tags == 0 && state?.Held != AllMelodies) return;
        state ??= GetMelodyState(play.Player);
        int first = tags & ~state.Held;
        state.Held |= tags;
        if (first != 0 || state.Held == AllMelodies)
            state.Active.Add(new(card, play, first, state.Held == AllMelodies ? state.Resets : null));
    }

    internal void FinishMelodyPlay(CardPlay play)
    {
        var active = _melodies?.GetValueOrDefault(play.Player)?.Active;
        if (active is null) return;
        for (int i = active.Count - 1; i >= 0; i--)
            if (ReferenceEquals(active[i].Play, play)) { active.RemoveAt(i); return; }
    }

    internal void LoseAllMelodies(Player player)
    {
        var state = GetMelodyState(player);
        state.Held = 0;
        state.Resets++;
    }

    private MelodyPlay MelodyAtStart(CardPlay play)
    {
        var active = _melodies?.GetValueOrDefault(play.Player)?.Active;
        if (active != null)
            for (int i = active.Count - 1; i >= 0; i--)
                if (ReferenceEquals(active[i].Play, play)) return active[i];
        return default;
    }

    private static int MelodyBit(CardTag tag) => tag switch
    {
        CardTag.Wah => 1,
        CardTag.Cho => 2,
        CardTag.Ki => 4,
        _ => throw new InvalidOperationException($"{tag} is not a melody tag."),
    };

    public bool PlayedMelody(Player player, CardTag tag)
        => ((_melodies?.GetValueOrDefault(player)?.Held ?? 0) & MelodyBit(tag)) != 0;
    public int MelodyCount(Player player)
        => BitOperations.PopCount((uint)(_melodies?.GetValueOrDefault(player)?.Held ?? 0));
    public bool IsFirstMelodyPlay(CardPlay play, CardTag tag)
        => (MelodyAtStart(play).FirstTags & MelodyBit(tag)) != 0;
    internal int? AllMelodiesCompletion(CardPlay play) => MelodyAtStart(play).Completion;
    internal int? AllMelodiesCompletion(Player player)
        => _melodies?.GetValueOrDefault(player) is { Held: AllMelodies } state ? state.Resets : null;

    internal void AppendMelodyState(StringBuilder text, Player player)
        => AppendMelodyState(text, _melodies?.GetValueOrDefault(player));

    internal static void AppendLiveMelodyState(StringBuilder text, Player player, CombatState combat)
        => AppendMelodyState(text, CaptureLiveMelodies(player, combat));

    private static void AppendMelodyState(StringBuilder text, MelodyState? state)
    {
        text.Append(";melodies=").Append(state?.Held ?? 0).Append('/').Append(state?.Resets ?? 0);
        if (state == null) return;
        foreach (var item in state.Active)
            text.Append('/').Append(item.Play.Card.Id.Entry).Append(':').Append(item.Play.PlayIndex)
                .Append(':').Append(item.FirstTags).Append(':').Append(item.Completion ?? -1);
    }

    internal void AddMelodyFingerprint(ref StateFingerprintBuilder key, Player player)
    {
        var state = _melodies?.GetValueOrDefault(player);
        key.Add(state?.Held ?? 0);
        key.Add(state?.Resets ?? 0);
        key.Add(state?.Active.Count ?? 0);
        if (state == null) return;
        foreach (var item in state.Active)
        {
            key.Add(item.Play.Card.Id.Entry);
            key.Add(item.Play.PlayIndex);
            key.Add(item.FirstTags);
            key.Add(item.Completion ?? -1);
        }
    }
}
