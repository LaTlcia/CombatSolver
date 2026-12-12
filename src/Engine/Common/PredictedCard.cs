using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using System.Runtime.CompilerServices;

namespace CombatSolver.Engine.Common;

internal sealed class PredictedCard
{
    // A COW preview keeps the combat card's identity across hook snapshots. Gameplay
    // clones acquire their own identity when they enter a new prediction wrapper.
    private static readonly ConditionalWeakTable<CardModel, object> CardIdentities = new();

    private sealed class PreviewStorage(CardModel original, CardModel? preview)
    {
        public CardModel Original { get; } = original;
        public CardModel? Preview { get; } = preview;
        public object Identity { get; } = RegisterIdentity(original, preview);
        public volatile bool Shared;

        private static object RegisterIdentity(CardModel original, CardModel? preview)
        {
            object identity = CardIdentities.GetValue(original, static _ => new object());
            if (preview != null && !ReferenceEquals(CardIdentities.GetValue(preview, _ => identity), identity))
                throw new InvalidOperationException("A card preview belongs to a different combat-card identity.");
            return identity;
        }

        private bool _hasCachedFingerprint;
        private ulong _cachedFingerprintFirst;
        private ulong _cachedFingerprintSecond;
        private string? _cachedChoiceKey;

        public bool TryGetCachedFingerprint(out ulong first, out ulong second)
        {
            if (!Volatile.Read(ref _hasCachedFingerprint))
            {
                first = 0;
                second = 0;
                return false;
            }
            first = _cachedFingerprintFirst;
            second = _cachedFingerprintSecond;
            return true;
        }

        public void SetCachedFingerprint(ulong first, ulong second)
        {
            _cachedFingerprintFirst = first;
            _cachedFingerprintSecond = second;
            Volatile.Write(ref _hasCachedFingerprint, true);
        }

        public bool TryGetCachedChoiceKey(out string key)
        {
            string? cached = Volatile.Read(ref _cachedChoiceKey);
            key = cached ?? string.Empty;
            return cached is not null;
        }

        public void SetCachedChoiceKey(string key)
            => Volatile.Write(ref _cachedChoiceKey, key);

        public void InvalidateCaches()
        {
            Volatile.Write(ref _hasCachedFingerprint, false);
            Volatile.Write(ref _cachedChoiceKey, null);
        }
    }

    private PreviewStorage _previewStorage;
    private SimCardPile? _ownerPile;
    private CardMutationObserver? _mutationObserver;
    private int _registrationSlot;
    private bool _observeEveryPreviewMutation;
    private bool _isolateAttachedModelsOnFork;
    internal PredictedCard? DupeSource { get; set; }

    internal PredictedCard GameplayCloneSource => Preview.IsDupe
        ? DupeSource ?? throw new InvalidOperationException("Dupe source was not captured in branch state.")
        : this;

    internal void CaptureDupeSource(Func<CardModel, PredictedCard> resolve)
    {
        if (Preview.IsDupe && DupeSource is null)
            DupeSource = resolve(Preview.DupeOf
                ?? throw new InvalidOperationException("Native dupe has no source card."));
    }

    // Entry inspection belongs to this wrapper, including root cards that need no
    // entry effect. Fork preserves it; Clone starts unchecked. Root membership is
    // frozen for the search, so a checked card never needs another root-set lookup.
    internal bool HasCheckedPowerAfflictionEntry { get; private set; }

    internal bool TryMarkPowerAfflictionEntryChecked()
    {
        if (HasCheckedPowerAfflictionEntry)
            return false;
        HasCheckedPowerAfflictionEntry = true;
        return true;
    }

    public PredictedCard(CardModel original, CardModel? preview = null)
    {
        _previewStorage = new PreviewStorage(original, preview);
    }

    private PredictedCard(PreviewStorage previewStorage)
        => _previewStorage = previewStorage;

    public CardModel Original => _previewStorage.Original;

    public CardModel Preview => _previewStorage.Preview ?? _previewStorage.Original;

    internal SimCardPile? OwnerPile => _ownerPile;

    internal Action? MutationObserver => _mutationObserver?.Changed;

    internal bool HasExternallyMutableAttachedModels => _isolateAttachedModelsOnFork;

    public CardModel MutablePreview
    {
        get
        {
            _ownerPile?.InvalidateCardFingerprint(this);
            if (_observeEveryPreviewMutation)
                NotifyHookListenerStructureChanged();
            CardModel? preview = _previewStorage.Preview;
            if (preview is null)
            {
                preview = PredictionUtils.CloneCardStateForSimulation(_previewStorage.Original);
                _previewStorage = new PreviewStorage(_previewStorage.Original, preview);
                if (!_observeEveryPreviewMutation)
                    NotifyHookListenerStructureChanged();
            }
            else if (_previewStorage.Shared)
            {
                preview = PredictionUtils.CloneCardStateForSimulation(preview);
                _previewStorage = new PreviewStorage(_previewStorage.Original, preview);
                if (!_observeEveryPreviewMutation)
                    NotifyHookListenerStructureChanged();
            }
            else
            {
                _previewStorage.InvalidateCaches();
            }
            return preview;
        }
    }

