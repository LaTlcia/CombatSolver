using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Hooks;
using CombatSolver.Engine.Common;

namespace CombatSolver.Engine.InCombat.Simulation;

internal sealed partial class CombatPredictionSimulator
{
    // A custom native AttackContext only groups hooks. IsAttacking belongs to AttackCommand.Execute.
    internal CreatureActionScope BeginMonsterMove(Creature monster) => new(this, monster, monsterMove: true);

    private CreatureActionScope BeginAttackCommand(Creature attacker) => new(this, attacker, monsterMove: false);

    internal readonly struct CreatureActionScope : IDisposable
    {
        private readonly CombatPredictionSimulator _simulator;
        private readonly SimCreatureState _actor;
        private readonly bool _monsterMove;
        private readonly bool _previous;
        private readonly bool _startedAlive;

        internal CreatureActionScope(CombatPredictionSimulator simulator, Creature actor, bool monsterMove)
        {
            _simulator = simulator;
            _actor = simulator.State.GetCreature(actor);
            _startedAlive = _actor.IsAlive;
            _monsterMove = monsterMove;
            _previous = monsterMove ? _actor.IsPerformingMove : _actor.IsAttacking;
            if (monsterMove) _actor.IsPerformingMove = true;
            else _actor.IsAttacking = true;
        }

        public void Dispose()
        {
            if (_monsterMove) _actor.IsPerformingMove = _previous;
            else _actor.IsAttacking = _previous;
            if (_simulator.HasPendingChoice)
            {
                if (_actor.IsDead) _simulator.RejectExecutionContinuation();
                return;
            }
            if (_actor.IsDead && (_monsterMove || (_startedAlive && !_actor.IsPerformingMove)))
                _simulator.FinishActionDeath(_actor.Creature);
        }
    }

    private void FinishActionDeath(Creature actor)
    {
        if (State.CombatState is SimulatedCombatState combat && actor.Side == CombatSide.Enemy
            && !combat.HasCompletedDeathEffects(actor))
        {
            if (!CorePowerSupport.ApplyEnemyDeathPowers(this, combat, [actor], new HashSet<uint>()))
                return;
        }
        if (actor.Side == CombatSide.Enemy && State.Enemies.Contains(actor))
        {
            bool remove = State.CombatState is ICombatPredictionCreatureSemantics semantics
                ? semantics.ShouldRemoveAfterDeath(actor)
                : Hook.ShouldCreatureBeRemovedFromCombatAfterDeath(State.CombatState, actor);
            if (remove) State.RemoveCreature(actor);
        }
        if (State.CombatState is SimulatedCombatState shadow) shadow.RemovePowersAfterDeath(actor);
        if (actor.Player is { } deadPlayer) DeactivatePlayerHooks(deadPlayer);
    }

    private void DeactivatePlayerHooks(Player player)
    {
        State.GetPlayerCombatState(player).HooksActive = false;
        if (State.CombatState is SimulatedCombatState shadow) shadow.OnPlayerHooksDeactivated(player);
    }
}
