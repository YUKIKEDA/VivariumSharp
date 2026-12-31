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
    private const string PipePrefix = @"\\.\pipe\";
    private readonly string _barePipeName;
    private int _disposed;

    public NamedPipeIpcListener(string packageName, string? customEndpoint)
    {
        if (!string.IsNullOrWhiteSpace(customEndpoint))
        {
            string trimmed = customEndpoint.Trim();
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

    public string Endpoint { get; }

    public async Task<Stream> AcceptAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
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

    public ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _disposed, 1);
        return ValueTask.CompletedTask;
    }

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
