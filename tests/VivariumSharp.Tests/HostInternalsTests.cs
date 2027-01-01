using System.Text;
using System.Text.Json;
using VivariumSharp.Concurrency;
using VivariumSharp.Transport;
using Xunit;

namespace VivariumSharp.Tests;

/// <summary>
/// タイマー精度に依存するテストを他クラスの並列負荷から隔離する xUnit コレクション定義です。
/// </summary>
[CollectionDefinition("TimingSensitive", DisableParallelization = true)]
public sealed class TimingSensitiveCollectionDefinition
{
}

/// <summary>
/// 分割後の内部モジュール（<see cref="ClientSession"/>・<see cref="RequestCancelSlot"/>・
/// <see cref="JsonRpcWireCodec"/>・<see cref="InteractiveTransactionCoordinator"/>）の状態遷移を直接検証します。
/// </summary>
[Collection("TimingSensitive")]
public sealed class HostInternalsTests
{
    /// <summary>LSP フレームバイト列から送信された JSON 本文を順次読み出します。</summary>
    private static List<string> ReadAllFrames(byte[] streamBytes)
    {
        var results = new List<string>();
        int offset = 0;
        while (offset < streamBytes.Length)
        {
            int sep = streamBytes.AsSpan(offset).IndexOf("\r\n\r\n"u8);
            Assert.True(sep > 0);
            string header = Encoding.ASCII.GetString(streamBytes, offset, sep);
            int colon = header.IndexOf(':');
            int len = int.Parse(header[(colon + 1)..].Trim(), System.Globalization.CultureInfo.InvariantCulture);
            offset += sep + 4;
            results.Add(Encoding.UTF8.GetString(streamBytes, offset, len));
            offset += len;
        }
        return results;
    }

    /// <summary>単一 FIFO 送信チャネルが進捗通知と応答の順序を保ち、通知上限超過時は非ブロッキング破棄することを検証します。</summary>
    [Fact]
    public async Task ClientSession_PreservesFifoOrderAndDropsExcessNotifications()
    {
        using var ms = new MemoryStream();
        await using var session = new ClientSession(1, new LspFrameStream(ms, 1024 * 1024), maxBufferedNotifications: 2, maxPendingResponses: 4);

        // 送信ループ起動前に 3 件の通知と 1 件の応答を投入すると、通知 3 件目だけが破棄され順序が保たれる。
        session.TryEnqueueNotification("{\"n\":1}"u8.ToArray());
        session.TryEnqueueNotification("{\"n\":2}"u8.ToArray());
        session.TryEnqueueNotification("{\"n\":3}"u8.ToArray());
        session.TryEnqueueResponse("{\"r\":1}"u8.ToArray());
        session.CompleteOutbound();

        await session.StartWriterLoop();
        List<string> frames = ReadAllFrames(ms.ToArray());
        Assert.Equal(["{\"n\":1}", "{\"n\":2}", "{\"r\":1}"], frames);
    }

    /// <summary>応答キュー上限超過時にセッションが切断されることを検証します。</summary>
    [Fact]
    public async Task ClientSession_ClosesWhenPendingResponseLimitExceeded()
    {
        using var ms = new MemoryStream();
        await using var session = new ClientSession(2, new LspFrameStream(ms, 1024 * 1024), maxBufferedNotifications: 2, maxPendingResponses: 2);

        session.TryEnqueueResponse("{\"r\":1}"u8.ToArray());
        session.TryEnqueueResponse("{\"r\":2}"u8.ToArray());
        Assert.False(session.IsClosed);

        // 上限（2）を超える 3 件目の投入でメモリ肥大化防止のため即座にクローズされる。
        session.TryEnqueueResponse("{\"r\":3}"u8.ToArray());
        Assert.True(session.IsClosed);
    }

