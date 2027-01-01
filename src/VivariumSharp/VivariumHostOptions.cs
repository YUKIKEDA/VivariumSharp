namespace VivariumSharp;

/// <summary>
/// <see cref="VivariumHost"/> の待受エンドポイント、認証、並行実行、クォータを設定します。
/// </summary>
public sealed class VivariumHostOptions
{
    /// <summary>
    /// 既定の最大フレームサイズ（64 MiB）。
    /// </summary>
    public const int DefaultMaxFrameBytes = 64 * 1024 * 1024;

    /// <summary>
    /// 既定の 1 セッションあたり最大共有メモリリース数（1024）。
    /// </summary>
    public const int DefaultMaxLeasesPerSession = 1024;

    /// <summary>
    /// 既定の 1 セッションあたり最大待機 RPC 応答件数（8192）。
    /// </summary>
    public const int DefaultMaxPendingResponsesPerSession = 8192;

    /// <summary>
    /// 既定のバッチトランザクション最大コマンド数（4096）。
    /// </summary>
    public const int DefaultMaxBatchCommands = 4096;

    /// <summary>
    /// 任意のカスタム Named Pipe パス（例: <c>\\.\pipe\my-pipe</c>）または Unix Domain Socket パスを取得または設定します。
    /// </summary>
    public string? CustomEndpoint { get; set; }

    /// <summary>
    /// 任意の認証トークンを取得または設定します。未指定時は暗号学的に安全な 256-bit 乱数を生成します。
    /// </summary>
    public string? CustomAuthToken { get; set; }

    /// <summary>
    /// セッションディスカバリ情報および <c>rpc.ping</c> に公開するウィンドウタイトルを取得または設定します。
    /// </summary>
    public string? WindowTitle { get; set; }

    /// <summary>
    /// 外部 VS Code / Jupyter から接続可能にするライブセッションディスカバリ JSON の書き出しを有効にするかどうかを取得または設定します。
    /// </summary>
    public bool EnableSessionDiscovery { get; set; }

    /// <summary>
    /// セッションディスカバリ JSON 保存先ルートディレクトリのオーバーライドを取得または設定します。
    /// </summary>
    public string? SessionDiscoveryBaseDir { get; set; }

    /// <summary>
    /// Linux / macOS でのファイルバックド共有メモリ配置ディレクトリオーバーライドを取得または設定します。
    /// </summary>
    public string? SharedMemoryDir { get; set; }

    /// <summary>
    /// Linux / macOS での Unix Domain Socket 配置ディレクトリ（<c>XDG_RUNTIME_DIR</c>）オーバーライドを取得または設定します。
    /// </summary>
    public string? XdgRuntimeDir { get; set; }

    /// <summary>
    /// LSP <c>Content-Length</c> フレーミングの最大ペイロードバイト数を取得または設定します。既定値は 64 MiB です。
    /// </summary>
    public int MaxFrameBytes { get; set; } = DefaultMaxFrameBytes;

    /// <summary>
    /// 同時に接続可能な認証済みゲストセッションの最大数を取得または設定します。<c>0</c> は無制限です。
    /// </summary>
    public int MaxConcurrentSessions { get; set; }

    /// <summary>
    /// 1 セッションあたりの最大イベント通知バッファ件数を取得または設定します。滞留セッションはこの上限を超えると新規通知を非ブロッキングで破棄します。
    /// </summary>
    public int MaxBufferedNotificationsPerSession { get; set; } = 4096;

    /// <summary>
    /// 1 セッションあたりの最大待機 RPC 応答件数を取得または設定します。超過時は受信停止クライアントとみなしてセッションを切断します。<c>0</c> は無制限です。
    /// </summary>
    public int MaxPendingResponsesPerSession { get; set; } = DefaultMaxPendingResponsesPerSession;

    /// <summary>
    /// 単一のバッチトランザクション内で許可する最大コマンド数を取得または設定します。<c>0</c> は無制限です。
    /// </summary>
    public int MaxBatchCommands { get; set; } = DefaultMaxBatchCommands;

