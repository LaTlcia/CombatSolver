using System.Collections;

namespace CombatSolver;

internal sealed class ForkableList<T> : IReadOnlyList<T>
{
    private sealed class Storage(List<T> values)
    {
        public List<T> Values { get; } = values;
        public volatile bool Shared;
    }

    private Storage _storage;

    public ForkableList()
        : this(new List<T>())
    {
    }

    public ForkableList(IEnumerable<T> values)
        : this(new List<T>(values))
    {
    }

    private ForkableList(List<T> values)
        => _storage = new Storage(values);

    private ForkableList(Storage storage)
        => _storage = storage;

    public int Count => _storage.Values.Count;
    public T this[int index]
    {
        get => _storage.Values[index];
        set
        {
            EnsureWritable();
            _storage.Values[index] = value;
        }
    }

    public ForkableList<T> Fork()
    {
        _storage.Shared = true;
        return new ForkableList<T>(_storage);
    }

    public void Add(T value)
    {
        EnsureWritable();
        _storage.Values.Add(value);
    }

    public void Insert(int index, T value)
    {
        EnsureWritable();
        _storage.Values.Insert(index, value);
    }

    public bool Remove(T value)
    {
        // 未命中的 Remove 不得触发写时复制，所以只有共享存储才需要先探测一次。
        // 独占存储直接删，省掉 Contains + Remove 的双次线性查找。
        if (_storage.Shared)
        {
            if (!_storage.Values.Contains(value))
                return false;
            EnsureWritable();
        }
        return _storage.Values.Remove(value);
    }

    public void RemoveAt(int index)
    {
        EnsureWritable();
        _storage.Values.RemoveAt(index);
    }

    public int IndexOf(T value) => _storage.Values.IndexOf(value);
    public bool Contains(T value) => _storage.Values.Contains(value);
    public List<T>.Enumerator GetEnumerator() => _storage.Values.GetEnumerator();
    IEnumerator<T> IEnumerable<T>.GetEnumerator() => GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    private void EnsureWritable()
    {
        if (!_storage.Shared)
            return;
        _storage = new Storage(new List<T>(_storage.Values));
    }
}

