using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace VivariumSharp.Python;

/// <summary>
/// ポータブル CPython ランタイムを検証・展開・スタンプ管理するプロビジョナーです。
/// </summary>
internal static class PythonBundleProvisioner
{
    /// <summary>展開済みバンドルに書き込む冪等スタンプファイル名。</summary>
    public const string StampFileName = ".vivarium-stamp.json";
    /// <summary>許可するアーカイブダウンロード最大サイズ（512 MiB）。</summary>
    public const long MaxDownloadBytes = 512L * 1024 * 1024;
    /// <summary>展開後の累積ファイルサイズ上限（zip-bomb / 非信頼ローカルアーカイブ対策: 2 GiB）。</summary>
    private const long MaxExtractedTotalBytes = 2L * 1024 * 1024 * 1024;
    /// <summary>VivariumSharp が配置する <c>sitecustomize.py</c> の識別マーカー。</summary>
    private const string SiteCustomizeMarker = "# VivariumSharp PYTHONPATH bridge";
    /// <summary>Windows embeddable の <c>PYTHONPATH</c> 橋渡しスクリプト本体。</summary>
    private const string SiteCustomizeScript = """
        # VivariumSharp PYTHONPATH bridge
        # Windows embeddable CPython は python*._pth が存在すると sys.flags.isolated=1 を強制し PYTHONPATH を無視します。
        # PYTHONHOME とユーザー site-packages の隔離を保ちつつ PYTHONPATH だけを sys.path へ橋渡しします。
        import os
        import sys

        _raw = os.environ.get("PYTHONPATH", "")
        if _raw:
            for _entry in reversed(_raw.split(os.pathsep)):
                if _entry:
                    _abs = os.path.abspath(_entry)
                    if _abs not in sys.path:
                        sys.path.insert(0, _abs)
        """;

    /// <summary>アーカイブダウンロードに再利用する共有 HTTP クライアント。</summary>
    private static readonly HttpClient SharedHttp = CreateSharedHttpClient();

