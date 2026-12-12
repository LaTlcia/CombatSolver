using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Powers;
using System.Text;

namespace CombatSolver;

internal sealed partial class SimulatedCombatState
{
    // A monster has very few private counters. Insert once in canonical order and
    // share the dense vector on fork. A replacement never changes the order.
    private readonly record struct MonsterCounter(Creature Owner, string Name, StateFingerprint Field, int Value);
    private ForkableList<MonsterCounter>? _monsterIntStates;

    private int? Counter(Creature creature, string name)
    {
        if (_monsterIntStates != null)
            foreach (var slot in _monsterIntStates)
                if (slot.Owner == creature && slot.Name == name) return slot.Value;
        return null;
    }

    public int GetMonsterInt(Creature creature, string name)
        => Counter(creature, name) ?? CaptureCounter(creature, name, false);

    public int GetCustomMonsterInt(Creature creature, string name, int defaultValue = 0)
        => Counter(creature, name) ?? defaultValue;

    private int CaptureCounter(Creature creature, string name, bool boolean)
    {
        if (_rootMaterialized && _rootCreatures.Contains(creature))
            throw new InvalidOperationException($"Root monster state {name} was not captured for {creature.Name}.");
        var monster = creature.Monster ?? throw new InvalidOperationException("生物不是怪物。");
        int value = boolean ? (MonsterValueReader.ReadBool(monster, name) ? 1 : 0) : MonsterValueReader.ReadInt(monster, name);
        SetMonsterInt(creature, name, value);
        return value;
    }

    public int GetFabricatorLastSpawn(Creature creature)
    {
        const string stateName = "fabricator_last_spawn";
        if (Counter(creature, stateName) is int captured) return captured;
        if (_rootMaterialized && _rootCreatures.Contains(creature))
            throw new InvalidOperationException($"Root monster state {stateName} was not captured for {creature.Name}.");
        string id = (MonsterValueReader.ReadObject(creature.Monster!, "_lastSpawned") as MonsterModel)?.Id.Entry
            ?? string.Empty;
        int value = id switch
        {
            "GUARDBOT" => 1,
            "NOISEBOT" => 2,
            "ZAPBOT" => 3,
            "STABBOT" => 4,
            _ => 0,
        };
        SetMonsterInt(creature, stateName, value);
        return value;
    }

    public bool GetMonsterBool(Creature creature, string name)
        => (Counter(creature, name) ?? CaptureCounter(creature, name, true)) != 0;

    public void SetMonsterInt(Creature creature, string name, int value)
    {
        var slots = _monsterIntStates ??= [];
        int i = 0;
        for (; i < slots.Count; ++i)
        {
            var entry = slots[i];
            if (entry.Owner == creature && entry.Name == name)
            {
                if (entry.Value != value) slots[i] = entry with { Value = value };
                return;
            }
            int order = Nullable.Compare(entry.Owner.CombatId, creature.CombatId);
            if (order > 0 || order == 0 && string.CompareOrdinal(entry.Name, name) > 0) break;
        }
        StateFingerprintBuilder field = new();
        field.Add(name);
        slots.Insert(i, new(creature, name, field.Finish(), value));
    }

    public void SetMonsterBool(Creature creature, string name, bool value)
        => SetMonsterInt(creature, name, value ? 1 : 0);

    private void CaptureMonsterCounters(Creature creature)
    {
        switch (creature.Monster?.GetType().Name)
        {
            case "FrogKnight": GetMonsterBool(creature, "_hasBeetleCharged"); break;
            case "TwoTailedRat":
                GetMonsterInt(creature, "_turnsUntilSummonable");
                GetMonsterInt(creature, "_callForBackupCount");
                break;
            case "Fabricator": GetFabricatorLastSpawn(creature); break;
            case "ToughEgg": GetMonsterBool(creature, "_isHatched"); break;
            case "TestSubject":
                GetMonsterInt(creature, "SecondFormHp");
                GetMonsterInt(creature, "ThirdFormHp");
                GetMonsterInt(creature, "_respawns");
                GetMonsterInt(creature, "_extraMultiClawCount");
                break;
            case "Tunneler": GetMonsterBool(creature, "_isStunned"); break;
            case "LagavulinMatriarch" or "SlumberingBeetle": GetMonsterBool(creature, "_isAwake"); break;
            case "Queen": GetMonsterBool(creature, "_hasAmalgamDied"); break;
        }
    }

    private void AppendMonsterStateFingerprint(ref StateFingerprintBuilder fingerprint)
    {
        if (_monsterIntStates == null) return;
        foreach (var slot in _monsterIntStates)
        {
            fingerprint.Add('m');
            fingerprint.Add(slot.Owner.CombatId ?? uint.MaxValue);
            fingerprint.Add(slot.Field.First);
            fingerprint.Add(slot.Field.Second);
            fingerprint.Add(slot.Value);
        }
    }

    public void AppendPredictedMonsterStateContinuation(StringBuilder text)
    {
        for (int index = 0; index < Enemies.Count; index++)
        {
            Creature creature = Enemies[index];
            text.Append(";MS").Append(index).Append('=')
                .Append(DescribePredictedMonsterState(creature)).Append('/')
                .Append((int)(_deathPhases?.GetValueOrDefault(creature) ?? PredictedDeathPhase.None));
        }
    }

