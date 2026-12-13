using System.Text;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Combat.History.Entries;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.Models.Orbs;
using MegaCrit.Sts2.Core.ValueProps;
using CombatSolver.Engine.Common;
using CombatSolver.Engine.InCombat.Simulation;

namespace CombatSolver;

internal sealed partial class SimulatedCombatState
{
    // Each native replay has its own started entry. Capture scalar costs before the worker runs.
    private static int CaptureBrightestFlameMaxHpSpent(IEnumerable<CardPlayStartedEntry> entries)
        => entries.Where(entry => entry.CardPlay.Card is BrightestFlame)
            .Sum(entry => entry.CardPlay.Card.DynamicVars.MaxHp.IntValue);

    public int GetCardsDrawnBeforePrediction(Player player)
        => _rootHistory.CardsDrawn.Count(entry => entry.Actor.Player == player);

    internal int GetCardsGeneratedBeforePrediction(Player player)
        => _rootHistory.CardsGenerated.Count(entry => entry.Creator == player);

    internal int GetSadnessGeneratedBeforePrediction(Player player)
        => _rootHistory.CardsGenerated.Count(entry => entry.Creator == player && entry.Card is MegaCrit.Sts2.Core.Models.Cards.Sadness);

    internal int GetLightningChannelsBeforePrediction(Player player)
        => _rootHistory.OrbsChanneled.Count(entry => entry.Actor.Player == player && entry.Orb is LightningOrb);

    internal int GetUnblockedHitsBeforePrediction(Creature owner)
        => _rootHistory.DamageReceived.Count(entry => entry.Receiver == owner && entry.Result.UnblockedDamage > 0);

    internal int GetEtherealPlaysBeforePrediction(Player player)
        => _rootHistory.CardPlaysFinished.Count(entry => entry.CardPlay.Player == player && entry.WasEthereal);

    internal int GetFinishedPlaysBeforePrediction()
        => _rootHistory.CardPlaysFinished.Length;

    internal bool WasCardPlayFinishedBeforePrediction(CardPlay play)
        => _rootHistory.CardPlaysFinished.Any(entry => ReferenceEquals(entry.CardPlay, play));

    public void RecordCardExhausted(Creature actor)
        => (_cardsExhaustedThisTurn ??= [])[actor] = GetCardsExhaustedThisTurn(actor) + 1;

    public void RecordCardDiscarded(Creature actor)
        => (_cardsDiscardedThisTurn ??= [])[actor] = GetCardsDiscardedThisTurn(actor) + 1;

    public void RecordCreatureAttacked(Creature actor)
        => (_creatureAttacksThisTurn ??= [])[actor] = GetCreatureAttacksThisTurn(actor) + 1;

    public void RecordEnergySpent(Player player, int amount)
    {
        if (amount > 0)
            (_energySpentThisTurn ??= [])[player] = GetEnergySpentThisTurn(player) + amount;
    }

    public void AfterEnergySpent(
        CombatPredictionSimulator simulator,
        PredictedCard card,
        int amount)
        => PowerLifecycleSupport.AfterEnergySpent(simulator, this, card, amount);

    public void AfterStarsSpent(
        CombatPredictionSimulator simulator,
        PredictedCard card,
        int amount)
        => PowerLifecycleSupport.AfterStarsSpent(simulator, this, card, amount);

    public void RecordStarsGained(Player player, int amount)
    {
        if (amount > 0)
            (_starsGainedThisTurn ??= [])[player] = GetStarsGainedThisTurn(player) + amount;
    }

    public void RecordCardDrawn(PredictedCard card, bool fromHandDraw)
    {
        Player player = card.Preview.Owner;
        if (!fromHandDraw)
            (_nonHandDrawsThisTurn ??= [])[player] = GetNonHandDrawsThisTurn(player) + 1;
        if (card.Preview.Type == CardType.Status)
        {
            (_statusCardsDrawnThisTurn ??= [])[player] =
                GetStatusCardsDrawnThisTurn(player) + 1;
        }
    }

