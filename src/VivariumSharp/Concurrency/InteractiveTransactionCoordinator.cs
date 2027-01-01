using System.Diagnostics;
using System.Text;
using System.Text.Json;
using VivariumSharp.Transport;

namespace VivariumSharp.Concurrency;

/// <summary>
/// バッチ／対話型トランザクションの状態機械、単調増加アイドル期限タイマー、および共有メモリリース回収を管理します。
/// </summary>
internal sealed class InteractiveTransactionCoordinator : IDisposable, IAsyncDisposable
{
    /// <summary>実行順序と排他所有を調停するゲート。</summary>
    private readonly AsyncExecutionGate _executionGate;

    /// <summary>任意のトランザクションコールバック実装。</summary>
    private readonly IVivariumTransactionHandler? _txHandler;

    /// <summary>コマンド／Tx コールバック用スケジューラ。</summary>
    private readonly TaskScheduler? _commandScheduler;

    /// <summary>対話型トランザクションのアイドルタイムアウト時間。</summary>
    private readonly TimeSpan _idleTimeout;

    /// <summary>バッチトランザクションで許可する最大コマンド件数。</summary>
    private readonly int _maxBatchCommands;

    /// <summary>セッション ID からセッションを取得するデリゲート。</summary>
    private readonly Func<ulong, ClientSession?> _sessionLookup;

    /// <summary>ワイヤ名からメソッド記述子を検索するデリゲート。</summary>
    private readonly Func<string, VivariumMethodDescriptor?> _methodLookup;

    /// <summary>個別コマンドをスケジューラ上で実行するデリゲート。</summary>
    private readonly Func<VivariumMethodDescriptor, ulong, ulong, ulong, ReadOnlyMemory<byte>, CancellationToken, VivariumRequestContext.TransactionLeaseTracker?, Task<byte[]>> _invokeMethod;

    /// <summary>ロールバック時にセッション所有の共有メモリリースを解放するデリゲート。</summary>
    private readonly Action<string, ulong> _releaseSessionLease;

    /// <summary>停止待機対象としてタスクを登録するデリゲート。</summary>
    private readonly Action<Task> _trackTask;

    /// <summary>ホストが停止処理中かどうかを返すデリゲート。</summary>
    private readonly Func<bool> _isStopping;

    /// <summary>未処理例外の詳細メッセージをエラー応答へ含めるかどうか。</summary>
    private readonly bool _includeExceptionDetails;

    /// <summary>実験的な対話型トランザクション（<c>rpc.tx.begin</c>）を許可するかどうか。</summary>
    private readonly bool _allowInteractiveTransactions;

    /// <summary>トランザクション ID 発番カウンタ。</summary>
    private long _nextTxId;

    /// <summary>対話型トランザクションのアイドルタイムアウト監視タイマー。</summary>
    private Timer? _idleTimer;

    /// <summary>タイマーが監視している対話型トランザクション ID。</summary>
    private ulong _timerTxId;

    /// <summary>対話型トランザクションのアイドル期限（<see cref="Stopwatch.GetTimestamp"/> 単位、一時停止・解除時は 0）。</summary>
    private long _idleDeadlineTicks;

    /// <summary>タイマー状態と所有セッションの並行実行カウントを保護するロック。</summary>
    private readonly object _timerLock = new();

    /// <summary>対話型トランザクション所有セッションで実行中のゲート済みリクエスト数。</summary>
    private int _activeOwnerRequests;

    /// <summary>アクティブな対話型トランザクション中に確保された共有メモリリースの追跡器。</summary>
    private VivariumRequestContext.TransactionLeaseTracker? _activeLeaseTracker;

