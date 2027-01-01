using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using VivariumSharp.Concurrency;
using VivariumSharp.SharedMemory;
using VivariumSharp.Transport;

namespace VivariumSharp;

/// <summary>
/// 生成された契約ディスパッチャが受け取る RPC メソッド登録エントリです。
/// </summary>
/// <param name="Method">ワイヤ上の RPC メソッド名。</param>
/// <param name="IsQuery">読み取り専用クエリの場合 <see langword="true"/>。</param>
/// <param name="Invoke">ハンドラを実行し、UTF-8 JSON 結果を返すデリゲート。</param>
public readonly record struct VivariumMethodDescriptor(
    string Method,
    bool IsQuery,
    Func<VivariumRequestContext, ReadOnlyMemory<byte>, Task<byte[]>> Invoke);

/// <summary>
/// 契約のメタデータとディスパッチテーブルを保持する記述子です。
/// </summary>
public sealed class VivariumContractDescriptor
{
    /// <summary>
    /// 契約記述子を初期化します。
    /// </summary>
    /// <param name="packageName">Python ゲストパッケージ名。</param>
    /// <param name="envPrefix">環境変数接頭辞。</param>
    /// <param name="appFolder">セッションディスカバリフォルダ名。</param>
    /// <param name="methods">公開 RPC メソッド一覧。</param>
    public VivariumContractDescriptor(
        string packageName,
        string envPrefix,
        string appFolder,
        IReadOnlyList<VivariumMethodDescriptor> methods)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packageName);
        ArgumentException.ThrowIfNullOrWhiteSpace(envPrefix);
        ArgumentException.ThrowIfNullOrWhiteSpace(appFolder);
        ArgumentNullException.ThrowIfNull(methods);
        PackageName = packageName;
        EnvPrefix = envPrefix;
        AppFolder = appFolder;
        Methods = methods;
    }

    /// <summary>Python ゲストパッケージ名を取得します。</summary>
    public string PackageName { get; }

    /// <summary>接続環境変数接頭辞を取得します。</summary>
    public string EnvPrefix { get; }

    /// <summary>セッションディスカバリフォルダ名を取得します。</summary>
    public string AppFolder { get; }

    /// <summary>登録済み RPC メソッド一覧を取得します。</summary>
    public IReadOnlyList<VivariumMethodDescriptor> Methods { get; }
}

/// <summary>
/// Pure C# / NativeAOT 対応のアウトオブプロセス Python プラグインホストです。
/// </summary>
public sealed class VivariumHost : IDisposable, IAsyncDisposable
{
    /// <summary>サポートしているワイヤプロトコルバージョン。</summary>
    public const string ProtocolVersion = "1.0";

    /// <summary>JSON <c>null</c> の事前エンコード済み UTF-8 バイト列。</summary>
    private static readonly byte[] NullJsonBytes = "null"u8.ToArray();

    /// <summary>空 JSON オブジェクト <c>{}</c> の事前エンコード済み UTF-8 バイト列。</summary>
    private static readonly byte[] EmptyObjectJsonBytes = "{}"u8.ToArray();

    /// <summary>ホストが公開する契約記述子。</summary>
    private readonly VivariumContractDescriptor _contract;

    /// <summary>ワイヤ名からメソッド記述子への高速参照テーブル。</summary>
    private readonly Dictionary<string, VivariumMethodDescriptor> _methods;

    /// <summary>ホストの待受・並行実行・クォータ設定。</summary>
    private readonly VivariumHostOptions _options;

    /// <summary>任意のトランザクションコールバック実装。</summary>
    private readonly IVivariumTransactionHandler? _txHandler;

    /// <summary>クエリ並列 / コマンド直列 / 対話型 Tx 単一所有を制御するゲート。</summary>
    private readonly AsyncExecutionGate _executionGate = new();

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

    /// <summary>トランザクション ID 発番カウンタ。</summary>
    private long _nextTxId;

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

    /// <summary>対話型トランザクションのアイドルタイムアウト監視タイマー。</summary>
    private Timer? _interactiveTxIdleTimer;

    /// <summary>タイマーが監視している対話型トランザクション ID。</summary>
    private ulong _interactiveTxTimerTxId;

    /// <summary>対話型トランザクションのアイドル期限（<see cref="Stopwatch.GetTimestamp"/> 単位、一時停止・解除時は 0）。</summary>
    private long _interactiveTxIdleDeadlineTicks;