    /// <summary>TryRegisterInflight と Close の並列競合時に未キャンセルのまま残留する要求が出ないことを検証します。</summary>
    [Fact]
    public async Task ClientSession_ConcurrentRegisterAndClose_AlwaysCancelsLateSlot()
    {
        for (int i = 0; i < 200; i++)
        {
            using var ms = new MemoryStream();
            await using var session = new ClientSession((ulong)(i + 1), new LspFrameStream(ms, 65536), 4, 4);
            using var slot = new RequestCancelSlot(session.SessionId, (ulong)(i + 1), "1"u8.ToArray(), Timeout.InfiniteTimeSpan, CancellationToken.None, session.ClosedToken);
            bool registered = false;
            var gate = new ManualResetEventSlim(false);
            Task t1 = Task.Run(() =>
            {
                gate.Wait();
                registered = session.TryRegisterInflight("1", slot);
            });
            Task t2 = Task.Run(() =>
            {
                gate.Wait();
                session.Close();
            });
            gate.Set();
            await Task.WhenAll(t1, t2);
            // 登録成功でも失敗でもセッション閉鎖後は必ずトークンがキャンセルされている。
            Assert.True(slot.Token.IsCancellationRequested, $"iter={i}, registered={registered}");
        }
    }

    /// <summary>RequestCancelSlot の並列 TryCancel / Dispose が例外を起こさないことを検証します。</summary>
    [Fact]
    public async Task RequestCancelSlot_ConcurrentCancelAndDispose_DoesNotThrow()
    {
        for (int i = 0; i < 300; i++)
        {
            var slot = new RequestCancelSlot(1, (ulong)i, "9"u8.ToArray(), Timeout.InfiniteTimeSpan, CancellationToken.None, CancellationToken.None);
            var start = new ManualResetEventSlim(false);
            Task cancelTask = Task.Run(() =>
            {
                start.Wait();
                slot.TryCancel();
            });
            Task disposeTask = Task.Run(() =>
            {
                start.Wait();
                slot.Dispose();
            });
            start.Set();
            await Task.WhenAll(cancelTask, disposeTask);
        }
    }

    /// <summary>JsonRpcWireCodec のゼロコピー params スライス・txId 検証・不正 JSON からのルート id 救出を検証します。</summary>
    [Fact]
    public void JsonRpcWireCodec_ParsesZeroCopyAndRescuesRootIdOnly()
    {
        byte[] okFrame = "{\"jsonrpc\":\"2.0\",\"id\":42,\"txId\":7,\"method\":\"a.b\",\"params\":{\"x\":1}}"u8.ToArray();
        Assert.True(JsonRpcWireCodec.TryParseSessionFrame(okFrame, out var parsed, out _, out _));
        Assert.Equal("a.b", parsed.Method);
        Assert.Equal("42", parsed.WireIdKey);
        Assert.Equal(7UL, parsed.TxId);
        Assert.Equal("{\"x\":1}", Encoding.UTF8.GetString(parsed.ParamsJson.Span));

        // 壊れた JSON 内でネストされた "id" を無視し、ルート直下の "id" だけを救出する。
        byte[] badFrame = "{\"jsonrpc\":\"2.0\",\"params\":{\"id\":999,\"bad\":NaN},\"id\":\"req-7\"}"u8.ToArray();
        Assert.False(JsonRpcWireCodec.TryParseSessionFrame(badFrame, out _, out byte[] errId, out _));
        Assert.Equal("\"req-7\"", Encoding.UTF8.GetString(errId));

        byte[] badTxId = "{\"jsonrpc\":\"2.0\",\"id\":5,\"txId\":\"oops\",\"method\":\"a.b\"}"u8.ToArray();
        Assert.False(JsonRpcWireCodec.TryParseSessionFrame(badTxId, out _, out byte[] txErrId, out _));
        Assert.Equal("5", Encoding.UTF8.GetString(txErrId));
    }