    /// <summary>コーディネーターを初期化します。</summary>
    public InteractiveTransactionCoordinator(
        AsyncExecutionGate executionGate,
        IVivariumTransactionHandler? txHandler,
        TaskScheduler? commandScheduler,
        TimeSpan idleTimeout,
        int maxBatchCommands,
        Func<ulong, ClientSession?> sessionLookup,
        Func<string, VivariumMethodDescriptor?> methodLookup,
        Func<VivariumMethodDescriptor, ulong, ulong, ulong, ReadOnlyMemory<byte>, CancellationToken, VivariumRequestContext.TransactionLeaseTracker?, Task<byte[]>> invokeMethod,
        Action<string, ulong> releaseSessionLease,
        Action<Task> trackTask,
        Func<bool> isStopping,
        bool includeExceptionDetails = true,
        bool allowInteractiveTransactions = false)
    {
        _executionGate = executionGate;
        _txHandler = txHandler;
        _commandScheduler = commandScheduler;
        _idleTimeout = idleTimeout;
        _maxBatchCommands = maxBatchCommands;
        _sessionLookup = sessionLookup;
        _methodLookup = methodLookup;
        _invokeMethod = invokeMethod;
        _releaseSessionLease = releaseSessionLease;
        _trackTask = trackTask;
        _isStopping = isStopping;
        _includeExceptionDetails = includeExceptionDetails;
        _allowInteractiveTransactions = allowInteractiveTransactions;
    }

    /// <summary>現在アクティブな対話型トランザクションの ID と共有メモリリーストラッカーを取得します。</summary>
    public (ulong ActiveTxId, VivariumRequestContext.TransactionLeaseTracker? LeaseTracker) GetActiveContext()
    {
        (_, ulong activeTxId) = _executionGate.GetInteractiveTx();
        VivariumRequestContext.TransactionLeaseTracker? txTracker =
            activeTxId != 0 ? Volatile.Read(ref _activeLeaseTracker) : null;
        return (activeTxId, txTracker);
    }

    /// <summary>タイムアウトまたは終了済みの対話型トランザクションに対する後続要求を拒否します。</summary>
    public void EnsureNoStaleInteractiveTx(ClientSession session, ulong? reqTxId)
    {
        (ulong? owner, ulong activeTxId) = _executionGate.GetInteractiveTx();
        if (reqTxId.HasValue)
        {
            if (owner != session.SessionId || activeTxId != reqTxId.Value)
            {
                // 明示 txId を使用するクライアントは旧 tx 拒否後、後続の非 Tx 要求で復帰できるようフラグを解除する。
                session.ClearInteractiveTx();
                throw new VivariumRpcException(
                    VivariumErrorCodes.TransactionAborted,
                    $"対話型トランザクション (txId={reqTxId.Value}) は既に終了またはタイムアウトによりロールバックされています。");
            }
            session.MarkSawExplicitTxId();
            return;
        }

        if (session.IsInteractiveTxTimedOut && !session.SawExplicitTxId)
        {
            throw new VivariumRpcException(
                VivariumErrorCodes.TransactionAborted,
                "直前の対話型トランザクションはアイドルタイムアウトによりロールバックされました。rpc.tx.rollback または新規 rpc.tx.begin でリセットするか、対話型要求に txId を付与してください。");
        }
    }