    /// <summary>アクティブな対話型トランザクション中に確保された共有メモリリースの追跡器。</summary>
    private VivariumRequestContext.TransactionLeaseTracker? _activeInteractiveLeaseTracker;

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
        _txHandler = transactionHandler;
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
        byte[] frame = BuildEventNotification(topic, payloadJson);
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
        double clamped = double.IsNaN(progress) ? 0.0 : Math.Clamp(progress, 0.0, 1.0);
        byte[] frame = BuildProgressNotification(slot.WireIdJson, clamped, message);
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
        DisarmInteractiveTxTimer();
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
        DisarmInteractiveTxTimer();
    }

    /// <summary>リスナー・全セッション・監視スクリプトを停止し、完了を待機します。</summary>
    private async Task StopCoreAsync(TimeSpan timeout)
    {
        Interlocked.Exchange(ref _stopping, 1);
        SessionDiscovery.DeleteSessionFile(_sessionFilePath);
        _sessionFilePath = string.Empty;
        DisarmInteractiveTxTimer();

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

        await DisarmInteractiveTxTimerAsync().ConfigureAwait(false);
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
        byte[] wireIdJson = NullJsonBytes;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(frame);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                session.TryEnqueueResponse(BuildErrorResponse(wireIdJson, VivariumErrorCodes.InvalidRequest, "JSON-RPC オブジェクトが必要です。"));
                return false;
            }
            if (root.TryGetProperty("id", out JsonElement idEl))
            {
                wireIdJson = Encoding.UTF8.GetBytes(idEl.GetRawText());
            }
            string method = root.TryGetProperty("method", out JsonElement mEl) && mEl.ValueKind == JsonValueKind.String
                ? mEl.GetString() ?? string.Empty
                : string.Empty;

            if (!string.Equals(method, "rpc.handshake", StringComparison.Ordinal))
            {
                session.TryEnqueueResponse(BuildErrorResponse(wireIdJson, VivariumErrorCodes.Unauthorized, "最初に rpc.handshake を実行してください。"));
                return false;
            }

            if (!root.TryGetProperty("params", out JsonElement pEl) || pEl.ValueKind != JsonValueKind.Object)
            {
                session.TryEnqueueResponse(BuildErrorResponse(wireIdJson, VivariumErrorCodes.Unauthorized, "ハンドシェイクパラメータが不正です。"));
                return false;
            }

            string token = pEl.TryGetProperty("token", out JsonElement tEl) && tEl.ValueKind == JsonValueKind.String
                ? tEl.GetString() ?? string.Empty
                : string.Empty;
            byte[] providedBytes = Encoding.UTF8.GetBytes(token);
            if (!CryptographicOperations.FixedTimeEquals(providedBytes, _authTokenUtf8))
            {
                session.TryEnqueueResponse(BuildErrorResponse(wireIdJson, VivariumErrorCodes.Unauthorized, "認証トークンが一致しません。"));
                return false;
            }

            if (_options.MaxConcurrentSessions > 0)
            {
                while (true)
                {
                    int cur = Volatile.Read(ref _authenticatedSessionCount);
                    if (cur >= _options.MaxConcurrentSessions)
                    {
                        session.TryEnqueueResponse(BuildErrorResponse(wireIdJson, VivariumErrorCodes.Unauthorized, "同時接続セッション数の上限に達しました。"));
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
            session.TryEnqueueResponse(BuildOkResponse(wireIdJson, result));
            return true;
        }
        catch (JsonException ex)
        {
            session.TryEnqueueResponse(BuildErrorResponse(wireIdJson, VivariumErrorCodes.InvalidRequest, $"ハンドシェイク JSON 解析に失敗しました: {ex.Message}"));
            return false;
        }
    }

    /// <summary>認証済みフレームをゼロコピー解析し、キャンセル処理または実行ゲート登録を行います。</summary>
    private void ProcessSessionFrame(ClientSession session, byte[] frame, CancellationToken hostCt)
    {
        string method = string.Empty;
        byte[]? wireIdJson = null;
        string? wireIdKey = null;
        ReadOnlyMemory<byte> paramsJson = EmptyObjectJsonBytes;
        ulong? reqTxId = null;

        try
        {
            var reader = new Utf8JsonReader(frame);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                session.TryEnqueueResponse(BuildErrorResponse(NullJsonBytes, VivariumErrorCodes.InvalidRequest, "JSON-RPC オブジェクトが必要です。"));
                return;
            }
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                if (reader.TokenType != JsonTokenType.PropertyName)
                {
                    throw new JsonException("プロパティ名が期待されます。");
                }
                if (reader.ValueTextEquals("method"u8))
                {
                    if (!reader.Read()) throw new JsonException("method 値が欠落しています。");
                    if (reader.TokenType == JsonTokenType.String)
                    {
                        method = reader.GetString() ?? string.Empty;
                    }
                    else
                    {
                        reader.Skip();
                    }
                }
                else if (reader.ValueTextEquals("id"u8))
                {
                    if (!reader.Read()) throw new JsonException("id 値が欠落しています。");
                    if (reader.TokenType != JsonTokenType.Null)
                    {
                        if (reader.TokenType is not (JsonTokenType.Number or JsonTokenType.String))
                        {
                            session.TryEnqueueResponse(BuildErrorResponse(NullJsonBytes, VivariumErrorCodes.InvalidRequest, "id は数値、文字列、または null である必要があります。"));
                            return;
                        }
                        long idStart = reader.TokenStartIndex;
                        reader.Skip();
                        long idEnd = reader.BytesConsumed;
                        int idLen = checked((int)(idEnd - idStart));
                        wireIdJson = frame.AsSpan((int)idStart, idLen).ToArray();
                        wireIdKey = Encoding.UTF8.GetString(wireIdJson);
                    }
                }
                else if (reader.ValueTextEquals("params"u8))
                {
                    if (!reader.Read()) throw new JsonException("params 値が欠落しています。");
                    long pStart = reader.TokenStartIndex;
                    reader.Skip();
                    long pEnd = reader.BytesConsumed;
                    // params を再シリアライズせずフレーム配列のスライスとして下流ディスパッチャへ渡す。
                    paramsJson = frame.AsMemory((int)pStart, checked((int)(pEnd - pStart)));
                }
                else if (reader.ValueTextEquals("txId"u8))
                {
                    if (!reader.Read()) throw new JsonException("txId 値が欠落しています。");
                    if (reader.TokenType != JsonTokenType.Null)
                    {
                        if (reader.TokenType != JsonTokenType.Number || !reader.TryGetUInt64(out ulong parsedTxId))
                        {
                            session.TryEnqueueResponse(BuildErrorResponse(wireIdJson ?? NullJsonBytes, VivariumErrorCodes.InvalidRequest, "txId は符号なし整数である必要があります。"));
                            return;
                        }
                        reqTxId = parsedTxId;
                    }
                }
                else
                {
                    if (!reader.Read()) throw new JsonException("プロパティ値が欠落しています。");
                    reader.Skip();
                }
            }
            if (reader.TokenType != JsonTokenType.EndObject || reader.Read())
            {
                throw new JsonException("JSON オブジェクトの終端が不正です。");
            }
        }
        catch (JsonException ex)
        {
            byte[] rescuedId = wireIdJson ?? TryExtractRawJsonId(frame.AsSpan());
            session.TryEnqueueResponse(BuildErrorResponse(rescuedId, VivariumErrorCodes.InvalidRequest, $"JSON 解析エラー: {ex.Message}"));
            return;
        }

        // 協調キャンセル通知は ID を持たないため即時処理します。
        if (string.Equals(method, "$/cancelRequest", StringComparison.Ordinal))
        {
            HandleCancelNotification(session, paramsJson);
            return;
        }

        if (wireIdJson is null || wireIdKey is null)
        {
            return;
        }

        ulong reqId = unchecked((ulong)Interlocked.Increment(ref _nextReqId));
        var cancelSlot = new RequestCancelSlot(session.SessionId, reqId, wireIdJson, _options.RequestTimeout, hostCt, session.ClosedToken);
        if (!session.TryRegisterInflight(wireIdKey, cancelSlot))
        {
            cancelSlot.Dispose();
            if (session.IsClosed)
            {
                return;
            }
            // 実行中の元リクエストを中断せず、重複した id の呼び出しだけを -32600 で拒否します。
            session.TryEnqueueResponse(BuildErrorResponse(
                wireIdJson,
                VivariumErrorCodes.InvalidRequest,
                $"重複する実行中リクエスト id '{wireIdKey}' が指定されました。"));
            return;
        }
        _activeCancels[reqId] = cancelSlot;

        // ゲートチケットは必ずフレーム受信ループ上で同期登録し、パイプライン送信されたリクエストの FIFO 順を保証します。
        bool needsWriteGate = method is "rpc.batch_transaction" or "rpc.tx.begin" or "rpc.tx.commit" or "rpc.tx.rollback"
            || (_methods.TryGetValue(method, out VivariumMethodDescriptor desc) && !desc.IsQuery);
        bool bypassGate = method is "rpc.ping" or "rpc.shm.alloc" or "rpc.shm.release";

        if (bypassGate)
        {
            TrackTask(DispatchBypassAsync(session, wireIdKey, wireIdJson, method, paramsJson, cancelSlot));
            return;
        }

        AsyncExecutionGate.WaitTicket ticket = _executionGate.EnqueueTicket(
            isWrite: needsWriteGate,
            sessionId: session.SessionId,
            bypassInteractiveTxWait: false,
            cancellationToken: cancelSlot.Token);

        TrackTask(DispatchGatedAsync(session, wireIdKey, wireIdJson, method, paramsJson, reqTxId, cancelSlot, ticket));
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
                "rpc.ping" => BuildPingResult(),
                "rpc.shm.alloc" => HandleShmAlloc(session.SessionId, paramsJson),
                "rpc.shm.release" => HandleShmRelease(session.SessionId, paramsJson),
                _ => throw new VivariumRpcException(VivariumErrorCodes.MethodNotFound, $"未知のメソッド: '{method}'"),
            };
            session.TryEnqueueResponse(BuildOkResponse(wireIdJson, result));
        }
        catch (VivariumRpcException ex)
        {
            session.TryEnqueueResponse(BuildErrorResponse(wireIdJson, ex.RpcCode, ex.Message, ex.DataJson.Span));
        }
        catch (Exception ex)
        {
            session.TryEnqueueResponse(BuildErrorResponse(wireIdJson, VivariumErrorCodes.InternalError, ex.Message));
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
        bool gateAcquired = false;
        try
        {
            await ticket.WaitAsync().ConfigureAwait(false);
            gateAcquired = true;
            // Timer 起床遅れに依存せず、ゲート取得時点で単調増加クロックによる期限超過を確定ロールバックする。
            await RollbackExpiredInteractiveTxOnGateAsync().ConfigureAwait(false);
            // リクエスト実行中はアイドルタイマーを一時停止し、処理時間による誤タイムアウトを防ぎます。
            PauseInteractiveTxTimerIfOwner(session.SessionId);

            byte[] result;
            switch (method)
            {
                case "rpc.batch_transaction":
                    EnsureNoStaleInteractiveTx(session, reqTxId);
                    result = await HandleBatchTransactionAsync(session.SessionId, paramsJson, slot).ConfigureAwait(false);
                    break;
                case "rpc.tx.begin":
                    result = await HandleTxBeginAsync(session, paramsJson, slot).ConfigureAwait(false);
                    break;
                case "rpc.tx.commit":
                    result = await HandleTxCommitAsync(session, reqTxId, slot).ConfigureAwait(false);
                    break;
                case "rpc.tx.rollback":
                    result = await HandleTxRollbackAsync(session, reqTxId, slot).ConfigureAwait(false);
                    break;
                default:
                    EnsureNoStaleInteractiveTx(session, reqTxId);
                    if (!_methods.TryGetValue(method, out VivariumMethodDescriptor descriptor))
                    {
                        throw new VivariumRpcException(VivariumErrorCodes.MethodNotFound, $"未知のメソッド: '{method}'");
                    }
                    (_, ulong activeTxId) = _executionGate.GetInteractiveTx();
                    VivariumRequestContext.TransactionLeaseTracker? txTracker =
                        activeTxId != 0 ? Volatile.Read(ref _activeInteractiveLeaseTracker) : null;
                    result = await InvokeMethodOnSchedulerAsync(descriptor, session.SessionId, slot.ReqId, activeTxId, paramsJson, slot.Token, txTracker)
                        .ConfigureAwait(false);
                    break;
            }

            session.TryEnqueueResponse(BuildOkResponse(wireIdJson, result));
        }
        catch (OperationCanceledException) when (slot.Token.IsCancellationRequested)
        {
            session.TryEnqueueResponse(BuildErrorResponse(wireIdJson, VivariumErrorCodes.OperationCancelled, "リクエストはキャンセルされました。"));
        }
        catch (VivariumRpcException ex)
        {
            session.TryEnqueueResponse(BuildErrorResponse(wireIdJson, ex.RpcCode, ex.Message, ex.DataJson.Span));
        }
        catch (Exception ex)
        {
            session.TryEnqueueResponse(BuildErrorResponse(wireIdJson, VivariumErrorCodes.InternalError, ex.Message));
        }
        finally
        {
            if (gateAcquired)
            {
                // 次のリクエストを起床させる前にアイドルタイマーを再開します。
                ResumeInteractiveTxTimerIfOwner(session.SessionId);
            }
            ticket.Dispose();
            FinishRequest(session, wireIdKey, slot);
        }
    }

    /// <summary>タイムアウトまたは終了済みの対話型トランザクションに対する後続要求を拒否します。</summary>
    private void EnsureNoStaleInteractiveTx(ClientSession session, ulong? reqTxId)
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
    private async Task<byte[]> HandleBatchTransactionAsync(ulong sessionId, ReadOnlyMemory<byte> paramsJson, RequestCancelSlot slot)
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
                if (_options.MaxBatchCommands > 0 && commands.Count >= _options.MaxBatchCommands)
                {
                    throw new VivariumRpcException(
                        VivariumErrorCodes.InvalidParams,
                        $"バッチコマンド数が上限（{_options.MaxBatchCommands}）を超えています。");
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
                    : EmptyObjectJsonBytes;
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
            if (!_methods.TryGetValue(mName, out VivariumMethodDescriptor desc))
            {
                throw new VivariumRpcException(VivariumErrorCodes.MethodNotFound, $"未知のメソッド: '{mName}'");
            }
            if (desc.IsQuery)
            {
                throw new VivariumRpcException(VivariumErrorCodes.TransactionAborted, $"バッチトランザクション内でクエリ '{mName}' は実行できません。");
            }
        }

        ulong txId = unchecked((ulong)Interlocked.Increment(ref _nextTxId));
        if (_txHandler is not null)
        {
            await RunTxCallbackAsync(() => _txHandler.BeginAsync(txId, label, slot.Token)).ConfigureAwait(false);
        }

        // バッチ内の先行コマンドが確保した共有メモリリースも途中失敗時に一括回収する。
        var batchLeaseTracker = new VivariumRequestContext.TransactionLeaseTracker(sessionId);
        List<byte[]> results = new(commands.Count);
        try
        {
            foreach ((string mName, byte[] pBytes) in commands)
            {
                VivariumMethodDescriptor desc = _methods[mName];
                byte[] r = await InvokeMethodOnSchedulerAsync(desc, sessionId, slot.ReqId, txId, pBytes, slot.Token, batchLeaseTracker)
                    .ConfigureAwait(false);
                results.Add(r);
            }
            if (_txHandler is not null)
            {
                await RunTxCallbackAsync(() => _txHandler.CommitAsync(txId, slot.Token)).ConfigureAwait(false);
            }
            batchLeaseTracker.Clear();
        }
        catch (Exception ex)
        {
            batchLeaseTracker.Rollback(this);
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
            throw new VivariumRpcException(
                VivariumErrorCodes.TransactionAborted,
                $"バッチトランザクションをロールバックしました: {ex.Message}",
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
    private async Task<byte[]> HandleTxBeginAsync(ClientSession session, ReadOnlyMemory<byte> paramsJson, RequestCancelSlot slot)
    {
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
                await RunTxCallbackAsync(() => _txHandler.BeginAsync(txId, label, slot.Token)).ConfigureAwait(false);
            }
            catch
            {
                _executionGate.EndInteractiveTx(sessionId, txId);
                throw;
            }
        }

        Volatile.Write(ref _activeInteractiveLeaseTracker, new VivariumRequestContext.TransactionLeaseTracker(sessionId));
        session.SetInteractiveTx(txId);
        ArmInteractiveTxTimer(sessionId, txId);
        return Encoding.UTF8.GetBytes($"{{\"txId\":{txId}}}");
    }

    /// <summary>所有中の対話型トランザクションをコミットし、失敗時はロールバックします。</summary>
    private async Task<byte[]> HandleTxCommitAsync(ClientSession session, ulong? reqTxId, RequestCancelSlot slot)
    {
        ulong sessionId = session.SessionId;
        (ulong? owner, ulong txId) = _executionGate.GetInteractiveTx();
        if (owner != sessionId || txId == 0 || (reqTxId.HasValue && reqTxId.Value != txId))
        {
            session.ClearInteractiveTx();
            throw new VivariumRpcException(VivariumErrorCodes.TransactionAborted, "このセッションが所有する対話型トランザクションはありません。");
        }

        DisarmInteractiveTxTimer();
        bool committed = false;
        try
        {
            if (_txHandler is not null)
            {
                await RunTxCallbackAsync(() => _txHandler.CommitAsync(txId, slot.Token)).ConfigureAwait(false);
            }
            committed = true;
            Interlocked.Exchange(ref _activeInteractiveLeaseTracker, null)?.Clear();
        }
        catch (Exception ex)
        {
            Interlocked.Exchange(ref _activeInteractiveLeaseTracker, null)?.Rollback(this);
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
            throw new VivariumRpcException(VivariumErrorCodes.TransactionAborted, $"トランザクションコミットに失敗しました: {ex.Message}", innerException: ex);
        }
        finally
        {
            if (!committed)
            {
                Interlocked.Exchange(ref _activeInteractiveLeaseTracker, null)?.Rollback(this);
            }
            session.ClearInteractiveTx();
            _executionGate.EndInteractiveTx(sessionId, txId);
        }
        return Encoding.UTF8.GetBytes($"{{\"txId\":{txId},\"committed\":true}}");
    }

    /// <summary>所有中の対話型トランザクションをロールバックします。</summary>
    private async Task<byte[]> HandleTxRollbackAsync(ClientSession session, ulong? reqTxId, RequestCancelSlot slot)
    {
        ulong sessionId = session.SessionId;
        (ulong? owner, ulong txId) = _executionGate.GetInteractiveTx();
        if (owner != sessionId || txId == 0 || (reqTxId.HasValue && reqTxId.Value != txId))
        {
            session.ClearInteractiveTx();
            throw new VivariumRpcException(VivariumErrorCodes.TransactionAborted, "このセッションが所有する対話型トランザクションはありません。");
        }

        DisarmInteractiveTxTimer();
        Interlocked.Exchange(ref _activeInteractiveLeaseTracker, null)?.Rollback(this);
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

    /// <summary>不正な JSON フレームからトップレベル <c>"id"</c> トークンを可能な限り救出します。</summary>
    private static byte[] TryExtractRawJsonId(ReadOnlySpan<byte> utf8Frame)
    {
        int i = 0;
        int depth = 0;
        while (i < utf8Frame.Length)
        {
            byte b = utf8Frame[i];
            if (b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
            {
                i++;
                continue;
            }
            if (b is (byte)'{' or (byte)'[')
            {
                depth++;
                i++;
                continue;
            }
            if (b is (byte)'}' or (byte)']')
            {
                depth--;
                i++;
                continue;
            }
            if (b == (byte)'"')
            {
                int strStart = i;
                int strEnd = SkipJsonString(utf8Frame, i);
                if (strEnd < 0)
                {
                    return NullJsonBytes;
                }
                i = strEnd;
                if (depth != 1)
                {
                    continue;
                }
                ReadOnlySpan<byte> keyBytes = utf8Frame.Slice(strStart + 1, strEnd - strStart - 2);
                if (!keyBytes.SequenceEqual("id"u8))
                {
                    continue;
                }
                while (i < utf8Frame.Length && utf8Frame[i] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
                {
                    i++;
                }
                if (i >= utf8Frame.Length || utf8Frame[i] != (byte)':')
                {
                    continue;
                }
                i++;
                while (i < utf8Frame.Length && utf8Frame[i] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
                {
                    i++;
                }
                if (i >= utf8Frame.Length)
                {
                    return NullJsonBytes;
                }
                int valStart = i;
                int valEnd;
                if (utf8Frame[i] == (byte)'"')
                {
                    valEnd = SkipJsonString(utf8Frame, i);
                    if (valEnd < 0)
                    {
                        return NullJsonBytes;
                    }
                }
                else
                {
                    valEnd = i;
                    while (valEnd < utf8Frame.Length
                        && utf8Frame[valEnd] is not ((byte)',' or (byte)'}' or (byte)']' or (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n'))
                    {
                        valEnd++;
                    }
                }
                ReadOnlySpan<byte> tokenSlice = utf8Frame.Slice(valStart, valEnd - valStart);
                return ValidateRescuedIdToken(tokenSlice);
            }
            i++;
        }
        return NullJsonBytes;
    }

    /// <summary>JSON 文字列リテラルの終端直後インデックスを返します。</summary>
    private static int SkipJsonString(ReadOnlySpan<byte> utf8, int startQuote)
    {
        int i = startQuote + 1;
        while (i < utf8.Length)
        {
            byte b = utf8[i];
            if (b == (byte)'\\')
            {
                i += 2;
                continue;
            }
            if (b == (byte)'"')
            {
                return i + 1;
            }
            i++;
        }
        return -1;
    }

    /// <summary>抽出した <c>id</c> トークンを <see cref="Utf8JsonReader"/> で厳密検証してバイト配列へコピーします。</summary>
    private static byte[] ValidateRescuedIdToken(ReadOnlySpan<byte> tokenSlice)
    {
        if (tokenSlice.IsEmpty)
        {
            return NullJsonBytes;
        }
        try
        {
            var reader = new Utf8JsonReader(tokenSlice);
            if (!reader.Read() || reader.BytesConsumed != tokenSlice.Length)
            {
                return NullJsonBytes;
            }
            if (reader.TokenType == JsonTokenType.String || reader.TokenType == JsonTokenType.Null)
            {
                return tokenSlice.ToArray();
            }
            if (reader.TokenType == JsonTokenType.Number && (reader.TryGetInt64(out _) || reader.TryGetUInt64(out _)))
            {
                return tokenSlice.ToArray();
            }
        }
        catch (JsonException)
        {
        }
        return NullJsonBytes;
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

    /// <summary>トランザクションコールバックをコマンド用スケジューラ上で実行します。</summary>
    private async Task RunTxCallbackAsync(Func<Task> action)
    {
        if (_options.CommandScheduler is null)
        {
            await action().ConfigureAwait(false);
            return;
        }

        Task<Task> scheduled = Task.Factory.StartNew(
            action,
            CancellationToken.None,
            TaskCreationOptions.DenyChildAttach,
            _options.CommandScheduler);
        await (await scheduled.ConfigureAwait(false)).ConfigureAwait(false);
    }

    /// <summary>現在時刻から単調増加クロック単位のアイドルタイムアウト期限を算出します。</summary>
    private long ComputeInteractiveTxDeadlineTicks()
    {
        long now = Stopwatch.GetTimestamp();
        long delta = (long)Math.Ceiling(_options.InteractiveTransactionTimeout.TotalSeconds * Stopwatch.Frequency);
        if (delta <= 0)
        {
            return now;
        }
        return long.MaxValue - now < delta ? long.MaxValue : now + delta;
    }

    /// <summary>対話型トランザクションのアイドルタイムアウトタイマーを起動します。</summary>
    private void ArmInteractiveTxTimer(ulong sessionId, ulong txId)
    {
        if (_options.InteractiveTransactionTimeout <= TimeSpan.Zero)
        {
            return;
        }
        DisarmInteractiveTxTimer();
        Volatile.Write(ref _interactiveTxTimerTxId, txId);
        Volatile.Write(ref _interactiveTxIdleDeadlineTicks, ComputeInteractiveTxDeadlineTicks());
        _interactiveTxIdleTimer = new Timer(
            _ =>
            {
                if (Volatile.Read(ref _stopping) != 0)
                {
                    return;
                }
                // StopCoreAsync の完了待機対象に含め、_shm.Dispose() との競合を防ぐ。
                TrackTask(ForceRollbackInteractiveTxAsync(sessionId, txId, enforceIdleDeadline: true));
            },
            null,
            _options.InteractiveTransactionTimeout,
            Timeout.InfiniteTimeSpan);
    }

    /// <summary>所有セッションのリクエスト実行中にアイドルタイムアウトを一時停止します。</summary>
    private void PauseInteractiveTxTimerIfOwner(ulong sessionId)
    {
        if (_options.InteractiveTransactionTimeout <= TimeSpan.Zero)
        {
            return;
        }
        (ulong? owner, ulong txId) = _executionGate.GetInteractiveTx();
        if (owner == sessionId && txId != 0 && txId == Volatile.Read(ref _interactiveTxTimerTxId))
        {
            Volatile.Write(ref _interactiveTxIdleDeadlineTicks, 0);
            try
            {
                _interactiveTxIdleTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    /// <summary>所有セッションのリクエスト完了時にアイドルタイムアウトを再アームします。</summary>
    private void ResumeInteractiveTxTimerIfOwner(ulong sessionId)
    {
        if (_options.InteractiveTransactionTimeout <= TimeSpan.Zero)
        {
            return;
        }
        (ulong? owner, ulong txId) = _executionGate.GetInteractiveTx();
        if (owner == sessionId && txId != 0 && txId == Volatile.Read(ref _interactiveTxTimerTxId))
        {
            Volatile.Write(ref _interactiveTxIdleDeadlineTicks, ComputeInteractiveTxDeadlineTicks());
            try
            {
                _interactiveTxIdleTimer?.Change(_options.InteractiveTransactionTimeout, Timeout.InfiniteTimeSpan);
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    /// <summary>対話型トランザクションの監視タイマーを解除・破棄します。</summary>
    private void DisarmInteractiveTxTimer()
    {
        Timer? old = Interlocked.Exchange(ref _interactiveTxIdleTimer, null);
        Volatile.Write(ref _interactiveTxTimerTxId, 0);
        Volatile.Write(ref _interactiveTxIdleDeadlineTicks, 0);
        old?.Dispose();
    }

    /// <summary>対話型トランザクションの監視タイマーを解除し、実行中コールバックの完了を待機します。</summary>
    private async ValueTask DisarmInteractiveTxTimerAsync()
    {
        Timer? old = Interlocked.Exchange(ref _interactiveTxIdleTimer, null);
        Volatile.Write(ref _interactiveTxTimerTxId, 0);
        Volatile.Write(ref _interactiveTxIdleDeadlineTicks, 0);
        if (old is not null)
        {
            await old.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>ゲート保持下で単調増加クロックによる期限超過を検査し、満了済みであれば即時ロールバックします。</summary>
    private async Task RollbackExpiredInteractiveTxOnGateAsync()
    {
        long deadline = Volatile.Read(ref _interactiveTxIdleDeadlineTicks);
        if (deadline <= 0 || Stopwatch.GetTimestamp() < deadline)
        {
            return;
        }
        (ulong? owner, ulong currentTxId) = _executionGate.GetInteractiveTx();
        if (owner is null || currentTxId == 0 || currentTxId != Volatile.Read(ref _interactiveTxTimerTxId))
        {
            return;
        }
        await ExecuteInteractiveTxRollbackCoreOnGateAsync(owner.Value, currentTxId, markTimedOut: true).ConfigureAwait(false);
    }

    /// <summary>切断またはアイドル超過した対話型トランザクションを強制ロールバックします。</summary>
    private async Task ForceRollbackInteractiveTxAsync(ulong sessionId, ulong expectedTxId, bool enforceIdleDeadline)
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
            long deadline = Volatile.Read(ref _interactiveTxIdleDeadlineTicks);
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
                    _interactiveTxIdleTimer?.Change(TimeSpan.FromMilliseconds(remainingMs), Timeout.InfiniteTimeSpan);
                }
                catch (ObjectDisposedException)
                {
                }
                return;
            }
        }
        await ExecuteInteractiveTxRollbackCoreOnGateAsync(sessionId, currentTxId, markTimedOut: enforceIdleDeadline).ConfigureAwait(false);
    }

    /// <summary>ゲート保持下で対話型トランザクションのタイマー解除・ロールバック・排他解放を実行します。</summary>
    private async Task ExecuteInteractiveTxRollbackCoreOnGateAsync(ulong sessionId, ulong currentTxId, bool markTimedOut)
    {
        DisarmInteractiveTxTimer();
        Interlocked.Exchange(ref _activeInteractiveLeaseTracker, null)?.Rollback(this);
        if (markTimedOut && _sessions.TryGetValue(sessionId, out ClientSession? session))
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
            await ForceRollbackInteractiveTxAsync(session.SessionId, txId, enforceIdleDeadline: false).ConfigureAwait(false);
        }

        _shm.ReleaseSessionLeases(session.SessionId);
        await session.DisposeAsync().ConfigureAwait(false);

        if (_options.OnSessionClosed is { } callback)
        {
            try
            {
                if (_options.CommandScheduler is not null)
                {
                    _ = Task.Factory.StartNew(
                        () => callback(session.SessionId),
                        CancellationToken.None,
                        TaskCreationOptions.DenyChildAttach,
                        _options.CommandScheduler);
                }
                else
                {
                    callback(session.SessionId);
                }
            }
            catch
            {
            }
        }
    }

    /// <summary>クライアントから送信された協調キャンセル通知を処理します。</summary>
    /// <param name="session">通知元クライアントセッション。</param>
    /// <param name="paramsJson">キャンセル対象 <c>id</c> を含む JSON ペイロード。</param>
    private static void HandleCancelNotification(ClientSession session, ReadOnlyMemory<byte> paramsJson)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(paramsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("id", out JsonElement idEl))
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

    /// <summary>ハンドシェイク応答用のホスト情報 JSON を生成します。</summary>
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

    /// <summary><c>rpc.ping</c> 応答用のホスト情報 JSON を生成します。</summary>
    private byte[] BuildPingResult() => BuildHandshakeResult();

    /// <summary>JSON-RPC 成功応答フレームの UTF-8 バイト列を生成します。</summary>
    private static byte[] BuildOkResponse(byte[] wireIdJson, ReadOnlySpan<byte> resultJson)
    {
        using var ms = new MemoryStream(resultJson.Length + wireIdJson.Length + 48);
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc", "2.0");
            writer.WritePropertyName("id");
            writer.WriteRawValue(wireIdJson, skipInputValidation: true);
            writer.WritePropertyName("result");
            writer.WriteRawValue(resultJson, skipInputValidation: true);
            writer.WriteEndObject();
        }
        return ms.ToArray();
    }

    /// <summary>JSON-RPC エラー応答フレームの UTF-8 バイト列を生成します。</summary>
    private static byte[] BuildErrorResponse(byte[] wireIdJson, int code, string message, ReadOnlySpan<byte> dataJson = default)
    {
        using var ms = new MemoryStream(message.Length + dataJson.Length + wireIdJson.Length + 96);
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc", "2.0");
            writer.WritePropertyName("id");
            writer.WriteRawValue(wireIdJson, skipInputValidation: true);
            writer.WriteStartObject("error");
            writer.WriteNumber("code", code);
            writer.WriteString("message", message);
            if (!dataJson.IsEmpty)
            {
                writer.WritePropertyName("data");
                writer.WriteRawValue(dataJson, skipInputValidation: true);
            }
            writer.WriteEndObject();
            writer.WriteEndObject();
        }
        return ms.ToArray();
    }

    /// <summary>イベントブロードキャスト通知フレームを生成します。</summary>
    private static byte[] BuildEventNotification(string topic, ReadOnlySpan<byte> payloadJson)
    {
        using var ms = new MemoryStream(topic.Length + payloadJson.Length + 96);
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc", "2.0");
            writer.WriteString("method", "rpc.event");
            writer.WriteStartObject("params");
            writer.WriteString("topic", topic);
            writer.WritePropertyName("payload");
            writer.WriteRawValue(payloadJson, skipInputValidation: true);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }
        return ms.ToArray();
    }

    /// <summary>進捗通知（<c>$/progress</c>）フレームを生成します。</summary>
    private static byte[] BuildProgressNotification(byte[] wireIdJson, double progress, string? message)
    {
        using var ms = new MemoryStream((message?.Length ?? 0) + wireIdJson.Length + 96);
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc", "2.0");
            writer.WriteString("method", "$/progress");
            writer.WriteStartObject("params");
            writer.WritePropertyName("id");
            writer.WriteRawValue(wireIdJson, skipInputValidation: true);
            writer.WriteNumber("progress", double.Parse(progress.ToString("R", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture));
            if (message is not null)
            {
                writer.WriteString("message", message);
            }
            writer.WriteEndObject();
            writer.WriteEndObject();
        }
        return ms.ToArray();
    }

    /// <summary>
    /// キャンセル要求と破棄処理の競合を防ぎ、安全に <see cref="CancellationTokenSource"/> を解放するスロットです。
    /// </summary>
    private sealed class RequestCancelSlot : IDisposable
    {
        /// <summary>キャンセル実行と破棄の競合を防ぐロック。</summary>
        private readonly object _gate = new();

        /// <summary>ホスト停止トークンに連結されたキャンセルソース。</summary>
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

    /// <summary>単一クライアント接続の送信キュー・実行中要求・ライフサイクルを管理します。</summary>
    private sealed class ClientSession : IAsyncDisposable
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
        public bool TryGetInflight(string wireIdKey, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out RequestCancelSlot? slot) =>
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
}
