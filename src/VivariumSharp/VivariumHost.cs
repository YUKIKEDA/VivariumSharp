using System.Collections.Concurrent;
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

    private static readonly byte[] NullJsonBytes = "null"u8.ToArray();
    private static readonly byte[] EmptyObjectJsonBytes = "{}"u8.ToArray();

    private readonly VivariumContractDescriptor _contract;
    private readonly Dictionary<string, VivariumMethodDescriptor> _methods;
    private readonly VivariumHostOptions _options;
    private readonly IVivariumTransactionHandler? _txHandler;
    private readonly AsyncExecutionGate _executionGate = new();
    private readonly SharedMemoryManager _shm;
    private readonly string _authToken;
    private readonly byte[] _authTokenUtf8;
    private readonly string _instanceId;

    private readonly ConcurrentDictionary<ulong, ClientSession> _sessions = new();
    private readonly ConcurrentDictionary<ulong, RequestCancelSlot> _activeCancels = new();
    private readonly ConcurrentDictionary<ulong, ScriptSupervisor.ActiveScript> _activeScripts = new();
    private readonly ConcurrentDictionary<long, Task> _inflightTasks = new();

    private IIpcListener? _listener;
    private CancellationTokenSource? _hostCts;
    private Task? _acceptLoopTask;
    private string _endpoint = string.Empty;
    private string _sessionFilePath = string.Empty;
    private long _nextSessionId;
    private long _nextReqId;
    private long _nextTxId;
    private long _nextScriptId;
    private long _nextTaskKey;
    private int _started;
    private int _stopping;
    private int _disposed;
    private readonly object _stopLock = new();
    private Task? _stopTask;
    private Timer? _interactiveTxIdleTimer;
    private ulong _interactiveTxTimerTxId;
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
            _methods[m.Method] = m;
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
            _options.SharedMemoryDir);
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
            : new UnixSocketIpcListener(_contract.PackageName, _options.CustomEndpoint, _options.XdgRuntimeDir);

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
    /// 既存の共有メモリリースをピン留めして型付き <see cref="SharedTensor{T}"/> を取得します。
    /// </summary>
    /// <typeparam name="T">記述子 <see cref="TensorRef.Dtype"/> に一致するアンマネージ型。</typeparam>
    /// <param name="descriptor">検証対象のテンソル記述子。</param>
    public SharedTensor<T> PinTensor<T>(TensorRef descriptor) where T : unmanaged =>
        _shm.PinTensor<T>(descriptor);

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
            () => _activeScripts.TryRemove(scriptId, out _),
            _hostCts?.Token ?? CancellationToken.None);
        _activeScripts[scriptId] = active;
        return scriptId;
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
            () => _activeScripts.TryRemove(scriptId, out _),
            cancellationToken);
        _activeScripts[scriptId] = active;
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
        Channel<VivariumScriptOutputLine> channel = Channel.CreateUnbounded<VivariumScriptOutputLine>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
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

        Task<VivariumScriptResult> runTask = RunScriptAsync(cloned, cancellationToken);
        _ = runTask.ContinueWith(
            _ => channel.Writer.TryComplete(),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        await foreach (VivariumScriptOutputLine line in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            yield return line;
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

        foreach (ClientSession session in _sessions.Values)
        {
            session.Close();
        }

        if (_acceptLoopTask is not null)
        {
            await Task.WhenAny(_acceptLoopTask, Task.Delay(timeout)).ConfigureAwait(false);
        }

        Task[] pending = [.. _inflightTasks.Values];
        if (pending.Length > 0)
        {
            Task all = Task.WhenAll(pending);
            await Task.WhenAny(all, Task.Delay(timeout)).ConfigureAwait(false);
        }
    }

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
                _options.MaxBufferedNotificationsPerSession);
            _sessions[sessionId] = session;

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

    private void ProcessSessionFrame(ClientSession session, byte[] frame, CancellationToken hostCt)
    {
        string method;
        byte[]? wireIdJson = null;
        string? wireIdKey = null;
        byte[] paramsJson = EmptyObjectJsonBytes;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(frame);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                session.TryEnqueueResponse(BuildErrorResponse(NullJsonBytes, VivariumErrorCodes.InvalidRequest, "JSON-RPC オブジェクトが必要です。"));
                return;
            }
            method = root.TryGetProperty("method", out JsonElement mEl) && mEl.ValueKind == JsonValueKind.String
                ? mEl.GetString() ?? string.Empty
                : string.Empty;
            if (root.TryGetProperty("id", out JsonElement idEl) && idEl.ValueKind != JsonValueKind.Null)
            {
                wireIdKey = idEl.GetRawText();
                wireIdJson = Encoding.UTF8.GetBytes(wireIdKey);
            }
            if (root.TryGetProperty("params", out JsonElement pEl))
            {
                paramsJson = Encoding.UTF8.GetBytes(pEl.GetRawText());
            }
        }
        catch (JsonException ex)
        {
            session.TryEnqueueResponse(BuildErrorResponse(NullJsonBytes, VivariumErrorCodes.InvalidRequest, $"JSON 解析エラー: {ex.Message}"));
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
        var cancelSlot = new RequestCancelSlot(session.SessionId, reqId, wireIdJson, hostCt);
        if (!session.TryRegisterInflight(wireIdKey, cancelSlot))
        {
            cancelSlot.Dispose();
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

        TrackTask(DispatchGatedAsync(session, wireIdKey, wireIdJson, method, paramsJson, cancelSlot, ticket));
    }

    private async Task DispatchBypassAsync(
        ClientSession session,
        string wireIdKey,
        byte[] wireIdJson,
        string method,
        byte[] paramsJson,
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

    private async Task DispatchGatedAsync(
        ClientSession session,
        string wireIdKey,
        byte[] wireIdJson,
        string method,
        byte[] paramsJson,
        RequestCancelSlot slot,
        AsyncExecutionGate.WaitTicket ticket)
    {
        try
        {
            await ticket.WaitAsync().ConfigureAwait(false);
            ResetInteractiveTxTimerIfOwner(session.SessionId);

            byte[] result;
            switch (method)
            {
                case "rpc.batch_transaction":
                    result = await HandleBatchTransactionAsync(session.SessionId, paramsJson, slot).ConfigureAwait(false);
                    break;
                case "rpc.tx.begin":
                    result = await HandleTxBeginAsync(session.SessionId, paramsJson, slot).ConfigureAwait(false);
                    break;
                case "rpc.tx.commit":
                    result = await HandleTxCommitAsync(session.SessionId, slot).ConfigureAwait(false);
                    break;
                case "rpc.tx.rollback":
                    result = await HandleTxRollbackAsync(session.SessionId, slot).ConfigureAwait(false);
                    break;
                default:
                    if (!_methods.TryGetValue(method, out VivariumMethodDescriptor descriptor))
                    {
                        throw new VivariumRpcException(VivariumErrorCodes.MethodNotFound, $"未知のメソッド: '{method}'");
                    }
                    (_, ulong activeTxId) = _executionGate.GetInteractiveTx();
                    result = await InvokeMethodOnSchedulerAsync(descriptor, session.SessionId, slot.ReqId, activeTxId, paramsJson, slot.Token)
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
            ticket.Dispose();
            FinishRequest(session, wireIdKey, slot);
        }
    }

    private async Task<byte[]> HandleBatchTransactionAsync(ulong sessionId, byte[] paramsJson, RequestCancelSlot slot)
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

        List<byte[]> results = new(commands.Count);
        try
        {
            foreach ((string mName, byte[] pBytes) in commands)
            {
                VivariumMethodDescriptor desc = _methods[mName];
                byte[] r = await InvokeMethodOnSchedulerAsync(desc, sessionId, slot.ReqId, txId, pBytes, slot.Token)
                    .ConfigureAwait(false);
                results.Add(r);
            }
            if (_txHandler is not null)
            {
                await RunTxCallbackAsync(() => _txHandler.CommitAsync(txId, slot.Token)).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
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

    private async Task<byte[]> HandleTxBeginAsync(ulong sessionId, byte[] paramsJson, RequestCancelSlot slot)
    {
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

        ArmInteractiveTxTimer(sessionId, txId);
        return Encoding.UTF8.GetBytes($"{{\"txId\":{txId}}}");
    }

    private async Task<byte[]> HandleTxCommitAsync(ulong sessionId, RequestCancelSlot slot)
    {
        (ulong? owner, ulong txId) = _executionGate.GetInteractiveTx();
        if (owner != sessionId || txId == 0)
        {
            throw new VivariumRpcException(VivariumErrorCodes.TransactionAborted, "このセッションが所有する対話型トランザクションはありません。");
        }

        DisarmInteractiveTxTimer();
        try
        {
            if (_txHandler is not null)
            {
                await RunTxCallbackAsync(() => _txHandler.CommitAsync(txId, slot.Token)).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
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
            _executionGate.EndInteractiveTx(sessionId, txId);
        }
        return Encoding.UTF8.GetBytes($"{{\"txId\":{txId},\"committed\":true}}");
    }

    private async Task<byte[]> HandleTxRollbackAsync(ulong sessionId, RequestCancelSlot slot)
    {
        (ulong? owner, ulong txId) = _executionGate.GetInteractiveTx();
        if (owner != sessionId || txId == 0)
        {
            throw new VivariumRpcException(VivariumErrorCodes.TransactionAborted, "このセッションが所有する対話型トランザクションはありません。");
        }

        DisarmInteractiveTxTimer();
        try
        {
            if (_txHandler is not null)
            {
                await RunTxCallbackAsync(() => _txHandler.RollbackAsync(txId, CancellationToken.None)).ConfigureAwait(false);
            }
        }
        finally
        {
            _executionGate.EndInteractiveTx(sessionId, txId);
        }
        return Encoding.UTF8.GetBytes($"{{\"txId\":{txId},\"rolledBack\":true}}");
    }

    private byte[] HandleShmAlloc(ulong sessionId, byte[] paramsJson)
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

    private byte[] HandleShmRelease(ulong sessionId, byte[] paramsJson)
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

    private async Task<byte[]> InvokeMethodOnSchedulerAsync(
        VivariumMethodDescriptor descriptor,
        ulong sessionId,
        ulong reqId,
        ulong txId,
        byte[] paramsJson,
        CancellationToken ct)
    {
        var ctx = new VivariumRequestContext(this, reqId, txId, sessionId, ct);
        TaskScheduler? scheduler = descriptor.IsQuery ? _options.QueryScheduler : _options.CommandScheduler;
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

    private void ArmInteractiveTxTimer(ulong sessionId, ulong txId)
    {
        if (_options.InteractiveTransactionTimeout <= TimeSpan.Zero)
        {
            return;
        }
        DisarmInteractiveTxTimer();
        _interactiveTxTimerTxId = txId;
        _interactiveTxIdleTimer = new Timer(
            _ =>
            {
                _ = Task.Run(() => ForceRollbackInteractiveTxAsync(sessionId, txId));
            },
            null,
            _options.InteractiveTransactionTimeout,
            Timeout.InfiniteTimeSpan);
    }

    private void ResetInteractiveTxTimerIfOwner(ulong sessionId)
    {
        if (_options.InteractiveTransactionTimeout <= TimeSpan.Zero)
        {
            return;
        }
        (ulong? owner, ulong txId) = _executionGate.GetInteractiveTx();
        if (owner == sessionId && txId != 0 && txId == _interactiveTxTimerTxId)
        {
            try
            {
                _interactiveTxIdleTimer?.Change(_options.InteractiveTransactionTimeout, Timeout.InfiniteTimeSpan);
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private void DisarmInteractiveTxTimer()
    {
        Timer? old = Interlocked.Exchange(ref _interactiveTxIdleTimer, null);
        _interactiveTxTimerTxId = 0;
        old?.Dispose();
    }

    private async Task ForceRollbackInteractiveTxAsync(ulong sessionId, ulong expectedTxId)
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
        DisarmInteractiveTxTimer();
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
            await ForceRollbackInteractiveTxAsync(session.SessionId, txId).ConfigureAwait(false);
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

    private void HandleCancelNotification(ClientSession session, byte[] paramsJson)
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

    private void FinishRequest(ClientSession session, string wireIdKey, RequestCancelSlot slot)
    {
        session.RemoveInflight(wireIdKey);
        _activeCancels.TryRemove(slot.ReqId, out _);
        slot.Dispose();
    }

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

    private byte[] BuildPingResult() => BuildHandshakeResult();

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

    private sealed class RequestCancelSlot : IDisposable
    {
        private readonly object _gate = new();
        private readonly CancellationTokenSource _cts;
        private bool _cancelRequested;
        private bool _cancelling;
        private bool _disposeRequested;

        public RequestCancelSlot(ulong sessionId, ulong reqId, byte[] wireIdJson, CancellationToken hostCt)
        {
            SessionId = sessionId;
            ReqId = reqId;
            WireIdJson = wireIdJson;
            _cts = CancellationTokenSource.CreateLinkedTokenSource(hostCt);
        }

        public ulong SessionId { get; }
        public ulong ReqId { get; }
        public byte[] WireIdJson { get; }
        public CancellationToken Token => _cts.Token;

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

    private sealed class ClientSession : IAsyncDisposable
    {
        private readonly record struct OutboundFrame(byte[] Bytes, bool IsNotification);

        private readonly Channel<OutboundFrame> _outbound = Channel.CreateUnbounded<OutboundFrame>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
        private readonly int _maxBufferedNotifications;
        private int _bufferedNotifications;
        private readonly ConcurrentDictionary<string, RequestCancelSlot> _inflight = new(StringComparer.Ordinal);
        private readonly CancellationTokenSource _closedCts = new();
        private int _authenticated;
        private int _closed;

        public ClientSession(ulong sessionId, LspFrameStream frames, int maxBufferedNotifications)
        {
            SessionId = sessionId;
            Frames = frames;
            _maxBufferedNotifications = maxBufferedNotifications <= 0 ? 4096 : maxBufferedNotifications;
        }

        public ulong SessionId { get; }
        public LspFrameStream Frames { get; }
        public CancellationToken ClosedToken => _closedCts.Token;
        public bool IsAuthenticated => Volatile.Read(ref _authenticated) != 0;

        public void MarkAuthenticated() => Interlocked.Exchange(ref _authenticated, 1);

        public bool TryRegisterInflight(string wireIdKey, RequestCancelSlot slot) =>
            _inflight.TryAdd(wireIdKey, slot);

        public bool TryGetInflight(string wireIdKey, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out RequestCancelSlot? slot) =>
            _inflight.TryGetValue(wireIdKey, out slot);

        public void RemoveInflight(string wireIdKey) => _inflight.TryRemove(wireIdKey, out _);

        public void TryEnqueueResponse(byte[] frame)
        {
            if (Volatile.Read(ref _closed) == 0)
            {
                _outbound.Writer.TryWrite(new OutboundFrame(frame, IsNotification: false));
            }
        }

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

        public Task StartWriterLoop() => Task.Run(WriterLoopAsync);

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

        public void CompleteOutbound() => _outbound.Writer.TryComplete();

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

        public async ValueTask DisposeAsync()
        {
            Close();
            await Frames.DisposeAsync().ConfigureAwait(false);
            _closedCts.Dispose();
        }
    }
}
