using System.Diagnostics;
using System.Text.Json;

namespace VivariumSharp.Transport;

/// <summary>
/// 外部 VS Code / Jupyter から実行中ホストを発見するためのセッションディスカバリ JSON を管理します。
/// </summary>
internal static class SessionDiscovery
{
    /// <summary>稼働中ホストのセッションディスカバリ JSON をアトミックに書き出します。</summary>
    public static string WriteSessionFile(
        string appFolder,
        string packageName,
        string instanceId,
        string endpoint,
        string token,
        string? windowTitle,
        string? baseDirOverride)
    {
        string dir = ResolveSessionDir(appFolder, baseDirOverride);
        EnsurePrivateDirectory(dir);
        string path = Path.Combine(dir, $"{SanitizeSegment(instanceId)}.json");

        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteString("instanceId", instanceId);
            writer.WriteString("packageName", packageName);
            writer.WriteNumber("pid", Environment.ProcessId);
            long? startTime = TryGetProcessStartTime();
            if (startTime.HasValue)
            {
                writer.WriteNumber("processStartTime", startTime.Value);
            }
            writer.WriteString("endpoint", endpoint);
            writer.WriteString("token", token);
            if (!string.IsNullOrEmpty(windowTitle))
            {
                writer.WriteString("windowTitle", windowTitle);
            }
            writer.WriteString("startedAt", DateTimeOffset.UtcNow.ToString("O"));
            writer.WriteEndObject();
        }

        // 一時ファイルへ書き切ってからリネームし、同時接続中の Python が破損 JSON を読まないようにします。
        string tempPath = path + $".tmp-{Environment.ProcessId}-{Guid.NewGuid():N}";
        File.WriteAllBytes(tempPath, ms.ToArray());
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(tempPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        File.Move(tempPath, path, overwrite: true);
        return path;
    }

    /// <summary>書き出したセッションディスカバリ JSON を削除します。</summary>
    public static void DeleteSessionFile(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return;
        }
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
    }

    /// <summary>OS 規約および Python 側 <c>_session_dir</c> と一致する保存先を算出します。</summary>
    private static string ResolveSessionDir(string appFolder, string? baseDirOverride)
    {
        string safeFolder = SanitizeSegment(appFolder);
        if (!string.IsNullOrWhiteSpace(baseDirOverride))
        {
            return Path.Combine(baseDirOverride, "sessions", safeFolder);
        }
        if (OperatingSystem.IsWindows())
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(local))
            {
                local = Path.GetTempPath();
            }
            return Path.Combine(local, "Vivarium", "sessions", safeFolder);
        }
        string? xdg = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        if (!string.IsNullOrEmpty(xdg))
        {
            return Path.Combine(xdg, "vivarium", "sessions", safeFolder);
        }
        return Path.Combine(Path.GetTempPath(), $"vivarium-{Environment.UserName}", "sessions", safeFolder);
    }

    /// <summary>PID 再利用と区別するため現在プロセスの起動時刻トークンを取得します。</summary>
    private static long? TryGetProcessStartTime()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var proc = Process.GetCurrentProcess();
                return proc.StartTime.ToFileTimeUtc();
            }
            if (OperatingSystem.IsLinux())
            {
                string stat = File.ReadAllText("/proc/self/stat");
                int rparen = stat.LastIndexOf(')');
                if (rparen >= 0)
                {
                    string[] fields = stat[(rparen + 2)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (fields.Length > 19 && long.TryParse(fields[19], out long ticks))
                    {
                        return ticks;
                    }
                }
            }
        }
        catch
        {
            // 起動時刻取得が制限される環境では省略します。
        }
        return null;
    }

    /// <summary>POSIX 上で所有者のみアクセス可能な <c>0700</c> ディレクトリを作成します。</summary>
    private static void EnsurePrivateDirectory(string dir)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(dir);
        }
        else
        {
            Directory.CreateDirectory(
                dir,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(
                dir,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    /// <summary>ファイル名に安全な ASCII 文字のみへ正規化します。</summary>
    private static string SanitizeSegment(string raw)
    {
        Span<char> buf = raw.Length <= 128 ? stackalloc char[raw.Length] : new char[raw.Length];
        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            buf[i] = (c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_' or '.')
                ? c
                : '_';
        }
        return new string(buf);
    }
}