    internal void MaterializePreview()
    {
        if (_previewStorage.Preview is not null)
            return;
        _previewStorage = new PreviewStorage(
            _previewStorage.Original,
            PredictionUtils.CloneCardStateForSimulation(_previewStorage.Original));
    }

    public static List<PredictedCard> FromCards(IEnumerable<CardModel> cards)
    {
        return cards.Select(card => new PredictedCard(card)).ToList();
    }

    public static PredictedCard FromGenerated(CardModel card)
    {
        return new(card, card);
    }

    public static PredictedCard Create(CardModel canonicalCard, Player player)
    {
        return FromGenerated(PredictionUtils.CreateCard(canonicalCard, player));
    }

    public bool References(object? card)
    {
        return ReferenceEquals(_previewStorage.Original, card)
            || ReferenceEquals(_previewStorage.Preview, card)
            || card is CardModel model && CardIdentities.TryGetValue(model, out object? identity)
                && ReferenceEquals(_previewStorage.Identity, identity);
    }

    // Clones the prediction wrapper state only. Combat effects that generate a gameplay
    // clone of a card should use CombatPredictedCardExtensions.CreateClone instead.
    public PredictedCard Clone()
    {
        return new PredictedCard(_previewStorage.Original, _previewStorage.Preview is { } preview
            ? PredictionUtils.CloneCardStateForSimulation(preview)
            : null)
        {
            _isolateAttachedModelsOnFork = _isolateAttachedModelsOnFork,
            DupeSource = DupeSource,
        };
    }

    internal PredictedCard Fork(PredictionForkContext context)
    {
        if (context.TryRemap(this, out PredictedCard? existing)) return existing!;
        PreviewStorage forkStorage;
        if (_isolateAttachedModelsOnFork)
        {
            CardModel source = _previewStorage.Preview ?? _previewStorage.Original;
            forkStorage = new PreviewStorage(
                _previewStorage.Original,
                PredictionUtils.CloneCardStateForSimulation(source));
        }
        else
        {
            _previewStorage.Shared = true;
            forkStorage = _previewStorage;
        }
        PredictedCard fork = new(forkStorage)
        {
            _isolateAttachedModelsOnFork = _isolateAttachedModelsOnFork,
            HasCheckedPowerAfflictionEntry = HasCheckedPowerAfflictionEntry,
        };
        context.Register(this, fork);
        if (_mutationObserver is CombatCardRegistration cards)
            context.ForkCardRegistration(cards).FillSlot(_registrationSlot, fork, _observeEveryPreviewMutation);
        fork.DupeSource = DupeSource?.Fork(context);
        return fork;
    }

    internal bool TryGetCachedFingerprint(out ulong first, out ulong second)
    {
        if (_isolateAttachedModelsOnFork || DupeSource is not null)
        {
            first = 0;
            second = 0;
            return false;
        }
        return _previewStorage.TryGetCachedFingerprint(out first, out second);
    }

    internal void SetCachedFingerprint(ulong first, ulong second)
    {
        if (_isolateAttachedModelsOnFork || DupeSource is not null)
            return;
        _previewStorage.SetCachedFingerprint(first, second);
    }

    internal bool TryGetCachedChoiceKey(out string key)
    {
        if (_isolateAttachedModelsOnFork || DupeSource is not null)
        {
            key = string.Empty;
            return false;
        }
        return _previewStorage.TryGetCachedChoiceKey(out key);
    }

    internal void SetCachedChoiceKey(string key)
    {
        if (!_isolateAttachedModelsOnFork && DupeSource is null)
            _previewStorage.SetCachedChoiceKey(key);
    }

    internal void InvalidateCaches()
    {
        _ownerPile?.InvalidateCardFingerprint(this);
        _previewStorage.InvalidateCaches();
    }

    internal void SetOwnerPile(SimCardPile? pile, SimCardPile? membershipChangedPile = null)
    {
        if (!ReferenceEquals(_ownerPile, pile))
        {
            if (_ownerPile is not null && ReferenceEquals(_ownerPile, membershipChangedPile))
                _ownerPile.InvalidateMembershipStateFingerprints();
            else
                _ownerPile?.InvalidateFingerprint();
        }
        _ownerPile = pile;
        if (_isolateAttachedModelsOnFork || DupeSource is not null)
            pile?.DisableFingerprintCache();
        if (ReferenceEquals(pile, membershipChangedPile))
            MutationObserver?.Invoke();
        else
            NotifyHookListenerStructureChanged();
    }

