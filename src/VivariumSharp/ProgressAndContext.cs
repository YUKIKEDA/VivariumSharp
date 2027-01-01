namespace VivariumSharp;

/// <summary>
/// RPC 呼び出しの進捗率（<c>0.0</c> 〜 <c>1.0</c>）および任意の状態メッセージを表します。
/// </summary>
/// <param name="Progress">完了割合（<c>0.0</c> 〜 <c>1.0</c> にクランプされます）。</param>
/// <param name="Message">呼び出し元へ通知する任意の状態メッセージ。</param>
public readonly record struct VivariumProgress(double Progress, string? Message = null);

/// <summary>
/// バッチトランザクションおよび対話型トランザクションのライフサイクルコールバックを定義します。
/// </summary>
public interface IVivariumTransactionHandler
{
    /// <summary>
    /// トランザクションスコープを開始します。
    /// </summary>
    /// <param name="txId">ホストが割り当てたトランザクション識別子。</param>
    /// <param name="label">人間が識別するためのトランザクションラベル。</param>
    /// <param name="cancellationToken">ホスト停止時などに通知されるキャンセルトークン。</param>
    Task BeginAsync(ulong txId, string label, CancellationToken cancellationToken);

    /// <summary>
    /// アクティブなトランザクションをコミットします。
    /// </summary>
    /// <param name="txId">ホストが割り当てたトランザクション識別子。</param>
    /// <param name="cancellationToken">ホスト停止時などに通知されるキャンセルトークン。</param>
    Task CommitAsync(ulong txId, CancellationToken cancellationToken);

    /// <summary>
    /// アクティブなトランザクションをロールバックします。
    /// </summary>
    /// <param name="txId">ホストが割り当てたトランザクション識別子。</param>
    /// <param name="cancellationToken">ホスト停止時などに通知されるキャンセルトークン。</param>
    Task RollbackAsync(ulong txId, CancellationToken cancellationToken);
}

/// <summary>
/// 個別の RPC 呼び出しに関連付けられるコンテキスト情報と共有メモリ確保ヘルパーを提供します。
/// </summary>
public sealed class VivariumRequestContext
{
    /// <summary>このリクエスト中に <c>ctx.Alloc*</c> で確保したリース識別子の保護ロック。</summary>
    private readonly object _leaseLock = new();

    /// <summary>ハンドラ例外時の自動回収用に追跡するリース識別子一覧。</summary>
    private List<string>? _allocatedLeases;

    /// <summary>所属トランザクション全体のロールバック時に共有回収するリーストラッカー。</summary>
    private readonly TransactionLeaseTracker? _txLeaseTracker;

    /// <summary>
    /// 実行中の RPC 呼び出しに対応するコンテキストを初期化します。
    /// </summary>
    internal VivariumRequestContext(
        VivariumHost host,
        ulong reqId,
        ulong txId,
        ulong sessionId,
        CancellationToken cancellationToken,
        TransactionLeaseTracker? txLeaseTracker = null)
    {
        Host = host;
        ReqId = reqId;
        TxId = txId;
        SessionId = sessionId;
        CancellationToken = cancellationToken;
        _txLeaseTracker = txLeaseTracker;
        // 進捗通知レポーターは生成ディスパッチャが任意の引数位置へ自動注入します。
        Progress = new RequestProgressReporter(host, reqId);
    }

    /// <summary>このリクエストを処理している親ホストインスタンスを取得します。</summary>
    public VivariumHost Host { get; }

    /// <summary>ホスト内部で一意なリクエスト相関識別子を取得します。</summary>
    public ulong ReqId { get; }

    /// <summary>アクティブなトランザクション識別子を取得します。トランザクション外では <c>0</c> です。</summary>
    public ulong TxId { get; }

    /// <summary>呼び出し元 Python セッションの識別子を取得します。</summary>
    public ulong SessionId { get; }

    /// <summary><c>$/cancelRequest</c> 受信時にキャンセルされるトークンを取得します。</summary>
    public CancellationToken CancellationToken { get; }

    /// <summary>
    /// <c>IProgress&lt;VivariumProgress&gt;</c> 経由で進捗を通知するレポーターを取得します。
    /// </summary>
    public IProgress<VivariumProgress> Progress { get; }

