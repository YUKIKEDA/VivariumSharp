using System.Buffers;
using System.Globalization;
using System.Text;

namespace VivariumSharp.Transport;

/// <summary>
/// LSP 互換の <c>Content-Length</c> ヘッダー付き UTF-8 フレームを読み書きします。
/// </summary>
internal sealed class LspFrameStream : IAsyncDisposable
{
    private const int MaxHeaderBytes = 16 * 1024;
    private readonly Stream _stream;
    private readonly int _maxFrameBytes;
    private readonly byte[] _readBuffer = new byte[16 * 1024];
    private int _readPos;
    private int _readLen;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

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
        string header = $"Content-Length: {body.Length}\r\n\r\n";
        int headerByteCount = Encoding.ASCII.GetByteCount(header);
        byte[] headerBytes = ArrayPool<byte>.Shared.Rent(headerByteCount);
        try
        {
            Encoding.ASCII.GetBytes(header, headerBytes);
            await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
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

    public async ValueTask DisposeAsync()
    {
        _writeLock.Dispose();
        await _stream.DisposeAsync().ConfigureAwait(false);
    }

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

    private static int ParseContentLength(string headerText)
    {
        int? contentLength = null;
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
