using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Models;
using CombatSolver.Engine.Common;

namespace CombatSolver.Engine.InCombat.Simulation;

internal sealed class CombatPredictionState
{
    public ICombatState CombatState { get; }

    // 首次捕获时分配槽号。按引用查找，召唤只追加；名册重排或死亡都不回收旧槽。
    // 实体数通常很少，直接扫描连续槽即可。移除名单只在移出时替换，父子可共享。
    private SimCreatureState[] _creatures;
    private (Player Player, SimPlayerCombatState State)[] _playerCombatStates;
    private Creature[] _removedCreatures;
    private HittableEnemyView? _hittableEnemies;

    private sealed class HittableEnemyView(CombatPredictionState owner) : IReadOnlyList<Creature>
    {
        public int Count
        {
            get
            {
                int count = 0;
                foreach (Creature enemy in owner.CombatState.Enemies)
                {
                    if (owner.IsHittable(enemy))
                        count++;
                }
                return count;
            }
        }

        public Creature this[int index]
        {
            get
            {
                foreach (Creature enemy in owner.CombatState.Enemies)
                {
                    if (!owner.IsHittable(enemy))
                        continue;
                    if (index-- == 0)
                        return enemy;
                }
                throw new ArgumentOutOfRangeException(nameof(index));
            }
        }

