using System.Buffers;

namespace VivariumSharp;

/// <summary>
/// 共有メモリリースの生ポインタを <see cref="Memory{T}"/> として安全に公開する <see cref="MemoryManager{T}"/> 実装です。
/// </summary>
/// <typeparam name="T">アンマネージ要素型。</typeparam>
internal sealed unsafe class UnmanagedLeaseMemoryManager<T> : MemoryManager<T> where T : unmanaged
{
    /// <summary>ピン解除コールバック。</summary>
    private readonly Action _releasePin;
    /// <summary>共有メモリ先頭生ポインタ。</summary>
    private readonly byte* _basePtr;
    /// <summary>要素数。</summary>
    private readonly int _elementCount;
    /// <summary>二重破棄防止用フラグ。</summary>
    private int _disposed;
    /// <summary>所有参照（初期値 1）とアクティブ <see cref="MemoryHandle"/> ピン数の合計。</summary>
    private int _refCount = 1;

    /// <summary>生ポインタと解放コールバックでマネージャーを初期化します。</summary>
    public UnmanagedLeaseMemoryManager(byte* basePtr, int elementCount, Action releasePin)
    {
        _basePtr = basePtr;
        _elementCount = elementCount;
        _releasePin = releasePin;
    }

    /// <summary>既に破棄済みかどうかを取得します。</summary>
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <inheritdoc />
    public override Span<T> GetSpan()
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        if (_elementCount == 0)
        {
            // 0 要素時は null ポインタから Span を生成せず Empty を返します。
            return Span<T>.Empty;
        }
        return new Span<T>(_basePtr, _elementCount);
    }

    /// <inheritdoc />
    public override MemoryHandle Pin(int elementIndex = 0)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        if ((uint)elementIndex > (uint)_elementCount)
        {
            throw new ArgumentOutOfRangeException(nameof(elementIndex));
        }

        // Dispose と並行しても早期解放が起きないよう参照カウントを CAS で加算します。
        while (true)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            int current = Volatile.Read(ref _refCount);
            ObjectDisposedException.ThrowIf(current <= 0, this);
            if (Interlocked.CompareExchange(ref _refCount, current + 1, current) == current)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    ReleaseRef();
                    throw new ObjectDisposedException(nameof(UnmanagedLeaseMemoryManager<T>));
                }
                break;
            }
        }

        byte* ptr = _basePtr is null ? null : _basePtr + ((nuint)elementIndex * (nuint)sizeof(T));
        return new MemoryHandle(ptr, pinnable: this);
    }

    /// <inheritdoc />
    public override void Unpin() => ReleaseRef();

    /// <summary>参照カウントを 1 減算し、最後の所有／ピン参照が外れた時点でのみリースを解放します。</summary>
    private void ReleaseRef()
    {
        if (Interlocked.Decrement(ref _refCount) == 0)
        {
            _releasePin();
        }
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        // OS マッピングの参照カウントは所有参照と全 Unpin の完了後に 1 度だけデクリメントします。
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            ReleaseRef();
        }
    }
}

/// <summary>
/// ピン留めされたゼロコピー共有メモリバイト領域へのビューを提供します。
/// </summary>
/// <remarks>
/// <see cref="AsSpan"/> および <see cref="AsMemory"/> が返すビューは <see cref="Dispose"/> 呼び出し前まで有効です。
/// </remarks>
public sealed unsafe class SharedBlob : IDisposable
{
    /// <summary>生ポインタを <see cref="Memory{T}"/> として管理するラッパー。</summary>
    private readonly UnmanagedLeaseMemoryManager<byte> _manager;
    /// <summary>論理バッファ長（バイト）。</summary>
    private readonly int _length;

    /// <summary>共有メモリバイトビューを初期化します。</summary>
    internal SharedBlob(BlobRef descriptor, byte* ptr, long byteLength, Action releasePin)
    {
        bool succeeded = false;
        try
        {
            if (byteLength < 0 || byteLength > int.MaxValue)
            {
                throw new VivariumRpcException(
                    VivariumErrorCodes.SharedMemoryError,
                    $"SharedBlob の長さ（{byteLength} バイト）がサポート範囲（0〜{int.MaxValue}）を超えています。");
            }
            Descriptor = descriptor;
            _length = (int)byteLength;
            _manager = new UnmanagedLeaseMemoryManager<byte>(ptr, _length, releasePin);
            succeeded = true;
        }
        finally
        {
            // 初期化失敗時は既に取得済みのピン参照を必ず 1 回解放します。
            if (!succeeded)
            {
                releasePin();
            }
        }
    }

    /// <summary>この共有メモリバッファを表すワイヤ記述子を取得します。</summary>
    public BlobRef Descriptor { get; }

    /// <summary>Python ゲスト側で読み取り専用扱いとするかどうかを取得します。</summary>
    public bool ReadOnly => Descriptor.ReadOnly;

    /// <summary>論理バッファ長（バイト）を取得します。</summary>
    public int Length => _length;

    /// <summary>ゼロコピーの可変 <see cref="Span{T}"/> を返します。</summary>
    /// <exception cref="ObjectDisposedException">既に破棄されている場合。</exception>
    public Span<byte> AsSpan()
    {
        ObjectDisposedException.ThrowIf(_manager.IsDisposed, this);
        return _manager.GetSpan();
    }

    /// <summary>ゼロコピーの読み取り専用 <see cref="ReadOnlySpan{T}"/> を返します。</summary>
    /// <exception cref="ObjectDisposedException">既に破棄されている場合。</exception>
    public ReadOnlySpan<byte> AsReadOnlySpan() => AsSpan();

    /// <summary><see langword="async"/> メソッド境界を跨げるゼロコピーの <see cref="Memory{T}"/> を返します。</summary>
    /// <exception cref="ObjectDisposedException">既に破棄されている場合。</exception>
    public Memory<byte> AsMemory()
    {
        ObjectDisposedException.ThrowIf(_manager.IsDisposed, this);
        return _manager.Memory;
    }

    /// <summary><see langword="async"/> メソッド境界を跨げるゼロコピーの読み取り専用 <see cref="ReadOnlyMemory{T}"/> を返します。</summary>
    /// <exception cref="ObjectDisposedException">既に破棄されている場合。</exception>
    public ReadOnlyMemory<byte> AsReadOnlyMemory() => AsMemory();

    /// <inheritdoc />
    public void Dispose() => ((IDisposable)_manager).Dispose();
}