    public static void AppendLiveMonsterStateContinuation(StringBuilder text, IReadOnlyList<Creature> enemies)
    {
        for (int index = 0; index < enemies.Count; index++)
        {
            Creature creature = enemies[index];
            text.Append(";MS").Append(index).Append('=')
                .Append(DescribeLiveMonsterState(creature)).Append('/')
                .Append(LiveDeathPhase(creature));
        }
    }

    private string DescribePredictedMonsterState(Creature creature)
    {
        string type = creature.Monster?.GetType().Name ?? string.Empty;
        return type switch
        {
            "FrogKnight" => Bool("_hasBeetleCharged"),
            "TwoTailedRat" => $"{GetMonsterInt(creature, "_turnsUntilSummonable")},{GetMonsterInt(creature, "_callForBackupCount")}",
            "Fabricator" => FabricatorSpawnId(GetFabricatorLastSpawn(creature)),
            "ToughEgg" => Bool("_isHatched"),
            "WaterfallGiant" when _steamEruptionPhases?.TryGetValue(creature, out var phase) == true =>
                $"{phase},{_steamEruptionDamage?.GetValueOrDefault(creature) ?? 0}",
            "TestSubject" => $"{GetMonsterInt(creature, "_respawns")},{GetMonsterInt(creature, "_extraMultiClawCount")}",
            "Tunneler" => Bool("_isStunned"),
            "LagavulinMatriarch" or "SlumberingBeetle" => Bool("_isAwake"),
            "Queen" => Bool("_hasAmalgamDied"),
            _ => "-",
        };

        string Bool(string name) => GetMonsterBool(creature, name) ? "1" : "0";
    }

    private static string DescribeLiveMonsterState(Creature creature)
    {
        MonsterModel monster = creature.Monster!;
        return monster.GetType().Name switch
        {
            "FrogKnight" => Bool("_hasBeetleCharged"),
            "TwoTailedRat" => $"{MonsterValueReader.ReadInt(monster, "_turnsUntilSummonable")},{MonsterValueReader.ReadInt(monster, "_callForBackupCount")}",
            "Fabricator" => (MonsterValueReader.ReadObject(monster, "_lastSpawned") as MonsterModel)?.Id.Entry ?? "-",
            "ToughEgg" => Bool("_isHatched"),
            "WaterfallGiant" when monster is MegaCrit.Sts2.Core.Models.Monsters.WaterfallGiant giant && LiveSteamPhase(giant) is { } phase =>
                $"{phase},{(phase == SteamEruptionPhase.Explode ? giant._steamEruptionDamage : 0)}",
            "TestSubject" => $"{MonsterValueReader.ReadInt(monster, "_respawns")},{MonsterValueReader.ReadInt(monster, "_extraMultiClawCount")}",
            "Tunneler" => Bool("_isStunned"),
            "LagavulinMatriarch" or "SlumberingBeetle" => Bool("_isAwake"),
            "Queen" => Bool("_hasAmalgamDied"),
            _ => "-",
        };

        string Bool(string name) => MonsterValueReader.ReadBool(monster, name) ? "1" : "0";
    }

    private static int LiveDeathPhase(Creature creature)
    {
        if (creature.CurrentHp > 0)
            return (int)PredictedDeathPhase.None;
        if (creature.Monster is MegaCrit.Sts2.Core.Models.Monsters.TestSubject)
        {
            var adaptable = creature.GetPower<AdaptablePower>();
            return adaptable?.GetInternalData<AdaptablePower.Data>().isReviving == true
                ? (int)PredictedDeathPhase.Reviving : (int)PredictedDeathPhase.PermanentlyDead;
        }
        string move = creature.Monster?.NextMove.Id ?? string.Empty;
        // Reattach's final-death hook leaves the old DEAD/REATTACH move (and
        // private animation flag) on segments already waiting to revive. Its
        // actual revival contract requires another living Reattach owner.
        // Project that contract for both root capture and continuation checks;
        // a stale move label is not evidence of a remaining revival.
        if (move is "DEAD_MOVE" or "REATTACH_MOVE"
            && creature.HasPower<ReattachPower>()
            && (creature.CombatState
                    ?? throw new InvalidOperationException("重新接合的死亡阶段缺少所属战斗。"))
                .GetTeammatesOf(creature)
                .Where(other => other != creature
                    && other.HasPower<ReattachPower>())
                .All(static other => other.IsDead))
        {
            return (int)PredictedDeathPhase.PermanentlyDead;
        }
        return move is "RESPAWN_MOVE" or "REVIVE_MOVE" or "DEAD_MOVE" or "REATTACH_MOVE"
            ? (int)PredictedDeathPhase.Reviving
            : (int)PredictedDeathPhase.PermanentlyDead;
    }

    private static string FabricatorSpawnId(int value)
        => value switch
        {
            1 => "GUARDBOT",
            2 => "NOISEBOT",
            3 => "ZAPBOT",
            4 => "STABBOT",
            _ => "-",
        };
}