    /// <summary>対話型 Tx の一時停止/再開・単調増加期限ロールバック・コミット例外時のリース回収を検証します。</summary>
    [Fact]
    public async Task InteractiveTransactionCoordinator_PauseResumeDeadlineAndLeaseRollback()
    {
        var gate = new AsyncExecutionGate();
        var released = new List<(string LeaseId, ulong SessionId)>();
        var handler = new RecordingTxHandler();
        using var ms = new MemoryStream();
        await using var session = new ClientSession(10, new LspFrameStream(ms, 65536), 8, 8);
        var trackedTasks = new List<Task>();
        bool stopping = false;

        var coordinator = new InteractiveTransactionCoordinator(
            gate,
            handler,
            commandScheduler: null,
            idleTimeout: TimeSpan.FromMilliseconds(220),
            maxBatchCommands: 4,
            sessionLookup: id => id == session.SessionId ? session : null,
            methodLookup: name => name == "cmd.alloc"
                ? new VivariumMethodDescriptor(name, IsQuery: false, (_, _) => Task.FromResult("null"u8.ToArray()))
                : null,
            invokeMethod: (_, _, _, _, _, _, tracker) =>
            {
                tracker?.Track("lease-tx-1");
                return Task.FromResult("null"u8.ToArray());
            },
            releaseSessionLease: (leaseId, sid) => released.Add((leaseId, sid)),
            trackTask: t => { lock (trackedTasks) trackedTasks.Add(t); },
            isStopping: () => stopping,
            allowInteractiveTransactions: true);

        // 1. 実行中ポーズ時は期限（120ms）を超えてもロールバックされず、再開後の期限超過でロールバックされる。
        byte[] beginJson = await coordinator.HandleTxBeginAsync(session, "{\"label\":\"PauseTest\"}"u8.ToArray(), CancellationToken.None);
        using (var doc = JsonDocument.Parse(beginJson))
        {
            Assert.True(doc.RootElement.GetProperty("txId").GetUInt64() > 0);
        }
        coordinator.PauseTimerIfOwner(session.SessionId);
        await Task.Delay(340);
        await coordinator.RollbackExpiredOnGateAsync();
        Assert.Equal(0, handler.RollbackCount);

        var (_, activeTracker) = coordinator.GetActiveContext();
        activeTracker?.Track("lease-idle-1");
        coordinator.ResumeTimerIfOwner(session.SessionId);
        await Task.Delay(360);
        await coordinator.RollbackExpiredOnGateAsync();
        // 背景タイマーコールバックが先に DisarmTimer() した場合でも完了を確実に待機する。
        Task[] pendingTimerTasks;
        lock (trackedTasks)
        {
            pendingTimerTasks = [.. trackedTasks];
        }
        await Task.WhenAll(pendingTimerTasks);
        Assert.Equal(1, handler.RollbackCount);
        Assert.True(session.IsInteractiveTxTimedOut);
        Assert.Contains(("lease-idle-1", session.SessionId), released);

        // 2. コミット例外時にロールバックと未解放リース回収が同時に走る。
        handler.ThrowOnCommit = true;
        released.Clear();
        await coordinator.HandleTxBeginAsync(session, "{\"label\":\"FailCommit\"}"u8.ToArray(), CancellationToken.None);
        var (_, failTracker) = coordinator.GetActiveContext();
        failTracker?.Track("lease-commit-fail");
        await Assert.ThrowsAsync<VivariumRpcException>(() =>
            coordinator.HandleTxCommitAsync(session, reqTxId: null, CancellationToken.None));
        Assert.Equal(2, handler.RollbackCount);
        Assert.Contains(("lease-commit-fail", session.SessionId), released);

        // 3. バッチ実行失敗時、先行コマンドで確保されたリースが一括回収される。
        handler.ThrowOnCommit = true;
        released.Clear();
        await Assert.ThrowsAsync<VivariumRpcException>(() =>
            coordinator.HandleBatchTransactionAsync(
                session.SessionId,
                reqId: 99,
                "{\"label\":\"BatchFail\",\"commands\":[{\"method\":\"cmd.alloc\",\"params\":{}}]}"u8.ToArray(),
                CancellationToken.None));
        Assert.Contains(("lease-tx-1", session.SessionId), released);

        stopping = true;
        await coordinator.DisarmTimerAsync();
    }

