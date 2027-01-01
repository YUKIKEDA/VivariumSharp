using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Channels;

namespace VivariumSharp.Transport;

/// <summary>単一クライアント接続の送信キュー・実行中要求・ライフサイクルを管理します。</summary>
internal sealed class ClientSession : IAsyncDisposable
{
    /// <summary>単一 FIFO 送信チャネルへ投入するフレーム要素です。</summary>
    private readonly record struct OutboundFrame(byte[] Bytes, bool IsNotification);

    /// <summary>応答と通知の順序を保つ単一 FIFO 送信チャネル。</summary>
    private readonly Channel<OutboundFrame> _outbound;

    /// <summary>キュー内に許容する通知フレームの最大件数。</summary>
    private readonly int _maxBufferedNotifications;

    /// <summary>キュー内に許容する RPC 応答フレームの最大件数（0 は無制限）。</summary>
    private readonly int _maxPendingResponses;

    /// <summary>現在送信待ちの通知フレーム件数。</summary>
    private int _bufferedNotifications;

    /// <summary>現在送信待ちの RPC 応答フレーム件数。</summary>
    private int _bufferedResponses;

    /// <summary>ワイヤ <c>id</c> をキーとする実行中リクエスト表。</summary>
    private readonly ConcurrentDictionary<string, RequestCancelSlot> _inflight = new(StringComparer.Ordinal);

    /// <summary>セッション切断時にキャンセルされるトークンソース。</summary>
    private readonly CancellationTokenSource _closedCts = new();

    /// <summary>認証完了フラグ（0/1）。</summary>
    private int _authenticated;

    /// <summary>クローズ済みフラグ（0/1）。</summary>
    private int _closed;

    /// <summary>対話型トランザクション状態ロック。</summary>
    private readonly object _txStateLock = new();

    /// <summary>このセッションで開始済みの対話型トランザクション ID。</summary>
    private ulong _activeInteractiveTxId;

    /// <summary>直前の対話型トランザクションがタイムアウトロールバック済みかどうか。</summary>
    private bool _interactiveTxTimedOut;

    /// <summary>この対話型トランザクションで明示的なトップレベル <c>txId</c> を受信済みかどうか。</summary>
    private bool _sawExplicitTxId;