    /// <summary>複数コマンドを単一トランザクションで原子的に実行します。</summary>
    public async Task<byte[]> HandleBatchTransactionAsync(
        ulong sessionId,
        ulong reqId,
        ReadOnlyMemory<byte> paramsJson,
        CancellationToken cancellationToken)
    {
        (ulong? owner, _) = _executionGate.GetInteractiveTx();
        if (owner is not null)
        {
            throw new VivariumRpcException(VivariumErrorCodes.TransactionAborted, "対話型トランザクション中はバッチトランザクションを開始できません。");
        }

        string label = "Batch";
        List<(string Method, byte[] Params)> commands = [];
        try
        {
            using JsonDocument doc = JsonDocument.Parse(paramsJson);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new VivariumRpcException(VivariumErrorCodes.InvalidParams, "rpc.batch_transaction の params はオブジェクトである必要があります。");
            }
            if (root.TryGetProperty("label", out JsonElement labelEl) && labelEl.ValueKind == JsonValueKind.String)
            {
                label = labelEl.GetString() ?? "Batch";
            }
            if (!root.TryGetProperty("commands", out JsonElement cmdsEl) || cmdsEl.ValueKind != JsonValueKind.Array)
            {
                throw new VivariumRpcException(VivariumErrorCodes.InvalidParams, "commands 配列が必要です。");
            }
            foreach (JsonElement cmdEl in cmdsEl.EnumerateArray())
            {
                if (_maxBatchCommands > 0 && commands.Count >= _maxBatchCommands)
                {
                    throw new VivariumRpcException(
                        VivariumErrorCodes.InvalidParams,
                        $"バッチコマンド数が上限（{_maxBatchCommands}）を超えています。");
                }
                if (cmdEl.ValueKind != JsonValueKind.Object
                    || !cmdEl.TryGetProperty("method", out JsonElement mEl)
                    || mEl.ValueKind != JsonValueKind.String)
                {
                    throw new VivariumRpcException(VivariumErrorCodes.InvalidParams, "各コマンドに文字列の method が必要です。");
                }
                string mName = mEl.GetString() ?? string.Empty;
                byte[] pBytes = cmdEl.TryGetProperty("params", out JsonElement pEl)
                    ? Encoding.UTF8.GetBytes(pEl.GetRawText())
                    : JsonRpcWireCodec.EmptyObjectJsonBytes;
                commands.Add((mName, pBytes));
            }
        }
        catch (JsonException ex)
        {
            throw new VivariumRpcException(VivariumErrorCodes.InvalidParams, $"バッチ要求 JSON が不正です: {ex.Message}");
        }

        // 開始前に全メソッドが登録済みコマンドであることを検証します。
        foreach ((string mName, _) in commands)
        {
            VivariumMethodDescriptor? desc = _methodLookup(mName);
            if (desc is null)
            {
                throw new VivariumRpcException(VivariumErrorCodes.MethodNotFound, $"未知のメソッド: '{mName}'");
            }
            if (desc.Value.IsQuery)
            {
                throw new VivariumRpcException(VivariumErrorCodes.TransactionAborted, $"バッチトランザクション内でクエリ '{mName}' は実行できません。");
            }
        }

        ulong txId = unchecked((ulong)Interlocked.Increment(ref _nextTxId));
        if (_txHandler is not null)
        {
            await RunTxCallbackAsync(() => _txHandler.BeginAsync(txId, label, cancellationToken)).ConfigureAwait(false);
        }

        // バッチ内の先行コマンドが確保した共有メモリリースも途中失敗時に一括回収する。
        var batchLeaseTracker = new VivariumRequestContext.TransactionLeaseTracker(sessionId);
        List<byte[]> results = new(commands.Count);
        try
        {
            foreach ((string mName, byte[] pBytes) in commands)
            {
                VivariumMethodDescriptor desc = _methodLookup(mName)!.Value;
                byte[] r = await _invokeMethod(desc, sessionId, reqId, txId, pBytes, cancellationToken, batchLeaseTracker)
                    .ConfigureAwait(false);
                results.Add(r);
            }
            if (_txHandler is not null)
            {
                await RunTxCallbackAsync(() => _txHandler.CommitAsync(txId, cancellationToken)).ConfigureAwait(false);
            }
            batchLeaseTracker.Clear();
        }
        catch (Exception ex)
        {
            batchLeaseTracker.Rollback(_releaseSessionLease);
            if (_txHandler is not null)
            {
                try
                {
                    await RunTxCallbackAsync(() => _txHandler.RollbackAsync(txId, CancellationToken.None)).ConfigureAwait(false);
                }
                catch
                {
                    // ロールバック失敗は元のトランザクションエラーを優先します。
                }
            }
            if (ex is VivariumRpcException rpcEx)
            {
                throw new VivariumRpcException(
                    VivariumErrorCodes.TransactionAborted,
                    $"バッチトランザクションをロールバックしました: {rpcEx.Message}",
                    rpcEx.DataJson,
                    rpcEx);
            }
            string detail = _includeExceptionDetails ? ex.Message : "ホスト内部でエラーが発生しました。";
            throw new VivariumRpcException(
                VivariumErrorCodes.TransactionAborted,
                $"バッチトランザクションをロールバックしました: {detail}",
                innerException: ex);
        }

        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartObject();
            writer.WriteNumber("txId", txId);
            writer.WriteStartArray("results");
            foreach (byte[] raw in results)
            {
                writer.WriteRawValue(raw, skipInputValidation: true);
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        return ms.ToArray();
    }

