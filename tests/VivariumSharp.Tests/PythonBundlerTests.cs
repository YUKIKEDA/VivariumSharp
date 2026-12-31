using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using VivariumSharp.Python;
using Xunit;

namespace VivariumSharp.Tests;

/// <summary>
/// CPython 解決ロジックおよび <see cref="VivariumPython.EnsureBundleAsync"/> の検証を行います。
/// </summary>
public sealed class PythonBundlerTests : IDisposable
{
    /// <summary>テスト用一時作業ディレクトリ。</summary>
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"viv_bundler_{Guid.NewGuid():N}");

    /// <summary>テスト用一時ディレクトリを作成します。</summary>
    public PythonBundlerTests() => Directory.CreateDirectory(_tempRoot);

    /// <summary>テスト用一時ディレクトリを削除します。</summary>
    public void Dispose()
    {
        try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true); } catch (IOException) { }
    }

    /// <summary>ローカル ZIP 展開・_pth パッチ・sitecustomize 生成・スタンプキャッシュヒットを検証します。</summary>
    [Fact]
    public async Task LocalZipArchive_ExtractsPatchesPthAndHitsCacheOnSecondRun()
    {
        string zipPath = Path.Combine(_tempRoot, "fake-python.zip");
        using (ZipArchive zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            // Windows embeddable 配布の典型構造（python.exe + #import site 付き _pth）を模擬します。
            WriteZipEntry(zip, "python.exe", "MZ");
            WriteZipEntry(zip, "python315._pth", "python315.zip\r\n.\r\n#import site\r\n");
        }
        string sha = Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(zipPath)));

        string outDir = Path.Combine(_tempRoot, "out-zip");
        var options = new VivariumPythonBundleOptions
        {
            OutputDirectory = outDir,
            RuntimeIdentifier = "win-x64",
            Distribution = "embed",
            ArchivePath = zipPath,
            ArchiveSha256 = sha,
        };

        VivariumPythonBundleResult first = await VivariumPython.EnsureBundleAsync(options);
        Assert.False(first.CacheHit);
        Assert.True(File.Exists(first.ExecutablePath));
        string pthText = await File.ReadAllTextAsync(Path.Combine(first.PythonDirectory, "python315._pth"));
        Assert.Contains("import site", pthText);
        Assert.DoesNotContain("#import site", pthText);
        Assert.True(File.Exists(Path.Combine(first.PythonDirectory, "sitecustomize.py")));
        Assert.True(File.Exists(Path.Combine(first.PythonDirectory, PythonBundleProvisioner.StampFileName)));

        VivariumPythonBundleResult second = await VivariumPython.EnsureBundleAsync(options);
        Assert.True(second.CacheHit);
    }

    /// <summary>ローカル tar.gz 展開と SHA-256 不一致拒否を検証します。</summary>
    [Fact]
    public async Task LocalTarGzArchive_ExtractsAndRejectsChecksumMismatch()
    {
        string tgzPath = Path.Combine(_tempRoot, "fake-python.tar.gz");
        using (var fs = File.Create(tgzPath))
        using (var gz = new GZipStream(fs, CompressionLevel.Fastest))
        using (var tar = new TarWriter(gz))
        {
            var entry = new PaxTarEntry(TarEntryType.RegularFile, "python/bin/python3")
            {
                DataStream = new MemoryStream(Encoding.UTF8.GetBytes("#!/bin/sh\n")),
            };
            tar.WriteEntry(entry);
        }

        string outDir = Path.Combine(_tempRoot, "out-tgz");
        VivariumPythonBundleResult ok = await VivariumPython.EnsureBundleAsync(new VivariumPythonBundleOptions
        {
            OutputDirectory = outDir,
            RuntimeIdentifier = "linux-x64",
            Distribution = "standalone",
            ArchivePath = tgzPath,
        });
        Assert.False(ok.CacheHit);
        Assert.True(File.Exists(ok.ExecutablePath));
        // 単一トップディレクトリ "python/" が引き上げられ、<PythonDirectory>/bin/python3 に配置される（二重 python/python/ を防ぐ）。
        Assert.Equal(Path.GetFullPath(Path.Combine(ok.PythonDirectory, "bin", "python3")), Path.GetFullPath(ok.ExecutablePath));

        await Assert.ThrowsAsync<VivariumException>(() => VivariumPython.EnsureBundleAsync(new VivariumPythonBundleOptions
        {
            OutputDirectory = Path.Combine(_tempRoot, "out-badsha"),
            RuntimeIdentifier = "linux-x64",
            Distribution = "standalone",
            ArchivePath = tgzPath,
            ArchiveSha256 = new string('0', 64),
        }));
    }

    /// <summary>tar.gz 内のシンボリックリンクが既存エントリや壊れたリンクを上書きできることを検証します（POSIX のみ）。</summary>
    [Fact]
    public async Task LocalTarGzArchive_OverwritesExistingDirAndDanglingSymlink_OnPosix()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }
        string tgzPath = Path.Combine(_tempRoot, "symlink-python.tar.gz");
        using (var fs = File.Create(tgzPath))
        using (var gz = new GZipStream(fs, CompressionLevel.Fastest))
        using (var tar = new TarWriter(gz))
        {
            var pyEntry = new PaxTarEntry(TarEntryType.RegularFile, "python/bin/python3.15")
            {
                DataStream = new MemoryStream(Encoding.UTF8.GetBytes("#!/bin/sh\n")),
            };
            tar.WriteEntry(pyEntry);
            tar.WriteEntry(new PaxTarEntry(TarEntryType.Directory, "python/bin/python3"));
            tar.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "python/bin/python3") { LinkName = "python3.15" });
            tar.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "python/bin/broken") { LinkName = "nonexistent" });
            tar.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "python/bin/broken") { LinkName = "python3.15" });
        }

        string outDir = Path.Combine(_tempRoot, "out-symlink");
        VivariumPythonBundleResult res = await VivariumPython.EnsureBundleAsync(new VivariumPythonBundleOptions
        {
            OutputDirectory = outDir,
            RuntimeIdentifier = "linux-x64",
            Distribution = "standalone",
            ArchivePath = tgzPath,
        });
        Assert.Equal("python3.15", new FileInfo(res.ExecutablePath).LinkTarget);
        Assert.Equal("python3.15", new FileInfo(Path.Combine(res.PythonDirectory, "bin", "broken")).LinkTarget);
    }

    /// <summary>zip-slip / tar-slip パストラバーサルが拒否されることを検証します。</summary>
    [Fact]
    public async Task PathTraversalArchives_AreRejected()
    {
        // 展開先ディレクトリ外を指す相対パスを ZIP / tar.gz の双方で拒否することを確認します。
        string evilZip = Path.Combine(_tempRoot, "evil.zip");
        using (ZipArchive zip = ZipFile.Open(evilZip, ZipArchiveMode.Create))
        {
            WriteZipEntry(zip, "../escape.txt", "boom");
        }
        await Assert.ThrowsAsync<VivariumException>(() => VivariumPython.EnsureBundleAsync(new VivariumPythonBundleOptions
        {
            OutputDirectory = Path.Combine(_tempRoot, "out-evil-zip"),
            RuntimeIdentifier = "win-x64",
            ArchivePath = evilZip,
        }));

        string evilTgz = Path.Combine(_tempRoot, "evil.tar.gz");
        using (var fs = File.Create(evilTgz))
        using (var gz = new GZipStream(fs, CompressionLevel.Fastest))
        using (var tar = new TarWriter(gz))
        {
            var entry = new PaxTarEntry(TarEntryType.RegularFile, "../escape.txt")
            {
                DataStream = new MemoryStream(Encoding.UTF8.GetBytes("boom")),
            };
            tar.WriteEntry(entry);
        }
        await Assert.ThrowsAsync<VivariumException>(() => VivariumPython.EnsureBundleAsync(new VivariumPythonBundleOptions
        {
            OutputDirectory = Path.Combine(_tempRoot, "out-evil-tgz"),
            RuntimeIdentifier = "linux-x64",
            Distribution = "standalone",
            ArchivePath = evilTgz,
        }));
    }

    /// <summary>オフラインモードでキャッシュ未存在時に失敗することを検証します。</summary>
    [Fact]
    public async Task OfflineMode_FailsWhenCacheMissing()
    {
        await Assert.ThrowsAsync<VivariumException>(() => VivariumPython.EnsureBundleAsync(new VivariumPythonBundleOptions
        {
            OutputDirectory = Path.Combine(_tempRoot, "out-offline"),
            CacheDirectory = Path.Combine(_tempRoot, "empty-cache"),
            Version = "3.15",
            Offline = true,
        }));
    }

    /// <summary>偽実行ファイルを拒否し、正常な Python 3.11+ 解決結果がキャッシュされることを検証します。</summary>
    [Fact]
    public void TryResolve_CachesProbeResultAndRejectsFakeExecutable()
    {
        string fakeExe = Path.Combine(_tempRoot, OperatingSystem.IsWindows() ? "fake-py.cmd" : "fake-py");
        File.WriteAllText(fakeExe, OperatingSystem.IsWindows() ? "@exit /b 1\r\n" : "#!/bin/sh\nexit 1\n");
        Assert.False(VivariumPython.TryResolve(out _, preferredPath: fakeExe));
        // 同一更新時刻・サイズの 2 回目はキャッシュヒットし同様に false を返す。
        Assert.False(VivariumPython.TryResolve(out _, preferredPath: fakeExe));

        Assert.True(VivariumPython.TryResolve(out VivariumPythonResolution? first));
        Assert.NotNull(first);
        Assert.True(VivariumPython.TryResolve(out VivariumPythonResolution? second));
        Assert.Equal(first!.ExecutablePath, second!.ExecutablePath);
    }

    /// <summary>ZIP アーカイブへ UTF-8 テキストエントリを書き込みます。</summary>
    private static void WriteZipEntry(ZipArchive zip, string entryName, string content)
    {
        ZipArchiveEntry entry = zip.CreateEntry(entryName);
        using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
        writer.Write(content);
    }
}