    /// <summary>
    /// 呼び出し元へ <c>$/progress</c> 通知を送信します。
    /// </summary>
    /// <param name="progress">完了割合（<c>0.0</c> 〜 <c>1.0</c> にクランプされます）。</param>
    /// <param name="message">任意の進捗メッセージ。</param>
    public void ReportProgress(double progress, string? message = null) =>
        Host.ReportProgress(ReqId, progress, message);

    /// <summary>
    /// 呼び出し元セッションが所有するゼロコピー共有メモリバイトバッファを確保します。
    /// </summary>
    /// <param name="byteLength">確保するバイト長（<c>0</c> 以上）。</param>
    /// <param name="clientReadOnly"><see langword="true"/> の場合、Python 側では読み取り専用として扱われます。</param>
    /// <returns>破棄時にホスト側ピンを解除する <see cref="SharedBlob"/>。</returns>
    public SharedBlob AllocBlob(int byteLength, bool clientReadOnly = false)
    {
        SharedBlob blob = Host.AllocBlob(byteLength, clientReadOnly, SessionId);
        TrackAllocatedLease(blob.Descriptor.LeaseId);
        return blob;
    }

    /// <summary>
    /// 呼び出し元セッションが所有するゼロコピー共有メモリテンソルを確保します。
    /// </summary>
    /// <typeparam name="T">DLPack 要素型（<c>bool</c>, <c>sbyte</c>, <c>byte</c>, <c>short</c>, <c>ushort</c>, <c>int</c>, <c>uint</c>, <c>long</c>, <c>ulong</c>, <c>Half</c>, <c>float</c>, <c>double</c>）。</typeparam>
    /// <param name="shape">各次元の要素数。</param>
    /// <param name="clientReadOnly"><see langword="true"/> の場合、Python 側では読み取り専用として扱われます。</param>
    /// <returns>破棄時にホスト側ピンを解除する <see cref="SharedTensor{T}"/>。</returns>
    public SharedTensor<T> AllocTensor<T>(ReadOnlySpan<long> shape, bool clientReadOnly = false)
        where T : unmanaged
    {
        SharedTensor<T> tensor = Host.AllocTensor<T>(shape, clientReadOnly, SessionId);
        TrackAllocatedLease(tensor.Descriptor.Blob.LeaseId);
        return tensor;
    }

    /// <summary>
    /// 呼び出し元セッションが所有する共有メモリースの基本参照を解放します。
    /// </summary>
    /// <param name="leaseId">解放するリース識別子（<see cref="BlobRef.LeaseId"/>）。</param>
    /// <returns>解放された場合 <see langword="true"/>、既に解放済みまたは存在しない場合 <see langword="false"/>。</returns>
    public bool ReleaseLease(string leaseId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(leaseId);
        lock (_leaseLock)
        {
            _allocatedLeases?.Remove(leaseId);
        }
        _txLeaseTracker?.Untrack(leaseId);
        return Host.ReleaseSessionLease(leaseId, SessionId);
    }

    /// <summary>ハンドラ例外時の自動回収対象としてリース識別子を記録します。</summary>
    private void TrackAllocatedLease(string leaseId)
    {
        lock (_leaseLock)
        {
            _allocatedLeases ??= [];
            _allocatedLeases.Add(leaseId);
        }
        _txLeaseTracker?.Track(leaseId);
    }