    /// <summary>セッション専有の対話型トランザクションを開始します。</summary>
    public async Task<byte[]> HandleTxBeginAsync(ClientSession session, ReadOnlyMemory<byte> paramsJson, CancellationToken cancellationToken)
    {
        if (!_allowInteractiveTransactions)
        {
            throw new VivariumRpcException(
                VivariumErrorCodes.TransactionAborted,
                "このホストでは対話型トランザクション（実験的機能）は無効化されています。バッチトランザクション（interactive=False）を使用するか、ホスト側で VivariumHostOptions.AllowInteractiveTransactions = true を設定してください。");
        }
        ulong sessionId = session.SessionId;
        string label = "Transaction";
        try
        {
            using JsonDocument doc = JsonDocument.Parse(paramsJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("label", out JsonElement labelEl)
                && labelEl.ValueKind == JsonValueKind.String)
            {
                label = labelEl.GetString() ?? "Transaction";
            }
        }
        catch (JsonException ex)
        {
            throw new VivariumRpcException(VivariumErrorCodes.InvalidParams, $"rpc.tx.begin の JSON が不正です: {ex.Message}");
        }

        ulong txId = unchecked((ulong)Interlocked.Increment(ref _nextTxId));
        if (!_executionGate.TryBeginInteractiveTx(sessionId, txId))
        {
            throw new VivariumRpcException(VivariumErrorCodes.TransactionAborted, "既に別の対話型トランザクションが開始されています。");
        }

        if (_txHandler is not null)
        {
            try
            {
                await RunTxCallbackAsync(() => _txHandler.BeginAsync(txId, label, cancellationToken)).ConfigureAwait(false);
            }
            catch
            {
                _executionGate.EndInteractiveTx(sessionId, txId);
                throw;
            }
        }

        Volatile.Write(ref _activeLeaseTracker, new VivariumRequestContext.TransactionLeaseTracker(sessionId));
        session.SetInteractiveTx(txId);
        ArmTimer(sessionId, txId);
        return Encoding.UTF8.GetBytes($"{{\"txId\":{txId}}}");
    }

    /// <summary>所有中の対話型トランザクションをコミットし、失敗時はロールバックします。</summary>
    public async Task<byte[]> HandleTxCommitAsync(ClientSession session, ulong? reqTxId, CancellationToken cancellationToken)
    {
        ulong sessionId = session.SessionId;
        (ulong? owner, ulong txId) = _executionGate.GetInteractiveTx();
        if (owner != sessionId || txId == 0 || (reqTxId.HasValue && reqTxId.Value != txId))
        {
            session.ClearInteractiveTx();
            throw new VivariumRpcException(VivariumErrorCodes.TransactionAborted, "このセッションが所有する対話型トランザクションはありません。");
        }

        DisarmTimer();
        bool committed = false;
        try
        {
            if (_txHandler is not null)
            {
                await RunTxCallbackAsync(() => _txHandler.CommitAsync(txId, cancellationToken)).ConfigureAwait(false);
            }
            committed = true;
            Interlocked.Exchange(ref _activeLeaseTracker, null)?.Clear();
        }
        catch (Exception ex)
        {
            Interlocked.Exchange(ref _activeLeaseTracker, null)?.Rollback(_releaseSessionLease);
            if (_txHandler is not null)
            {
                try
                {
                    await RunTxCallbackAsync(() => _txHandler.RollbackAsync(txId, CancellationToken.None)).ConfigureAwait(false);
                }
                catch
                {
                }
            }
            string detail = _includeExceptionDetails ? ex.Message : "ホスト内部でエラーが発生しました。";
            throw new VivariumRpcException(VivariumErrorCodes.TransactionAborted, $"トランザクションコミットに失敗しました: {detail}", innerException: ex);
        }
        finally
        {
            if (!committed)
            {
                Interlocked.Exchange(ref _activeLeaseTracker, null)?.Rollback(_releaseSessionLease);
            }
            session.ClearInteractiveTx();
            _executionGate.EndInteractiveTx(sessionId, txId);
        }
        return Encoding.UTF8.GetBytes($"{{\"txId\":{txId},\"committed\":true}}");
    }