    /// <summary>TouchTimerIfOwner が待機中の対話型 Tx アイドル期限を延長することを検証します。</summary>
    [Fact]
    public async Task InteractiveTransactionCoordinator_TouchTimerExtendsIdleDeadline()
    {
        var gate = new AsyncExecutionGate();
        var handler = new RecordingTxHandler();
        using var ms = new MemoryStream();
        await using var session = new ClientSession(20, new LspFrameStream(ms, 65536), 8, 8);
        var tracked = new List<Task>();
        var coordinator = new InteractiveTransactionCoordinator(
            gate,
            handler,
            commandScheduler: null,
            idleTimeout: TimeSpan.FromMilliseconds(320),
            maxBatchCommands: 4,
            sessionLookup: id => id == session.SessionId ? session : null,
            methodLookup: _ => null,
            invokeMethod: (_, _, _, _, _, _, _) => Task.FromResult("null"u8.ToArray()),
            releaseSessionLease: (_, _) => { },
            trackTask: t => { lock (tracked) tracked.Add(t); },
            isStopping: () => false,
            allowInteractiveTransactions: true);

        await coordinator.HandleTxBeginAsync(session, "{\"label\":\"TouchTest\"}"u8.ToArray(), CancellationToken.None);
        // 100ms おきに TouchTimerIfOwner を呼ぶことで合計 300ms 経過してもタイムアウトしない。
        for (int i = 0; i < 3; i++)
        {
            await Task.Delay(100);
            coordinator.TouchTimerIfOwner(session.SessionId);
        }
        await coordinator.RollbackExpiredOnGateAsync();
        Assert.Equal(0, handler.RollbackCount);
        await coordinator.DisarmTimerAsync();
    }

    /// <summary>
    /// JsonRpcWireCodec がキー順序に依存せず id を救出し、非文字列 method・欠落 method・不正 jsonrpc を拒否することを検証します。
    /// </summary>
    [Fact]
    public void JsonRpcWireCodec_RejectsBadKeyOrderTxIdNonStringMethodAndInvalidJsonRpc()
    {
        // txId 不正が id より先に出現しても後続の id: 42 が救出される。
        byte[] txBeforeId = "{\"jsonrpc\":\"2.0\",\"txId\":-1,\"id\":42,\"method\":\"note.list\"}"u8.ToArray();
        Assert.False(JsonRpcWireCodec.TryParseSessionFrame(txBeforeId, out _, out byte[] id42, out _));
        Assert.Equal("42", Encoding.UTF8.GetString(id42));

        // 非文字列 method が id より先・後のどちらに出現しても -32600 相当の解析失敗かつ id が救出される。
        byte[] badMethodBefore = "{\"jsonrpc\":\"2.0\",\"method\":12345,\"id\":99}"u8.ToArray();
        Assert.False(JsonRpcWireCodec.TryParseSessionFrame(badMethodBefore, out _, out byte[] id99, out _));
        Assert.Equal("99", Encoding.UTF8.GetString(id99));

        byte[] badMethodAfter = "{\"jsonrpc\":\"2.0\",\"id\":100,\"method\":true}"u8.ToArray();
        Assert.False(JsonRpcWireCodec.TryParseSessionFrame(badMethodAfter, out _, out byte[] id100, out _));
        Assert.Equal("100", Encoding.UTF8.GetString(id100));

        // method 欠落・空文字列・不正 jsonrpc バージョンもすべて拒否して id を返す。
        byte[] missingMethod = "{\"jsonrpc\":\"2.0\",\"id\":7,\"params\":{}}"u8.ToArray();
        Assert.False(JsonRpcWireCodec.TryParseSessionFrame(missingMethod, out _, out byte[] id7, out _));
        Assert.Equal("7", Encoding.UTF8.GetString(id7));

        byte[] badVersion = "{\"jsonrpc\":\"1.0\",\"id\":8,\"method\":\"note.list\"}"u8.ToArray();
        Assert.False(JsonRpcWireCodec.TryParseSessionFrame(badVersion, out _, out byte[] id8, out _));
        Assert.Equal("8", Encoding.UTF8.GetString(id8));

        byte[] emptyMethod = "{\"jsonrpc\":\"2.0\",\"id\":9,\"method\":\"  \"}"u8.ToArray();
        Assert.False(JsonRpcWireCodec.TryParseSessionFrame(emptyMethod, out _, out byte[] id9, out _));
        Assert.Equal("9", Encoding.UTF8.GetString(id9));

        // jsonrpc 欠落を拒否し、後続の id を救出する。
        byte[] missingJsonRpc = "{\"id\":11,\"method\":\"note.list\"}"u8.ToArray();
        Assert.False(JsonRpcWireCodec.TryParseSessionFrame(missingJsonRpc, out _, out byte[] id11, out _));
        Assert.Equal("11", Encoding.UTF8.GetString(id11));

        // 明示的な "id": null は応答必須の Request、id 省略は Notification として区別される。
        byte[] explicitNullId = "{\"jsonrpc\":\"2.0\",\"id\":null,\"method\":\"note.list\"}"u8.ToArray();
        Assert.True(JsonRpcWireCodec.TryParseSessionFrame(explicitNullId, out var nullIdFrame, out _, out _));
        Assert.NotNull(nullIdFrame.WireIdJson);
        Assert.Equal("null", nullIdFrame.WireIdKey);

        byte[] omittedId = "{\"jsonrpc\":\"2.0\",\"method\":\"note.list\"}"u8.ToArray();
        Assert.True(JsonRpcWireCodec.TryParseSessionFrame(omittedId, out var notifyFrame, out _, out _));
        Assert.Null(notifyFrame.WireIdJson);
        Assert.Null(notifyFrame.WireIdKey);
    }

