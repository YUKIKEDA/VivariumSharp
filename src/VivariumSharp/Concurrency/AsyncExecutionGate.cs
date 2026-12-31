namespace VivariumSharp.Concurrency;

/// <summary>
/// 読み取り並列・書き込み排他・単一オーナー対話型トランザクションを FIFO 到着順で制御する非同期実行ゲートです。
/// </summary>
/// <remarks>
/// 到着順にチケットを同期登録してから待機することで、パイプライン送信されたリクエスト群が
/// スレッドプールスケジューリングの揺らぎで順序逆転することを防ぎます。
/// </remarks>
internal sealed class AsyncExecutionGate
{
    /// <summary>内部状態と待機キューを保護するロック。</summary>
    private readonly object _gate = new();
    /// <summary>到着順 FIFO 待機チケットキュー。</summary>
    private readonly Queue<Waiter> _waiters = new();
    /// <summary>現在実行中のリーダー（クエリ）数。</summary>
    private int _activeReaders;
    /// <summary>現在排他ライターが実行中かどうか。</summary>
    private bool _activeWriter;
    /// <summary>対話型トランザクション所有セッション ID。</summary>
    private ulong? _interactiveTxOwnerSessionId;
    /// <summary>アクティブな対話型トランザクション ID。</summary>
    private ulong _interactiveTxId;

    /// <summary>
    /// 現在のアクティブな対話型トランザクション識別子（非アクティブ時は <c>0</c>）を取得します。
    /// </summary>
    public (ulong? OwnerSessionId, ulong TxId) GetInteractiveTx()
    {
        lock (_gate)
        {
            return (_interactiveTxOwnerSessionId, _interactiveTxId);
        }
    }

    /// <summary>
    /// ゲートチケットを FIFO 末尾へ同期的に登録し、取得完了を表す <see cref="Task"/> を返します。
    /// </summary>
    /// <param name="isWrite"><see langword="true"/> の場合は排他ライター、それ以外はリーダーとして登録します。</param>
    /// <param name="sessionId">要求元セッション識別子。</param>
    /// <param name="bypassInteractiveTxWait"><see langword="true"/> の場合、自身の対話型トランザクション内でも直列順に従って実行します。</param>
    /// <param name="cancellationToken">待機中キャンセルを通知するトークン。</param>
    public WaitTicket EnqueueTicket(
        bool isWrite,
        ulong sessionId,
        bool bypassInteractiveTxWait,
        CancellationToken cancellationToken)
    {
        var waiter = new Waiter(isWrite, sessionId, bypassInteractiveTxWait);
        lock (_gate)
        {
            if (_waiters.Count == 0 && CanGrantLocked(waiter))
            {
                GrantLocked(waiter);
                waiter.Completion.SetResult();
            }
            else
            {
                _waiters.Enqueue(waiter);
            }
        }

        if (cancellationToken.CanBeCanceled && !waiter.Completion.Task.IsCompleted)
        {
            waiter.CancelRegistration = cancellationToken.Register(static state =>
            {
                var (self, target) = ((AsyncExecutionGate, Waiter))state!;
                self.TryCancelWaiter(target);
            }, (this, waiter));
        }

        return new WaitTicket(this, waiter);
    }

    /// <summary>
    /// 排他ライターロックを保持した状態で、現在のセッションを対話型トランザクションの所有者として記録します。
    /// </summary>
    public bool TryBeginInteractiveTx(ulong sessionId, ulong txId)
    {
        lock (_gate)
        {
            if (_interactiveTxOwnerSessionId is not null)
            {
                return false;
            }
            _interactiveTxOwnerSessionId = sessionId;
            _interactiveTxId = txId;
            return true;
        }
    }

    /// <summary>
    /// 対話型トランザクション所有状態を解除し、待機中の後続チケットを起こします。
    /// </summary>
    public void EndInteractiveTx(ulong sessionId, ulong txId)
    {
        lock (_gate)
        {
            if (_interactiveTxOwnerSessionId == sessionId && _interactiveTxId == txId)
            {
                _interactiveTxOwnerSessionId = null;
                _interactiveTxId = 0;
                PumpWaitersLocked();
            }
        }
    }

    /// <summary>
    /// 待機中または実行中のチケットが保持しているゲートを解放します。
    /// </summary>
    private void Release(Waiter waiter)
    {
        waiter.CancelRegistration.Dispose();
        lock (_gate)
        {
            if (!waiter.Granted)
            {
                waiter.Cancelled = true;
                return;
            }
            if (waiter.Released)
            {
                return;
            }
            waiter.Released = true;

            if (waiter.IsWrite)
            {
                _activeWriter = false;
            }
            else
            {
                _activeReaders--;
            }

            PumpWaitersLocked();
        }
    }

