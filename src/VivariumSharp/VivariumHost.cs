using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using VivariumSharp.Concurrency;
using VivariumSharp.SharedMemory;
using VivariumSharp.Transport;

namespace VivariumSharp;

/// <summary>
/// Pure C# / NativeAOT 対応のアウトオブプロセス Python プラグインホストです。
/// </summary>
public sealed class VivariumHost : IDisposable, IAsyncDisposable
{
    /// <summary>サポートしているワイヤプロトコルバージョン。</summary>
    public const string ProtocolVersion = "1.0";

    /// <summary>ホストが公開する契約記述子。</summary>
    private readonly VivariumContractDescriptor _contract;

    /// <summary>ワイヤ名からメソッド記述子への高速参照テーブル。</summary>
    private readonly Dictionary<string, VivariumMethodDescriptor> _methods;

    /// <summary>ホストの待受・並行実行・クォータ設定。</summary>
    private readonly VivariumHostOptions _options;

    /// <summary>クエリ並列 / コマンド直列 / 対話型 Tx 単一所有を制御するゲート。</summary>
    private readonly AsyncExecutionGate _executionGate = new();

    /// <summary>バッチ／対話型トランザクションの状態機械およびアイドルタイマーを管理するコーディネーター。</summary>
    private readonly InteractiveTransactionCoordinator _tx;

    /// <summary>ゼロコピー共有メモリリースとクォータを管理するマネージャ。</summary>
    private readonly SharedMemoryManager _shm;

    /// <summary>256-bit 認証トークン文字列。</summary>
    private readonly string _authToken;

    /// <summary>定数時間比較用の認証トークン UTF-8 バイト列。</summary>
    private readonly byte[] _authTokenUtf8;

    /// <summary>ディスカバリ情報に記録されるホスト固有インスタンス ID。</summary>
    private readonly string _instanceId;

    /// <summary>接続中の全クライアントセッション。</summary>
    private readonly ConcurrentDictionary<ulong, ClientSession> _sessions = new();

    /// <summary>実行中リクエストの協調キャンセルスロット。</summary>
    private readonly ConcurrentDictionary<ulong, RequestCancelSlot> _activeCancels = new();

    /// <summary>ホストが監督中の Python スクリプト一覧。</summary>
    private readonly ConcurrentDictionary<ulong, ScriptSupervisor.ActiveScript> _activeScripts = new();

    /// <summary>停止待機対象の実行中セッション・ディスパッチタスク。</summary>
    private readonly ConcurrentDictionary<long, Task> _inflightTasks = new();

    /// <summary>現在の IPC リスナー。</summary>
    private IIpcListener? _listener;

    /// <summary>ホスト停止時にキャンセルされるトークンソース。</summary>
    private CancellationTokenSource? _hostCts;

    /// <summary>接続受付ループの実行タスク。</summary>
    private Task? _acceptLoopTask;

    /// <summary>公開中の IPC エンドポイント文字列。</summary>
    private string _endpoint = string.Empty;

    /// <summary>書き出されたディスカバリ JSON ファイルパス。</summary>
    private string _sessionFilePath = string.Empty;

    /// <summary>セッション ID 発番カウンタ。</summary>
    private long _nextSessionId;

    /// <summary>リクエスト ID 発番カウンタ。</summary>
    private long _nextReqId;

    /// <summary>スクリプト ID 発番カウンタ。</summary>
    private long _nextScriptId;

    /// <summary>追跡タスクキー発番カウンタ。</summary>
    private long _nextTaskKey;

    /// <summary>起動済みフラグ（0/1）。</summary>
    private int _started;

    /// <summary>停止処理中フラグ（0/1）。</summary>
    private int _stopping;

    /// <summary>破棄済みフラグ（0/1）。</summary>
    private int _disposed;

    /// <summary><see cref="_stopTask"/> 初期化を直列化するロック。</summary>
    private readonly object _stopLock = new();

    /// <summary>冪等な停止処理を共有するタスク。</summary>
    private Task? _stopTask;

    /// <summary>認証済みセッションの現在数。</summary>
    private int _authenticatedSessionCount;

    /// <summary>
    /// 契約記述子とオプションを指定して新しいホストを初期化します。
    /// </summary>
    /// <param name="contract">生成された契約記述子。</param>
    /// <param name="options">待受・認証・並行実行・クォータ設定。</param>
    /// <param name="transactionHandler">任意のトランザクションコールバック実装。</param>
    public VivariumHost(
        VivariumContractDescriptor contract,
        VivariumHostOptions? options = null,
        IVivariumTransactionHandler? transactionHandler = null)
    {
        ArgumentNullException.ThrowIfNull(contract);
        _contract = contract;
        _options = options ?? new VivariumHostOptions();
        _methods = new Dictionary<string, VivariumMethodDescriptor>(StringComparer.Ordinal);
        foreach (VivariumMethodDescriptor m in contract.Methods)
        {
            if (!_methods.TryAdd(m.Method, m))
            {
                throw new ArgumentException($"契約メソッド '{m.Method}' が重複して登録されています。", nameof(contract));
            }
        }

        _authToken = !string.IsNullOrWhiteSpace(_options.CustomAuthToken)
            ? _options.CustomAuthToken!
            : RandomNumberGenerator.GetHexString(64, lowercase: true);
        _authTokenUtf8 = Encoding.UTF8.GetBytes(_authToken);
        _instanceId = $"{contract.PackageName}-{Environment.ProcessId}-{RandomNumberGenerator.GetHexString(8, lowercase: true)}";

        _shm = new SharedMemoryManager(
            _options.MaxLeasesPerSession,
            _options.MaxShmBytesPerSession,
            _options.MaxTotalShmBytes,
            _options.SharedMemoryDir,
            _instanceId);

        _tx = new InteractiveTransactionCoordinator(
            _executionGate,
            transactionHandler,
            _options.CommandScheduler,
            _options.InteractiveTransactionTimeout,
            _options.MaxBatchCommands,
            sessionId => _sessions.TryGetValue(sessionId, out ClientSession? s) ? s : null,
            method => _methods.TryGetValue(method, out VivariumMethodDescriptor d) ? d : null,
            InvokeMethodOnSchedulerAsync,
            (leaseId, sessionId) => _ = ReleaseSessionLease(leaseId, sessionId),
            TrackTask,
            () => Volatile.Read(ref _stopping) != 0,
            _options.IncludeExceptionDetails,
            _options.AllowInteractiveTransactions);
    }