    public int GetStatusCardsDrawnThisTurn(Player player)
    {
        if (_statusCardsDrawnThisTurn?.TryGetValue(player, out int value) == true)
            return value;
        value = _rootHistory.CardsDrawn.Count(entry =>
            entry.HappenedThisTurn(this)
            && entry.Actor.Player == player
            && entry.Card.Type == CardType.Status);
        (_statusCardsDrawnThisTurn ??= [])[player] = value;
        return value;
    }

    public static void AppendLiveTurnCardHistory(
        StringBuilder text,
        CombatState combatState,
        Player player)
    {
        int statusCardsDrawn = CombatManager.Instance.History.Entries
            .OfType<CardDrawnEntry>()
            .Count(entry =>
            entry.HappenedThisTurn(combatState)
            && entry.Actor.Player == player
            && entry.Card.Type == CardType.Status);
        int zeroCostAttackStarts = CombatManager.Instance.History.CardPlaysStarted.Count(entry =>
            entry.HappenedThisTurn(combatState)
            && entry.CardPlay.Player == player
            && entry.CardPlay.Card.Type == CardType.Attack
            && entry.CardPlay.Resources.EnergyValue == 0);
        int cardPlayStarts = CombatManager.Instance.History.CardPlaysStarted.Count(entry =>
            entry.HappenedThisTurn(combatState) && entry.CardPlay.Player == player);
        int attackSkillStarts = CombatManager.Instance.History.CardPlaysStarted.Count(entry =>
            entry.HappenedThisTurn(combatState) && entry.CardPlay.Player == player
            && entry.CardPlay.Card.Type is CardType.Attack or CardType.Skill);
        AppendTurnCardHistory(text, statusCardsDrawn, zeroCostAttackStarts, cardPlayStarts, attackSkillStarts);
        text.Append(";FlameHp=").Append(CaptureBrightestFlameMaxHpSpent(CombatManager.Instance.History.CardPlaysStarted));
        text.Append(";AttackStarts=").Append(CombatManager.Instance.History.CardPlaysStarted.Count(entry =>
            entry.HappenedThisTurn(combatState) && entry.CardPlay.Player == player
            && entry.CardPlay.Card.Type == CardType.Attack));
    }

    public void AppendPredictedTurnCardHistory(StringBuilder text, Player player)
    {
        AppendTurnCardHistory(
            text,
            GetStatusCardsDrawnThisTurn(player),
            GetZeroCostAttackStartsThisTurn(player.Creature),
            GetCardPlayStartsThisTurn(player.Creature),
            GetAttackSkillStartsThisTurn(player.Creature));
        text.Append(";FlameHp=").Append(_brightestFlameMaxHpSpent);
        text.Append(";AttackStarts=").Append(GetAttackPlayStartsThisTurn(player.Creature));
    }

    private static void AppendTurnCardHistory(
        StringBuilder text,
        int statusCardsDrawn,
        int zeroCostAttackStarts,
        int cardPlayStarts,
        int attackSkillStarts)
        => text.Append(";Y=")
            .Append(statusCardsDrawn)
            .Append('/')
            .Append(zeroCostAttackStarts)
            .Append('/')
            .Append(cardPlayStarts)
            .Append('/')
            .Append(attackSkillStarts);