    /// <summary>所有中の対話型トランザクションをロールバックします。</summary>
    public async Task<byte[]> HandleTxRollbackAsync(ClientSession session, ulong? reqTxId)
    {
        ulong sessionId = session.SessionId;
        (ulong? owner, ulong txId) = _executionGate.GetInteractiveTx();
        if (owner != sessionId || txId == 0 || (reqTxId.HasValue && reqTxId.Value != txId))
        {
            session.ClearInteractiveTx();
            throw new VivariumRpcException(VivariumErrorCodes.TransactionAborted, "このセッションが所有する対話型トランザクションはありません。");
        }

        DisarmTimer();
        Interlocked.Exchange(ref _activeLeaseTracker, null)?.Rollback(_releaseSessionLease);
        try
        {
            if (_txHandler is not null)
            {
                await RunTxCallbackAsync(() => _txHandler.RollbackAsync(txId, CancellationToken.None)).ConfigureAwait(false);
            }
        }
        finally
        {
            session.ClearInteractiveTx();
            _executionGate.EndInteractiveTx(sessionId, txId);
        }
        return Encoding.UTF8.GetBytes($"{{\"txId\":{txId},\"rolledBack\":true}}");
    }

    /// <summary>所有セッションのリクエスト実行中にアイドルタイムアウトを一時停止します。</summary>
    /// <param name="sessionId">要求元セッション ID。</param>
    /// <returns>一時停止した対話型トランザクション ID。非所有・無効時は <c>0</c>。</returns>
    public ulong PauseTimerIfOwner(ulong sessionId)
    {
        if (_idleTimeout <= TimeSpan.Zero)
        {
            return 0;
        }
        lock (_timerLock)
        {
            (ulong? owner, ulong txId) = _executionGate.GetInteractiveTx();
            if (owner == sessionId && txId != 0 && txId == _timerTxId)
            {
                _activeOwnerRequests++;
                Volatile.Write(ref _idleDeadlineTicks, 0);
                try
                {
                    _idleTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                }
                catch (ObjectDisposedException)
                {
                }
                return txId;
            }
        }
        return 0;
    }

