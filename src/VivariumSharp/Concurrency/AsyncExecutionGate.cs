namespace VivariumSharp.Concurrency;

/// <summary>
/// 読み取り並列・書き込み排他・単一オーナー対話型トランザクションを到着順で制御する非同期実行ゲートです。
/// </summary>
/// <remarks>
/// 到着順にチケットを同期登録してから待機することで、パイプライン送信されたリクエスト群が
/// スレッドプールスケジューリングの揺らぎで順序逆転することを防ぎます。
/// また、対話型トランザクション所有中は非所有セッションの待機ノードを追い越して所有セッションおよび
/// 強制ロールバック（<c>bypassInteractiveTxWait: true</c>）を優先承認し、複数セッション時のデッドロックを防ぎます。
/// </remarks>
internal sealed class AsyncExecutionGate
{
    /// <summary>内部状態と待機リストを保護するロック。</summary>
    private readonly object _gate = new();
    /// <summary>到着順を保持する待機チケットリスト。</summary>
    private readonly LinkedList<Waiter> _waiters = new();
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
    /// ゲートチケットを到着順リスト末尾へ同期的に登録し、取得完了を表すチケットを返します。
    /// </summary>
    /// <param name="isWrite"><see langword="true"/> の場合は排他ライター、それ以外はリーダーとして登録します。</param>
    /// <param name="sessionId">要求元セッション識別子。</param>
    /// <param name="bypassInteractiveTxWait"><see langword="true"/> の場合、強制ロールバック等として所有セッション優先枠で実行します。</param>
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
            bool canBypassQueue = !HasBlockingAheadLocked(waiter) && CanGrantLocked(waiter);
            if (canBypassQueue)
            {
                GrantLocked(waiter);
                waiter.Completion.SetResult();
            }
            else
            {
                _waiters.AddLast(waiter);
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

    /// <summary>新規チケットより前に割り込み不可の先行待機チケットが存在するか判定します。</summary>
    private bool HasBlockingAheadLocked(Waiter incoming)
    {
        if (_interactiveTxOwnerSessionId is { } owner)
        {
            // 非所有セッションは常に待機列末尾で Tx 終了を待ちます。
            if (!IsPriorityWaiter(incoming, owner))
            {
                return true;
            }
            // 所有セッション・強制ロールバックは非所有セッションを追い越せるが、同一優先枠内の FIFO 順は維持します。
            for (LinkedListNode<Waiter>? node = _waiters.First; node is not null; node = node.Next)
            {
                Waiter existing = node.Value;
                if (!existing.Cancelled && IsPriorityWaiter(existing, owner))
                {
                    return true;
                }
            }
            return false;
        }

        for (LinkedListNode<Waiter>? node = _waiters.First; node is not null; node = node.Next)
        {
            if (!node.Value.Cancelled)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>対話型トランザクション中に非所有セッションより優先すべきチケットかを判定します。</summary>
    private static bool IsPriorityWaiter(Waiter waiter, ulong owner) =>
        waiter.SessionId == owner || waiter.BypassInteractiveTxWait;

    /// <summary>現在の実行状態から対象チケットを承認できるか判定します。</summary>
    private bool CanGrantLocked(Waiter waiter)
    {
        if (waiter.Cancelled)
        {
            return false;
        }

        // 他セッションが対話型トランザクションを所有中は、そのセッション以外（バイパス指定を除く）をブロックします。
        if (_interactiveTxOwnerSessionId is { } owner && !IsPriorityWaiter(waiter, owner))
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

    /// <summary>待機リストから承認可能なチケットを到着順に起床させます。</summary>
    private void PumpWaitersLocked()
    {
        while (_waiters.Count > 0)
        {
            if (_interactiveTxOwnerSessionId is { } owner)
            {
                // 対話型 Tx 所有中はキャンセル済みノードを除去しつつ、最初の優先チケットだけを検査します。
                LinkedListNode<Waiter>? priorityNode = null;
                LinkedListNode<Waiter>? cur = _waiters.First;
                while (cur is not null)
                {
                    LinkedListNode<Waiter>? next = cur.Next;
                    if (cur.Value.Cancelled)
                    {
                        _waiters.Remove(cur);
                        cur = next;
                        continue;
                    }
                    if (IsPriorityWaiter(cur.Value, owner))
                    {
                        priorityNode = cur;
                        break;
                    }
                    cur = next;
                }

                if (priorityNode is null || !CanGrantLocked(priorityNode.Value))
                {
                    break;
                }

                Waiter granted = priorityNode.Value;
                _waiters.Remove(priorityNode);
                GrantLocked(granted);
                granted.Completion.TrySetResult();
                continue;
            }

            // 通常時は先頭ノードのみを承認して Writer 飢餓を防ぎつつ厳密 FIFO 順を保ちます。
            LinkedListNode<Waiter> headNode = _waiters.First!;
            Waiter head = headNode.Value;
            if (head.Cancelled)
            {
                _waiters.RemoveFirst();
                continue;
            }
            if (!CanGrantLocked(head))
            {
                break;
            }
            _waiters.RemoveFirst();
            GrantLocked(head);
            head.Completion.TrySetResult();
        }
    }

    /// <summary>ゲート待機リスト上の 1 要求を表す内部ノードです。</summary>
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
