using System.Diagnostics;
using System.Text;

namespace VivariumSharp;

/// <summary>
/// 監視付き Python サブプロセスを起動し、出力キャプチャ・タイムアウト・プロセスツリー終了を管理します。
/// </summary>
internal static class ScriptSupervisor
{
    /// <summary>既定の標準出力／エラー最大キャプチャバイト数（1 MiB）。</summary>
    private const int DefaultMaxCapturedBytes = 1024 * 1024;

    /// <summary>Python サブプロセスを起動して監視ハンドルを返します。</summary>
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

    /// <summary>監視中の単一 Python サブプロセスとその出力・終了制御状態を保持します。</summary>
    internal sealed class ActiveScript : IDisposable
    {
        /// <summary>起動済み子プロセス。</summary>
        private readonly Process _process;
        /// <summary>行単位出力コールバック。</summary>
        private readonly Action<VivariumScriptOutputLine>? _onOutput;
        /// <summary>終了時クリーンアップコールバック。</summary>
        private readonly Action _onFinished;
        /// <summary>キャプチャバイト上限。</summary>
        private readonly int _maxCapturedBytes;
        /// <summary>標準出力バッファ。</summary>
        private readonly StringBuilder _stdout = new();
        /// <summary>標準エラー出力バッファ。</summary>
        private readonly StringBuilder _stderr = new();
        /// <summary>出力バッファ保護ロック。</summary>
        private readonly object _bufLock = new();
        /// <summary>内部キャンセルソース。</summary>
        private readonly CancellationTokenSource _cancelCts = new();
        /// <summary>外部キャンセルトークン登録ハンドル。</summary>
        private readonly CancellationTokenRegistration _externalReg;
        /// <summary>タイムアウトタイマー。</summary>
        private readonly Timer? _timeoutTimer;
        /// <summary>タイムアウト発生フラグ。</summary>
        private int _timedOut;
        /// <summary>キャンセル発生フラグ。</summary>
        private int _cancelled;
        /// <summary>標準出力キャプチャ済みバイト数。</summary>
        private int _capturedStdoutBytes;
        /// <summary>標準エラーキャプチャ済みバイト数。</summary>
        private int _capturedStderrBytes;
        /// <summary>破棄済みフラグ。</summary>
        private int _disposed;

        /// <summary>プロセスとタイムアウト・キャンセル監視を初期化します。</summary>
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

        /// <summary>スクリプト監視 ID。</summary>
        public ulong ScriptId { get; }
        /// <summary>プロセス終了と出力回収の完了タスク。</summary>
        public Task<VivariumScriptResult> Completion { get; }

        /// <summary>キャンセルを要求し、プロセスツリー全体を強制終了します。</summary>
        public void RequestCancel()
        {
            if (Interlocked.Exchange(ref _cancelled, 1) == 0)
            {
                KillTreeSafe();
                try { _cancelCts.Cancel(); } catch (ObjectDisposedException) { }
            }
        }

        /// <summary>タイムアウトをトリガーしてプロセスツリー全体を終了します。</summary>
        private void TriggerTimeout()
        {
            if (Interlocked.Exchange(ref _timedOut, 1) == 0)
            {
                KillTreeSafe();
                try { _cancelCts.Cancel(); } catch (ObjectDisposedException) { }
            }
        }

        /// <summary>出力読み取りとプロセス終了を待機して結果を組み立てます。</summary>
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

        /// <summary>単一ストリームを行単位で読み取り、上限内でバッファとコールバックへ転送します。</summary>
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

        /// <summary>子孫プロセスを含めて安全に終了します。</summary>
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

        /// <inheritdoc />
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