    public void AfterCardEnteredCombat(CombatPredictionSimulator simulator, PredictedCard card)
    {
        RegisterGeneratedCombatCard(card);
        foreach (var relic in RelicsOf(card.Preview.Owner).OfType<MegaCrit.Sts2.Core.Models.Relics.GhostSeed>())
            if (!relic.IsMelted)
                CombatSolver.Engine.InCombat.Mirrors.Hooks.Card.GhostSeedMirrors.AfterCardEnteredCombat(relic, card);
        CardModel preview = card.MutablePreview;
        if (preview is Flatten flatten && simulator.State.GetOsty(preview.Owner) is { } osty
            && GetCreatureAttacksThisTurn(osty) > 0)
            flatten.EnergyCost.SetThisTurn(0);
        if (preview.IsClone)
            return;
        Creature owner = preview.Owner.Creature;
        switch (preview)
        {
            case BansheesCry bansheesCry:
            {
                int etherealPlays = simulator.History.Entries
                    .OfType<CombatPredictionCardPlayFinishedEntry>()
                    .Count(entry => entry.WasEthereal && ReferenceEquals(entry.CardPlay.Player, preview.Owner));
                bansheesCry.EnergyCost.AddThisCombat(-etherealPlays * bansheesCry.DynamicVars.Energy.IntValue);
                break;
            }
            case Pinpoint pinpoint:
                pinpoint.EnergyCost.AddThisTurn(-GetSkillCardsPlayedThisTurn(owner));
                break;
            case Stomp stomp:
                stomp.EnergyCost.AddThisTurn(-GetAttacksPlayedThisTurn(owner));
                break;
        }
        NormalizeCardAfflictions(simulator);
    }

    public void AfterCardRemovedFromCombat(PredictedCard card)
        => UnregisterGeneratedCombatCard(card);

    public void AfterHandEmptied(CombatPredictionSimulator simulator, Player player)
        => TriggerRelicsAfterHandEmptied(simulator, player);

    public void RecordDamageReceived(Creature receiver, Creature? dealer, DamageResult result)
    {
        if (result.UnblockedDamage > 0)
        {
            (_unblockedDamageThisTurn ??= []).Add(receiver);
            (_cumulativeHpLost ??= [])[receiver] =
                GetDamageHpLost(receiver) + result.UnblockedDamage;
        }
        if (dealer == null || !result.Props.IsPoweredAttack())
            return;
        (_poweredAttackHitsThisTurn ??= new(_rootCreatures)).ReadOrIncrement(this, dealer, receiver, increment: true);
    }

    /// <summary>
    /// Records HP a heal actually put back. <paramref name="amount"/> is already clamped by max HP, so an
    /// overheal never reaches here and a route cannot be credited for HP it did not restore.
    /// </summary>
    /// <remarks>
    /// This is the counterpart of <see cref="GetCumulativeHpLost"/> on the same axis: cumulative loss is the
    /// gross damage a route took, recovery is how much of it the route bought back. Both only ever grow, so a
    /// route's strategic HP result stays monotonic in the search.
    /// </remarks>
    public void RecordHpRecovered(Creature receiver, int amount)
    {
        if (amount <= 0)
            throw new ArgumentOutOfRangeException(nameof(amount), amount, "生命回复量必须为正数。");
        (_recoveredHp ??= [])[receiver] = GetRecoveredHp(receiver) + amount;
    }

    // Ordering only. Keep full pre-block attack pressure, including lethal overkill.
    public void RecordIncomingAttack(Creature receiver, int amount)
    {
        if (_players.Count > 1 && amount > 0)
            (_incomingAttack ??= [])[receiver] = IncomingAttack(receiver) + amount;
    }

    internal int IncomingAttack(Creature receiver) => _incomingAttack?.GetValueOrDefault(receiver) ?? 0;

    public void RecordDirectKillHpLost(Creature receiver, int amount)
        => (_directKillHpLost ??= [])[receiver] = GetDirectKillHpLost(receiver) + amount;

    public int GetDirectKillHpLost(Creature receiver)
        => _directKillHpLost?.GetValueOrDefault(receiver) ?? 0;

    public int GetCumulativeHpLost(Creature receiver)
        => GetDamageHpLost(receiver) + GetDirectKillHpLost(receiver);

    public int GetDamageHpLost(Creature receiver)
        => _cumulativeHpLost?.GetValueOrDefault(receiver) ?? 0;

    public int GetRecoveredHp(Creature receiver)
        => _recoveredHp?.GetValueOrDefault(receiver) ?? 0;