    /// <summary>ハンドラ例外送出時に、このリクエスト内で確保された未解放リースをベストエフォートで回収します。</summary>
    internal void RollbackAllocatedLeases()
    {
        List<string>? snapshot;
        lock (_leaseLock)
        {
            if (_allocatedLeases is null || _allocatedLeases.Count == 0)
            {
                return;
            }
            snapshot = [.. _allocatedLeases];
            _allocatedLeases.Clear();
        }
        foreach (string leaseId in snapshot)
        {
            _txLeaseTracker?.Untrack(leaseId);
            try
            {
                Host.ReleaseSessionLease(leaseId, SessionId);
            }
            catch (VivariumRpcException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    /// <summary>トランザクション境界を跨いで確保された未解放リースを一括追跡・ロールバックする内部トラッカーです。</summary>
    internal sealed class TransactionLeaseTracker
    {
        /// <summary>リース一覧の保護ロック。</summary>
        private readonly object _gate = new();
        /// <summary>トランザクション中に確保されたリース ID 一覧。</summary>
        private readonly List<string> _leaseIds = [];
        /// <summary>リース所有セッション ID。</summary>
        private readonly ulong _sessionId;

        /// <summary>対象セッション ID でトラッカーを初期化します。</summary>
        public TransactionLeaseTracker(ulong sessionId)
        {
            _sessionId = sessionId;
        }

        /// <summary>リース ID をロールバック回収対象へ追加します。</summary>
        public void Track(string leaseId)
        {
            lock (_gate)
            {
                _leaseIds.Add(leaseId);
            }
        }

        /// <summary>既に個別解放されたリース ID を追跡対象から除外します。</summary>
        public void Untrack(string leaseId)
        {
            lock (_gate)
            {
                _leaseIds.Remove(leaseId);
            }
        }

        /// <summary>トランザクション正常コミット時に追跡記録を破棄します。</summary>
        public void Clear()
        {
            lock (_gate)
            {
                _leaseIds.Clear();
            }
        }

        /// <summary>ロールバック時に追跡中の全未解放リースをベストエフォートで回収します。</summary>
        public void Rollback(VivariumHost host) => Rollback((leaseId, sessionId) => host.ReleaseSessionLease(leaseId, sessionId));

        /// <summary>任意の解放デリゲートを使って追跡中の全未解放リースをベストエフォートで回収します。</summary>
        public void Rollback(Action<string, ulong> releaseSessionLease)
        {
            string[] snapshot;
            lock (_gate)
            {
                if (_leaseIds.Count == 0)
                {
                    return;
                }
                snapshot = [.. _leaseIds];
                _leaseIds.Clear();
            }
            foreach (string leaseId in snapshot)
            {
                try
                {
                    releaseSessionLease(leaseId, _sessionId);
                }
                catch (VivariumRpcException)
                {
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }
    }

    /// <summary>
    /// 既存の共有メモリリース ID をピン留めしてバイトビューを取得します。
    /// </summary>
    /// <param name="leaseId"><see cref="BlobRef.LeaseId"/> または <see cref="TensorRef.Blob"/> のリース識別子。</param>
    /// <returns>マッピングを生存維持する <see cref="SharedBlob"/> ガード。</returns>
    public SharedBlob PinLease(string leaseId) => Host.PinLease(leaseId);

    /// <summary>
    /// 既存の <see cref="BlobRef"/> スライスを境界検証付きでピン留めしてバイトビューを取得します。
    /// </summary>
    /// <param name="descriptor">検証対象の <see cref="BlobRef"/> 記述子。</param>
    /// <returns>マッピングを生存維持する <see cref="SharedBlob"/> ガード。</returns>
    public SharedBlob PinBlob(BlobRef descriptor) => Host.PinBlob(descriptor);

    /// <summary>
    /// 既存の共有メモリリース ID をピン留めし、テンソル記述子と照合して型付きビューを取得します。
    /// </summary>
    /// <typeparam name="T">記述子の <see cref="TensorRef.Dtype"/> に一致するアンマネージ要素型。</typeparam>
    /// <param name="descriptor">検証対象の <see cref="TensorRef"/> 記述子。</param>
    /// <returns>マッピングを生存維持する <see cref="SharedTensor{T}"/> ガード。</returns>
    public SharedTensor<T> PinTensor<T>(TensorRef descriptor)
        where T : unmanaged =>
        Host.PinTensor<T>(descriptor);

    /// <summary>
    /// <see cref="IProgress{T}"/> を <see cref="VivariumHost.ReportProgress"/> へ転送する内部レポーターです。
    /// </summary>
    private sealed class RequestProgressReporter : IProgress<VivariumProgress>
    {
        /// <summary>内部ホストインスタンス。</summary>
        private readonly VivariumHost _host;
        /// <summary>このリクエスト固有の相関 ID。</summary>
        private readonly ulong _reqId;

        /// <summary>親ホストとリクエスト ID を指定してレポーターを初期化します。</summary>
        public RequestProgressReporter(VivariumHost host, ulong reqId)
        {
            // RequestContext はハンドラ終了後のリークを防ぐためホストが管理する reqId を保持します。
            _host = host;
            _reqId = reqId;
        }

        /// <inheritdoc />
        public void Report(VivariumProgress value) =>
            _host.ReportProgress(_reqId, value.Progress, value.Message);
    }
}
