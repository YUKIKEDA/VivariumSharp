using System.Diagnostics;
using System.Text;

namespace VivariumSharp;

/// <summary>
/// 監視付き Python サブプロセスを起動し、出力キャプチャ・タイムアウト・プロセスツリー終了を管理します。
/// </summary>
internal static class ScriptSupervisor
{
    private const int DefaultMaxCapturedBytes = 1024 * 1024;

    public static ActiveScript Start(
        ulong scriptId,
        VivariumScriptOptions options,
        string envPrefix,
        string endpoint,
        string authToken,
        Action onFinished,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(options.ScriptPath);
        string scriptFull = Path.GetFullPath(options.ScriptPath);
        if (!File.Exists(scriptFull))
        {
            throw new FileNotFoundException($"Python スクリプトが見つかりません: '{scriptFull}'。", scriptFull);
        }

        VivariumPythonResolution python = VivariumPython.Resolve(options.PythonExecutable, options.AppBaseDirectory);
        var psi = new ProcessStartInfo(python.ExecutablePath)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Path.GetDirectoryName(scriptFull) ?? Environment.CurrentDirectory,
        };

        // バッファリングなしで stdout/stderr を即時ストリームし、UTF-8 モードを強制します。
        psi.ArgumentList.Add("-u");
        psi.ArgumentList.Add(scriptFull);
        if (options.Args is { Count: > 0 } args)
        {
            foreach (string arg in args)
            {
                psi.ArgumentList.Add(arg);
            }
        }

        psi.Environment["PYTHONUTF8"] = "1";
        psi.Environment["PYTHONIOENCODING"] = "utf-8";
        psi.Environment[$"{envPrefix}_PIPE"] = endpoint;
        psi.Environment[$"{envPrefix}_TOKEN"] = authToken;

        if (!string.IsNullOrWhiteSpace(options.SdkDirectory))
        {
            string sdkFull = Path.GetFullPath(options.SdkDirectory);
            string existing = psi.Environment.TryGetValue("PYTHONPATH", out string? cur) && !string.IsNullOrEmpty(cur)
                ? cur
                : string.Empty;
            psi.Environment["PYTHONPATH"] = string.IsNullOrEmpty(existing)
                ? sdkFull
                : $"{sdkFull}{Path.PathSeparator}{existing}";
        }

        if (options.Environment is { Count: > 0 } env)
        {
            foreach (KeyValuePair<string, string?> kv in env)
            {
                if (kv.Value is null)
                {
                    psi.Environment.Remove(kv.Key);
                }
                else
                {
                    psi.Environment[kv.Key] = kv.Value;
                }
            }
        }

        Process process = Process.Start(psi)
            ?? throw new VivariumException("Python スクリプトプロセスの起動に失敗しました。");

