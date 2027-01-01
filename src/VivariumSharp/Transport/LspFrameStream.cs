using System.Buffers;
using System.Globalization;
using System.Text;

namespace VivariumSharp.Transport;

/// <summary>
/// LSP 互換の <c>Content-Length</c> ヘッダー付き UTF-8 フレームを読み書きします。
/// </summary>
internal sealed class LspFrameStream : IAsyncDisposable
{
    /// <summary>許可するヘッダー最大サイズ（16 KiB）。</summary>
    private const int MaxHeaderBytes = 16 * 1024;
    /// <summary>下位の双方向バイトストリーム。</summary>
    private readonly Stream _stream;
    /// <summary>フレーム本文の最大バイト数。</summary>
    private readonly int _maxFrameBytes;
    /// <summary>読み取りバッファ。</summary>
    private readonly byte[] _readBuffer = new byte[16 * 1024];
    /// <summary>読み取りバッファの現在位置。</summary>
    private int _readPos;
    /// <summary>読み取りバッファ内の有効バイト長。</summary>
    private int _readLen;
    /// <summary>ヘッダーと本文のインターリーブ送信を防ぐ排他ロック。</summary>
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    /// <summary>破棄済みフラグ（0/1）。</summary>
    private int _disposed;

    /// <summary>ストリームとフレームサイズ上限を指定して初期化します。</summary>
    public LspFrameStream(Stream stream, int maxFrameBytes)
    {
        _stream = stream;
        _maxFrameBytes = maxFrameBytes <= 0 ? VivariumHostOptions.DefaultMaxFrameBytes : maxFrameBytes;
    }

    /// <summary>
    /// 次のフレーム本文を読み込みます。ストリーム終端（EOF）では <see langword="null"/> を返します。
    /// </summary>
    public async ValueTask<byte[]?> ReadFrameAsync(CancellationToken cancellationToken)
    {
        using var headerMs = new MemoryStream(64);
        int matched = 0;
        while (true)
        {
            int b = await ReadByteAsync(cancellationToken).ConfigureAwait(false);
            if (b < 0)
            {
                if (headerMs.Length == 0)
                {
                    return null;
                }
                throw new EndOfStreamException("フレームヘッダー受信中にストリームが終了しました。");
            }

            if (headerMs.Length >= MaxHeaderBytes)
            {
                throw new InvalidDataException($"フレームヘッダーが上限（{MaxHeaderBytes} バイト）を超えました。");
            }

            headerMs.WriteByte((byte)b);
            // "\r\n\r\n" を検出してヘッダー終端を確定します。
            matched = (matched, b) switch
            {
                (0, '\r') => 1,
                (1, '\n') => 2,
                (2, '\r') => 3,
                (3, '\n') => 4,
                (_, '\r') => 1,
                _ => 0,
            };
            if (matched == 4)
            {
                break;
            }
        }

        string headerText = Encoding.ASCII.GetString(headerMs.GetBuffer(), 0, (int)headerMs.Length);
        int contentLength = ParseContentLength(headerText);
        if (contentLength < 0 || contentLength > _maxFrameBytes)
        {
            throw new InvalidDataException(
                $"フレームサイズ（{contentLength}）が上限（{_maxFrameBytes}）を超えています。");
        }

        byte[] payload = new byte[contentLength];
        await ReadExactAsync(payload, cancellationToken).ConfigureAwait(false);
        return payload;
    }

    /// <summary>
    /// 単一フレームをアトミックに書き込みます。
    /// </summary>
    public async ValueTask WriteFrameAsync(ReadOnlyMemory<byte> body, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        string header = $"Content-Length: {body.Length}\r\n\r\n";
        int headerByteCount = Encoding.ASCII.GetByteCount(header);
        byte[] headerBytes = ArrayPool<byte>.Shared.Rent(headerByteCount);
        try
        {
            Encoding.ASCII.GetBytes(header, headerBytes);
            await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                await _stream.WriteAsync(headerBytes.AsMemory(0, headerByteCount), cancellationToken).ConfigureAwait(false);
                if (!body.IsEmpty)
                {
                    await _stream.WriteAsync(body, cancellationToken).ConfigureAwait(false);
                }
                await _stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(headerBytes);
        }
    }

    /// <summary>下位ストリームを排他ロックごと破棄します。</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        // 先に下位ストリームを閉じて進行中 I/O を中断してから書き込みロックを安全に破棄します。
        await _stream.DisposeAsync().ConfigureAwait(false);
        await _writeLock.WaitAsync().ConfigureAwait(false);
        _writeLock.Dispose();
    }

    /// <summary>バッファから 1 バイトを読み込み、必要なら下位ストリームから補充します。</summary>
    private async ValueTask<int> ReadByteAsync(CancellationToken cancellationToken)
    {
        if (_readPos >= _readLen)
        {
            _readLen = await _stream.ReadAsync(_readBuffer, cancellationToken).ConfigureAwait(false);
            _readPos = 0;
            if (_readLen == 0)
            {
                return -1;
            }
        }
        return _readBuffer[_readPos++];
    }

    /// <summary>指定長ちょうどを埋めるまで読み取ります。</summary>
    private async ValueTask ReadExactAsync(byte[] destination, CancellationToken cancellationToken)
    {
        int offset = 0;
        int buffered = Math.Min(_readLen - _readPos, destination.Length);
        if (buffered > 0)
        {
            Buffer.BlockCopy(_readBuffer, _readPos, destination, 0, buffered);
            _readPos += buffered;
            offset += buffered;
        }
        while (offset < destination.Length)
        {
            int n = await _stream.ReadAsync(destination.AsMemory(offset), cancellationToken).ConfigureAwait(false);
            if (n == 0)
            {
                throw new EndOfStreamException("フレーム本文受信中にストリームが終了しました。");
            }
            offset += n;
        }
    }

    /// <summary>ASCII ヘッダーブロックから <c>Content-Length</c> 値を抽出・検証します。</summary>
    private static int ParseContentLength(string headerText)
    {
        int? contentLength = null;
        // 改行区切りヘッダーを大文字小文字非区別で検査し、非数値や欠落を拒否します。
        foreach (string rawLine in headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
        {
            int colon = rawLine.IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }
            string name = rawLine[..colon].Trim();
            if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                if (contentLength.HasValue)
                {
                    throw new InvalidDataException("重複する Content-Length ヘッダーが含まれています。");
                }
                string value = rawLine[(colon + 1)..].Trim();
                if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed))
                {
                    throw new InvalidDataException($"不正な Content-Length 値です: '{value}'。");
                }
                contentLength = parsed;
            }
        }
        return contentLength ?? throw new InvalidDataException("Content-Length ヘッダーがありません。");
    }
}