    /// <summary>
    /// <see cref="Start"/> 後にアクティブとなった IPC エンドポイントパスを取得します。
    /// </summary>
    public string Endpoint => _endpoint;

    /// <summary>
    /// 接続認証に使用する 256-bit トークンを取得します。
    /// </summary>
    public string AuthToken => _authToken;

    /// <summary>
    /// セッションディスカバリ情報に記録されるホスト固有インスタンス ID を取得します。
    /// </summary>
    public string InstanceId => _instanceId;

    /// <summary>
    /// 書き出されたセッションディスカバリ JSON ファイルのパスを取得します。無効時は空文字列です。
    /// </summary>
    public string SessionFilePath => _sessionFilePath;

    /// <summary>
    /// ホストが公開している契約のパッケージ名を取得します。
    /// </summary>
    public string PackageName => _contract.PackageName;

    /// <summary>
    /// IPC リスナーを開始し、接続待機ループと必要に応じてセッションディスカバリ登録を行います。
    /// </summary>
    /// <exception cref="InvalidOperationException">既に起動済み、または破棄済みの場合。</exception>
    public void Start()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            throw new InvalidOperationException("VivariumHost は既に起動しています。");
        }

        _listener = OperatingSystem.IsWindows()
            ? new NamedPipeIpcListener(_contract.PackageName, _options.CustomEndpoint)
            : new UnixSocketIpcListener(_options.CustomEndpoint, _options.XdgRuntimeDir);

        _endpoint = _listener.Endpoint;
        _hostCts = new CancellationTokenSource();

        if (_options.EnableSessionDiscovery)
        {
            _sessionFilePath = SessionDiscovery.WriteSessionFile(
                _contract.AppFolder,
                _contract.PackageName,
                _instanceId,
                _endpoint,
                _authToken,
                _options.WindowTitle,
                _options.SessionDiscoveryBaseDir);
        }

        _acceptLoopTask = Task.Run(() => AcceptLoopAsync(_listener, _hostCts.Token));
    }

    /// <summary>
    /// ホストを同期的に停止します。UI スレッドからは <see cref="StopAsync()"/> または <see cref="DisposeAsync"/> を使用してください。
    /// </summary>
    public void Stop() => StopAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();

    /// <summary>
    /// ホストを非同期に停止し、全セッション・スクリプト・共有メモリを解放します。
    /// </summary>
    public Task StopAsync() => StopAsync(TimeSpan.FromSeconds(5));

    /// <summary>
    /// タイムアウトを指定してホストを非同期に停止します。
    /// </summary>
    /// <param name="timeout">実行中タスクの完了を待機する最大時間。</param>
    public Task StopAsync(TimeSpan timeout)
    {
        lock (_stopLock)
        {
            _stopTask ??= StopCoreAsync(timeout);
            return _stopTask;
        }
    }

    /// <summary>
    /// 接続中のすべての認証済みクライアントへイベント通知を非ブロッキングでブロードキャストします。
    /// </summary>
    /// <param name="topic">契約で宣言されたイベントトピック名。</param>
    /// <param name="payloadJson">UTF-8 JSON エンコード済みペイロード。</param>
    public void PublishEventJson(string topic, ReadOnlySpan<byte> payloadJson)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(topic);
        byte[] frame = JsonRpcWireCodec.BuildEventNotification(topic, payloadJson);
        foreach (ClientSession session in _sessions.Values)
        {
            if (session.IsAuthenticated)
            {
                session.TryEnqueueNotification(frame);
            }
        }
    }

    /// <summary>
    /// 実行中の RPC リクエストへ <c>$/progress</c> 通知を送信します。
    /// </summary>
    /// <param name="reqId">対象リクエスト識別子。</param>
    /// <param name="progress">完了割合（<c>0.0</c> 〜 <c>1.0</c> にクランプ）。</param>
    /// <param name="message">任意の進捗メッセージ。</param>
    public void ReportProgress(ulong reqId, double progress, string? message = null)
    {
        if (!_activeCancels.TryGetValue(reqId, out RequestCancelSlot? slot))
        {
            return;
        }
        if (!_sessions.TryGetValue(slot.SessionId, out ClientSession? session))
        {
            return;
        }
        if (slot.WireIdJson.AsSpan().SequenceEqual(JsonRpcWireCodec.NullJsonBytes))
        {
            return;
        }
        double clamped = double.IsNaN(progress) ? 0.0 : Math.Clamp(progress, 0.0, 1.0);
        byte[] frame = JsonRpcWireCodec.BuildProgressNotification(slot.WireIdJson, clamped, message);
        session.TryEnqueueNotification(frame);
    }

    /// <summary>
    /// ホストまたは指定セッションが所有するゼロコピー共有メモリバイトバッファを確保します。
    /// </summary>
    /// <param name="byteLength">確保するバイト長（<c>0</c> 以上）。</param>
    /// <param name="clientReadOnly"><see langword="true"/> の場合、Python 側で読み取り専用になります。</param>
    /// <param name="ownerSessionId">所有セッション ID。ホスト所有の場合は <c>0</c>。</param>
    public SharedBlob AllocBlob(int byteLength, bool clientReadOnly = false, ulong ownerSessionId = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(byteLength);
        return _shm.AllocBlob(byteLength, clientReadOnly, ownerSessionId);
    }

    /// <summary>
    /// <typeparamref name="T"/> から <c>dtype</c> を自動導出し、ゼロコピー共有メモリテンソルを確保します。
    /// </summary>
    /// <typeparam name="T">DLPack 互換のアンマネージ要素型。</typeparam>
    /// <param name="shape">各次元の要素数。</param>
    /// <param name="clientReadOnly"><see langword="true"/> の場合、Python 側で読み取り専用になります。</param>
    /// <param name="ownerSessionId">所有セッション ID。ホスト所有の場合は <c>0</c>。</param>
    public SharedTensor<T> AllocTensor<T>(ReadOnlySpan<long> shape, bool clientReadOnly = false, ulong ownerSessionId = 0)
        where T : unmanaged =>
        _shm.AllocTensor<T>(shape, clientReadOnly, ownerSessionId);

    /// <summary>
    /// 既存の共有メモリリースをピン留めして <see cref="SharedBlob"/> を取得します。
    /// </summary>
    /// <param name="leaseId">リース識別子。</param>
    public SharedBlob PinLease(string leaseId) => _shm.PinLease(leaseId);

    /// <summary>
    /// 既存の <see cref="BlobRef"/> スライスを境界検証付きでピン留めし、<see cref="SharedBlob"/> を取得します。
    /// </summary>
    /// <param name="descriptor">検証対象のバイトバッファ記述子。</param>
    public SharedBlob PinBlob(BlobRef descriptor) => _shm.PinBlob(descriptor);

    /// <summary>
    /// 既存の共有メモリリースをピン留めして型付き <see cref="SharedTensor{T}"/> を取得します。
    /// </summary>
    /// <typeparam name="T">記述子 <see cref="TensorRef.Dtype"/> に一致するアンマネージ型。</typeparam>
    /// <param name="descriptor">検証対象のテンソル記述子。</param>
    public SharedTensor<T> PinTensor<T>(TensorRef descriptor) where T : unmanaged =>
        _shm.PinTensor<T>(descriptor);

    /// <summary>
    /// 指定された共有メモリースの基本参照を解放します。ピン留め中のビューがある場合は全ビューの破棄後に実メモリが回収されます。
    /// </summary>
    /// <param name="leaseId">解放するリース識別子（<see cref="BlobRef.LeaseId"/>）。</param>
    /// <returns>未解放のリースが見つかり解放された場合 <see langword="true"/>、既に解放済みまたは存在しない場合 <see langword="false"/>。</returns>
    public bool ReleaseLease(string leaseId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(leaseId);
        return _shm.ReleaseLease(leaseId, callerSessionId: 0, enforceOwner: false);
    }

    /// <summary>所有セッションを検証して共有メモリースの基本参照を解放します。</summary>
    internal bool ReleaseSessionLease(string leaseId, ulong sessionId) =>
        _shm.ReleaseLease(leaseId, sessionId, enforceOwner: true);

    /// <summary>
    /// 監視付き Python スクリプトをバックグラウンドで起動し、制御用 ID を返します。
    /// </summary>
    /// <param name="options">スクリプト実行設定。</param>
    /// <returns><see cref="KillScript"/> で指定できるスクリプト識別子。</returns>
    public ulong SpawnScript(VivariumScriptOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _stopping) != 0, this);
        if (string.IsNullOrEmpty(_endpoint))
        {
            throw new InvalidOperationException("スクリプトを起動する前に Start() を呼び出してください。");
        }
        ulong scriptId = unchecked((ulong)Interlocked.Increment(ref _nextScriptId));
        var active = ScriptSupervisor.Start(
            scriptId,
            options,
            _contract.EnvPrefix,
            _endpoint,
            _authToken,
            _hostCts?.Token ?? CancellationToken.None);
        // 辞書登録を済ませてから監視を開始し、短命スクリプトでの TryRemove 空振りを防ぎます。
        _activeScripts[scriptId] = active;
        active.StartMonitoring();
        if (Volatile.Read(ref _stopping) != 0)
        {
            active.RequestCancel();
        }
        TrackTask(CleanupSpawnedScriptAsync(scriptId, active));
        return scriptId;
    }

    /// <summary>バックグラウンドスクリプト終了時に辞書除去とハンドル破棄を確実に実行します。</summary>
    private async Task CleanupSpawnedScriptAsync(ulong scriptId, ScriptSupervisor.ActiveScript active)
    {
        try
        {
            await active.Completion.ConfigureAwait(false);
        }
        finally
        {
            _activeScripts.TryRemove(scriptId, out _);
            active.Dispose();
        }
    }

    /// <summary>
    /// 実行中の監視付き Python スクリプトとその子孫プロセスツリーを終了させます。
    /// </summary>
    /// <param name="scriptId"><see cref="SpawnScript"/> が返した識別子。</param>
    public void KillScript(ulong scriptId)
    {
        if (_activeScripts.TryGetValue(scriptId, out ScriptSupervisor.ActiveScript? active))
        {
            active.RequestCancel();
        }
    }

    /// <summary>
    /// 監視付き Python スクリプトを実行し、終了結果を非同期に待機します。
    /// </summary>
    /// <param name="options">スクリプト実行設定。</param>
    /// <param name="cancellationToken">プロセスツリーを強制終了するキャンセルトークン。</param>
    public async Task<VivariumScriptResult> RunScriptAsync(
        VivariumScriptOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _stopping) != 0, this);
        if (string.IsNullOrEmpty(_endpoint))
        {
            throw new InvalidOperationException("スクリプトを実行する前に Start() を呼び出してください。");
        }
        ulong scriptId = unchecked((ulong)Interlocked.Increment(ref _nextScriptId));
        var active = ScriptSupervisor.Start(
            scriptId,
            options,
            _contract.EnvPrefix,
            _endpoint,
            _authToken,
            cancellationToken);
        _activeScripts[scriptId] = active;
        active.StartMonitoring();
        if (Volatile.Read(ref _stopping) != 0)
        {
            active.RequestCancel();
        }
        try
        {
            return await active.Completion.ConfigureAwait(false);
        }
        finally
        {
            _activeScripts.TryRemove(scriptId, out _);
            active.Dispose();
        }
    }

    /// <summary>
    /// 監視付き Python スクリプトの stdout / stderr 行を <see cref="IAsyncEnumerable{T}"/> としてストリーミング受信します。
    /// </summary>
    /// <param name="options">スクリプト実行設定。</param>
    /// <param name="cancellationToken">ストリームとスクリプトを中止するキャンセルトークン。</param>
    public async IAsyncEnumerable<VivariumScriptOutputLine> StreamScriptAsync(
        VivariumScriptOptions options,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        // 子プロセス stdout/stderr 読み取りがブロックしないよう上限付き DropOldest チャネルでメモリ使用量を制限します。
        Channel<VivariumScriptOutputLine> channel = Channel.CreateBounded<VivariumScriptOutputLine>(
            new BoundedChannelOptions(4096)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.DropOldest,
            });
        Action<VivariumScriptOutputLine>? origCallback = options.OnOutput;
        var cloned = new VivariumScriptOptions
        {
            ScriptPath = options.ScriptPath,
            PythonExecutable = options.PythonExecutable,
            AppBaseDirectory = options.AppBaseDirectory,
            SdkDirectory = options.SdkDirectory,
            Args = options.Args,
            Environment = options.Environment,
            Timeout = options.Timeout,
            MaxCapturedOutputBytes = options.MaxCapturedOutputBytes,
            OnOutput = line =>
            {
                channel.Writer.TryWrite(line);
                origCallback?.Invoke(line);
            },
        };

        using var streamCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task<VivariumScriptResult> runTask = RunScriptAsync(cloned, streamCts.Token);
        _ = runTask.ContinueWith(
            _ => channel.Writer.TryComplete(),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        bool completedNormally = false;
        try
        {
            await foreach (VivariumScriptOutputLine line in channel.Reader.ReadAllAsync(streamCts.Token).ConfigureAwait(false))
            {
                yield return line;
            }
            completedNormally = true;
        }
        finally
        {
            if (!runTask.IsCompleted)
            {
                try
                {
                    streamCts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }
            if (!completedNormally)
            {
                try
                {
                    await runTask.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
                catch
                {
                }
            }
        }
        await runTask.ConfigureAwait(false);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        StopAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        _shm.Dispose();
        _hostCts?.Dispose();
        _tx.Dispose();
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        await StopAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        _shm.Dispose();
        _hostCts?.Dispose();
        await _tx.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>リスナー・全セッション・監視スクリプトを停止し、完了を待機します。</summary>
    private async Task StopCoreAsync(TimeSpan timeout)
    {
        Interlocked.Exchange(ref _stopping, 1);
        SessionDiscovery.DeleteSessionFile(_sessionFilePath);
        _sessionFilePath = string.Empty;

        try
        {
            _hostCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        foreach (ScriptSupervisor.ActiveScript script in _activeScripts.Values)
        {
            script.RequestCancel();
        }
        _activeScripts.Clear();

        if (_listener is not null)
        {
            await _listener.DisposeAsync().ConfigureAwait(false);
        }

        await _tx.DisarmTimerAsync().ConfigureAwait(false);
        foreach (ClientSession session in _sessions.Values)
        {
            session.Close();
        }

        if (_acceptLoopTask is not null)
        {
            try
            {
                // Task.WhenAny + Task.Delay は完了後もタイマーを保持するため WaitAsync を使用します（CA2027）。
                await _acceptLoopTask.WaitAsync(timeout).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
            }
        }

        Task[] pending = [.. _inflightTasks.Values];
        if (pending.Length > 0)
        {
            try
            {
                await Task.WhenAll(pending).WaitAsync(timeout).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
            }
        }
    }

    /// <summary>新規 IPC 接続を受け付け、セッション処理タスクを起動し続けます。</summary>
    private async Task AcceptLoopAsync(IIpcListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            Stream stream;
            try
            {
                stream = await listener.AcceptAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch
            {
                if (ct.IsCancellationRequested)
                {
                    break;
                }
                await Task.Delay(25, ct).ConfigureAwait(false);
                continue;
            }

            ulong sessionId = unchecked((ulong)Interlocked.Increment(ref _nextSessionId));
            var session = new ClientSession(
                sessionId,
                new LspFrameStream(stream, _options.MaxFrameBytes),
                _options.MaxBufferedNotificationsPerSession,
                _options.MaxPendingResponsesPerSession);
            _sessions[sessionId] = session;
            _shm.RegisterSession(sessionId);

            long taskKey = Interlocked.Increment(ref _nextTaskKey);
            Task sessionTask = Task.Run(() => RunSessionAsync(session, ct), CancellationToken.None);
            _inflightTasks[taskKey] = sessionTask;
            _ = sessionTask.ContinueWith(
                _ => { _inflightTasks.TryRemove(taskKey, out Task? _); },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    /// <summary>単一クライアントセッションのハンドシェイク・受信ループ・後始末を実行します。</summary>
    private async Task RunSessionAsync(ClientSession session, CancellationToken hostCt)
    {
        using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(hostCt, session.ClosedToken);
        if (_options.HandshakeTimeout > TimeSpan.Zero)
        {
            handshakeCts.CancelAfter(_options.HandshakeTimeout);
        }

        Task writerTask = session.StartWriterLoop();
        try
        {
            // ハンドシェイクを必ず最初に完了させます。
            byte[]? firstFrame = await session.Frames.ReadFrameAsync(handshakeCts.Token).ConfigureAwait(false);
            if (firstFrame is null)
            {
                return;
            }
            if (!TryHandleHandshake(session, firstFrame))
            {
                // エラー応答（-32001 / -32600）が相手へ届いてからソケットを閉じるために送信完了を待ちます。
                session.CompleteOutbound();
                await writerTask.ConfigureAwait(false);
                return;
            }

            while (!hostCt.IsCancellationRequested && !session.ClosedToken.IsCancellationRequested)
            {
                byte[]? frame = await session.Frames.ReadFrameAsync(session.ClosedToken).ConfigureAwait(false);
                if (frame is null)
                {
                    break;
                }
                ProcessSessionFrame(session, frame, hostCt);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (EndOfStreamException)
        {
        }
        catch (IOException)
        {
        }
        catch (InvalidDataException)
        {
        }
        finally
        {
            session.Close();
            await writerTask.ConfigureAwait(false);
            await CleanupSessionAsync(session).ConfigureAwait(false);
        }
    }

    /// <summary>初回フレームの <c>rpc.handshake</c> と認証トークン、接続上限を検証します。</summary>
    private bool TryHandleHandshake(ClientSession session, byte[] frame)
    {
        byte[] wireIdJson = JsonRpcWireCodec.NullJsonBytes;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(frame);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                session.TryEnqueueResponse(JsonRpcWireCodec.BuildErrorResponse(wireIdJson, VivariumErrorCodes.InvalidRequest, "JSON-RPC オブジェクトが必要です。"));
                return false;
            }
            if (root.TryGetProperty("id", out JsonElement idEl))
            {
                wireIdJson = Encoding.UTF8.GetBytes(idEl.GetRawText());
            }
            if (!root.TryGetProperty("jsonrpc", out JsonElement jrEl)
                || jrEl.ValueKind != JsonValueKind.String
                || !string.Equals(jrEl.GetString(), "2.0", StringComparison.Ordinal))
            {
                session.TryEnqueueResponse(JsonRpcWireCodec.BuildErrorResponse(wireIdJson, VivariumErrorCodes.InvalidRequest, "jsonrpc バージョンは '2.0' である必要があります。"));
                return false;
            }
            string method = root.TryGetProperty("method", out JsonElement mEl) && mEl.ValueKind == JsonValueKind.String
                ? mEl.GetString() ?? string.Empty
                : string.Empty;

            if (!string.Equals(method, "rpc.handshake", StringComparison.Ordinal))
            {
                session.TryEnqueueResponse(JsonRpcWireCodec.BuildErrorResponse(wireIdJson, VivariumErrorCodes.Unauthorized, "最初に rpc.handshake を実行してください。"));
                return false;
            }

            if (!root.TryGetProperty("params", out JsonElement pEl) || pEl.ValueKind != JsonValueKind.Object)
            {
                session.TryEnqueueResponse(JsonRpcWireCodec.BuildErrorResponse(wireIdJson, VivariumErrorCodes.Unauthorized, "ハンドシェイクパラメータが不正です。"));
                return false;
            }

            string token = pEl.TryGetProperty("token", out JsonElement tEl) && tEl.ValueKind == JsonValueKind.String
                ? tEl.GetString() ?? string.Empty
                : string.Empty;
            byte[] providedBytes = Encoding.UTF8.GetBytes(token);
            if (!CryptographicOperations.FixedTimeEquals(providedBytes, _authTokenUtf8))
            {
                session.TryEnqueueResponse(JsonRpcWireCodec.BuildErrorResponse(wireIdJson, VivariumErrorCodes.Unauthorized, "認証トークンが一致しません。"));
                return false;
            }

            if (_options.MaxConcurrentSessions > 0)
            {
                while (true)
                {
                    int cur = Volatile.Read(ref _authenticatedSessionCount);
                    if (cur >= _options.MaxConcurrentSessions)
                    {
                        session.TryEnqueueResponse(JsonRpcWireCodec.BuildErrorResponse(wireIdJson, VivariumErrorCodes.Unauthorized, "同時接続セッション数の上限に達しました。"));
                        return false;
                    }
                    if (Interlocked.CompareExchange(ref _authenticatedSessionCount, cur + 1, cur) == cur)
                    {
                        break;
                    }
                }
            }
            else
            {
                Interlocked.Increment(ref _authenticatedSessionCount);
            }

            session.MarkAuthenticated();
            byte[] result = BuildHandshakeResult();
            session.TryEnqueueResponse(JsonRpcWireCodec.BuildOkResponse(wireIdJson, result));
            return true;
        }
        catch (JsonException ex)
        {
            session.TryEnqueueResponse(JsonRpcWireCodec.BuildErrorResponse(wireIdJson, VivariumErrorCodes.InvalidRequest, $"ハンドシェイク JSON 解析に失敗しました: {ex.Message}"));
            return false;
        }
    }

    /// <summary>認証済みフレームをゼロコピー解析し、キャンセル処理または実行ゲート登録を行います。</summary>
    private void ProcessSessionFrame(ClientSession session, byte[] frame, CancellationToken hostCt)
    {
        if (!JsonRpcWireCodec.TryParseSessionFrame(frame, out JsonRpcWireCodec.ParsedSessionFrame parsed, out byte[] errId, out string errMsg))
        {
            session.TryEnqueueResponse(JsonRpcWireCodec.BuildErrorResponse(errId, VivariumErrorCodes.InvalidRequest, errMsg));
            return;
        }

        // 協調キャンセル通知は ID を持たないため即時処理します。
        if (string.Equals(parsed.Method, "$/cancelRequest", StringComparison.Ordinal))
        {
            HandleCancelNotification(session, parsed.ParamsJson);
            return;
        }

        if (parsed.WireIdJson is null || parsed.WireIdKey is null)
        {
            return;
        }

        ulong reqId = unchecked((ulong)Interlocked.Increment(ref _nextReqId));
        var cancelSlot = new RequestCancelSlot(session.SessionId, reqId, parsed.WireIdJson, _options.RequestTimeout, hostCt, session.ClosedToken);
        if (!session.TryRegisterInflight(parsed.WireIdKey, cancelSlot))
        {
            cancelSlot.Dispose();
            if (session.IsClosed)
            {
                return;
            }
            // 実行中の元リクエストを中断せず、重複した id の呼び出しだけを -32600 で拒否します。
            session.TryEnqueueResponse(JsonRpcWireCodec.BuildErrorResponse(
                parsed.WireIdJson,
                VivariumErrorCodes.InvalidRequest,
                $"重複する実行中リクエスト id '{parsed.WireIdKey}' が指定されました。"));
            return;
        }
        _activeCancels[reqId] = cancelSlot;

        // ゲートチケットは必ずフレーム受信ループ上で同期登録し、パイプライン送信されたリクエストの FIFO 順を保証します。
        bool needsWriteGate = parsed.Method is "rpc.batch_transaction" or "rpc.tx.begin" or "rpc.tx.commit" or "rpc.tx.rollback"
            || (_methods.TryGetValue(parsed.Method, out VivariumMethodDescriptor desc) && !desc.IsQuery);
        bool bypassGate = parsed.Method is "rpc.ping" or "rpc.shm.alloc" or "rpc.shm.release";

        if (bypassGate)
        {
            TrackTask(DispatchBypassAsync(session, parsed.WireIdKey, parsed.WireIdJson, parsed.Method, parsed.ParamsJson, cancelSlot));
            return;
        }

        AsyncExecutionGate.WaitTicket ticket = _executionGate.EnqueueTicket(
            isWrite: needsWriteGate,
            sessionId: session.SessionId,
            bypassInteractiveTxWait: false,
            cancellationToken: cancelSlot.Token);

        TrackTask(DispatchGatedAsync(session, parsed.WireIdKey, parsed.WireIdJson, parsed.Method, parsed.ParamsJson, parsed.TxId, cancelSlot, ticket));
    }

    /// <summary>実行ゲートを経由しない制御系 RPC（ping / shm）を即時処理します。</summary>
    private async Task DispatchBypassAsync(
        ClientSession session,
        string wireIdKey,
        byte[] wireIdJson,
        string method,
        ReadOnlyMemory<byte> paramsJson,
        RequestCancelSlot slot)
    {
        try
        {
            byte[] result = method switch
            {
                "rpc.ping" => BuildHandshakeResult(),
                "rpc.shm.alloc" => HandleShmAlloc(session.SessionId, paramsJson),
                "rpc.shm.release" => HandleShmRelease(session.SessionId, paramsJson),
                _ => throw new VivariumRpcException(VivariumErrorCodes.MethodNotFound, $"未知のメソッド: '{method}'"),
            };
            // 対話型 Tx 所有者が大容量テンソル確保・解放を連続実行する間にアイドル期限切れしないよう延長する。
            if (method is "rpc.shm.alloc" or "rpc.shm.release")
            {
                _tx.TouchTimerIfOwner(session.SessionId);
            }
            session.TryEnqueueResponse(JsonRpcWireCodec.BuildOkResponse(wireIdJson, result));
        }
        catch (VivariumRpcException ex)
        {
            session.TryEnqueueResponse(JsonRpcWireCodec.BuildErrorResponse(wireIdJson, ex.RpcCode, ex.Message, ex.DataJson.Span));
        }
        catch (Exception ex)
        {
            string msg = _options.IncludeExceptionDetails ? ex.Message : "ホスト内部でエラーが発生しました。";
            session.TryEnqueueResponse(JsonRpcWireCodec.BuildErrorResponse(wireIdJson, VivariumErrorCodes.InternalError, msg));
        }
        finally
        {
            FinishRequest(session, wireIdKey, slot);
        }
    }

    /// <summary>実行ゲートの順番待ちを完了してから RPC または Tx 操作を実行します。</summary>
    private async Task DispatchGatedAsync(
        ClientSession session,
        string wireIdKey,
        byte[] wireIdJson,
        string method,
        ReadOnlyMemory<byte> paramsJson,
        ulong? reqTxId,
        RequestCancelSlot slot,
        AsyncExecutionGate.WaitTicket ticket)
    {
        ulong pausedTxId = 0;
        try
        {
            await ticket.WaitAsync().ConfigureAwait(false);
            // Timer 起床遅れに依存せず、ゲート取得時点で単調増加クロックによる期限超過を確定ロールバックする。
            await _tx.RollbackExpiredOnGateAsync().ConfigureAwait(false);
            // リクエスト実行中はアイドルタイマーを参照カウント付きで一時停止し、処理時間による誤タイムアウトを防ぎます。
            pausedTxId = _tx.PauseTimerIfOwner(session.SessionId);

            byte[] result;
            switch (method)
            {
                case "rpc.batch_transaction":
                    _tx.EnsureNoStaleInteractiveTx(session, reqTxId);
                    result = await _tx.HandleBatchTransactionAsync(session.SessionId, slot.ReqId, paramsJson, slot.Token).ConfigureAwait(false);
                    break;
                case "rpc.tx.begin":
                    result = await _tx.HandleTxBeginAsync(session, paramsJson, slot.Token).ConfigureAwait(false);
                    break;
                case "rpc.tx.commit":
                    result = await _tx.HandleTxCommitAsync(session, reqTxId, slot.Token).ConfigureAwait(false);
                    break;
                case "rpc.tx.rollback":
                    result = await _tx.HandleTxRollbackAsync(session, reqTxId).ConfigureAwait(false);
                    break;
                default:
                    _tx.EnsureNoStaleInteractiveTx(session, reqTxId);
                    if (!_methods.TryGetValue(method, out VivariumMethodDescriptor descriptor))
                    {
                        throw new VivariumRpcException(VivariumErrorCodes.MethodNotFound, $"未知のメソッド: '{method}'");
                    }
                    (ulong activeTxId, VivariumRequestContext.TransactionLeaseTracker? txTracker) = _tx.GetActiveContext();
                    result = await InvokeMethodOnSchedulerAsync(descriptor, session.SessionId, slot.ReqId, activeTxId, paramsJson, slot.Token, txTracker)
                        .ConfigureAwait(false);
                    break;
            }

            session.TryEnqueueResponse(JsonRpcWireCodec.BuildOkResponse(wireIdJson, result));
        }
        catch (OperationCanceledException) when (slot.Token.IsCancellationRequested)
        {
            session.TryEnqueueResponse(JsonRpcWireCodec.BuildErrorResponse(wireIdJson, VivariumErrorCodes.OperationCancelled, "リクエストはキャンセルされました。"));
        }
        catch (VivariumRpcException ex)
        {
            session.TryEnqueueResponse(JsonRpcWireCodec.BuildErrorResponse(wireIdJson, ex.RpcCode, ex.Message, ex.DataJson.Span));
        }
        catch (Exception ex)
        {
            string msg = _options.IncludeExceptionDetails ? ex.Message : "ホスト内部でエラーが発生しました。";
            session.TryEnqueueResponse(JsonRpcWireCodec.BuildErrorResponse(wireIdJson, VivariumErrorCodes.InternalError, msg));
        }
        finally
        {
            if (pausedTxId != 0)
            {
                // 次のリクエストを起床させる前に参照カウントを減算し、全完了時にアイドルタイマーを再開します。
                _tx.ResumeTimerIfOwner(session.SessionId, pausedTxId);
            }
            ticket.Dispose();
            FinishRequest(session, wireIdKey, slot);
        }
    }

    /// <summary>ゲスト要求に応じて共有メモリ Blob またはテンソルを確保します。</summary>
    private byte[] HandleShmAlloc(ulong sessionId, ReadOnlyMemory<byte> paramsJson)
    {
        using JsonDocument doc = JsonDocument.Parse(paramsJson);
        JsonElement root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new VivariumRpcException(VivariumErrorCodes.InvalidParams, "rpc.shm.alloc の params はオブジェクトである必要があります。");
        }
        string kind = root.TryGetProperty("kind", out JsonElement kEl) && kEl.ValueKind == JsonValueKind.String
            ? kEl.GetString() ?? "blob"
            : "blob";
        bool readOnly = root.TryGetProperty("readOnly", out JsonElement rEl) && rEl.ValueKind == JsonValueKind.True;

        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            if (string.Equals(kind, "blob", StringComparison.Ordinal))
            {
                if (!root.TryGetProperty("byteLength", out JsonElement bEl) || !bEl.TryGetInt64(out long len))
                {
                    throw new VivariumRpcException(VivariumErrorCodes.InvalidParams, "byteLength 整数が必要です。");
                }
                BlobRef desc = _shm.AllocGuestBlob(len, readOnly, sessionId);
                desc.WriteJson(writer);
            }
            else if (string.Equals(kind, "tensor", StringComparison.Ordinal))
            {
                if (!root.TryGetProperty("dtype", out JsonElement dEl) || dEl.ValueKind != JsonValueKind.String)
                {
                    throw new VivariumRpcException(VivariumErrorCodes.InvalidParams, "dtype 文字列が必要です。");
                }
                if (!root.TryGetProperty("shape", out JsonElement sEl) || sEl.ValueKind != JsonValueKind.Array)
                {
                    throw new VivariumRpcException(VivariumErrorCodes.InvalidParams, "shape 配列が必要です。");
                }
                List<long> shape = [];
                foreach (JsonElement dim in sEl.EnumerateArray())
                {
                    shape.Add(dim.GetInt64());
                }
                TensorRef desc = _shm.AllocGuestTensor(dEl.GetString()!, [.. shape], readOnly, sessionId);
                desc.WriteJson(writer);
            }
            else
            {
                throw new VivariumRpcException(VivariumErrorCodes.InvalidParams, $"未知の shm kind です: '{kind}'。");
            }
        }
        return ms.ToArray();
    }

    /// <summary>ゲスト所有の共有メモリリースを所有権検証付きで解放します。</summary>
    private byte[] HandleShmRelease(ulong sessionId, ReadOnlyMemory<byte> paramsJson)
    {
        using JsonDocument doc = JsonDocument.Parse(paramsJson);
        JsonElement root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("leaseId", out JsonElement lEl)
            || lEl.ValueKind != JsonValueKind.String)
        {
            throw new VivariumRpcException(VivariumErrorCodes.InvalidParams, "leaseId 文字列が必要です。");
        }
        bool released = _shm.ReleaseLease(lEl.GetString()!, sessionId, enforceOwner: true);
        return Encoding.UTF8.GetBytes(released ? "{\"released\":true}" : "{\"released\":false}");
    }

    /// <summary>指定されたクエリ/コマンド用スケジューラ上で RPC ハンドラを実行します。</summary>
    private async Task<byte[]> InvokeMethodOnSchedulerAsync(
        VivariumMethodDescriptor descriptor,
        ulong sessionId,
        ulong reqId,
        ulong txId,
        ReadOnlyMemory<byte> paramsJson,
        CancellationToken ct,
        VivariumRequestContext.TransactionLeaseTracker? txLeaseTracker = null)
    {
        var ctx = new VivariumRequestContext(this, reqId, txId, sessionId, ct, txLeaseTracker);
        TaskScheduler? scheduler = descriptor.IsQuery ? _options.QueryScheduler : _options.CommandScheduler;
        try
        {
            if (scheduler is null)
            {
                return await descriptor.Invoke(ctx, paramsJson).ConfigureAwait(false);
            }

            Task<Task<byte[]>> scheduled = Task.Factory.StartNew(
                () => descriptor.Invoke(ctx, paramsJson),
                ct,
                TaskCreationOptions.DenyChildAttach,
                scheduler);
            return await (await scheduled.ConfigureAwait(false)).ConfigureAwait(false);
        }
        catch
        {
            // ハンドラが記述子返却前に例外送出した場合、確保済みセッション所有リースを回収してクォータ孤立を防ぎます。
            ctx.RollbackAllocatedLeases();
            throw;
        }
    }

    /// <summary>切断されたセッションの Tx・共有メモリ・リソースを回収し通知します。</summary>
    private async Task CleanupSessionAsync(ClientSession session)
    {
        _sessions.TryRemove(session.SessionId, out _);
        if (session.IsAuthenticated)
        {
            Interlocked.Decrement(ref _authenticatedSessionCount);
        }

        // 切断されたセッションが対話型トランザクションを所有していた場合は自動ロールバックします。
        (ulong? owner, ulong txId) = _executionGate.GetInteractiveTx();
        if (owner == session.SessionId && txId != 0)
        {
            await _tx.ForceRollbackAsync(session.SessionId, txId, enforceIdleDeadline: false).ConfigureAwait(false);
        }

        _shm.ReleaseSessionLeases(session.SessionId);
        await session.DisposeAsync().ConfigureAwait(false);

        if (_options.OnSessionClosed is { } callback)
        {
            if (_options.CommandScheduler is not null)
            {
                Task cbTask = Task.Factory.StartNew(
                    () =>
                    {
                        try
                        {
                            callback(session.SessionId);
                        }
                        catch
                        {
                        }
                    },
                    CancellationToken.None,
                    TaskCreationOptions.DenyChildAttach,
                    _options.CommandScheduler);
                TrackTask(cbTask);
            }
            else
            {
                try
                {
                    callback(session.SessionId);
                }
                catch
                {
                }
            }
        }
    }

    /// <summary>クライアントから送信された協調キャンセル通知を処理します。</summary>
    private static void HandleCancelNotification(ClientSession session, ReadOnlyMemory<byte> paramsJson)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(paramsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("id", out JsonElement idEl) || idEl.ValueKind == JsonValueKind.Null)
            {
                return;
            }
            string key = idEl.GetRawText();
            if (session.TryGetInflight(key, out RequestCancelSlot? slot))
            {
                slot.TryCancel();
            }
        }
        catch (JsonException)
        {
        }
    }

    /// <summary>リクエスト完了時に実行中マップから除去し、キャンセルスロットを破棄します。</summary>
    private void FinishRequest(ClientSession session, string wireIdKey, RequestCancelSlot slot)
    {
        session.RemoveInflight(wireIdKey);
        _activeCancels.TryRemove(slot.ReqId, out _);
        slot.Dispose();
    }

    /// <summary>停止待機対象としてバックグラウンドタスクを追跡登録します。</summary>
    private void TrackTask(Task task)
    {
        long key = Interlocked.Increment(ref _nextTaskKey);
        _inflightTasks[key] = task;
        _ = task.ContinueWith(
            _ => { _inflightTasks.TryRemove(key, out Task? _); },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    /// <summary>ハンドシェイクおよび <c>rpc.ping</c> 応答用のホスト情報 JSON を生成します。</summary>
    private byte[] BuildHandshakeResult()
    {
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartObject();
            writer.WriteString("protocolVersion", ProtocolVersion);
            writer.WriteString("packageName", _contract.PackageName);
            writer.WriteNumber("hostPid", Environment.ProcessId);
            writer.WriteString("instanceId", _instanceId);
            if (!string.IsNullOrEmpty(_options.WindowTitle))
            {
                writer.WriteString("windowTitle", _options.WindowTitle);
            }
            writer.WriteEndObject();
        }
        return ms.ToArray();
    }
}