        int maxBytes = options.MaxCapturedOutputBytes <= 0 ? DefaultMaxCapturedBytes : options.MaxCapturedOutputBytes;
        return new ActiveScript(scriptId, process, options.Timeout, maxBytes, options.OnOutput, onFinished, cancellationToken);
    }

    internal sealed class ActiveScript : IDisposable
    {
        private readonly Process _process;
        private readonly Action<VivariumScriptOutputLine>? _onOutput;
        private readonly Action _onFinished;
        private readonly int _maxCapturedBytes;
        private readonly StringBuilder _stdout = new();
        private readonly StringBuilder _stderr = new();
        private readonly object _bufLock = new();
        private readonly CancellationTokenSource _cancelCts = new();
        private readonly CancellationTokenRegistration _externalReg;
        private readonly Timer? _timeoutTimer;
        private int _timedOut;
        private int _cancelled;
        private int _capturedStdoutBytes;
        private int _capturedStderrBytes;
        private int _disposed;

        public ActiveScript(
            ulong scriptId,
            Process process,
            TimeSpan timeout,
            int maxCapturedBytes,
            Action<VivariumScriptOutputLine>? onOutput,
            Action onFinished,
            CancellationToken externalToken)
        {
            ScriptId = scriptId;
            _process = process;
            _maxCapturedBytes = maxCapturedBytes;
            _onOutput = onOutput;
            _onFinished = onFinished;

            if (externalToken.CanBeCanceled)
            {
                _externalReg = externalToken.Register(RequestCancel);
            }
            if (timeout > TimeSpan.Zero)
            {
                _timeoutTimer = new Timer(_ => TriggerTimeout(), null, timeout, Timeout.InfiniteTimeSpan);
            }

            Completion = Task.Run(MonitorAsync);
        }

        public ulong ScriptId { get; }
        public Task<VivariumScriptResult> Completion { get; }

        public void RequestCancel()
        {
            if (Interlocked.Exchange(ref _cancelled, 1) == 0)
            {
                KillTreeSafe();
                try { _cancelCts.Cancel(); } catch (ObjectDisposedException) { }
            }
        }

        private void TriggerTimeout()
        {
            if (Interlocked.Exchange(ref _timedOut, 1) == 0)
            {
                KillTreeSafe();
                try { _cancelCts.Cancel(); } catch (ObjectDisposedException) { }
            }
        }

        private async Task<VivariumScriptResult> MonitorAsync()
        {
            try
            {
                Task outTask = PumpStreamAsync(_process.StandardOutput, isStderr: false);
                Task errTask = PumpStreamAsync(_process.StandardError, isStderr: true);
                await _process.WaitForExitAsync().ConfigureAwait(false);
                await Task.WhenAll(outTask, errTask).ConfigureAwait(false);

                bool timedOut = Volatile.Read(ref _timedOut) != 0;
                bool cancelled = Volatile.Read(ref _cancelled) != 0;
                string stdoutText;
                string stderrText;
                lock (_bufLock)
                {
                    stdoutText = _stdout.ToString();
                    stderrText = _stderr.ToString();
                }

                return new VivariumScriptResult(_process.ExitCode, timedOut, cancelled, stdoutText, stderrText);
            }
            catch (Exception)
            {
                bool timedOut = Volatile.Read(ref _timedOut) != 0;
                bool cancelled = Volatile.Read(ref _cancelled) != 0;
                return new VivariumScriptResult(-1, timedOut, cancelled);
            }
            finally
            {
                _onFinished();
            }
        }

        private async Task PumpStreamAsync(StreamReader reader, bool isStderr)
        {
            while (true)
            {
                string? line;
                try
                {
                    line = await reader.ReadLineAsync().ConfigureAwait(false);
                }
                catch (IOException)
                {
                    break;
                }
                if (line is null)
                {
                    break;
                }

                int bytes = Encoding.UTF8.GetByteCount(line) + 1;
                lock (_bufLock)
                {
                    if (isStderr)
                    {
                        if (_capturedStderrBytes + bytes <= _maxCapturedBytes)
                        {
                            _stderr.AppendLine(line);
                            _capturedStderrBytes += bytes;
                        }
                    }
                    else
                    {
                        if (_capturedStdoutBytes + bytes <= _maxCapturedBytes)
                        {
                            _stdout.AppendLine(line);
                            _capturedStdoutBytes += bytes;
                        }
                    }
                }

                try
                {
                    _onOutput?.Invoke(new VivariumScriptOutputLine(isStderr, line));
                }
                catch
                {
                    // 出力コールバック側の例外で監視ループを停止させません。
                }
            }
        }

        private void KillTreeSafe()
        {
            try
            {
                if (!_process.HasExited)
                {
                    _process.Kill(entireProcessTree: true);
                }
            }
            catch (InvalidOperationException)
            {
            }
            catch (System.ComponentModel.Win32Exception)
            {
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }
            _externalReg.Dispose();
            _timeoutTimer?.Dispose();
            _cancelCts.Dispose();
            _process.Dispose();
        }
    }
}