        public IEnumerator<Creature> GetEnumerator()
        {
            foreach (Creature enemy in owner.CombatState.Enemies)
            {
                if (owner.IsHittable(enemy))
                    yield return enemy;
            }
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    public CombatPredictionState(ICombatState combatState)
        : this(combatState, [], [], [])
    {
    }

    private CombatPredictionState(
        ICombatState combatState,
        SimCreatureState[] creatures,
        Creature[] removedCreatures,
        (Player Player, SimPlayerCombatState State)[] playerCombatStates)
    {
        CombatState = combatState;
        _creatures = creatures;
        _removedCreatures = removedCreatures;
        _playerCombatStates = playerCombatStates;
        if (combatState is ICombatPredictionStateOwner owner)
            owner.AttachPredictionState(this);
    }

    public IReadOnlyList<Creature> Allies => !RequiresRemovedCreatureFiltering
        ? CombatState.Allies
        : [.. ExcludeRemoved(CombatState.Allies)];

    public IReadOnlyList<Creature> Enemies => !RequiresRemovedCreatureFiltering
        ? CombatState.Enemies
        : [.. ExcludeRemoved(CombatState.Enemies)];

    public IReadOnlyList<Creature> Creatures => !RequiresRemovedCreatureFiltering
        ? CombatState.Creatures
        : [.. ExcludeRemoved(CombatState.Creatures)];

    // SimulatedCombatState updates its allies/enemies rosters, but PlayerCreatures is an
    // immutable root projection and can still contain a removed player-side summon.
    public IReadOnlyList<Creature> PlayerCreatures => _removedCreatures.Length == 0
        ? CombatState.PlayerCreatures
        : [.. ExcludeRemoved(CombatState.PlayerCreatures)];

    public IReadOnlyList<Player> Players => CombatState.Players;

    public IReadOnlyList<Creature> HittableEnemies => _hittableEnemies ??= new HittableEnemyView(this);

    public SimCreatureState GetCreature(Creature creature)
    {
        foreach (SimCreatureState state in _creatures)
            if (ReferenceEquals(state.Creature, creature))
                return state;
        return CaptureCreature(creature);
    }

    private SimCreatureState CaptureCreature(Creature creature)
    {
        ArgumentNullException.ThrowIfNull(creature);
        if (CombatState is ICombatPredictionRootCaptureBoundary boundary)
            boundary.AssertCanCaptureCreature(creature);
        var state = new SimCreatureState(creature);
        _creatures = [.. _creatures, state];
        return state;
    }

    public Creature? GetOsty(Player player)
        => CombatState is ICombatPredictionPetState pets
            ? pets.GetOsty(player)
            : throw new InvalidOperationException("预测状态缺少宠物快照。");

    public bool IsHittable(Creature creature)
    {
        if (!IsAttachedToCombat(creature) || !GetCreature(creature).IsAlive)
            return false;
        return CombatState is ICombatPredictionCreatureSemantics semantics
            ? semantics.IsHittable(creature)
            : Hook.ShouldAllowHitting(CombatState, creature);
    }

    /// <summary>
    /// 实机 <c>Creature.CanReceivePowers</c> 里的「个体仍在战斗里」那一半。
    /// </summary>
    /// <remarks>
    /// 实机 <c>CreatureCmd.Kill</c> 在击杀当时就 <c>combatState.RemoveCreature</c>
    /// （<c>CombatState = null</c>，只放过正在执行自己行动的怪物），于是同一动作里后续对它施加
    /// Power 是空操作。预测侧同一处也走 <see cref="RemoveCreature"/>，所以「有没有被移除」
    /// 就是这条判据的等价物；它换来的是「死亡效果被推迟到 ApplyEnemyDeathPowers」那个窗口里的
    /// 正确行为，见 <c>SimulatedCombatState.CanReceivePredictedPowers</c>。
    /// </remarks>
    public bool IsAttachedToCombat(Creature creature)
    {
        foreach (Creature removed in _removedCreatures)
            if (ReferenceEquals(removed, creature))
                return false;
        return true;
    }

    public IReadOnlyList<Creature> GetOpponentsOf(Creature creature)
        => !RequiresRemovedCreatureFiltering
            ? CombatState.GetOpponentsOf(creature)
            : [.. ExcludeRemoved(CombatState.GetOpponentsOf(creature))];

    public IReadOnlyList<Creature> GetTeammatesOf(Creature creature)
        => !RequiresRemovedCreatureFiltering
            ? CombatState.GetTeammatesOf(creature)
            : [.. ExcludeRemoved(CombatState.GetTeammatesOf(creature))];

    public IReadOnlyList<Creature> GetCreaturesOnSide(CombatSide side)
        => !RequiresRemovedCreatureFiltering
            ? CombatState.GetCreaturesOnSide(side)
            : [.. ExcludeRemoved(CombatState.GetCreaturesOnSide(side))];

    // A prediction roster sink has already removed the creature from its mutable side rosters.
    // Filtering those views again used to rebuild LINQ iterators and arrays on every read after
    // the first death, which dominates long multi-enemy searches. Keep the fallback for combat
    // state implementations that cannot update their own roster.
    private bool RequiresRemovedCreatureFiltering
        => _removedCreatures.Length != 0 && CombatState is not ICombatPredictionRosterSink;

    public IReadOnlyList<AbstractModel> IterateHookListeners()
    {
        if (CombatState is ICombatPredictionHookListenerSource source)
            return source.HookListeners;
        return CombatState.IterateHookListeners().ToArray();
    }

    public SimPlayerCombatState GetPlayerCombatState(Player player)
    {
        foreach (var slot in _playerCombatStates)
            if (ReferenceEquals(slot.Player, player))
                return slot.State;
        return CapturePlayer(player);
    }

    private SimPlayerCombatState CapturePlayer(Player player)
    {
        ArgumentNullException.ThrowIfNull(player);
        if (CombatState is ICombatPredictionRootCaptureBoundary boundary)
            boundary.AssertCanCapturePlayer(player);
        var liveState = player.PlayerCombatState
            ?? throw new InvalidOperationException($"Player {player.Creature.Name} has no combat state to simulate.");
        var state = new SimPlayerCombatState(liveState);
        _playerCombatStates = [.. _playerCombatStates, (player, state)];
        return state;
    }

    public void RemoveCreature(Creature creature)
    {
        if (Creatures.Contains(creature))
        {
            if (IsAttachedToCombat(creature))
                _removedCreatures = [.. _removedCreatures, creature];
            if (CombatState is ICombatPredictionRosterSink roster)
                roster.RemoveCreatureFromPrediction(creature);
        }
    }

    public PredictedCard? FindCard(CardModel card)
    {
        return GetPlayerCombatState(card.Owner).FindCard(card);
    }

    internal void MaterializeRoot()
    {
        foreach (Creature creature in CombatState.Creatures)
            _ = GetCreature(creature);
        foreach (Player player in CombatState.Players)
        {
            if (GetOsty(player) is { } osty)
                _ = GetCreature(osty);
            GetPlayerCombatState(player).MaterializeRoot();
        }
        var captured = Players.SelectMany(player => GetPlayerCombatState(player).AllCards).ToList();
        foreach (PredictedCard card in captured.ToArray()) card.CaptureDupeSource(ResolveSource);

        PredictedCard ResolveSource(CardModel model)
        {
            PredictedCard? source = captured.FirstOrDefault(card => card.References(model));
            if (source is not null) return source;
            source = new PredictedCard(model);
            source.MaterializePreview();
            captured.Add(source);
            source.CaptureDupeSource(ResolveSource);
            return source;
        }
    }

    private IEnumerable<Creature> ExcludeRemoved(IEnumerable<Creature> creatures)
    {
        return creatures.Where(IsAttachedToCombat);
    }

    internal CombatPredictionState Fork(PredictionForkContext context)
    {
        var creatures = new SimCreatureState[_creatures.Length];
        for (int i = 0; i < creatures.Length; i++)
            creatures[i] = _creatures[i].Fork(context);

        var players = new (Player, SimPlayerCombatState)[_playerCombatStates.Length];
        for (int i = 0; i < players.Length; i++)
        {
            var slot = _playerCombatStates[i];
            players[i] = (slot.Player, slot.State.Fork(context));
        }

        if (CombatState is not ICombatPredictionForkableState forkableCombatState)
        {
            throw new InvalidOperationException(
                $"Combat state {CombatState.GetType().FullName} does not implement " +
                $"{nameof(ICombatPredictionForkableState)}.");
        }
        ICombatState combatState = forkableCombatState.Fork(context);
        CombatPredictionState fork = new(combatState, creatures, _removedCreatures, players);
        context.Register(this, fork);
        return fork;
    }
}