    /// <summary>待機中チケットのキャンセルを試行し、後続の実行可能チケットを起こします。</summary>
    private void TryCancelWaiter(Waiter target)
    {
        lock (_gate)
        {
            if (target.Granted || target.Cancelled)
            {
                return;
            }
            target.Cancelled = true;
            PumpWaitersLocked();
        }
        target.Completion.TrySetCanceled();
    }

    /// <summary>現在の実行状態から対象チケットを承認できるか判定します。</summary>
    private bool CanGrantLocked(Waiter waiter)
    {
        if (waiter.Cancelled)
        {
            return false;
        }

        // 他セッションが対話型トランザクションを所有中は、そのセッション以外をブロックします。
        if (_interactiveTxOwnerSessionId is { } owner && owner != waiter.SessionId)
        {
            return false;
        }

        // 同一セッションの対話型トランザクション中はコマンドもクエリも単一排他（到着順）で処理します。
        if (_interactiveTxOwnerSessionId == waiter.SessionId && !waiter.BypassInteractiveTxWait)
        {
            return !_activeWriter && _activeReaders == 0;
        }

        if (waiter.IsWrite)
        {
            return !_activeWriter && _activeReaders == 0;
        }

        return !_activeWriter;
    }

    /// <summary>ロック保持下で対象チケットを承認状態へ遷移させます。</summary>
    private void GrantLocked(Waiter waiter)
    {
        waiter.Granted = true;
        if (waiter.IsWrite)
        {
            _activeWriter = true;
        }
        else
        {
            _activeReaders++;
        }
    }

    /// <summary>FIFO キュー先頭から承認可能なチケットをすべて起床させます。</summary>
    private void PumpWaitersLocked()
    {
        // キャンセル済みの先頭要素を取り除きつつ、FIFO 順を壊さずに起床可能なチケットをすべて承認します。
        while (_waiters.Count > 0)
        {
            Waiter head = _waiters.Peek();
            if (head.Cancelled)
            {
                _waiters.Dequeue();
                continue;
            }
            if (!CanGrantLocked(head))
            {
                break;
            }
            _waiters.Dequeue();
            GrantLocked(head);
            head.Completion.TrySetResult();
        }
    }

    /// <summary>ゲート待機キュー上の 1 要求を表す内部ノードです。</summary>
    internal sealed class Waiter
    {
        /// <summary>種別・セッション ID・バイパス有無を指定してノードを初期化します。</summary>
        public Waiter(bool isWrite, ulong sessionId, bool bypassInteractiveTxWait)
        {
            IsWrite = isWrite;
            SessionId = sessionId;
            BypassInteractiveTxWait = bypassInteractiveTxWait;
        }

        /// <summary>排他ライター要求の場合 <see langword="true"/>。</summary>
        public bool IsWrite { get; }
        /// <summary>要求元セッション ID。</summary>
        public ulong SessionId { get; }
        /// <summary>強制ロールバックなど対話型 tx 排他をバイパスする場合 <see langword="true"/>。</summary>
        public bool BypassInteractiveTxWait { get; }
        /// <summary>ゲート取得承認済みかどうか。</summary>
        public bool Granted { get; set; }
        /// <summary>解放済みかどうか。</summary>
        public bool Released { get; set; }
        /// <summary>待機中にキャンセルされたかどうか。</summary>
        public bool Cancelled { get; set; }
        /// <summary>承認完了を通知する <see cref="TaskCompletionSource"/>。</summary>
        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        /// <summary>キャンセルトークン登録ハンドル。</summary>
        public CancellationTokenRegistration CancelRegistration { get; set; }
    }

    /// <summary>ゲート取得と <see langword="using"/> 解放をカプセル化するチケット。</summary>
    internal readonly struct WaitTicket : IDisposable
    {
        /// <summary>親ゲート。</summary>
        private readonly AsyncExecutionGate _gate;
        /// <summary>対応する待機ノード。</summary>
        private readonly Waiter _waiter;

        /// <summary>親ゲートと待機ノードを指定してチケットを初期化します。</summary>
        public WaitTicket(AsyncExecutionGate gate, Waiter waiter)
        {
            _gate = gate;
            _waiter = waiter;
        }

        /// <summary>ゲート取得完了を待機します。</summary>
        public Task WaitAsync() => _waiter.Completion.Task;

        /// <inheritdoc />
        public void Dispose() => _gate.Release(_waiter);
    }
}