    /// <summary>
    /// 単一 RPC リクエストの最大実行時間を取得または設定します。超過時はキャンセルトークンが発火し <c>-32003</c> を返します。<see cref="TimeSpan.Zero"/> は無制限です。
    /// </summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.Zero;

    /// <summary>
    /// コマンドおよびトランザクションコールバックを実行する <see cref="TaskScheduler"/>（例: WPF UI スレッド）を取得または設定します。
    /// </summary>
    public TaskScheduler? CommandScheduler { get; set; }

    /// <summary>
    /// 読み取り専用クエリを実行する <see cref="TaskScheduler"/> を取得または設定します。<see langword="null"/> の場合はスレッドプールを使用します。
    /// </summary>
    public TaskScheduler? QueryScheduler { get; set; }

    /// <summary>
    /// 1 セッションあたりの最大共有メモリリース数を取得または設定します。既定値は 1024 です。
    /// </summary>
    public int MaxLeasesPerSession { get; set; } = DefaultMaxLeasesPerSession;

    /// <summary>
    /// 1 セッションあたりの最大共有メモリバイト数を取得または設定します。<c>0</c> は無制限です。
    /// </summary>
    public long MaxShmBytesPerSession { get; set; }

    /// <summary>
    /// ホスト全体の最大共有メモリバイト数を取得または設定します。<c>0</c> は無制限です。
    /// </summary>
    public long MaxTotalShmBytes { get; set; }

    /// <summary>
    /// 実験的（Experimental / Opt-in）な対話型トランザクション（<c>rpc.tx.begin</c>）を許可するかどうかを取得または設定します。
    /// 既定値は <see langword="false"/> です。バッチトランザクション（<c>rpc.batch_transaction</c>）はこの設定に関わらず常に有効です。
    /// </summary>
    public bool AllowInteractiveTransactions { get; set; }

    /// <summary>
    /// 対話型トランザクションのアイドルタイムアウトを取得または設定します。既定値は 30 秒です。<see cref="TimeSpan.Zero"/> 以下の場合は無制限です。
    /// </summary>
    public TimeSpan InteractiveTransactionTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// 未認証接続を自動切断するまでのハンドシェイクタイムアウトを取得または設定します。既定値は 15 秒です。
    /// </summary>
    public TimeSpan HandshakeTimeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// 未処理例外（<see cref="VivariumRpcException"/> 以外）が発生した際に、元の例外メッセージを JSON-RPC <c>-32603</c> 応答へ含めるかどうかを取得または設定します。
    /// 既定値は <see langword="true"/> です。信頼度の低いプラグイン実行環境では <see langword="false"/> にして内部パス等の露出を抑止できます。
    /// </summary>
    public bool IncludeExceptionDetails { get; set; } = true;

    /// <summary>
    /// ゲストセッションが切断されたときに呼び出されるコールバックを取得または設定します。
    /// </summary>
    public Action<ulong>? OnSessionClosed { get; set; }

    /// <summary>
    /// 現在のスレッドの <see cref="SynchronizationContext"/>（WPF / WinUI / Avalonia などの UI スレッド）をキャプチャし、
    /// <see cref="CommandScheduler"/>（および必要に応じて <see cref="QueryScheduler"/>）へ設定します。
    /// </summary>
    /// <param name="marshalQueries"><see langword="true"/> の場合、クエリも UI スレッド上で実行します。</param>
    /// <returns>メソッドチェーン用の自身インスタンス。</returns>
    /// <exception cref="InvalidOperationException">現在のスレッドに <see cref="SynchronizationContext"/> が存在しない場合。</exception>
    public VivariumHostOptions CaptureUiSynchronizationContext(bool marshalQueries = true)
    {
        if (SynchronizationContext.Current is null)
        {
            throw new InvalidOperationException(
                "現在のスレッドに SynchronizationContext が設定されていません。UI スレッド上で呼び出してください。");
        }

        TaskScheduler uiScheduler = TaskScheduler.FromCurrentSynchronizationContext();
        CommandScheduler = uiScheduler;
        if (marshalQueries)
        {
            QueryScheduler = uiScheduler;
        }
        return this;
    }
}