    /// <summary>クライアントセッションを初期化します。</summary>
    public ClientSession(
        ulong sessionId,
        LspFrameStream frames,
        int maxBufferedNotifications,
        int maxPendingResponses)
    {
        SessionId = sessionId;
        Frames = frames;
        _maxBufferedNotifications = maxBufferedNotifications <= 0 ? 4096 : maxBufferedNotifications;
        _maxPendingResponses = maxPendingResponses > 0 ? maxPendingResponses : 0;
        if (_maxPendingResponses > 0)
        {
            long cap = (long)_maxBufferedNotifications + _maxPendingResponses;
            int boundedCap = cap > int.MaxValue ? int.MaxValue : (int)cap;
            _outbound = Channel.CreateBounded<OutboundFrame>(
                new BoundedChannelOptions(boundedCap)
                {
                    SingleReader = true,
                    SingleWriter = false,
                    FullMode = BoundedChannelFullMode.Wait,
                });
        }
        else
        {
            _outbound = Channel.CreateUnbounded<OutboundFrame>(
                new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
        }
    }

    /// <summary>セッション固有 ID。</summary>
    public ulong SessionId { get; }

    /// <summary>LSP フレーミングストリーム。</summary>
    public LspFrameStream Frames { get; }

    /// <summary>切断時に発火するトークン。</summary>
    public CancellationToken ClosedToken => _closedCts.Token;

    /// <summary>ハンドシェイク認証が完了しているかどうか。</summary>
    public bool IsAuthenticated => Volatile.Read(ref _authenticated) != 0;

    /// <summary>セッションが閉じられたかどうか。</summary>
    public bool IsClosed => Volatile.Read(ref _closed) != 0;

    /// <summary>直前の対話型トランザクションがタイムアウトで中断された状態かどうか。</summary>
    public bool IsInteractiveTxTimedOut
    {
        get
        {
            lock (_txStateLock)
            {
                return _interactiveTxTimedOut;
            }
        }
    }

    /// <summary>対話型トランザクション中に明示的な <c>txId</c> を使用していたかどうか。</summary>
    public bool SawExplicitTxId
    {
        get
        {
            lock (_txStateLock)
            {
                return _sawExplicitTxId;
            }
        }
    }

    /// <summary>セッションが開始した対話型トランザクション ID を記録します。</summary>
    public void SetInteractiveTx(ulong txId)
    {
        lock (_txStateLock)
        {
            _activeInteractiveTxId = txId;
            _interactiveTxTimedOut = false;
            _sawExplicitTxId = false;
        }
    }

    /// <summary>現在の対話型トランザクションで明示的な <c>txId</c> を受信したことを記録します。</summary>
    public void MarkSawExplicitTxId()
    {
        lock (_txStateLock)
        {
            _sawExplicitTxId = true;
        }
    }

    /// <summary>対象トランザクションがタイムアウト強制ロールバックされたことを記録します。</summary>
    public void MarkInteractiveTxTimedOut(ulong txId)
    {
        lock (_txStateLock)
        {
            if (_activeInteractiveTxId == txId)
            {
                _activeInteractiveTxId = 0;
                _interactiveTxTimedOut = true;
            }
        }
    }

    /// <summary>セッションの対話型トランザクション状態（タイムアウトフラグ含む）を解除します。</summary>
    public void ClearInteractiveTx()
    {
        lock (_txStateLock)
        {
            _activeInteractiveTxId = 0;
            _interactiveTxTimedOut = false;
            _sawExplicitTxId = false;
        }
    }

    /// <summary>セッションを認証済み状態へ遷移させます。</summary>
    public void MarkAuthenticated() => Interlocked.Exchange(ref _authenticated, 1);

    /// <summary>実行中ワイヤ <c>id</c> を重複なく登録します。セッション切断済みの場合は登録せずキャンセルします。</summary>
    public bool TryRegisterInflight(string wireIdKey, RequestCancelSlot slot)
    {
        if (Volatile.Read(ref _closed) != 0)
        {
            slot.TryCancel();
            return false;
        }
        if (!_inflight.TryAdd(wireIdKey, slot))
        {
            return false;
        }
        // Close() と並行して TryAdd が完了した窓を閉じるため登録後に再検査する。
        if (Volatile.Read(ref _closed) != 0)
        {
            _inflight.TryRemove(wireIdKey, out _);
            slot.TryCancel();
            return false;
        }
        return true;
    }

    /// <summary>指定ワイヤ <c>id</c> のキャンセルスロットを取得します。</summary>
    public bool TryGetInflight(string wireIdKey, [NotNullWhen(true)] out RequestCancelSlot? slot) =>
        _inflight.TryGetValue(wireIdKey, out slot);

    /// <summary>実行中テーブルからワイヤ <c>id</c> を除去します。</summary>
    public void RemoveInflight(string wireIdKey) => _inflight.TryRemove(wireIdKey, out _);

    /// <summary>RPC 応答フレームを非ブロッキングで送信キューへ投入します。</summary>
    public void TryEnqueueResponse(byte[] frame)
    {
        if (Volatile.Read(ref _closed) != 0)
        {
            return;
        }
        if (_maxPendingResponses > 0)
        {
            int pending = Interlocked.Increment(ref _bufferedResponses);
            if (pending > _maxPendingResponses)
            {
                Interlocked.Decrement(ref _bufferedResponses);
                // 受信停止したクライアントによる応答メモリ肥大化を防ぐため切断する。
                Close();
                return;
            }
            if (!_outbound.Writer.TryWrite(new OutboundFrame(frame, IsNotification: false)))
            {
                Interlocked.Decrement(ref _bufferedResponses);
            }
            return;
        }
        _outbound.Writer.TryWrite(new OutboundFrame(frame, IsNotification: false));
    }

    /// <summary>通知フレームを上限付き・非ブロッキングで送信キューへ投入します。</summary>
    public void TryEnqueueNotification(byte[] frame)
    {
        if (Volatile.Read(ref _closed) != 0)
        {
            return;
        }
        // 滞留セッションがブロードキャストを止めないよう通知件数だけを非ブロッキングで制限します。
        int count = Interlocked.Increment(ref _bufferedNotifications);
        if (count > _maxBufferedNotifications)
        {
            Interlocked.Decrement(ref _bufferedNotifications);
            return;
        }
        if (!_outbound.Writer.TryWrite(new OutboundFrame(frame, IsNotification: true)))
        {
            Interlocked.Decrement(ref _bufferedNotifications);
        }
    }

    /// <summary>単一送信ライターループを開始します。</summary>
    public Task StartWriterLoop() => Task.Run(WriterLoopAsync);

    /// <summary>送信チャネルから順番にフレームを取り出してソケットへ書き込みます。</summary>
    private async Task WriterLoopAsync()
    {
        try
        {
            // 単一 FIFO キューから送信するため、$/progress が直後の RPC 応答に追い越されません。
            await foreach (OutboundFrame item in _outbound.Reader.ReadAllAsync(_closedCts.Token).ConfigureAwait(false))
            {
                if (item.IsNotification)
                {
                    Interlocked.Decrement(ref _bufferedNotifications);
                }
                else if (_maxPendingResponses > 0)
                {
                    Interlocked.Decrement(ref _bufferedResponses);
                }
                await Frames.WriteFrameAsync(item.Bytes, _closedCts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            Close();
        }
    }

    /// <summary>送信チャネルへの新規追加を終了し、残余フレームのフラッシュを促します。</summary>
    public void CompleteOutbound() => _outbound.Writer.TryComplete();

    /// <summary>セッションを閉じ、実行中の全リクエストをキャンセルします。</summary>
    public void Close()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
        {
            return;
        }
        _outbound.Writer.TryComplete();
        foreach (RequestCancelSlot slot in _inflight.Values)
        {
            slot.TryCancel();
        }
        try
        {
            _closedCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        Close();
        await Frames.DisposeAsync().ConfigureAwait(false);
        _closedCts.Dispose();
    }
}
