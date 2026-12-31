using System.Buffers;

namespace VivariumSharp;

/// <summary>
/// 共有メモリリースの生ポインタを <see cref="Memory{T}"/> として安全に公開する <see cref="MemoryManager{T}"/> 実装です。
/// </summary>
/// <typeparam name="T">アンマネージ要素型。</typeparam>
internal sealed unsafe class UnmanagedLeaseMemoryManager<T> : MemoryManager<T> where T : unmanaged
{
    private readonly Action _releasePin;
    private readonly byte* _basePtr;
    private readonly int _elementCount;
    private int _disposed;

    public UnmanagedLeaseMemoryManager(byte* basePtr, int elementCount, Action releasePin)
    {
        _basePtr = basePtr;
        _elementCount = elementCount;
        _releasePin = releasePin;
    }

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public override Span<T> GetSpan()
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        if (_elementCount == 0)
        {
            return Span<T>.Empty;
        }
        return new Span<T>(_basePtr, _elementCount);
    }

    public override MemoryHandle Pin(int elementIndex = 0)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        if ((uint)elementIndex > (uint)_elementCount)
        {
            throw new ArgumentOutOfRangeException(nameof(elementIndex));
        }
        return new MemoryHandle(_basePtr + ((nuint)elementIndex * (nuint)sizeof(T)));
    }

    public override void Unpin()
    {
    }

    protected override void Dispose(bool disposing)
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _releasePin();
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
    private readonly UnmanagedLeaseMemoryManager<byte> _manager;
    private readonly int _length;

    internal SharedBlob(BlobRef descriptor, byte* ptr, long byteLength, Action releasePin)
    {
        Descriptor = descriptor;
        _length = checked((int)byteLength);
        _manager = new UnmanagedLeaseMemoryManager<byte>(ptr, _length, releasePin);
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
