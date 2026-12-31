using System.Collections;
using System.Collections.Immutable;

namespace VivariumSharp.Generator;

/// <summary>
/// Roslyn 増分ジェネレーターのキャッシュキー向けに構造的等価比較を提供する不変配列ラッパーです。
/// </summary>
internal readonly struct EquatableArray<T> : IEquatable<EquatableArray<T>>, IEnumerable<T>
    where T : IEquatable<T>
{
    /// <summary>内部格納配列。</summary>
    private readonly T[]? _array;

    /// <summary>不変配列から値を複製して初期化します。</summary>
    public EquatableArray(ImmutableArray<T> array)
    {
        _array = array.IsDefaultOrEmpty ? [] : [.. array];
    }

    /// <summary>要素の読み取り専用スパンを返します。</summary>
    public ReadOnlySpan<T> AsSpan() => _array ?? [];
    /// <summary>要素数を取得します。</summary>
    public int Length => _array?.Length ?? 0;
    /// <summary>指定インデックスの要素を取得します。</summary>
    public T this[int index] => _array![index];

    /// <inheritdoc />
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

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is EquatableArray<T> other && Equals(other);

    /// <inheritdoc />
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

    /// <inheritdoc />
    public IEnumerator<T> GetEnumerator() => ((IEnumerable<T>)(_array ?? [])).GetEnumerator();
    /// <inheritdoc />
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
