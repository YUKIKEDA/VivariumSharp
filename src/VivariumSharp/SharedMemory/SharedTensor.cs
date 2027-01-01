namespace VivariumSharp;

/// <summary>
/// ピン留めされたゼロコピー共有メモリテンソルへの型付きビューを提供します。
/// </summary>
/// <typeparam name="T">DLPack 互換のアンマネージ要素型。</typeparam>
/// <remarks>
/// <see cref="AsSpan"/> および <see cref="AsMemory"/> が返すビューは <see cref="Dispose"/> 呼び出し前まで有効です。
/// </remarks>
public sealed unsafe class SharedTensor<T> : IDisposable where T : unmanaged
{
    /// <summary>生ポインタを <see cref="Memory{T}"/> として管理するラッパー。</summary>
    private readonly UnmanagedLeaseMemoryManager<T> _manager;
    /// <summary>テンソル総要素数。</summary>
    private readonly int _elementCount;

    /// <summary>dtype・アラインメント・連続性を検証して共有メモリテンソルビューを初期化します。</summary>
    internal SharedTensor(TensorRef descriptor, byte* ptr, long byteLength, Action releasePin)
    {
        bool succeeded = false;
        try
        {
            // 型不一致や未対応型（NotSupportedException 等）でも既に取得済みのピン参照を 1 回だけ解放します。
            string expected = TensorDtypes.FromType<T>();
            if (!string.Equals(descriptor.Dtype, expected, StringComparison.Ordinal))
            {
                throw new VivariumRpcException(
                    VivariumErrorCodes.SharedMemoryError,
                    $"テンソルの dtype '{descriptor.Dtype}' は型 '{typeof(T).Name}'（期待値 '{expected}'）と一致しません。");
            }

            int elemSize = sizeof(T);
            if (byteLength > 0 && ((nuint)ptr % (nuint)elemSize) != 0)
            {
                throw new VivariumRpcException(
                    VivariumErrorCodes.SharedMemoryError,
                    $"テンソル領域のアラインメントが型 '{typeof(T).Name}'（{elemSize} バイト）に合致しません。");
            }

            int count = ValidateContiguousAndCount(descriptor, byteLength, elemSize);
            Descriptor = descriptor;
            _elementCount = count;
            _manager = new UnmanagedLeaseMemoryManager<T>(ptr, count, releasePin);
            succeeded = true;
        }
        finally
        {
            if (!succeeded)
            {
                releasePin();
            }
        }
    }

    /// <summary>この共有メモリテンソルを表すワイヤ記述子を取得します。</summary>
    public TensorRef Descriptor { get; }

    /// <summary>テンソルの総要素数を取得します。</summary>
    public int ElementCount => _elementCount;

    /// <summary>ゼロコピーの可変 <see cref="Span{T}"/> を返します。</summary>
    /// <exception cref="ObjectDisposedException">既に破棄されている場合。</exception>
    public Span<T> AsSpan()
    {
        ObjectDisposedException.ThrowIf(_manager.IsDisposed, this);
        return _manager.GetSpan();
    }

    /// <summary>ゼロコピーの読み取り専用 <see cref="ReadOnlySpan{T}"/> を返します。</summary>
    /// <exception cref="ObjectDisposedException">既に破棄されている場合。</exception>
    public ReadOnlySpan<T> AsReadOnlySpan() => AsSpan();

    /// <summary><see langword="async"/> メソッド境界を跨げるゼロコピーの <see cref="Memory{T}"/> を返します。</summary>
    /// <exception cref="ObjectDisposedException">既に破棄されている場合。</exception>
    public Memory<T> AsMemory()
    {
        ObjectDisposedException.ThrowIf(_manager.IsDisposed, this);
        return _manager.Memory;
    }

    /// <summary><see langword="async"/> メソッド境界を跨げるゼロコピーの読み取り専用 <see cref="ReadOnlyMemory{T}"/> を返します。</summary>
    /// <exception cref="ObjectDisposedException">既に破棄されている場合。</exception>
    public ReadOnlyMemory<T> AsReadOnlyMemory() => AsMemory();

    /// <inheritdoc />
    public void Dispose() => ((IDisposable)_manager).Dispose();

    /// <summary>C 連続レイアウトと境界バイト数を検証し、総要素数を返します。</summary>
    private static int ValidateContiguousAndCount(
        TensorRef descriptor,
        long byteLength,
        int elemSize)
    {
        if (descriptor.Shape.Length != descriptor.ByteStrides.Length)
        {
            throw new VivariumRpcException(
                VivariumErrorCodes.SharedMemoryError,
                "テンソルの shape と byteStrides の長さが一致しません。");
        }

        bool hasZero = false;
        for (int i = 0; i < descriptor.Shape.Length; i++)
        {
            long dim = descriptor.Shape[i];
            if (dim < 0)
            {
                throw new VivariumRpcException(
                    VivariumErrorCodes.SharedMemoryError,
                    $"テンソル次元 {i} が負の値（{dim}）です。");
            }
            if (dim == 0)
            {
                hasZero = true;
            }
        }
        if (hasZero)
        {
            // 0 要素テンソルは外側次元の乗算オーバーフローを避けて即座に 0 要素と確定します。
            return 0;
        }

        try
        {
            // 最内次元から expectedStride を積み上げ、row-major 連続性とオーバーフローを同時検査します。
            long expectedStride = elemSize;
            long count = 1;
            for (int i = descriptor.Shape.Length - 1; i >= 0; i--)
            {
                long dim = descriptor.Shape[i];
                if (dim > 1 && descriptor.ByteStrides[i] != expectedStride)
                {
                    throw new VivariumRpcException(
                        VivariumErrorCodes.SharedMemoryError,
                        "テンソルは C 連続（row-major）レイアウトである必要があります。");
                }
                checked
                {
                    count *= dim;
                    if (i > 0)
                    {
                        expectedStride *= dim;
                    }
                }
            }

            long neededBytes = checked(count * elemSize);
            if (neededBytes > byteLength)
            {
                throw new VivariumRpcException(
                    VivariumErrorCodes.SharedMemoryError,
                    "テンソルの必要バイト数がバッキング共有メモリ長を超えています。");
            }
            return checked((int)count);
        }
        catch (OverflowException ex)
        {
            throw new VivariumRpcException(
                VivariumErrorCodes.SharedMemoryError,
                "テンソル要素数の検証でオーバーフローが発生しました。",
                innerException: ex);
        }
    }
}
