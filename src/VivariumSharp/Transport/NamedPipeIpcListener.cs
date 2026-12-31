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
    /// <summary>破棄済みフラグ。</summary>
    private int _disposed;

    /// <summary>パッケージ名またはカスタムエンドポイントからリスナーを初期化します。</summary>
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
    }

    /// <inheritdoc />
    public string Endpoint { get; }

    /// <inheritdoc />
    public async Task<Stream> AcceptAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        // CurrentUserOnly により別 OS ユーザーからのパイプ接続をカーネルレベルで遮断します。
        var server = new NamedPipeServerStream(
            _barePipeName,
            PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await server.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
            return server;
        }
        catch
        {
            await server.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _disposed, 1);
        return ValueTask.CompletedTask;
    }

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
