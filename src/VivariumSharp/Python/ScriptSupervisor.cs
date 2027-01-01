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

    /// <summary>Python サブプロセスを起動し、監視開始前の <see cref="ActiveScript"/> を返します。</summary>
    public static ActiveScript Start(
        ulong scriptId,
        VivariumScriptOptions options,
        string envPrefix,
        string endpoint,
        string authToken,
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
        return new ActiveScript(scriptId, process, options.Timeout, maxBytes, options.OnOutput, cancellationToken);
    }

    /// <summary>監視中の単一 Python サブプロセスとその出力・終了制御状態を保持します。</summary>
    internal sealed class ActiveScript : IDisposable
    {
        /// <summary>起動済み子プロセス。</summary>
        private readonly Process _process;
        /// <summary>行単位出力コールバック。</summary>
        private readonly Action<VivariumScriptOutputLine>? _onOutput;
        /// <summary>キャプチャバイト上限。</summary>
        private readonly int _maxCapturedBytes;
        /// <summary>標準出力バッファ。</summary>
        private readonly StringBuilder _stdout = new();
        /// <summary>標準エラー出力バッファ。</summary>
        private readonly StringBuilder _stderr = new();
        /// <summary>出力バッファ保護ロック。</summary>
        private readonly object _bufLock = new();
        /// <summary>監視タスク完了を通知するソース。</summary>
        private readonly TaskCompletionSource<VivariumScriptResult> _completionTcs =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        /// <summary>監視開始済みフラグ（1 回だけ起動）。</summary>
        private int _monitorStarted;
        /// <summary>実行タイムアウト時間。</summary>
        private readonly TimeSpan _timeout;
        /// <summary>内部キャンセルソース。</summary>
        private readonly CancellationTokenSource _cancelCts = new();
        /// <summary>外部キャンセルトークン登録ハンドル。</summary>
        private readonly CancellationTokenRegistration _externalReg;
        /// <summary>タイムアウトタイマー。</summary>
        private Timer? _timeoutTimer;
        /// <summary>タイムアウト発生フラグ。</summary>
        private int _timedOut;
        /// <summary>キャンセル発生フラグ。</summary>
        private int _cancelled;
        /// <summary>標準出力キャプチャ済みバイト数。</summary>
        private int _capturedStdoutBytes;
        /// <summary>標準エラーキャプチャ済みバイト数。</summary>
        private int _capturedStderrBytes;
        /// <summary>標準出力のキャプチャ上限到達による切り捨てラッチ。</summary>
        private bool _stdoutTruncated;
        /// <summary>標準エラー出力のキャプチャ上限到達による切り捨てラッチ。</summary>
        private bool _stderrTruncated;
        /// <summary>破棄済みフラグ。</summary>
        private int _disposed;

        /// <summary>プロセスとキャンセル監視を初期化します（監視ループは <see cref="StartMonitoring"/> で開始）。</summary>
        public ActiveScript(
            ulong scriptId,
            Process process,
            TimeSpan timeout,
            int maxCapturedBytes,
            Action<VivariumScriptOutputLine>? onOutput,
            CancellationToken externalToken)
        {
            ScriptId = scriptId;
            _process = process;
            _timeout = timeout;
            _maxCapturedBytes = maxCapturedBytes;
            _onOutput = onOutput;

            if (externalToken.CanBeCanceled)
            {
                _externalReg = externalToken.Register(RequestCancel);
            }
            Completion = _completionTcs.Task;
        }

        /// <summary>ホスト側テーブルへの登録完了後にタイムアウトタイマーと監視ループを開始します。</summary>
        public void StartMonitoring()
        {
            if (Interlocked.Exchange(ref _monitorStarted, 1) != 0)
            {
                return;
            }
            if (_timeout > TimeSpan.Zero && Volatile.Read(ref _disposed) == 0)
            {
                _timeoutTimer = new Timer(_ => TriggerTimeout(), null, _timeout, Timeout.InfiniteTimeSpan);
            }
            _ = Task.Run(MonitorAsync);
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

        /// <summary>出力読み取りとプロセス終了を待機して完了タスクを解決します。</summary>
        private async Task MonitorAsync()
        {
            VivariumScriptResult result;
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

                result = new VivariumScriptResult(_process.ExitCode, timedOut, cancelled, stdoutText, stderrText);
            }
            catch (Exception)
            {
                bool timedOut = Volatile.Read(ref _timedOut) != 0;
                bool cancelled = Volatile.Read(ref _cancelled) != 0;
                result = new VivariumScriptResult(-1, timedOut, cancelled);
            }
            _completionTcs.TrySetResult(result);
        }

        /// <summary>単一ストリームを固定長チャンクで読み取り、上限ラッチ内でバッファとコールバックへ転送します。</summary>
        private async Task PumpStreamAsync(StreamReader reader, bool isStderr)
        {
            char[] chunk = new char[4096];
            int maxLineBytes = Math.Clamp(_maxCapturedBytes, 4096, DefaultMaxCapturedBytes);
            StringBuilder? lineBuf = _onOutput is not null ? new StringBuilder() : null;
            int lineBytes = 0;
            bool lineOverflowed = false;
            bool pendingCr = false;

            while (true)
            {
                int readCount;
                try
                {
                    readCount = await reader.ReadAsync(chunk.AsMemory()).ConfigureAwait(false);
                }
                catch (IOException)
                {
                    break;
                }
                if (readCount == 0)
                {
                    break;
                }

                ReadOnlySpan<char> span = chunk.AsSpan(0, readCount);
                AppendCapturedChunk(span, isStderr);

                if (lineBuf is not null)
                {
                    EmitLinesFromChunk(span, isStderr, lineBuf, maxLineBytes, ref lineBytes, ref lineOverflowed, ref pendingCr);
                }
            }

            if (lineBuf is not null && lineBuf.Length > 0)
            {
                InvokeOutputCallback(isStderr, lineBuf.ToString());
            }
        }

        /// <summary>チャンクを上限バイト数までサロゲート境界を守って追記し、超過時に切り捨てをラッチします。</summary>
        private void AppendCapturedChunk(ReadOnlySpan<char> span, bool isStderr)
        {
            lock (_bufLock)
            {
                bool truncated = isStderr ? _stderrTruncated : _stdoutTruncated;
                if (truncated)
                {
                    return;
                }
                int captured = isStderr ? _capturedStderrBytes : _capturedStdoutBytes;
                StringBuilder target = isStderr ? _stderr : _stdout;
                int remaining = _maxCapturedBytes - captured;
                if (remaining <= 0)
                {
                    SetTruncated(isStderr);
                    return;
                }

                int chunkBytes = Encoding.UTF8.GetByteCount(span);
                if (chunkBytes <= remaining)
                {
                    target.Append(span);
                    SetCapturedBytes(isStderr, captured + chunkBytes);
                    return;
                }

                // UTF-16 サロゲートペアを分断しない範囲で残り予算内に収まる先頭のみ追記してラッチする。
                int usedBytes = 0;
                int takeChars = 0;
                while (takeChars < span.Length)
                {
                    int charLen = 1;
                    int utf8Len;
                    char c = span[takeChars];
                    if (char.IsHighSurrogate(c) && takeChars + 1 < span.Length && char.IsLowSurrogate(span[takeChars + 1]))
                    {
                        charLen = 2;
                        utf8Len = 4;
                    }
                    else
                    {
                        utf8Len = Encoding.UTF8.GetByteCount(span.Slice(takeChars, 1));
                    }
                    if (usedBytes + utf8Len > remaining)
                    {
                        break;
                    }
                    usedBytes += utf8Len;
                    takeChars += charLen;
                }
                if (takeChars > 0)
                {
                    target.Append(span.Slice(0, takeChars));
                    SetCapturedBytes(isStderr, captured + usedBytes);
                }
                SetTruncated(isStderr);
            }
        }

        /// <summary>対象ストリームのキャプチャ済みバイト数を更新します。</summary>
        private void SetCapturedBytes(bool isStderr, int value)
        {
            if (isStderr)
            {
                _capturedStderrBytes = value;
            }
            else
            {
                _capturedStdoutBytes = value;
            }
        }

        /// <summary>対象ストリームの切り捨てラッチを立てます。</summary>
        private void SetTruncated(bool isStderr)
        {
            if (isStderr)
            {
                _stderrTruncated = true;
            }
            else
            {
                _stdoutTruncated = true;
            }
        }

        /// <summary>チャンクを行単位へ分割し、1 行上限付きでコールバックへ送出します。</summary>
        private void EmitLinesFromChunk(
            ReadOnlySpan<char> span,
            bool isStderr,
            StringBuilder lineBuf,
            int maxLineBytes,
            ref int lineBytes,
            ref bool lineOverflowed,
            ref bool pendingCr)
        {
            int i = 0;
            if (pendingCr)
            {
                pendingCr = false;
                if (span.Length > 0 && span[0] == '\n')
                {
                    i = 1;
                }
            }
            while (i < span.Length)
            {
                char c = span[i];
                if (c is '\r' or '\n')
                {
                    string line = lineBuf.ToString();
                    lineBuf.Clear();
                    lineBytes = 0;
                    lineOverflowed = false;
                    InvokeOutputCallback(isStderr, line);
                    if (c == '\r')
                    {
                        if (i + 1 < span.Length)
                        {
                            i += span[i + 1] == '\n' ? 2 : 1;
                        }
                        else
                        {
                            pendingCr = true;
                            i++;
                        }
                    }
                    else
                    {
                        i++;
                    }
                    continue;
                }

                if (!lineOverflowed)
                {
                    int charLen = char.IsHighSurrogate(c) && i + 1 < span.Length && char.IsLowSurrogate(span[i + 1]) ? 2 : 1;
                    int utf8Len = charLen == 2 ? 4 : Encoding.UTF8.GetByteCount(span.Slice(i, 1));
                    if (lineBytes + utf8Len <= maxLineBytes)
                    {
                        lineBuf.Append(span.Slice(i, charLen));
                        lineBytes += utf8Len;
                    }
                    else
                    {
                        lineOverflowed = true;
                    }
                    i += charLen;
                }
                else
                {
                    i++;
                }
            }
        }

        /// <summary>出力コールバックの例外を吸収して安全に呼び出します。</summary>
        private void InvokeOutputCallback(bool isStderr, string line)
        {
            try
            {
                _onOutput?.Invoke(new VivariumScriptOutputLine(isStderr, line));
            }
            catch
            {
                // 出力コールバック側の例外で監視ループを停止させません。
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
            // StartMonitoring が呼ばれずに破棄されるケースでも待機側がハングしないよう解決します。
            _completionTcs.TrySetResult(new VivariumScriptResult(-1, TimedOut: false, Cancelled: true));
            _externalReg.Dispose();
            _timeoutTimer?.Dispose();
            _cancelCts.Dispose();
            _process.Dispose();
        }
    }
}