internal sealed class ForkableDictionary<TKey, TValue> : IReadOnlyDictionary<TKey, TValue>
    where TKey : notnull
{
    // The wrapper stays one reference wide. Most combat counters have at most one
    // player and three monsters. The fifth distinct key promotes this storage once.
    private const int Capacity = 4;
    private const int Occupied = -2;
    private const int End = -1;

    [System.Runtime.CompilerServices.InlineArray(Capacity)]
    internal struct Slots
    {
        private (TKey Key, TValue Value, int NextFree) _first;
    }

    internal sealed class Storage(IEqualityComparer<TKey> comparer)
    {
        public readonly IEqualityComparer<TKey> Comparer = comparer;
        public volatile bool Shared;
        public Slots Items;
        public int Count;
        public int FreeHead = End;
        public int Version;
        public Dictionary<TKey, TValue>? Table;

        public Storage Copy()
        {
            var copy = new Storage(Comparer);
            if (Table is not null)
                copy.Table = new Dictionary<TKey, TValue>(Table, Comparer);
            else if (FreeHead == End)
            {
                copy.Items = Items;
                copy.Count = Count;
            }
            else
            {
                // Dictionary(source, comparer) compacts removed slots on COW.
                for (int i = 0; i < Capacity; i++)
                    if (Items[i].NextFree == Occupied)
                        copy.Items[copy.Count++] = Items[i];
            }
            return copy;
        }

        public int Find(TKey key)
        {
            ArgumentNullException.ThrowIfNull(key);
            int length = FreeHead == End ? Count : Capacity;
            for (int i = 0; i < length; i++)
                if (Items[i].NextFree == Occupied && Comparer.Equals(Items[i].Key, key))
                    return i;
            return End;
        }

        public void Insert(TKey key, TValue value)
        {
            if (Count == Capacity)
            {
                var table = new Dictionary<TKey, TValue>(Capacity + 1, Comparer);
                for (int i = 0; i < Capacity; i++)
                    table.Add(Items[i].Key, Items[i].Value);
                table.Add(key, value);
                Table = table;
                Items = default;
            }
            else
            {
                int index = Count;
                if (FreeHead != End)
                {
                    index = FreeHead;
                    FreeHead = Items[index].NextFree;
                }
                Items[index] = (key, value, Occupied);
                Count++;
            }
            Version++;
        }
    }

    private Storage _storage;

    public ForkableDictionary() : this(EqualityComparer<TKey>.Default) { }

    public ForkableDictionary(IEqualityComparer<TKey>? comparer)
        : this(new Storage(comparer ?? EqualityComparer<TKey>.Default)) { }

    private ForkableDictionary(Storage storage) => _storage = storage;

    public int Count => _storage.Table?.Count ?? _storage.Count;
    public IEqualityComparer<TKey> Comparer => _storage.Comparer;
    public IEnumerable<TKey> Keys => _storage.Table is { } table
        ? table.Keys : Project(_storage, static pair => pair.Key);
    public IEnumerable<TValue> Values => _storage.Table is { } table
        ? table.Values : Project(_storage, static pair => pair.Value);

    private static IEnumerable<T> Project<T>(Storage storage, Func<KeyValuePair<TKey, TValue>, T> select)
    {
        using var iterator = new Enumerator(storage);
        while (iterator.MoveNext())
            yield return select(iterator.Current);
    }

    public TValue this[TKey key]
    {
        get => TryGetValue(key, out var value) ? value
            : throw new KeyNotFoundException($"The given key '{key}' was not present in the dictionary.");
        set => Write(key, value, add: false);
    }

    public ForkableDictionary<TKey, TValue> Fork()
    {
        _storage.Shared = true;
        return new ForkableDictionary<TKey, TValue>(_storage);
    }

    public void Add(TKey key, TValue value) => Write(key, value, add: true);

    private void Write(TKey key, TValue value, bool add)
    {
        var storage = Writable();
        if (storage.Table is { } table)
        {
            int count = table.Count;
            if (add) table.Add(key, value);
            else table[key] = value;
            if (table.Count != count) storage.Version++;
            return;
        }
        int index = storage.Find(key);
        if (index < 0)
            storage.Insert(key, value);
        else if (add)
            throw new ArgumentException($"An item with the same key has already been added. Key: {key}");
        else
            storage.Items[index].Value = value;
    }

    public bool Remove(TKey key)
    {
        if (_storage.Shared && !ContainsKey(key))
            return false;
        var storage = Writable();
        if (storage.Table is { } table)
            return table.Remove(key);
        int index = storage.Find(key);
        if (index < 0)
            return false;
        storage.Items[index] = (default!, default!, storage.FreeHead);
        storage.FreeHead = index;
        storage.Count--;
        return true;
    }

    public void Clear()
    {
        if (Count == 0)
            return;
        if (_storage.Shared)
            _storage = new Storage(Comparer);
        else if (_storage.Table is { } table)
            table.Clear();
        else
        {
            _storage.Items = default;
            _storage.FreeHead = End;
            _storage.Count = 0;
        }
    }

    public bool ContainsKey(TKey key) => _storage.Table?.ContainsKey(key) ?? _storage.Find(key) >= 0;

    public bool TryGetValue(TKey key, out TValue value)
    {
        if (_storage.Table is { } table)
            return table.TryGetValue(key, out value!);
        int index = _storage.Find(key);
        value = index >= 0 ? _storage.Items[index].Value : default!;
        return index >= 0;
    }

    public TValue GetValueOrDefault(TKey key) => GetValueOrDefault(key, default!);

    public TValue GetValueOrDefault(TKey key, TValue defaultValue)
        => TryGetValue(key, out var value) ? value : defaultValue;

    public Enumerator GetEnumerator() => new(_storage);
    IEnumerator<KeyValuePair<TKey, TValue>> IEnumerable<KeyValuePair<TKey, TValue>>.GetEnumerator() => GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    private Storage Writable() => _storage.Shared ? _storage = _storage.Copy() : _storage;

    public struct Enumerator : IEnumerator<KeyValuePair<TKey, TValue>>
    {
        private readonly Storage _source;
        private readonly int _version;
        private Dictionary<TKey, TValue>.Enumerator _table;
        private int _index;
        private bool _valid;

        internal Enumerator(Storage source)
        {
            _source = source;
            _version = source.Version;
            _table = source.Table?.GetEnumerator() ?? default;
        }

        public KeyValuePair<TKey, TValue> Current { get; private set; }
        object IEnumerator.Current => _valid ? Current : throw new InvalidOperationException();

        public bool MoveNext()
        {
            CheckVersion();
            if (_source.Table is not null)
            {
                _valid = _table.MoveNext();
                Current = _table.Current;
                return _valid;
            }
            int length = _source.FreeHead == End ? _source.Count : Capacity;
            while (_index < length)
            {
                ref var item = ref _source.Items[_index++];
                if (item.NextFree != Occupied)
                    continue;
                Current = new(item.Key, item.Value);
                return _valid = true;
            }
            Current = default;
            return _valid = false;
        }

        private readonly void CheckVersion()
        {
            if (_version != _source.Version)
                throw new InvalidOperationException("Collection was modified; enumeration operation may not execute.");
        }

        void IEnumerator.Reset()
        {
            CheckVersion();
            this = new Enumerator(_source);
        }

        public void Dispose() => _table.Dispose();
    }
}

