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
        string dir = EnsureSessionDir(appFolder, baseDirOverride);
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

        // トークンが平文で瞬間的にでも他ユーザー可読にならないよう作成時点から 0600 を指定し、リネームで公開する。
        string tempPath = path + $".tmp-{Environment.ProcessId}-{Guid.NewGuid():N}";
        byte[] jsonBytes = ms.ToArray();
        var fsOptions = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
        };
        if (!OperatingSystem.IsWindows())
        {
            fsOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }
        using (var fs = new FileStream(tempPath, fsOptions))
        {
            fs.Write(jsonBytes);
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

    /// <summary>OS 規約および Python 側 <c>_session_dir</c> と一致する保存先を検証・作成して返します。</summary>
    private static string EnsureSessionDir(string appFolder, string? baseDirOverride)
    {
        string safeFolder = SanitizeSegment(appFolder);
        if (!string.IsNullOrWhiteSpace(baseDirOverride))
        {
            return PosixDirectorySecurity.EnsurePrivateHierarchy(baseDirOverride, "sessions", safeFolder);
        }
        if (OperatingSystem.IsWindows())
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(local))
            {
                local = Path.GetTempPath();
            }
            string dir = Path.Combine(local, "Vivarium", "sessions", safeFolder);
            Directory.CreateDirectory(dir);
            return dir;
        }
        string? xdg = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        if (!string.IsNullOrEmpty(xdg))
        {
            return PosixDirectorySecurity.EnsurePrivateHierarchy(Path.Combine(xdg, "vivarium"), "sessions", safeFolder);
        }
        return PosixDirectorySecurity.EnsurePrivateHierarchy(
            Path.Combine(Path.GetTempPath(), $"vivarium-{Environment.UserName}"),
            "sessions",
            safeFolder);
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
            if (OperatingSystem.IsMacOS())
            {
                using var proc = Process.GetCurrentProcess();
                return new DateTimeOffset(proc.StartTime.ToUniversalTime()).ToUnixTimeSeconds();
            }
        }
        catch
        {
            // 起動時刻取得が制限される環境では省略します。
        }
        return null;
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