    /// <summary>所有セッションのリクエスト完了時に参照カウントを減算し、全要求完了時にアイドルタイムアウトを再アームします。</summary>
    /// <param name="sessionId">要求元セッション ID。</param>
    /// <param name="pausedTxId"><see cref="PauseTimerIfOwner"/> が返したトランザクション ID（省略時は現在のアクティブ Tx を対象）。</param>
    public void ResumeTimerIfOwner(ulong sessionId, ulong pausedTxId = 0)
    {
        if (_idleTimeout <= TimeSpan.Zero)
        {
            return;
        }
        lock (_timerLock)
        {
            (ulong? owner, ulong txId) = _executionGate.GetInteractiveTx();
            if (owner == sessionId && txId != 0 && txId == _timerTxId && (pausedTxId == 0 || txId == pausedTxId))
            {
                if (_activeOwnerRequests > 0)
                {
                    _activeOwnerRequests--;
                }
                // 並行クエリが残っている間はアイドル期限のカウントダウンを再開しない。
                if (_activeOwnerRequests == 0)
                {
                    Volatile.Write(ref _idleDeadlineTicks, ComputeDeadlineTicks());
                    try
                    {
                        _idleTimer?.Change(_idleTimeout, Timeout.InfiniteTimeSpan);
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                }
            }
        }
    }

    /// <summary>
    /// 実行ゲートを経由しない制御要求（<c>rpc.shm.alloc</c> / <c>rpc.shm.release</c> 等）で
    /// 所有セッションのアクティブなアイドル期限を延長します。
    /// </summary>
    public void TouchTimerIfOwner(ulong sessionId)
    {
        if (_idleTimeout <= TimeSpan.Zero)
        {
            return;
        }
        lock (_timerLock)
        {
            // リクエスト実行中の一時停止（参照カウント > 0 または deadline == 0）を上書きしないよう待機中のみ延長する。
            if (_activeOwnerRequests > 0 || Volatile.Read(ref _idleDeadlineTicks) <= 0)
            {
                return;
            }
            (ulong? owner, ulong txId) = _executionGate.GetInteractiveTx();
            if (owner == sessionId && txId != 0 && txId == _timerTxId)
            {
                Volatile.Write(ref _idleDeadlineTicks, ComputeDeadlineTicks());
                try
                {
                    _idleTimer?.Change(_idleTimeout, Timeout.InfiniteTimeSpan);
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }
    }

    /// <summary>対話型トランザクションの監視タイマーを解除・破棄します。</summary>
    public void DisarmTimer()
    {
        Timer? old;
        lock (_timerLock)
        {
            old = _idleTimer;
            _idleTimer = null;
            Volatile.Write(ref _timerTxId, 0);
            Volatile.Write(ref _idleDeadlineTicks, 0);
            _activeOwnerRequests = 0;
        }
        old?.Dispose();
    }

    /// <summary>対話型トランザクションの監視タイマーを解除し、実行中コールバックの完了を待機します。</summary>
    public async ValueTask DisarmTimerAsync()
    {
        Timer? old;
        lock (_timerLock)
        {
            old = _idleTimer;
            _idleTimer = null;
            Volatile.Write(ref _timerTxId, 0);
            Volatile.Write(ref _idleDeadlineTicks, 0);
            _activeOwnerRequests = 0;
        }
        if (old is not null)
        {
            await old.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>ゲート保持下で単調増加クロックによる期限超過を検査し、満了済みであれば即時ロールバックします。</summary>
    public async Task RollbackExpiredOnGateAsync()
    {
        long deadline = Volatile.Read(ref _idleDeadlineTicks);
        if (deadline <= 0 || Stopwatch.GetTimestamp() < deadline)
        {
            return;
        }
        (ulong? owner, ulong currentTxId) = _executionGate.GetInteractiveTx();
        if (owner is null || currentTxId == 0 || currentTxId != Volatile.Read(ref _timerTxId))
        {
            return;
        }
        await ExecuteRollbackCoreOnGateAsync(owner.Value, currentTxId, markTimedOut: true).ConfigureAwait(false);
    }

    /// <summary>切断またはアイドル超過した対話型トランザクションを強制ロールバックします。</summary>
    public async Task ForceRollbackAsync(ulong sessionId, ulong expectedTxId, bool enforceIdleDeadline)
    {
        using AsyncExecutionGate.WaitTicket ticket = _executionGate.EnqueueTicket(
            isWrite: true,
            sessionId: sessionId,
            bypassInteractiveTxWait: true,
            cancellationToken: CancellationToken.None);
        await ticket.WaitAsync().ConfigureAwait(false);
        (ulong? owner, ulong currentTxId) = _executionGate.GetInteractiveTx();
        if (owner != sessionId || currentTxId != expectedTxId)
        {
            return;
        }
        if (enforceIdleDeadline)
        {
            long deadline = Volatile.Read(ref _idleDeadlineTicks);
            if (deadline <= 0)
            {
                return;
            }
            long remainingTicks = deadline - Stopwatch.GetTimestamp();
            if (remainingTicks > 0)
            {
                // OS タイマーが早期起床した場合は残り時間で再スケジュールする。
                long remainingMs = Math.Max(1L, (long)Math.Ceiling(remainingTicks * 1000.0 / Stopwatch.Frequency));
                try
                {
                    _idleTimer?.Change(TimeSpan.FromMilliseconds(remainingMs), Timeout.InfiniteTimeSpan);
                }
                catch (ObjectDisposedException)
                {
                }
                return;
            }
        }
        await ExecuteRollbackCoreOnGateAsync(sessionId, currentTxId, markTimedOut: enforceIdleDeadline).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public void Dispose() => DisarmTimer();

    /// <inheritdoc />
    public ValueTask DisposeAsync() => DisarmTimerAsync();

    /// <summary>現在時刻から単調増加クロック単位のアイドルタイムアウト期限を算出します。</summary>
    private long ComputeDeadlineTicks()
    {
        long now = Stopwatch.GetTimestamp();
        long delta = (long)Math.Ceiling(_idleTimeout.TotalSeconds * Stopwatch.Frequency);
        if (delta <= 0)
        {
            return now;
        }
        return long.MaxValue - now < delta ? long.MaxValue : now + delta;
    }

    /// <summary>対話型トランザクションのアイドルタイムアウトタイマーを起動します。</summary>
    private void ArmTimer(ulong sessionId, ulong txId)
    {
        if (_idleTimeout <= TimeSpan.Zero)
        {
            return;
        }
        Timer? old;
        lock (_timerLock)
        {
            old = _idleTimer;
            _idleTimer = null;
            Volatile.Write(ref _timerTxId, txId);
            Volatile.Write(ref _idleDeadlineTicks, ComputeDeadlineTicks());
            _activeOwnerRequests = 0;
            _idleTimer = new Timer(
                _ =>
                {
                    if (_isStopping())
                    {
                        return;
                    }
                    // StopCoreAsync の完了待機対象に含め、_shm.Dispose() との競合を防ぐ。
                    _trackTask(ForceRollbackAsync(sessionId, txId, enforceIdleDeadline: true));
                },
                null,
                _idleTimeout,
                Timeout.InfiniteTimeSpan);
        }
        old?.Dispose();
    }

    /// <summary>ゲート保持下で対話型トランザクションのタイマー解除・ロールバック・排他解放を実行します。</summary>
    private async Task ExecuteRollbackCoreOnGateAsync(ulong sessionId, ulong currentTxId, bool markTimedOut)
    {
        DisarmTimer();
        Interlocked.Exchange(ref _activeLeaseTracker, null)?.Rollback(_releaseSessionLease);
        if (markTimedOut && _sessionLookup(sessionId) is { } session)
        {
            session.MarkInteractiveTxTimedOut(currentTxId);
        }
        try
        {
            if (_txHandler is not null)
            {
                await RunTxCallbackAsync(() => _txHandler.RollbackAsync(currentTxId, CancellationToken.None)).ConfigureAwait(false);
            }
        }
        catch
        {
        }
        finally
        {
            _executionGate.EndInteractiveTx(sessionId, currentTxId);
        }
    }

    /// <summary>トランザクションコールバックをコマンド用スケジューラ上で実行します。</summary>
    private async Task RunTxCallbackAsync(Func<Task> action)
    {
        if (_commandScheduler is null)
        {
            await action().ConfigureAwait(false);
            return;
        }

        Task<Task> scheduled = Task.Factory.StartNew(
            action,
            CancellationToken.None,
            TaskCreationOptions.DenyChildAttach,
            _commandScheduler);
        await (await scheduled.ConfigureAwait(false)).ConfigureAwait(false);
    }
}
