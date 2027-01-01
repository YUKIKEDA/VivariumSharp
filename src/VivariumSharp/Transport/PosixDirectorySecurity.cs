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
        return EnsureValidatedChildren(current, subSegments);
    }

    /// <summary>
    /// 呼び出し元指定ルート自体の権限を変更せず、配下に作成する Vivarium 管理サブディレクトリのみを <c>0700</c> で検証・作成します。
    /// </summary>
    /// <param name="existingOrCallerRoot">呼び出し元または OS が所有する既存・ベースルートディレクトリ。</param>
    /// <param name="subSegments">ルート配下に作成する相対サブディレクトリ名。</param>
    /// <returns>作成・検証済みの最終ディレクトリパス。</returns>
    public static string EnsurePrivateSubtree(string existingOrCallerRoot, params ReadOnlySpan<string> subSegments)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(existingOrCallerRoot);
        string root = Path.GetFullPath(existingOrCallerRoot);
        // 呼び出し元指定ルート（/dev/shm や既存 0755 ディレクトリ等）には SetUnixFileMode を呼ばない。
        Directory.CreateDirectory(root);
        return EnsureValidatedChildren(root, subSegments);
    }

    /// <summary>単一パスセグメントにパストラバーサル要素が含まれないことを検証します。</summary>
    /// <param name="segment">検証対象の相対ディレクトリ名。</param>
    public static void ValidateSafeSingleSegment(string segment)
    {
        if (string.IsNullOrWhiteSpace(segment)
            || segment is "." or ".."
            || Path.IsPathRooted(segment)
            || segment.IndexOfAny(['/', '\\', '\0']) >= 0)
        {
            throw new VivariumException($"安全でないパスセグメント '{segment}' は使用できません。");
        }
    }

    /// <summary>検証済みルート配下の子セグメント群を包含検証付きで順次作成します。</summary>
    private static string EnsureValidatedChildren(string rootFullPath, ReadOnlySpan<string> subSegments)
    {
        string current = rootFullPath;
        string rootWithSep = rootFullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        StringComparison cmp = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        // 親ディレクトリが差し替えられてもルート外へ作成しないよう各階層を包含検証する。
        foreach (string segment in subSegments)
        {
            ValidateSafeSingleSegment(segment);
            string next = Path.GetFullPath(Path.Combine(current, segment));
            if (!next.StartsWith(rootWithSep, cmp))
            {
                throw new VivariumException($"パス '{next}' が基底ディレクトリ '{rootFullPath}' の外を指しています。");
            }
            EnsurePrivateDirectory(next);
            current = next;
        }
        return current;
    }

    /// <summary>対象パスがシンボリックリンクまたはリパースポイントの場合に例外を送出します。</summary>
    private static void RejectSymlink(string path)
    {
        // 壊れたシンボリックリンクや通常ファイルを指す symlink も CreateDirectory 前に拒否するため Exists に依存せず LinkTarget を検査する。
        var dirInfo = new DirectoryInfo(path);
        var fileInfo = new FileInfo(path);
        if (dirInfo.LinkTarget is not null
            || fileInfo.LinkTarget is not null
            || (dirInfo.Exists && (dirInfo.Attributes & FileAttributes.ReparsePoint) != 0)
            || (fileInfo.Exists && (fileInfo.Attributes & FileAttributes.ReparsePoint) != 0))
        {
            throw new VivariumException($"ディレクトリ '{path}' にシンボリックリンクは使用できません。");
        }
    }
}