internal sealed class ForkableSet<T> : ISet<T>, IReadOnlySet<T>
{
    private sealed class Storage(HashSet<T> values)
    {
        public HashSet<T> Values { get; } = values;
        public volatile bool Shared;
    }

    private Storage _storage;

    public ForkableSet()
        : this(new HashSet<T>())
    {
    }

    public ForkableSet(IEqualityComparer<T> comparer)
        : this(new HashSet<T>(comparer))
    {
    }

    public ForkableSet(IEnumerable<T> values)
        : this(new HashSet<T>(values))
    {
    }

    private ForkableSet(HashSet<T> values)
    {
        _storage = new Storage(values);
    }

    private ForkableSet(Storage storage)
    {
        _storage = storage;
    }

    public int Count => _storage.Values.Count;
    public bool IsReadOnly => false;
    public IEqualityComparer<T> Comparer => _storage.Values.Comparer;

    public ForkableSet<T> Fork()
    {
        _storage.Shared = true;
        return new ForkableSet<T>(_storage);
    }

    public bool Add(T value)
    {
        // 重复的 Add 不得触发写时复制，所以只有共享存储才需要先探测一次。
        // 独占存储直接加，省掉 Contains + Add 的双次哈希查找。
        if (_storage.Shared)
        {
            if (_storage.Values.Contains(value))
                return false;
            EnsureWritable();
        }
        return _storage.Values.Add(value);
    }

    void ICollection<T>.Add(T item) => Add(item);

    public bool Remove(T value)
    {
        // 未命中的 Remove 不得触发写时复制，所以只有共享存储才需要先探测一次。
        if (_storage.Shared)
        {
            if (!_storage.Values.Contains(value))
                return false;
            EnsureWritable();
        }
        return _storage.Values.Remove(value);
    }

    public void Clear()
    {
        if (_storage.Values.Count == 0)
            return;
        EnsureWritable();
        _storage.Values.Clear();
    }

    public bool Contains(T item) => _storage.Values.Contains(item);
    public void CopyTo(T[] array, int arrayIndex) => _storage.Values.CopyTo(array, arrayIndex);
    public void ExceptWith(IEnumerable<T> other)
    {
        EnsureWritable();
        _storage.Values.ExceptWith(other);
    }
    public void IntersectWith(IEnumerable<T> other)
    {
        EnsureWritable();
        _storage.Values.IntersectWith(other);
    }
    public bool IsProperSubsetOf(IEnumerable<T> other) => _storage.Values.IsProperSubsetOf(other);
    public bool IsProperSupersetOf(IEnumerable<T> other) => _storage.Values.IsProperSupersetOf(other);
    public bool IsSubsetOf(IEnumerable<T> other) => _storage.Values.IsSubsetOf(other);
    public bool IsSupersetOf(IEnumerable<T> other) => _storage.Values.IsSupersetOf(other);
    public bool Overlaps(IEnumerable<T> other) => _storage.Values.Overlaps(other);
    public bool SetEquals(IEnumerable<T> other) => _storage.Values.SetEquals(other);
    public void SymmetricExceptWith(IEnumerable<T> other)
    {
        EnsureWritable();
        _storage.Values.SymmetricExceptWith(other);
    }
    public void UnionWith(IEnumerable<T> other)
    {
        EnsureWritable();
        _storage.Values.UnionWith(other);
    }
    public HashSet<T>.Enumerator GetEnumerator() => _storage.Values.GetEnumerator();
    IEnumerator<T> IEnumerable<T>.GetEnumerator() => GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    private void EnsureWritable()
    {
        if (!_storage.Shared)
            return;
        _storage = new Storage(new HashSet<T>(_storage.Values, _storage.Values.Comparer));
    }
}
