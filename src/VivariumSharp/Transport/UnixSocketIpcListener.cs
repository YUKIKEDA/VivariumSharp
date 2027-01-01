using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace VivariumSharp.Transport;

/// <summary>
/// Linux / macOS の Unix Domain Socket（ディレクトリ <c>0700</c>、ソケット <c>0600</c>）を使用する IPC リスナーです。
/// </summary>
[UnsupportedOSPlatform("windows")]
internal sealed class UnixSocketIpcListener : IIpcListener
{
    /// <summary>待受用 <see cref="Socket"/>。</summary>
    private readonly Socket _listenSocket;
    /// <summary>バインドされた Unix Domain Socket ファイルパス。</summary>
    private readonly string _socketPath;
    /// <summary>破棄済みフラグ。</summary>
    private int _disposed;

    /// <summary>Unix Domain Socket リスナーを作成・バインドします。</summary>
    public UnixSocketIpcListener(string? customEndpoint, string? xdgRuntimeDir)
    {
        if (!string.IsNullOrWhiteSpace(customEndpoint))
        {
            _socketPath = Path.GetFullPath(customEndpoint.Trim());
            string? parent = Path.GetDirectoryName(_socketPath);
            if (!string.IsNullOrEmpty(parent) && !Directory.Exists(parent))
            {
                PosixDirectorySecurity.EnsurePrivateDirectory(parent);
            }
            RemoveStaleUnixSocketIfPresent(_socketPath);
        }
        else
        {
            string baseDir = !string.IsNullOrWhiteSpace(xdgRuntimeDir)
                ? xdgRuntimeDir
                : Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") is { Length: > 0 } xdg
                    ? xdg
                    : Directory.Exists("/tmp") ? "/tmp" : Path.GetTempPath();
            // macOS の AF_UNIX sun_path 上限（104 バイト）超過とマルチユーザー衝突を防ぐため短いユーザー専用ディレクトリを使用します。
            string dir = Path.Combine(baseDir, $"v-{SanitizeSegment(Environment.UserName)}");
            PosixDirectorySecurity.EnsurePrivateDirectory(dir);
            string rand = RandomNumberGenerator.GetHexString(8, lowercase: true);
            _socketPath = Path.Combine(dir, $"v-{Environment.ProcessId}-{rand}.sock");
        }

        Endpoint = _socketPath;
        _listenSocket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            _listenSocket.Bind(new UnixDomainSocketEndPoint(_socketPath));
            File.SetUnixFileMode(_socketPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            _listenSocket.Listen(64);
        }
        catch
        {
            _listenSocket.Dispose();
            TryDeleteSocketFile();
            throw;
        }
    }

    /// <inheritdoc />
    public string Endpoint { get; }

    /// <inheritdoc />
    public async Task<Stream> AcceptAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        Socket client = await _listenSocket.AcceptAsync(cancellationToken).ConfigureAwait(false);
        return new NetworkStream(client, ownsSocket: true);
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _listenSocket.Dispose();
            TryDeleteSocketFile();
        }
        return ValueTask.CompletedTask;
    }

    /// <summary>既存パスが未使用の Unix Domain Socket である場合のみ削除し、通常ファイルや稼働中ソケットの破壊を防ぎます。</summary>
    private static void RemoveStaleUnixSocketIfPresent(string socketPath)
    {
        if (Directory.Exists(socketPath))
        {
            throw new VivariumException($"指定されたカスタムエンドポイント '{socketPath}' はディレクトリです。");
        }
        var fi = new FileInfo(socketPath);
        if (fi.LinkTarget is not null || (fi.Exists && (fi.Attributes & FileAttributes.ReparsePoint) != 0))
        {
            throw new VivariumException($"カスタムエンドポイント '{socketPath}' にシンボリックリンクは使用できません。");
        }
        if (!fi.Exists)
        {
            return;
        }
        if (fi.Length != 0)
        {
            throw new VivariumException($"既存の非ソケットファイル '{socketPath}' は上書き削除できません。");
        }

        using var probe = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            probe.Connect(new UnixDomainSocketEndPoint(socketPath));
            throw new VivariumException($"カスタムエンドポイント '{socketPath}' は既に別プロセスが待受中です。");
        }
        catch (SocketException sex) when (sex.SocketErrorCode == SocketError.AddressNotAvailable)
        {
            return;
        }
        catch (SocketException)
        {
            // O_RDWR で開くことで 0 バイト FIFO (mkfifo) の書込側待機ハングを防ぎつつ S_IFSOCK (ENXIO/EOPNOTSUPP) と区別する。
            try
            {
                using var handle = File.OpenHandle(socketPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
                throw new VivariumException($"既存の非ソケットファイル '{socketPath}' は上書き削除できません。");
            }
            catch (UnauthorizedAccessException ex)
            {
                throw new VivariumException($"既存の保護されたファイル '{socketPath}' は上書き削除できません。", ex);
            }
            catch (IOException)
            {
                File.Delete(socketPath);
            }
        }
    }

    /// <summary>ソケットファイルを削除します。</summary>
    private void TryDeleteSocketFile()
    {
        try
        {
            if (File.Exists(_socketPath))
            {
                File.Delete(_socketPath);
            }
        }
        catch (IOException)
        {
        }
    }

    /// <summary>ディレクトリ名に安全な ASCII 文字のみへ正規化します。</summary>
    private static string SanitizeSegment(string raw)
    {
        Span<char> buf = raw.Length <= 24 ? stackalloc char[raw.Length] : new char[raw.Length];
        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            buf[i] = (c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_') ? c : '_';
        }
        return new string(buf);
    }
}