    public bool HasLostHpThisTurn(Creature receiver)
    {
        if (_unblockedDamageThisTurn?.Contains(receiver) == true)
            return true;
        bool live = _rootHistory.DamageReceived.Any(entry =>
            entry.HappenedThisTurn(this)
            && entry.Receiver == receiver
            && entry.Result.UnblockedDamage > 0);
        if (live)
            (_unblockedDamageThisTurn ??= []).Add(receiver);
        return live;
    }

    public bool WasCardExhaustedThisTurn(Creature actor)
        => GetCardsExhaustedThisTurn(actor) > 0;

    public bool WasDoomAppliedThisTurn(Creature applier)
    {
        if (_doomAppliersThisTurn?.Contains(applier) == true)
            return true;
        bool live = _rootHistory.PowerReceived.Any(entry =>
            entry.HappenedThisTurn(this)
            && entry.Power is DoomPower
            && entry.Applier == applier);
        if (live)
            (_doomAppliersThisTurn ??= []).Add(applier);
        return live;
    }

    private PoweredAttackHits? _poweredAttackHitsThisTurn;

    public int GetPoweredAttackHitsThisTurn(Creature dealer, Creature receiver)
        => (_poweredAttackHitsThisTurn ??= new(_rootCreatures)).ReadOrIncrement(this, dealer, receiver, increment: false);

    private void RemovePoweredAttackHitsDealtBy(Creature dealer)
        => _poweredAttackHitsThisTurn?.RemoveDealer(dealer);

    // Capture visits every root pair. Keep this dense part fixed even when summons
    // enter or leave combat. A missing pair must query history; zero is an explicit hit count.
    private sealed class PoweredAttackHits
    {
        public readonly Creature[] Root;
        public int[] Counts { get; private set; }
        public ForkableDictionary<(Creature Dealer, Creature Receiver), int>? Summons { get; private set; }
        private volatile bool _shared;

        public PoweredAttackHits(IReadOnlySet<Creature> root)
        {
            Root = [.. root];
            Counts = new int[checked(Root.Length * Root.Length)];
            Array.Fill(Counts, -1);
        }

        private PoweredAttackHits(PoweredAttackHits parent)
        {
            Root = parent.Root;
            Counts = parent.Counts;
            _shared = true;
            Summons = parent.Summons?.Fork();
        }

        public PoweredAttackHits Fork()
        {
            _shared = true;
            return new(this);
        }

        private int[] Writable()
        {
            if (_shared)
            {
                Counts = (int[])Counts.Clone();
                _shared = false;
            }
            return Counts;
        }

        private int Slot(Creature creature)
        {
            for (int i = 0; i < Root.Length; i++)
                if (ReferenceEquals(Root[i], creature))
                    return i;
            return -1;
        }

        public int ReadOrIncrement(SimulatedCombatState combat, Creature dealer, Creature receiver, bool increment)
        {
            int row = Slot(dealer);
            int column = row < 0 ? -1 : Slot(receiver);
            int index = column < 0 ? -1 : row * Root.Length + column;
            int value = index >= 0 ? Counts[index] : Summons?.GetValueOrDefault((dealer, receiver), -1) ?? -1;
            if (value < 0)
            {
                value = 0;
                foreach (var entry in combat._rootHistory.DamageReceived)
                    if (entry.HappenedThisTurn(combat) && entry.Dealer == dealer && entry.Receiver == receiver
                        && entry.Result.Props.IsPoweredAttack())
                        value++;
            }
            else if (!increment)
                return value;

            if (increment)
                value++;
            if (index >= 0)
                Writable()[index] = value;
            else
                (Summons ??= [])[(dealer, receiver)] = value;
            return value;
        }

