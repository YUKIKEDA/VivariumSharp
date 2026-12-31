using System.Collections;
using System.Collections.Immutable;

namespace VivariumSharp.Generator;

/// <summary>
/// Roslyn 増分ジェネレーターのキャッシュキー向けに構造的等価比較を提供する不変配列ラッパーです。
/// </summary>
internal readonly struct EquatableArray<T> : IEquatable<EquatableArray<T>>, IEnumerable<T>
    where T : IEquatable<T>
{
    private readonly T[]? _array;

    public EquatableArray(ImmutableArray<T> array)
    {
        _array = array.IsDefaultOrEmpty ? [] : [.. array];
    }

    public ReadOnlySpan<T> AsSpan() => _array ?? [];
    public int Length => _array?.Length ?? 0;
    public T this[int index] => _array![index];

    public bool Equals(EquatableArray<T> other)
    {
        ReadOnlySpan<T> a = AsSpan();
        ReadOnlySpan<T> b = other.AsSpan();
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++)
        {
            if (!EqualityComparer<T>.Default.Equals(a[i], b[i])) return false;
        }
        return true;
    }

    public override bool Equals(object? obj) => obj is EquatableArray<T> other && Equals(other);

    public override int GetHashCode()
    {
        unchecked
        {
            int hash = 17;
            foreach (T item in AsSpan())
            {
                hash = (hash * 31) ^ (item is null ? 0 : item.GetHashCode());
            }
            return hash;
        }
    }

    public IEnumerator<T> GetEnumerator() => ((IEnumerable<T>)(_array ?? [])).GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