    /// <summary>
    /// 並行する PauseTimerIfOwner / ResumeTimerIfOwner が参照カウントされ、
    /// 1 件目の完了ではアイドル期限が再開せず全件完了後にのみ期限切れになることを検証します。
    /// </summary>
    [Fact]
    public async Task InteractiveTransactionCoordinator_RefCountsConcurrentPauseAndResume()
    {
        var gate = new AsyncExecutionGate();
        var handler = new RecordingTxHandler();
        using var ms = new MemoryStream();
        await using var session = new ClientSession(25, new LspFrameStream(ms, 65536), 8, 8);
        var tracked = new List<Task>();
        var coordinator = new InteractiveTransactionCoordinator(
            gate,
            handler,
            commandScheduler: null,
            idleTimeout: TimeSpan.FromMilliseconds(220),
            maxBatchCommands: 4,
            sessionLookup: id => id == session.SessionId ? session : null,
            methodLookup: _ => null,
            invokeMethod: (_, _, _, _, _, _, _) => Task.FromResult("null"u8.ToArray()),
            releaseSessionLease: (_, _) => { },
            trackTask: t => { lock (tracked) tracked.Add(t); },
            isStopping: () => false,
            allowInteractiveTransactions: true);

        await coordinator.HandleTxBeginAsync(session, "{\"label\":\"NestedPause\"}"u8.ToArray(), CancellationToken.None);
        ulong p1 = coordinator.PauseTimerIfOwner(session.SessionId);
        ulong p2 = coordinator.PauseTimerIfOwner(session.SessionId);
        Assert.True(p1 > 0);
        Assert.Equal(p1, p2);

        // 1 件目完了後も 2 件目が実行中のためアイドルタイムアウトしない。
        coordinator.ResumeTimerIfOwner(session.SessionId, p1);
        await Task.Delay(320);
        await coordinator.RollbackExpiredOnGateAsync();
        Assert.Equal(0, handler.RollbackCount);

        // 2 件目完了後にのみアイドルカウントダウンが開始し、期限超過でロールバックされる。
        coordinator.ResumeTimerIfOwner(session.SessionId, p2);
        await Task.Delay(340);
        await coordinator.RollbackExpiredOnGateAsync();
        Task[] pending;
        lock (tracked)
        {
            pending = [.. tracked];
        }
        await Task.WhenAll(pending);
        Assert.Equal(1, handler.RollbackCount);
        await coordinator.DisarmTimerAsync();
    }

