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
    private readonly Socket _listenSocket;
    private readonly string _socketPath;
    private int _disposed;

    public UnixSocketIpcListener(string packageName, string? customEndpoint, string? xdgRuntimeDir)
    {
        if (!string.IsNullOrWhiteSpace(customEndpoint))
        {
            _socketPath = Path.GetFullPath(customEndpoint.Trim());
            string? parent = Path.GetDirectoryName(_socketPath);
            if (!string.IsNullOrEmpty(parent) && !Directory.Exists(parent))
            {
                // /tmp などの共有システムディレクトリ上で SetUnixFileMode が失敗しないよう新規作成時のみ 0700 を適用します。
                Directory.CreateDirectory(
                    parent,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            if (File.Exists(_socketPath))
            {
                File.Delete(_socketPath);
            }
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
            EnsurePrivateDirectory(dir);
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

    public string Endpoint { get; }

    public async Task<Stream> AcceptAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        Socket client = await _listenSocket.AcceptAsync(cancellationToken).ConfigureAwait(false);
        return new NetworkStream(client, ownsSocket: true);
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _listenSocket.Dispose();
            TryDeleteSocketFile();
        }
        return ValueTask.CompletedTask;
    }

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

    private static void EnsurePrivateDirectory(string dir)
    {
        Directory.CreateDirectory(
            dir,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.SetUnixFileMode(
            dir,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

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