    internal void SetMutationObserver(Action? observer, bool observeEveryPreviewMutation = false)
    {
        _mutationObserver = observer is null ? null : new CardMutationObserver(observer);
        _observeEveryPreviewMutation = observer is not null && observeEveryPreviewMutation;
    }

    internal void BindRegistration(CombatCardRegistration cards, int slot, bool observeEveryPreviewMutation)
    {
        _mutationObserver = cards;
        _registrationSlot = slot;
        _observeEveryPreviewMutation = observeEveryPreviewMutation;
    }

    internal void EnableAttachedModelForkIsolation()
    {
        _isolateAttachedModelsOnFork = true;
        _previewStorage.InvalidateCaches();
        _ownerPile?.DisableFingerprintCache();
        PredictionModModelSupport.RegisterBaseLibCardModifierOwner(Preview);
    }

    // The hook-listener cache contains the preview card object plus its optional attached
    // affliction/enchantment. Ordinary vanilla card-field mutations keep those identities stable
    // and do not require rebuilding a deck-sized listener list. A BaseLib CardModifier can change
    // its opaque DirectModifiers membership during any mutable access, so callers opt back into the
    // conservative per-access invalidation policy while such modifiers are present.
    internal void NotifyHookListenerStructureChanged()
    {
        // A nested query can refill an empty projection before attachment writes
        // finish. Mark this card again so the completed structure is rechecked.
        _ownerPile?.InvalidateHookCardProjection(this);
        MutationObserver?.Invoke();
    }

}

internal class CardMutationObserver(Action? changed)
{
    internal Action? Changed { get; private protected set; } = changed;
}

// Registration order is independent of pile order. Copying each wrapper fills its
// own slot, even if a continuation or a dupe source reaches it before the pile.
internal sealed class CombatCardRegistration : CardMutationObserver, IReadOnlyList<PredictedCard>
{
    private PredictedCard[] _cards;
    private int _missing;

    public int Count { get; private set; }
    public PredictedCard this[int index] => (uint)index < (uint)Count
        ? _cards[index] : throw new ArgumentOutOfRangeException(nameof(index));

    internal CombatCardRegistration(PredictedCard[] cards, Action changed, bool observeEveryMutation)
        : base(changed)
    {
        _cards = cards;
        Count = cards.Length;
        for (int index = 0; index < Count; index++)
            cards[index].BindRegistration(this, index, observeEveryMutation);
    }

    // A generated card enters before a transformed card leaves. Keep one spare slot.
    internal CombatCardRegistration(int count) : base(null)
    {
        _cards = count == 0 ? [] : new PredictedCard[count + 1];
        Count = _missing = count;
    }

    internal void FillSlot(int slot, PredictedCard card, bool observeEveryMutation)
    {
        if ((uint)slot >= (uint)Count || _cards[slot] is not null)
            throw new InvalidOperationException("Combat card has an invalid or duplicate fork slot.");
        _cards[slot] = card;
        _missing--;
        card.BindRegistration(this, slot, observeEveryMutation);
    }

    internal CombatCardRegistration Fork(PredictionForkContext context, Action changed, bool observeEveryMutation)
    {
        var fork = context.ForkCardRegistration(this);
        // Only orphaned registrations, repeated references and pre-mapped cards
        // need a pass. A recursive dupe can fill another slot during this loop.
        for (int index = 0; fork._missing != 0 && index < Count; index++)
        {
            if (fork._cards[index] is not null)
                continue;
            PredictedCard copy = _cards[index].Fork(context);
            if (fork._cards[index] is null)
                fork.FillSlot(index, copy, observeEveryMutation);
            else if (!ReferenceEquals(fork._cards[index], copy))
                throw new InvalidOperationException("Combat-card registration disagrees with the fork mapping.");
        }
        if (fork._missing != 0 || fork.Changed is not null)
            throw new InvalidOperationException("Combat-card registration is incomplete or was forked twice.");
        // Pile attachment during Fork must not invalidate either branch's caches.
        fork.Changed = changed;
        return fork;
    }

    internal int IndexOf(PredictedCard card) => Array.IndexOf(_cards, card, 0, Count);

    internal void Register(PredictedCard card, bool observeEveryMutation)
    {
        if (IndexOf(card) >= 0)
            return;
        if (Count == _cards.Length)
            Array.Resize(ref _cards, Math.Max(4, Count * 2));
        card.BindRegistration(this, Count, observeEveryMutation);
        _cards[Count++] = card;
    }

    internal void Remove(PredictedCard card, bool observeEveryMutation)
    {
        int index = IndexOf(card);
        if (index < 0)
            return;
        card.SetMutationObserver(null);
        Count--;
        for (; index < Count; index++)
        {
            _cards[index] = _cards[index + 1];
            _cards[index].BindRegistration(this, index, observeEveryMutation);
        }
        _cards[Count] = null!;
    }

    public IEnumerator<PredictedCard> GetEnumerator()
    {
        for (int index = 0; index < Count; index++)
            yield return _cards[index];
    }

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}