    /// <summary>
    /// VivariumHostOptions の既定値（対話型 Tx 無効・アイドル期限 30 秒）と、
    /// 無効時でもバッチトランザクションが動作しつつ rpc.tx.begin のみが -32004 で拒否されることを検証します。
    /// </summary>
    [Fact]
    public async Task InteractiveTransactionOptIn_DefaultsSafelyAndRejectsBeginWhenDisabled()
    {
        var opts = new VivariumHostOptions();
        Assert.False(opts.AllowInteractiveTransactions);
        Assert.Equal(TimeSpan.FromSeconds(30), opts.InteractiveTransactionTimeout);

        var gate = new AsyncExecutionGate();
        var handler = new RecordingTxHandler();
        using var ms = new MemoryStream();
        await using var session = new ClientSession(30, new LspFrameStream(ms, 65536), 8, 8);
        var coordinator = new InteractiveTransactionCoordinator(
            gate,
            handler,
            commandScheduler: null,
            idleTimeout: opts.InteractiveTransactionTimeout,
            maxBatchCommands: 4,
            sessionLookup: id => id == session.SessionId ? session : null,
            methodLookup: name => name == "cmd.noop"
                ? new VivariumMethodDescriptor(name, IsQuery: false, (_, _) => Task.FromResult("1"u8.ToArray()))
                : null,
            invokeMethod: (_, _, _, _, _, _, _) => Task.FromResult("1"u8.ToArray()),
            releaseSessionLease: (_, _) => { },
            trackTask: _ => { },
            isStopping: () => false);

        VivariumRpcException ex = await Assert.ThrowsAsync<VivariumRpcException>(() =>
            coordinator.HandleTxBeginAsync(session, "{\"label\":\"Disabled\"}"u8.ToArray(), CancellationToken.None));
        Assert.Equal(VivariumErrorCodes.TransactionAborted, ex.RpcCode);

        byte[] batchResult = await coordinator.HandleBatchTransactionAsync(
            session.SessionId,
            reqId: 1,
            "{\"label\":\"BatchStillWorks\",\"commands\":[{\"method\":\"cmd.noop\",\"params\":{}}]}"u8.ToArray(),
            CancellationToken.None);
        using var doc = JsonDocument.Parse(batchResult);
        Assert.Equal(1, doc.RootElement.GetProperty("results")[0].GetInt32());
        await coordinator.DisarmTimerAsync();
    }

    /// <summary>トランザクションコールバック回数を記録するテスト用ハンドラです。</summary>
    private sealed class RecordingTxHandler : IVivariumTransactionHandler
    {
        /// <summary>コミット時に例外を送出するかどうか。</summary>
        public bool ThrowOnCommit { get; set; }

        /// <summary>ロールバックが呼ばれた回数。</summary>
        private int _rollbackCount;

        /// <summary>ロールバックが呼ばれた回数を取得します。</summary>
        public int RollbackCount => Volatile.Read(ref _rollbackCount);

        /// <inheritdoc />
        public Task BeginAsync(ulong txId, string label, CancellationToken cancellationToken) => Task.CompletedTask;

        /// <inheritdoc />
        public Task CommitAsync(ulong txId, CancellationToken cancellationToken)
        {
            if (ThrowOnCommit)
            {
                throw new InvalidOperationException("commit failed");
            }
            return Task.CompletedTask;
        }

        /// <inheritdoc />
        public Task RollbackAsync(ulong txId, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _rollbackCount);
            return Task.CompletedTask;
        }
    }
}