    /// <summary>タイムアウトと明示的な User-Agent を設定した共有 HTTP クライアントを作成します。</summary>
    private static HttpClient CreateSharedHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        // GitHub Releases / CDN による匿名 User-Agent 拒否（HTTP 403）を回避します。
        client.DefaultRequestHeaders.UserAgent.ParseAdd("VivariumSharp/0.1.0");
        return client;
    }

    /// <summary>ポータブル CPython バンドルをロック・検証・展開・スタンプ管理します。</summary>
    public static async Task<VivariumPythonBundleResult> EnsureBundleAsync(
        VivariumPythonBundleOptions options,
        IProgress<VivariumProgress>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.OutputDirectory);

        string relSubdir = ValidateRelativeSubdir(options.OutputSubdirectory);
        string rid = PythonBundleManifest.NormalizeRid(options.RuntimeIdentifier);
        bool isWin = PythonBundleManifest.IsWindowsRid(rid);
        bool hasPackages = (options.Packages is { Count: > 0 }) || !string.IsNullOrWhiteSpace(options.RequirementsPath);
        PythonDistributionKind dist = PythonBundleManifest.ResolveDistribution(options.Distribution, rid, hasPackages);
        string version = PythonBundleManifest.ResolveVersion(options.Version);

        string finalDir = Path.GetFullPath(Path.Combine(options.OutputDirectory, relSubdir));
        string finalParent = Path.GetDirectoryName(finalDir) ?? Path.GetFullPath(options.OutputDirectory);
        string leafName = Path.GetFileName(finalDir);
        Directory.CreateDirectory(finalParent);

        string lockPath = Path.Combine(finalParent, $".{leafName}.vivarium-bundle.lock");
        using FileStream targetLock = await AcquireExclusiveLockAsync(lockPath, cancellationToken).ConfigureAwait(false);

        string? reqSha = !string.IsNullOrWhiteSpace(options.RequirementsPath)
            ? await ComputeSha256FileAsync(options.RequirementsPath, cancellationToken).ConfigureAwait(false)
            : null;

        progress?.Report(new VivariumProgress(0.05, "アーカイブを確認しています..."));
        (string archivePath, PythonArchiveFormat format, string? expectedSha) =
            await ResolveArchiveAsync(options, version, dist, rid, progress, cancellationToken).ConfigureAwait(false);

        string actualSha = await ComputeSha256FileAsync(archivePath, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(expectedSha) && !actualSha.Equals(expectedSha, StringComparison.OrdinalIgnoreCase))
        {
            throw new VivariumException(
                $"アーカイブ '{archivePath}' の SHA-256 が一致しません（期待: {expectedSha.ToLowerInvariant()} / 実際: {actualSha}）。");
        }

        string distName = PythonBundleManifest.DistributionName(dist);
        string[] packages = options.Packages is { Count: > 0 } ? [.. options.Packages] : [];
        var stamp = new BundleStamp(version, distName, rid, actualSha, packages, reqSha);

        string stampPath = Path.Combine(finalDir, StampFileName);
        if (Directory.Exists(finalDir) && File.Exists(stampPath))
        {
            try
            {
                string existingText = await File.ReadAllTextAsync(stampPath, cancellationToken).ConfigureAwait(false);
                if (TryParseStamp(existingText, out BundleStamp? existing) && existing.Matches(stamp))
                {
                    string? existingExe = FindPythonExecutable(finalDir, isWin);
                    if (existingExe is not null)
                    {
                        progress?.Report(new VivariumProgress(1.0, "既存バンドルを再利用しました。"));
                        return new VivariumPythonBundleResult(finalDir, existingExe, CacheHit: true);
                    }
                }
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                // 破損スタンプは無視して再展開します。
            }
        }

        string token = $"{Environment.ProcessId}-{Guid.NewGuid():N}";
        string stagingDir = Path.Combine(finalParent, $".{leafName}-staging-{token}");
        string backupDir = Path.Combine(finalParent, $".{leafName}-backup-{token}");
        TryDeleteDirectory(stagingDir);

        try
        {
            progress?.Report(new VivariumProgress(0.35, "CPython アーカイブを展開しています..."));
            ExtractArchiveSafe(archivePath, format, stagingDir);

            // 単一トップディレクトリ（python-build-standalone の python/ 等）がある場合は中身を引き上げます。
            FlattenSingleRootDirectoryIfApplicable(stagingDir);
            string? exeInStaging = FindPythonExecutable(stagingDir, isWin);
            if (exeInStaging is null)
            {
                throw new VivariumException($"展開後ディレクトリ '{stagingDir}' に Python 実行ファイルが見つかりません。");
            }

            if (isWin)
            {
                string pthDir = Path.GetDirectoryName(exeInStaging) ?? stagingDir;
                PatchPthDirectory(pthDir);
            }

            if (hasPackages)
            {
                progress?.Report(new VivariumProgress(0.75, "pip パッケージをインストールしています..."));
                await InstallPackagesAsync(exeInStaging, options, cancellationToken).ConfigureAwait(false);
            }

            await File.WriteAllTextAsync(
                Path.Combine(stagingDir, StampFileName),
                SerializeStamp(stamp),
                cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            TryDeleteDirectory(stagingDir);
            throw;
        }

        bool hadExisting = Directory.Exists(finalDir);
        if (hadExisting)
        {
            TryDeleteDirectory(backupDir);
            try
            {
                Directory.Move(finalDir, backupDir);
            }
            catch
            {
                TryDeleteDirectory(stagingDir);
                throw;
            }
        }
        try
        {
            Directory.Move(stagingDir, finalDir);
        }
        catch
        {
            TryDeleteDirectory(stagingDir);
            if (hadExisting && Directory.Exists(backupDir))
            {
                Directory.Move(backupDir, finalDir);
            }
            throw;
        }
        if (hadExisting)
        {
            TryDeleteDirectory(backupDir);
        }

        string finalExe = FindPythonExecutable(finalDir, isWin)
            ?? throw new VivariumException($"バンドル配置後のディレクトリ '{finalDir}' に Python 実行ファイルが見つかりません。");
        progress?.Report(new VivariumProgress(1.0, "CPython バンドルの準備が完了しました。"));
        return new VivariumPythonBundleResult(finalDir, finalExe, CacheHit: false);
    }

    /// <summary><c>python*._pth</c> 内の <c>import site</c> を有効化します。</summary>
    internal static string PatchPthContent(string content)
    {
        string newline = content.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        string normalized = content.Replace("\r\n", "\n", StringComparison.Ordinal);
        List<string> lines = [.. normalized.Split('\n')];
        if (normalized.EndsWith('\n') && lines.Count > 0 && lines[^1].Length == 0)
        {
            lines.RemoveAt(lines.Count - 1);
        }

        bool found = false;
        for (int i = 0; i < lines.Count; i++)
        {
            string trimmed = lines[i].Trim();
            if (trimmed == "import site")
            {
                found = true;
            }
            else if (trimmed.StartsWith('#') && trimmed[1..].Trim() == "import site")
            {
                lines[i] = "import site";
                found = true;
            }
        }

        if (!found)
        {
            lines.Add("import site");
        }
        return string.Join(newline, lines) + newline;
    }

    /// <summary>ディレクトリ内の <c>python*._pth</c> をパッチし、必要に応じて <c>sitecustomize.py</c> を配置します。</summary>
    internal static int PatchPthDirectory(string pythonDir)
    {
        int patched = 0;
        foreach (string file in Directory.EnumerateFiles(pythonDir))
        {
            string name = Path.GetFileName(file).ToLowerInvariant();
            if (name.StartsWith("python", StringComparison.Ordinal) && name.EndsWith("._pth", StringComparison.Ordinal))
            {
                string orig = File.ReadAllText(file);
                string updated = PatchPthContent(orig);
                if (!string.Equals(orig, updated, StringComparison.Ordinal))
                {
                    File.WriteAllText(file, updated);
                }
                patched++;
            }
        }

        if (patched > 0)
        {
            string siteCustomize = Path.Combine(pythonDir, "sitecustomize.py");
            bool needsWrite = !File.Exists(siteCustomize)
                || !File.ReadAllText(siteCustomize).Contains(SiteCustomizeMarker, StringComparison.Ordinal);
            if (needsWrite)
            {
                File.WriteAllText(siteCustomize, SiteCustomizeScript + Environment.NewLine);
            }
        }
        return patched;
    }

    /// <summary>ローカル指定・キャッシュ・HTTPS ダウンロードから検証対象アーカイブパスを確定します。</summary>
    private static async Task<(string ArchivePath, PythonArchiveFormat Format, string? ExpectedSha)> ResolveArchiveAsync(
        VivariumPythonBundleOptions options,
        string version,
        PythonDistributionKind dist,
        string rid,
        IProgress<VivariumProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(options.ArchivePath))
        {
            string local = Path.GetFullPath(options.ArchivePath);
            if (!File.Exists(local))
            {
                throw new VivariumException($"指定された ArchivePath '{local}' が存在しません。");
            }
            return (local, PythonBundleManifest.InferFormat(local), options.ArchiveSha256?.Trim());
        }

        string url;
        string fileName;
        PythonArchiveFormat format;
        string expectedSha;

        if (!string.IsNullOrWhiteSpace(options.ArchiveUrl))
        {
            url = options.ArchiveUrl.Trim();
            if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                throw new VivariumException("カスタム ArchiveUrl には https:// を使用してください。");
            }
            string sha = options.ArchiveSha256?.Trim() ?? string.Empty;
            if (sha.Length != 64 || !sha.All(Uri.IsHexDigit))
            {
                throw new VivariumException("カスタム ArchiveUrl を使用する場合、64 文字の SHA-256 16進文字列を ArchiveSha256 に指定してください。");
            }
            string urlPath = url.Split('?', '#')[0];
            format = PythonBundleManifest.InferFormat(urlPath);
            string baseName = Path.GetFileName(urlPath.Replace("%2B", "+", StringComparison.OrdinalIgnoreCase));
            string prefix = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(url)))[..16];
            fileName = $"{prefix}-{SanitizeFileName(baseName)}";
            expectedSha = sha;
        }
        else
        {
            PythonManifestEntry entry = PythonBundleManifest.FindEntry(version, dist, rid);
            url = entry.Url;
            fileName = entry.FileName;
            format = entry.Format;
            expectedSha = string.IsNullOrWhiteSpace(options.ArchiveSha256) ? entry.Sha256 : options.ArchiveSha256.Trim();
        }

        string cacheDir = ResolveCacheDir(options.CacheDirectory);
        Directory.CreateDirectory(cacheDir);
        string cachedPath = Path.Combine(cacheDir, fileName);

        using FileStream cacheLock = await AcquireExclusiveLockAsync(
            Path.Combine(cacheDir, $".{fileName}.lock"),
            cancellationToken).ConfigureAwait(false);

        if (File.Exists(cachedPath))
        {
            string existingSha = await ComputeSha256FileAsync(cachedPath, cancellationToken).ConfigureAwait(false);
            if (existingSha.Equals(expectedSha, StringComparison.OrdinalIgnoreCase))
            {
                return (cachedPath, format, expectedSha);
            }
        }

        if (options.Offline)
        {
            throw new VivariumException($"オフラインモードでキャッシュアーカイブが見つかりません: '{cachedPath}'。");
        }

        string partPath = cachedPath + $".part-{Environment.ProcessId}-{Guid.NewGuid():N}";
        try
        {
            using HttpResponseMessage response = await SharedHttp.GetAsync(
                url,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            long? contentLength = response.Content.Headers.ContentLength;
            if (contentLength > MaxDownloadBytes)
            {
                throw new VivariumException($"アーカイブサイズが上限（{MaxDownloadBytes} バイト）を超えています。");
            }

            await using (Stream remote = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            await using (var local = new FileStream(partPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                byte[] buffer = new byte[81920];
                long total = 0;
                int read;
                while ((read = await remote.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    total += read;
                    if (total > MaxDownloadBytes)
                    {
                        throw new VivariumException($"アーカイブサイズが上限（{MaxDownloadBytes} バイト）を超えました。");
                    }
                    await local.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    if (contentLength is > 0)
                    {
                        double pct = 0.05 + (0.28 * total / contentLength.Value);
                        progress?.Report(new VivariumProgress(pct, "CPython アーカイブをダウンロードしています..."));
                    }
                }
            }

            string downloadedSha = await ComputeSha256FileAsync(partPath, cancellationToken).ConfigureAwait(false);
            if (!downloadedSha.Equals(expectedSha, StringComparison.OrdinalIgnoreCase))
            {
                throw new VivariumException(
                    $"ダウンロードしたアーカイブの SHA-256 が一致しません（期待: {expectedSha.ToLowerInvariant()} / 実際: {downloadedSha}）。");
            }

            File.Move(partPath, cachedPath, overwrite: true);
        }
        finally
        {
            TryDeleteFile(partPath);
        }

        return (cachedPath, format, expectedSha);
    }

    /// <summary>パストラバーサルとシンボリックリンク脱出を拒否しながらアーカイブを展開します。</summary>
    private static void ExtractArchiveSafe(string archivePath, PythonArchiveFormat format, string destinationDir)
    {
        Directory.CreateDirectory(destinationDir);
        string destRoot = Path.GetFullPath(destinationDir);
        if (!destRoot.EndsWith(Path.DirectorySeparatorChar))
        {
            destRoot += Path.DirectorySeparatorChar;
        }

        long extractedBytes = 0;
        if (format == PythonArchiveFormat.Zip)
        {
            using ZipArchive zip = ZipFile.OpenRead(archivePath);
            foreach (ZipArchiveEntry entry in zip.Entries)
            {
                string target = ResolveSafeExtractPath(destRoot, entry.FullName);
                if (string.IsNullOrEmpty(entry.Name))
                {
                    Directory.CreateDirectory(target);
                    continue;
                }
                EnsureNoSymlinkAncestors(destRoot, target);
                string? parent = Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(parent))
                {
                    Directory.CreateDirectory(parent);
                }
                using Stream srcStream = entry.Open();
                using FileStream outStream = File.Create(target);
                extractedBytes = CopyBounded(srcStream, outStream, extractedBytes, entry.FullName);
            }
            return;
        }

        using FileStream fs = File.OpenRead(archivePath);
        using var gz = new GZipStream(fs, CompressionMode.Decompress);
        using var tar = new TarReader(gz);
        TarEntry? tarEntry;
        while ((tarEntry = tar.GetNextEntry()) is not null)
        {
            string entryName = tarEntry.Name;
            // python-build-standalone などの "python/..." 単一ルートを strip する場合としない場合の両方に備えそのまま検証展開します。
            string target = ResolveSafeExtractPath(destRoot, entryName);
            switch (tarEntry.EntryType)
            {
                case TarEntryType.Directory:
                    Directory.CreateDirectory(target);
                    break;
                case TarEntryType.RegularFile:
                    EnsureNoSymlinkAncestors(destRoot, target);
                    string? parent = Path.GetDirectoryName(target);
                    if (!string.IsNullOrEmpty(parent))
                    {
                        Directory.CreateDirectory(parent);
                    }
                    if (tarEntry.DataStream is { } tarData)
                    {
                        using FileStream outFile = File.Create(target);
                        extractedBytes = CopyBounded(tarData, outFile, extractedBytes, entryName);
                    }
                    else
                    {
                        using FileStream emptyFile = File.Create(target);
                    }
                    if (!OperatingSystem.IsWindows() && tarEntry.Mode != UnixFileMode.None)
                    {
                        try
                        {
                            File.SetUnixFileMode(target, tarEntry.Mode);
                        }
                        catch (IOException)
                        {
                        }
                    }
                    break;
                case TarEntryType.SymbolicLink:
                    ValidateSafeLink(destRoot, target, tarEntry.LinkName);
                    EnsureNoSymlinkAncestors(destRoot, target);
                    if (!OperatingSystem.IsWindows())
                    {
                        string? linkParent = Path.GetDirectoryName(target);
                        if (!string.IsNullOrEmpty(linkParent))
                        {
                            Directory.CreateDirectory(linkParent);
                        }
                        DeleteExistingFileSystemEntry(target);
                        File.CreateSymbolicLink(target, tarEntry.LinkName);
                    }
                    break;
                case TarEntryType.HardLink:
                    string linkSource = ResolveSafeExtractPath(destRoot, tarEntry.LinkName);
                    EnsureNoSymlinkAncestors(destRoot, target);
                    EnsureNoSymlinkAncestors(destRoot, linkSource);
                    var srcInfo = new FileInfo(linkSource);
                    if (!srcInfo.Exists || srcInfo.LinkTarget is not null)
                    {
                        throw new VivariumException($"tar ハードリンク参照先が不正または未展開です: '{tarEntry.LinkName}'");
                    }
                    string? hardParent = Path.GetDirectoryName(target);
                    if (!string.IsNullOrEmpty(hardParent))
                    {
                        Directory.CreateDirectory(hardParent);
                    }
                    DeleteExistingFileSystemEntry(target);
                    File.Copy(linkSource, target, overwrite: true);
                    if (!OperatingSystem.IsWindows())
                    {
                        try
                        {
                            File.SetUnixFileMode(target, File.GetUnixFileMode(linkSource));
                        }
                        catch (IOException)
                        {
                        }
                    }
                    break;
                default:
                    // 特殊デバイスファイルは無視または拒否して安全性を保ちます。
                    break;
            }
        }
    }

    /// <summary>累積展開サイズ上限（2 GiB）を強制しながらストリームをコピーします。</summary>
    private static long CopyBounded(Stream source, Stream destination, long currentTotal, string entryName)
    {
        byte[] buffer = new byte[81920];
        long total = currentTotal;
        int read;
        while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
        {
            total += read;
            if (total > MaxExtractedTotalBytes)
            {
                throw new VivariumException($"アーカイブ '{entryName}' の展開後サイズが上限（{MaxExtractedTotalBytes / (1024 * 1024)} MiB）を超過しました。");
            }
            destination.Write(buffer, 0, read);
        }
        return total;
    }

    /// <summary>展開先直下に単一の実ディレクトリのみが存在する場合、その中身をルートへ引き上げます。</summary>
    private static void FlattenSingleRootDirectoryIfApplicable(string stagingDir)
    {
        string[] entries = Directory.GetFileSystemEntries(stagingDir);
        if (entries.Length != 1)
        {
            return;
        }
        var singleDir = new DirectoryInfo(entries[0]);
        if (!singleDir.Exists || singleDir.LinkTarget is not null)
        {
            return;
        }
        // Python 標準レイアウトのトップディレクトリ自体は引き上げ対象から除外します。
        if (singleDir.Name.Equals("bin", StringComparison.OrdinalIgnoreCase)
            || singleDir.Name.Equals("Scripts", StringComparison.OrdinalIgnoreCase)
            || singleDir.Name.Equals("lib", StringComparison.OrdinalIgnoreCase)
            || singleDir.Name.Equals("DLLs", StringComparison.OrdinalIgnoreCase)
            || singleDir.Name.Equals("include", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        string unwrapDir = stagingDir + "-unwrap";
        TryDeleteDirectory(unwrapDir);
        Directory.Move(singleDir.FullName, unwrapDir);
        Directory.Delete(stagingDir, recursive: true);
        Directory.Move(unwrapDir, stagingDir);
    }

    /// <summary>既存ファイル・ディレクトリ・壊れたシンボリックリンクを安全に削除します。</summary>
    private static void DeleteExistingFileSystemEntry(string target)
    {
        // 壊れたシンボリックリンクは File.Exists / Directory.Exists が false になるため LinkTarget も判定します。
        var fileInfo = new FileInfo(target);
        var dirInfo = new DirectoryInfo(target);
        if (fileInfo.LinkTarget is not null || dirInfo.LinkTarget is not null)
        {
            if (OperatingSystem.IsWindows() && dirInfo.Exists)
            {
                Directory.Delete(target, recursive: false);
            }
            else
            {
                File.Delete(target);
            }
            return;
        }
        if (dirInfo.Exists)
        {
            Directory.Delete(target, recursive: true);
            return;
        }
        if (fileInfo.Exists)
        {
            File.Delete(target);
        }
    }

    /// <summary>エントリ名を展開先ディレクトリ内へ厳密に解決・検証します。</summary>
    private static string ResolveSafeExtractPath(string destRootWithSlash, string entryName)
    {
        if (string.IsNullOrEmpty(entryName) || entryName.Contains('\0'))
        {
            throw new VivariumException("アーカイブ内に不正なエントリ名が含まれています。");
        }
        string normalized = entryName.Replace('\\', '/');
        if (normalized.StartsWith('/') || Path.IsPathRooted(normalized))
        {
            throw new VivariumException($"アーカイブ内の絶対パスエントリ '{entryName}' は許可されていません。");
        }
        foreach (string part in normalized.Split('/'))
        {
            if (part == "..")
            {
                throw new VivariumException($"アーカイブ内のパストラバーサル '{entryName}' を検出しました。");
            }
        }

        string combined = Path.GetFullPath(Path.Combine(destRootWithSlash, normalized));
        StringComparison cmp = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (!combined.StartsWith(destRootWithSlash, cmp) && !string.Equals(combined + Path.DirectorySeparatorChar, destRootWithSlash, cmp))
        {
            throw new VivariumException($"アーカイブエントリ '{entryName}' が展開先ディレクトリ外を参照しています。");
        }
        return combined;
    }

    /// <summary>シンボリックリンク先が展開先ディレクトリ外を指さないことを検証します。</summary>
    private static void ValidateSafeLink(string destRootWithSlash, string linkPath, string linkTarget)
    {
        if (string.IsNullOrEmpty(linkTarget) || Path.IsPathRooted(linkTarget))
        {
            throw new VivariumException($"シンボリックリンク '{linkPath}' が絶対パス '{linkTarget}' を参照しています。");
        }
        string parent = Path.GetDirectoryName(linkPath) ?? destRootWithSlash;
        string resolved = Path.GetFullPath(Path.Combine(parent, linkTarget));
        StringComparison cmp = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (!resolved.StartsWith(destRootWithSlash, cmp))
        {
            throw new VivariumException($"シンボリックリンク '{linkPath}' が展開先ディレクトリ外 '{linkTarget}' を参照しています。");
        }
    }

    /// <summary>展開ディレクトリ内から Python 実行ファイルパスを探索します。</summary>
    internal static string? FindPythonExecutable(string rootDir, bool isWindows)
    {
        string[] candidates = isWindows
            ? [
                Path.Combine(rootDir, "python.exe"),
                Path.Combine(rootDir, "python", "python.exe"),
                Path.Combine(rootDir, "Scripts", "python.exe"),
                Path.Combine(rootDir, "python", "Scripts", "python.exe"),
            ]
            : [
                Path.Combine(rootDir, "bin", "python3"),
                Path.Combine(rootDir, "bin", "python"),
                Path.Combine(rootDir, "python", "bin", "python3"),
                Path.Combine(rootDir, "python", "bin", "python"),
            ];
        return candidates.FirstOrDefault(File.Exists);
    }

    /// <summary>バンドル内 Python の <c>pip install</c> を実行して依存を導入します。</summary>
    private static async Task InstallPackagesAsync(
        string pythonExe,
        VivariumPythonBundleOptions options,
        CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo(pythonExe)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-m");
        psi.ArgumentList.Add("pip");
        psi.ArgumentList.Add("install");
        psi.ArgumentList.Add("--no-input");

        if (options.Offline)
        {
            psi.ArgumentList.Add("--no-index");
        }
        if (!string.IsNullOrWhiteSpace(options.WheelhouseDirectory))
        {
            psi.ArgumentList.Add("--find-links");
            psi.ArgumentList.Add(Path.GetFullPath(options.WheelhouseDirectory));
        }
        if (!string.IsNullOrWhiteSpace(options.RequirementsPath))
        {
            psi.ArgumentList.Add("-r");
            psi.ArgumentList.Add(Path.GetFullPath(options.RequirementsPath));
        }
        if (options.Packages is { Count: > 0 } pkgs)
        {
            foreach (string pkg in pkgs)
            {
                psi.ArgumentList.Add(pkg);
            }
        }

        using Process proc = Process.Start(psi)
            ?? throw new VivariumException("pip プロセスの起動に失敗しました。");
        Task<string> stdoutTask = proc.StandardOutput.ReadToEndAsync(cancellationToken);
        Task<string> stderrTask = proc.StandardError.ReadToEndAsync(cancellationToken);
        try
        {
            await proc.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            throw;
        }
        string stderr = await stderrTask.ConfigureAwait(false);
        _ = await stdoutTask.ConfigureAwait(false);
        if (proc.ExitCode != 0)
        {
            throw new VivariumException($"pip install が終了コード {proc.ExitCode} で失敗しました: {stderr}");
        }
    }

    /// <summary><c>OutputSubdirectory</c> が安全な相対パスであることを検証します。</summary>
    private static string ValidateRelativeSubdir(string subdir)
    {
        if (string.IsNullOrWhiteSpace(subdir) || subdir.Contains('\0'))
        {
            throw new VivariumException("OutputSubdirectory は空でない相対パスである必要があります。");
        }
        string normalized = subdir.Replace('\\', '/');
        if (normalized.StartsWith('/') || Path.IsPathRooted(subdir))
        {
            throw new VivariumException($"OutputSubdirectory '{subdir}' は相対パスである必要があります。");
        }
        string[] parts = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || parts.Any(p => p is "." or ".."))
        {
            throw new VivariumException($"OutputSubdirectory '{subdir}' に不正なパス要素が含まれています。");
        }
        return Path.Combine(parts);
    }

    /// <summary>アーカイブキャッシュディレクトリを OS ごとの規約から算出します。</summary>
    private static string ResolveCacheDir(string? overrideDir)
    {
        if (!string.IsNullOrWhiteSpace(overrideDir))
        {
            return Path.GetFullPath(overrideDir);
        }
        if (OperatingSystem.IsWindows())
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return Path.Combine(string.IsNullOrEmpty(local) ? Path.GetTempPath() : local, "VivariumSharp", "python-cache");
        }
        string? xdg = Environment.GetEnvironmentVariable("XDG_CACHE_HOME");
        if (!string.IsNullOrEmpty(xdg))
        {
            return Path.Combine(xdg, "vivarium-sharp", "python-cache");
        }
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(string.IsNullOrEmpty(home) ? Path.GetTempPath() : home, ".cache", "vivarium-sharp", "python-cache");
    }

    /// <summary>キャッシュファイル名に安全な ASCII 文字のみへ正規化します。</summary>
    private static string SanitizeFileName(string raw)
    {
        Span<char> buf = stackalloc char[Math.Min(raw.Length, 96)];
        int start = Math.Max(0, raw.Length - buf.Length);
        for (int i = 0; i < buf.Length; i++)
        {
            char c = raw[start + i];
            buf[i] = (c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '.' or '_' or '+' or '-')
                ? c
                : '_';
        }
        string result = new string(buf).TrimStart('.');
        return string.IsNullOrEmpty(result) ? "python-archive" : result;
    }

    /// <summary>展開先ルート配下から対象パスまでの中間親ディレクトリにシンボリックリンクが無いことを検証します。</summary>
    private static void EnsureNoSymlinkAncestors(string destRootWithSlash, string targetPath)
    {
        string rootTrimmed = Path.GetFullPath(destRootWithSlash)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        StringComparison cmp = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        string? cur = Path.GetDirectoryName(Path.GetFullPath(targetPath));
        while (!string.IsNullOrEmpty(cur))
        {
            string normalized = cur.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(normalized, rootTrimmed, cmp))
            {
                return;
            }
            if (!normalized.StartsWith(rootTrimmed + Path.DirectorySeparatorChar, cmp))
            {
                throw new VivariumException($"アーカイブ展開経路が展開先ルート外を指しています: '{targetPath}'");
            }
            var dirInfo = new DirectoryInfo(normalized);
            if (dirInfo.Exists && (dirInfo.LinkTarget is not null || (dirInfo.Attributes & FileAttributes.ReparsePoint) != 0))
            {
                throw new VivariumException($"アーカイブ展開経路にシンボリックリンクディレクトリが含まれています: '{normalized}'");
            }
            cur = Path.GetDirectoryName(normalized);
        }
    }

    /// <summary>クロスプロセス排他ロックファイルを上限タイムアウト付きで待機取得します。</summary>
    private static async Task<FileStream> AcquireExclusiveLockAsync(string lockPath, CancellationToken cancellationToken)
    {
        long startTicks = System.Diagnostics.Stopwatch.GetTimestamp();
        const double maxWaitSeconds = 120.0;
        while (true)
        {
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException ex) when (IsTransientLockContention(ex, lockPath))
            {
                double elapsedSeconds = (System.Diagnostics.Stopwatch.GetTimestamp() - startTicks)
                    / (double)System.Diagnostics.Stopwatch.Frequency;
                if (elapsedSeconds >= maxWaitSeconds)
                {
                    throw new VivariumException($"バンドル排他ロック '{lockPath}' の取得がタイムアウトしました。", ex);
                }
                await Task.Delay(50, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>ロック取得失敗が一時的な共有違反・ロック競合かどうかを判定します。</summary>
    private static bool IsTransientLockContention(IOException ex, string lockPath)
    {
        if (ex is DirectoryNotFoundException or PathTooLongException or FileNotFoundException)
        {
            return false;
        }
        uint hr = unchecked((uint)ex.HResult);
        if (OperatingSystem.IsWindows())
        {
            // ERROR_SHARING_VIOLATION (0x20) / ERROR_LOCK_VIOLATION (0x21) のみ再試行する。
            return hr is 0x80070020u or 0x80070021u;
        }
        // POSIX ではディスク満杯（ENOSPC=28）や読取専用 FS（EROFS=30）を即時失敗させ、既存ロック競合のみ再試行する。
        if (hr is 28u or 30u or 0x80070070u)
        {
            return false;
        }
        return File.Exists(lockPath);
    }

    /// <summary>ファイルの SHA-256 小文字 16 進ダイジェストを計算します。</summary>
    private static async Task<string> ComputeSha256FileAsync(string path, CancellationToken cancellationToken)
    {
        await using var fs = File.OpenRead(path);
        byte[] hash = await SHA256.HashDataAsync(fs, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexStringLower(hash);
    }

    /// <summary>スタンプ情報を整形 JSON 文字列へシリアライズします。</summary>
    private static string SerializeStamp(BundleStamp stamp)
    {
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteString("version", stamp.Version);
            writer.WriteString("distribution", stamp.Distribution);
            writer.WriteString("rid", stamp.Rid);
            writer.WriteString("archiveSha256", stamp.ArchiveSha256);
            writer.WriteStartArray("packages");
            foreach (string pkg in stamp.Packages)
            {
                writer.WriteStringValue(pkg);
            }
            writer.WriteEndArray();
            if (stamp.RequirementsSha256 is not null)
            {
                writer.WriteString("requirementsSha256", stamp.RequirementsSha256);
            }
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    /// <summary>スタンプ JSON 文字列を解析します。</summary>
    private static bool TryParseStamp(string json, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out BundleStamp? stamp)
    {
        stamp = null;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            string version = root.GetProperty("version").GetString() ?? "";
            string dist = root.GetProperty("distribution").GetString() ?? "";
            string rid = root.GetProperty("rid").GetString() ?? "";
            string sha = root.GetProperty("archiveSha256").GetString() ?? "";
            List<string> pkgs = [];
            if (root.TryGetProperty("packages", out JsonElement pEl) && pEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in pEl.EnumerateArray())
                {
                    pkgs.Add(item.GetString() ?? "");
                }
            }
            string? reqSha = root.TryGetProperty("requirementsSha256", out JsonElement rEl) && rEl.ValueKind == JsonValueKind.String
                ? rEl.GetString()
                : null;
            stamp = new BundleStamp(version, dist, rid, sha, [.. pkgs], reqSha);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>ディレクトリをベストエフォートで再帰削除します。</summary>
    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }

    /// <summary>ファイルをベストエフォートで削除します。</summary>
    private static void TryDeleteFile(string path)
    {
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

    /// <summary>バンドルの冪等性判定に用いるスタンプメタデータ。</summary>
    private sealed record BundleStamp(
        string Version,
        string Distribution,
        string Rid,
        string ArchiveSha256,
        string[] Packages,
        string? RequirementsSha256)
    {
        /// <summary>別スタンプとすべての構成要素が一致するか判定します。</summary>
        public bool Matches(BundleStamp other) =>
            string.Equals(Version, other.Version, StringComparison.Ordinal)
            && string.Equals(Distribution, other.Distribution, StringComparison.Ordinal)
            && string.Equals(Rid, other.Rid, StringComparison.Ordinal)
            && string.Equals(ArchiveSha256, other.ArchiveSha256, StringComparison.OrdinalIgnoreCase)
            && string.Equals(RequirementsSha256, other.RequirementsSha256, StringComparison.OrdinalIgnoreCase)
            && Packages.SequenceEqual(other.Packages, StringComparer.Ordinal);
    }
}
