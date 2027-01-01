namespace VivariumSharp.Transport;

/// <summary>
/// キャンセル要求と破棄処理の競合を防ぎ、安全に <see cref="CancellationTokenSource"/> を解放するスロットです。
/// </summary>
internal sealed class RequestCancelSlot : IDisposable
{
    /// <summary>キャンセル実行と破棄の競合を防ぐロック。</summary>
    private readonly object _gate = new();

    /// <summary>ホスト停止トークンおよびセッション切断トークンに連結されたキャンセルソース。</summary>
    private readonly CancellationTokenSource _cts;

    /// <summary>キャンセルが既に要求されたかどうか。</summary>
    private bool _cancelRequested;

    /// <summary>現在 <c>Cancel()</c> を実行中かどうか。</summary>
    private bool _cancelling;

    /// <summary>破棄が要求されたかどうか。</summary>
    private bool _disposeRequested;

    /// <summary>スロットを初期化します。</summary>
    public RequestCancelSlot(
        ulong sessionId,
        ulong reqId,
        byte[] wireIdJson,
        TimeSpan requestTimeout,
        CancellationToken hostCt,
        CancellationToken sessionCt)
    {
        SessionId = sessionId;
        ReqId = reqId;
        WireIdJson = wireIdJson;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(hostCt, sessionCt);
        if (requestTimeout > TimeSpan.Zero)
        {
            _cts.CancelAfter(requestTimeout);
        }
    }

    /// <summary>所有セッション ID。</summary>
    public ulong SessionId { get; }

    /// <summary>ホスト内部リクエスト ID。</summary>
    public ulong ReqId { get; }

    /// <summary>ワイヤ上のリクエスト <c>id</c> JSON バイト列。</summary>
    public byte[] WireIdJson { get; }

    /// <summary>ハンドラに渡すキャンセルトークン。</summary>
    public CancellationToken Token => _cts.Token;

    /// <summary>破棄済みでない場合にキャンセルを 1 度だけ安全に発火します。</summary>
    public void TryCancel()
    {
        lock (_gate)
        {
            if (_disposeRequested || _cancelRequested)
            {
                return;
            }
            _cancelRequested = true;
            _cancelling = true;
        }
        try
        {
            _cts.Cancel();
        }
        finally
        {
            // Cancel() 実行中に Dispose() が来た場合のみここで遅延解放する。
            bool shouldDispose;
            lock (_gate)
            {
                _cancelling = false;
                shouldDispose = _disposeRequested;
            }
            if (shouldDispose)
            {
                _cts.Dispose();
            }
        }
    }

    /// <summary>キャンセル実行完了を待って内部トークンソースを破棄します。</summary>
    public void Dispose()
    {
        // Cancel() と並行した即時 Dispose() による ObjectDisposedException を防ぐ。
        bool shouldDispose;
        lock (_gate)
        {
            if (_disposeRequested)
            {
                return;
            }
            _disposeRequested = true;
            shouldDispose = !_cancelling;
        }
        if (shouldDispose)
        {
            _cts.Dispose();
        }
    }
}
