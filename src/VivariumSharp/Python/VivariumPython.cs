using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using VivariumSharp.Python;

namespace VivariumSharp;

/// <summary>
/// CPython インタープリターの探索とポータブル CPython バンドル構築を行う静的ヘルパーです。
/// </summary>
public static class VivariumPython
{
    /// <summary>実行ファイルパスごとの Python 3.11+ プローブ結果キャッシュ。</summary>
    private static readonly ConcurrentDictionary<string, CachedProbe> ProbeCache = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    /// <summary>
    /// 利用可能な CPython 実行ファイルを解決します。見つからない場合は例外を送出します。
    /// </summary>
    /// <param name="preferredPath">優先的に使用する明示実行ファイルパス。</param>
    /// <param name="appBaseDirectory">同梱 <c>python/</c> ランタイムを探索するベースディレクトリ。</param>
    /// <returns>解決された実行ファイルパスと探索経路。</returns>
    /// <exception cref="VivariumException">利用可能な CPython 3.11 以上が見つからない場合。</exception>
    public static VivariumPythonResolution Resolve(string? preferredPath = null, string? appBaseDirectory = null)
    {
        if (TryResolve(out VivariumPythonResolution? resolution, preferredPath, appBaseDirectory) && resolution is not null)
        {
            return resolution;
        }
        throw new VivariumException("利用可能な CPython 3.11 以上のインタープリターが見つかりませんでした。");
    }

    /// <summary>
    /// 利用可能な CPython 実行ファイルの解決を試み、見つからない場合は <see langword="false"/> を返します。
    /// </summary>
    /// <param name="resolution">成功時に解決結果を受け取ります。</param>
    /// <param name="preferredPath">優先的に使用する明示実行ファイルパス。</param>
    /// <param name="appBaseDirectory">同梱 <c>python/</c> ランタイムを探索するベースディレクトリ。</param>
    /// <returns>解決できた場合 <see langword="true"/>。</returns>
    public static bool TryResolve(
        out VivariumPythonResolution? resolution,
        string? preferredPath = null,
        string? appBaseDirectory = null)
    {
        // 1. 明示指定パス
        if (!string.IsNullOrWhiteSpace(preferredPath))
        {
            string full = Path.GetFullPath(preferredPath);
            if (IsUsablePython(full))
            {
                resolution = new VivariumPythonResolution(full, VivariumPythonSource.Explicit);
                return true;
            }
            resolution = null;
            return false;
        }

        // 2. 同梱ポータブル python/ ディレクトリ
        string baseDir = string.IsNullOrWhiteSpace(appBaseDirectory) ? AppContext.BaseDirectory : appBaseDirectory;
        string bundledSubdir = Path.Combine(baseDir, "python");
        if (Directory.Exists(bundledSubdir))
        {
            string? bundledExe = PythonBundleProvisioner.FindPythonExecutable(bundledSubdir, OperatingSystem.IsWindows());
            if (bundledExe is not null && IsUsablePython(bundledExe))
            {
                resolution = new VivariumPythonResolution(bundledExe, VivariumPythonSource.Bundled);
                return true;
            }
        }

        // 3. VIRTUAL_ENV 環境変数
        string? venv = Environment.GetEnvironmentVariable("VIRTUAL_ENV");
        if (!string.IsNullOrWhiteSpace(venv))
        {
            string venvExe = OperatingSystem.IsWindows()
                ? Path.Combine(venv, "Scripts", "python.exe")
                : Path.Combine(venv, "bin", "python");
            if (IsUsablePython(venvExe))
            {
                resolution = new VivariumPythonResolution(venvExe, VivariumPythonSource.Venv);
                return true;
            }
        }

        // 4. PATH（Windows Store の WindowsApps エイリアススタブはスキップ）
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            string[] candidates = OperatingSystem.IsWindows()
                ? ["python.exe", "python3.exe"]
                : ["python3", "python"];
            foreach (string rawDir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                string dir = rawDir.Trim().Trim('"');
                if (string.IsNullOrEmpty(dir))
                {
                    continue;
                }
                if (OperatingSystem.IsWindows()
                    && dir.Contains(@"\Microsoft\WindowsApps", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                foreach (string exeName in candidates)
                {
                    string candidate = Path.Combine(dir, exeName);
                    if (IsUsablePython(candidate))
                    {
                        resolution = new VivariumPythonResolution(candidate, VivariumPythonSource.Path);
                        return true;
                    }
                }
            }
        }

        resolution = null;
        return false;
    }

    /// <summary>
    /// 隔離されたポータブル CPython ランタイムを検証・展開し、冪等なスタンプで管理します。
    /// </summary>
    /// <param name="options">バンドル配置、バージョン、アーカイブ元、pip 依存設定。</param>
    /// <param name="progress">進捗通知を受け取る任意のレポーター。</param>
    /// <param name="cancellationToken">処理を中断するキャンセルトークン。</param>
    /// <returns>配置された Python ディレクトリ、実行ファイルパス、キャッシュヒット有無。</returns>
    public static Task<VivariumPythonBundleResult> EnsureBundleAsync(
        VivariumPythonBundleOptions options,
        IProgress<VivariumProgress>? progress = null,
        CancellationToken cancellationToken = default) =>
        PythonBundleProvisioner.EnsureBundleAsync(options, progress, cancellationToken);

    /// <summary>指定パスが応答可能な CPython 3.11 以上の実行ファイルかどうかをキャッシュ付きで確認します。</summary>
    private static bool IsUsablePython(string path)
    {
        FileInfo info;
        try
        {
            info = new FileInfo(path);
            if (!info.Exists)
            {
                return false;
            }
        }
        catch
        {
            return false;
        }

        string fullPath = info.FullName;
        long ticks = info.LastWriteTimeUtc.Ticks;
        long length = info.Length;
        // 同一バイナリに対する毎回のサブプロセス起動コスト（10〜250 ms）を回避する。
        if (ProbeCache.TryGetValue(fullPath, out CachedProbe cached)
            && cached.LastWriteTicks == ticks
            && cached.Length == length)
        {
            return cached.IsUsable;
        }

        bool usable = ProbePythonExecutable(fullPath);
        ProbeCache[fullPath] = new CachedProbe(ticks, length, usable);
        return usable;
    }

    /// <summary>実際にインタープリターを起動し、CPython 3.11 以上であることを検証します。</summary>
    private static bool ProbePythonExecutable(string fullPath)
    {
        try
        {
            var psi = new ProcessStartInfo(fullPath)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
            };
            psi.ArgumentList.Add("-c");
            // StrEnum・typing.Self など生成 SDK が依存する Python 3.11 以上であることを確認する。
            psi.ArgumentList.Add("import sys; raise SystemExit(0 if sys.version_info >= (3, 11) else 1)");
            using Process? proc = Process.Start(psi);
            if (proc is null)
            {
                return false;
            }
            if (!proc.WaitForExit(5000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return false;
            }
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>実行ファイルの更新時刻・サイズに紐づけたプローブ結果キャッシュ要素。</summary>
    /// <param name="LastWriteTicks">UTC 最終更新時刻ティック値。</param>
    /// <param name="Length">ファイルバイト長。</param>
    /// <param name="IsUsable">CPython 3.11 以上として利用可能かどうか。</param>
    private readonly record struct CachedProbe(long LastWriteTicks, long Length, bool IsUsable);
}
