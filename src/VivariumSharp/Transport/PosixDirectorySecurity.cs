namespace VivariumSharp.Transport;

/// <summary>
/// POSIX 上で共有ディレクトリ（<c>/tmp</c> 配下等）に対するシンボリックリンク誘導および他ユーザー所有ディレクトリ衝突を防止します。
/// </summary>
internal static class PosixDirectorySecurity
{
    /// <summary>所有者専用の権限ビットマスク（<c>0700</c>）。</summary>
    private const UnixFileMode OwnerOnlyMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    /// <summary>グループ・その他ユーザーの権限ビットマスク（<c>0077</c>）。</summary>
    private const UnixFileMode NonOwnerBits =
        UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
        | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

    /// <summary>
    /// 指定ディレクトリを所有者専用（<c>0700</c>）で作成し、シンボリックリンクでないことと所有者一致を検証します。
    /// </summary>
    /// <param name="dir">作成・検証するディレクトリパス。</param>
    public static void EnsurePrivateDirectory(string dir)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dir);
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(dir);
            return;
        }

        string fullPath = Path.GetFullPath(dir);
        RejectSymlink(fullPath);
        Directory.CreateDirectory(fullPath, OwnerOnlyMode);
        RejectSymlink(fullPath);
        // POSIX では chmod(2) が st_uid == geteuid() をカーネル検証するため、P/Invoke なしで他ユーザー所有を拒否できる。
        File.SetUnixFileMode(fullPath, OwnerOnlyMode);
        UnixFileMode actualMode = File.GetUnixFileMode(fullPath);
        if ((actualMode & NonOwnerBits) != 0)
        {
            throw new VivariumException($"ディレクトリ '{fullPath}' の権限が所有者専用（0700）ではありません。");
        }
    }

    /// <summary>
    /// プライベートルートディレクトリと各サブディレクトリを階層ごとに検証しながら作成します。
    /// </summary>
    /// <param name="privateRoot">所有者専用として検証するルートディレクトリ。</param>
    /// <param name="subSegments">ルート配下に作成する相対サブディレクトリ名。</param>
    /// <returns>作成・検証済みの最終ディレクトリパス。</returns>
    public static string EnsurePrivateHierarchy(string privateRoot, params ReadOnlySpan<string> subSegments)
    {
        string current = Path.GetFullPath(privateRoot);
        EnsurePrivateDirectory(current);
        // 親ディレクトリが差し替えられても配下を作成しないよう各階層を順に検証する。
        foreach (string segment in subSegments)
        {
            current = Path.Combine(current, segment);
            EnsurePrivateDirectory(current);
        }
        return current;
    }

    /// <summary>対象パスがシンボリックリンクまたはリパースポイントの場合に例外を送出します。</summary>
    private static void RejectSymlink(string path)
    {
        var info = new DirectoryInfo(path);
        if (info.Exists && (info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0))
        {
            throw new VivariumException($"ディレクトリ '{path}' にシンボリックリンクは使用できません。");
        }
    }
}