        public void RemoveDealer(Creature dealer)
        {
            int row = Slot(dealer);
            if (row >= 0 && Counts.AsSpan(row * Root.Length, Root.Length).ContainsAnyExcept(-1))
                Writable().AsSpan(row * Root.Length, Root.Length).Fill(-1);
            if (Summons is not { } summons)
                return;
            foreach (var pair in summons)
                if (ReferenceEquals(pair.Key.Dealer, dealer))
                    summons.Remove(pair.Key);
            if (summons.Count == 0)
                Summons = null;
        }
    }

    public int GetCardsDiscardedThisTurn(Creature actor)
    {
        if (_cardsDiscardedThisTurn?.TryGetValue(actor, out int value) == true)
            return value;
        value = _rootHistory.CardsDiscarded.Count(entry =>
            entry.HappenedThisTurn(this) && entry.Actor == actor);
        (_cardsDiscardedThisTurn ??= [])[actor] = value;
        return value;
    }

    public int GetCreatureAttacksThisTurn(Creature actor)
    {
        if (_creatureAttacksThisTurn?.TryGetValue(actor, out int value) == true)
            return value;
        value = _rootHistory.CreatureAttacked.Count(entry =>
            entry.HappenedThisTurn(this) && entry.Actor == actor);
        (_creatureAttacksThisTurn ??= [])[actor] = value;
        return value;
    }

    public int GetEnergySpentThisTurn(Player player)
    {
        if (_energySpentThisTurn?.TryGetValue(player, out int value) == true)
            return value;
        value = _rootHistory.EnergySpent
            .Where(entry => entry.HappenedThisTurn(this) && entry.Actor.Player == player)
            .Sum(entry => entry.Amount);
        (_energySpentThisTurn ??= [])[player] = value;
        return value;
    }

    public int GetStarsGainedThisTurn(Player player)
    {
        if (_starsGainedThisTurn?.TryGetValue(player, out int value) == true)
            return value;
        value = _rootHistory.StarsModified
            .Where(entry => entry.HappenedThisTurn(this)
                && entry.Actor.Player == player
                && entry.Amount > 0)
            .Sum(entry => entry.Amount);
        (_starsGainedThisTurn ??= [])[player] = value;
        return value;
    }

    public int GetNonHandDrawsThisTurn(Player player)
    {
        if (_nonHandDrawsThisTurn?.TryGetValue(player, out int value) == true)
            return value;
        value = 0;
        foreach (var entry in _rootHistory.CardsDrawn)
            if (!entry.FromHandDraw && entry.Actor.Player == player && entry.HappenedThisTurn(this))
                value++;
        (_nonHandDrawsThisTurn ??= [])[player] = value;
        return value;
    }

    internal int GetCardsExhaustedThisTurn(Creature actor)
    {
        if (_cardsExhaustedThisTurn?.TryGetValue(actor, out int value) == true)
            return value;
        value = 0;
        foreach (var entry in _rootHistory.CardsExhausted)
            if (entry.Actor == actor && entry.HappenedThisTurn(this)) value++;
        (_cardsExhaustedThisTurn ??= [])[actor] = value;
        return value;
    }

    private static void AddPoweredAttackHits(
        ref StateFingerprintBuilder fingerprint,
        PoweredAttackHits? values)
    {
        ulong first = 0;
        ulong second = 0;
        int count = 0;
        if (values != null)
        {
            int index = 0;
            foreach (var dealer in values.Root)
                foreach (var receiver in values.Root)
                {
                    int value = values.Counts[index++];
                    if (value >= 0)
                        AddHit(dealer, receiver, value);
                }
            if (values.Summons is { } summons)
                foreach (((Creature dealer, Creature receiver), int value) in summons)
                    AddHit(dealer, receiver, value);
        }
        AddUnordered(ref fingerprint, 'h', count, first, second);

        void AddHit(Creature dealer, Creature receiver, int value)
        {
            StateFingerprintBuilder item = new();
            item.Add(dealer.CombatId ?? uint.MaxValue);
            item.Add(receiver.CombatId ?? uint.MaxValue);
            item.Add(value);
            AddUnorderedItem(item.Finish(), ref first, ref second);
            count++;
        }
    }
}
