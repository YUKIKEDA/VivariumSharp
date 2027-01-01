using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace VivariumSharp.Transport;

/// <summary>
/// Windows Named Pipe（<c>PipeOptions.CurrentUserOnly</c> による所有者限定）を使用する IPC リスナーです。
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class NamedPipeIpcListener : IIpcListener
{
    /// <summary>Windows Named Pipe の共通プレフィックス。</summary>
    private const string PipePrefix = @"\\.\pipe\";
    /// <summary>プレフィックスを除いた <see cref="NamedPipeServerStream"/> 用パイプ名。</summary>
    private readonly string _barePipeName;
    /// <summary>先行生成済み待受パイプの入れ替え・破棄を保護するロック。</summary>
    private readonly object _gate = new();
    /// <summary>次回の <see cref="AcceptAsync"/> 用に事前生成された待受パイプインスタンス。</summary>
    private NamedPipeServerStream? _pendingServer;
    /// <summary>破棄済みフラグ。</summary>
    private int _disposed;

    /// <summary>パッケージ名またはカスタムエンドポイントからリスナーを初期化し、初回待受パイプを同期生成します。</summary>
    public NamedPipeIpcListener(string packageName, string? customEndpoint)
    {
        if (!string.IsNullOrWhiteSpace(customEndpoint))
        {
            string trimmed = customEndpoint.Trim();
            // .NET の NamedPipeServerStream は \\.\pipe\ を除いた名前を要求するため内部で正規化します。
            if (trimmed.StartsWith(PipePrefix, StringComparison.OrdinalIgnoreCase))
            {
                _barePipeName = trimmed[PipePrefix.Length..];
                Endpoint = trimmed;
            }
            else
            {
                _barePipeName = trimmed;
                Endpoint = PipePrefix + trimmed;
            }
        }
        else
        {
            string safePkg = SanitizePipeSegment(packageName);
            string rand = RandomNumberGenerator.GetHexString(16, lowercase: true);
            _barePipeName = $"vivarium-{safePkg}-{Environment.ProcessId}-{rand}";
            Endpoint = PipePrefix + _barePipeName;
        }

        // Start() 復帰時点でカーネル上に待受パイプが必ず存在するよう初回インスタンスを先行生成する。
        _pendingServer = CreateServerStream();
    }

    /// <inheritdoc />
    public string Endpoint { get; }

    /// <inheritdoc />
    public async Task<Stream> AcceptAsync(CancellationToken cancellationToken)
    {
        NamedPipeServerStream server;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            server = _pendingServer ?? CreateServerStream();
            _pendingServer = null;
        }

        try
        {
            await server.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
            // 接続成立直後に次回待受インスタンスを補充し、ERROR_FILE_NOT_FOUND (2) の空白窓を作らない。
            lock (_gate)
            {
                if (_disposed == 0 && _pendingServer is null)
                {
                    _pendingServer = CreateServerStream();
                }
            }
            return server;
        }
        catch
        {
            await server.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        NamedPipeServerStream? pending;
        lock (_gate)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }
            pending = _pendingServer;
            _pendingServer = null;
        }
        if (pending is not null)
        {
            await pending.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>所有者限定の新しい非同期 <see cref="NamedPipeServerStream"/> インスタンスを生成します。</summary>
    private NamedPipeServerStream CreateServerStream() =>
        // CurrentUserOnly により別 OS ユーザーからのパイプ接続をカーネルレベルで遮断します。
        new(
            _barePipeName,
            PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    /// <summary>パイプ名に含める安全な ASCII 文字のみへ正規化します。</summary>
    private static string SanitizePipeSegment(string raw)
    {
        Span<char> buf = raw.Length <= 64 ? stackalloc char[raw.Length] : new char[raw.Length];
        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            buf[i] = (c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_') ? c : '_';
        }
        return new string(buf);
    }
}
