using System.Collections.Concurrent;
using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Reflection;
using VivariumSharp.Python;
using VivariumSharp.SharedMemory;
using VivariumSharp.Transport;
using Xunit;

namespace VivariumSharp.Tests;

/// <summary>
/// <see cref="SharedMemoryManager"/> のマルチスレッドランダム状態遷移ストレステストと、
/// POSIX 特殊ファイル・シンボリックリンク・パストラバーサル防御マトリクスを検証します。
/// </summary>
public sealed class PosixAndShmStressTests
{
    /// <summary>複数ワーカーで確保・ピン・Memory.Pin・解放・切断をランダム並列実行し、破損やクォータリークが無いことを検証します。</summary>
    [Fact]
    public async Task SharedMemoryManager_RandomizedMultiThreadedStress_ZeroLeaksAndNoCorruption()
    {
        string shmRoot = Path.Combine(Path.GetTempPath(), $"viv_shm_stress_{Guid.NewGuid():N}");
        Directory.CreateDirectory(shmRoot);
        try
        {
            var mgr = new SharedMemoryManager(
                maxLeasesPerSession: 8,
                maxBytesPerSession: 64 * 1024,
                maxTotalBytes: 256 * 1024,
                sharedMemoryDir: shmRoot,
                instanceId: $"stress-{Guid.NewGuid():N}");

            const int sessionCount = 12;
            const int workerCount = 8;
            var liveLeases = new ConcurrentDictionary<string, (ulong SessionId, byte Marker)>(StringComparer.Ordinal);
            var errors = new ConcurrentQueue<Exception>();

            for (ulong sid = 1; sid <= sessionCount; sid++)
            {
                mgr.RegisterSession(sid);
            }

            Task[] workers = Enumerable.Range(0, workerCount).Select(workerId => Task.Run(async () =>
            {
                var rng = new Random(1000 + workerId);
                for (int step = 0; step < 250; step++)
                {
                    ulong sid = (ulong)(rng.Next(sessionCount) + 1);
                    int op = rng.Next(6);
                    try
                    {
                        switch (op)
                        {
                            case 0:
                                // ホスト／セッション所有 Blob の確保・書き込み・検証。
                                byte marker = (byte)(rng.Next(1, 250));
                                using (SharedBlob b = mgr.AllocBlob(64, clientReadOnly: false, ownerSessionId: sid))
                                {
                                    b.AsSpan().Fill(marker);
                                    using var handle = b.AsMemory().Pin();
                                    Assert.Equal(marker, b.AsReadOnlySpan()[0]);
                                    if (rng.Next(2) == 0)
                                    {
                                        liveLeases[b.Descriptor.LeaseId] = (sid, marker);
                                    }
                                    else
                                    {
                                        _ = mgr.ReleaseLease(b.Descriptor.LeaseId, sid, enforceOwner: true);
                                    }
                                }
                                break;
                            case 1:
                                // ゲスト所有 Blob 確保と即座ピン検証。
                                BlobRef gBlob = mgr.AllocGuestBlob(32, clientReadOnly: false, ownerSessionId: sid);
                                try
                                {
                                    using SharedBlob pinned = mgr.PinBlob(gBlob);
                                    pinned.AsSpan()[0] = 0x5A;
                                }
                                catch (VivariumRpcException)
                                {
                                }
                                _ = mgr.ReleaseLease(gBlob.LeaseId, sid, enforceOwner: true);
                                break;
                            case 2:
                                // テンソル確保と型付きピン検証。
                                using (SharedTensor<float> t = mgr.AllocTensor<float>([4, 2], clientReadOnly: false, ownerSessionId: sid))
                                {
                                    t.AsSpan()[0] = workerId + 0.5f;
                                    using SharedTensor<float> pinned = mgr.PinTensor<float>(t.Descriptor);
                                    Assert.Equal(workerId + 0.5f, pinned.AsReadOnlySpan()[0]);
                                    _ = mgr.ReleaseLease(t.Descriptor.Blob.LeaseId, sid, enforceOwner: true);
                                }
                                break;
                            case 3:
                                // 既存リースのランダムピン検証。
                                if (liveLeases.Keys.FirstOrDefault() is { } existingId && liveLeases.TryGetValue(existingId, out var meta))
                                {
                                    try
                                    {
                                        using SharedBlob view = mgr.PinLease(existingId);
                                        if (view.Descriptor.ByteLength > 0)
                                        {
                                            Assert.Equal(meta.Marker, view.AsReadOnlySpan()[0]);
                                        }
                                    }
                                    catch (VivariumRpcException)
                                    {
                                    }
                                }
                                break;
                            case 4:
                                // 既存リースのランダム解放。
                                if (liveLeases.Keys.FirstOrDefault() is { } relId && liveLeases.TryRemove(relId, out var relMeta))
                                {
                                    try
                                    {
                                        _ = mgr.ReleaseLease(relId, relMeta.SessionId, enforceOwner: true);
                                    }
                                    catch (VivariumRpcException)
                                    {
                                    }
                                }
                                break;
                            default:
                                // セッション切断を模擬し、直後に再登録して長期運用を再現する。
                                mgr.ReleaseSessionLeases(sid);
                                await Task.Yield();
                                mgr.RegisterSession(sid);
                                break;
                        }
                    }
                    catch (VivariumRpcException)
                    {
                        // クォータ上限超過や切断後アクセスは期待された制御例外。
                    }
                    catch (Exception ex)
                    {
                        errors.Enqueue(ex);
                    }
                }
            })).ToArray();

            await Task.WhenAll(workers);
            Assert.True(errors.IsEmpty, "SHM ストレステストで想定外の例外:\n" + string.Join("\n", errors));

            for (ulong sid = 1; sid <= sessionCount; sid++)
            {
                mgr.ReleaseSessionLeases(sid);
            }
            mgr.Dispose();
            // Dispose 後に一時共有メモリファイルが残っていないことを確認する。
            string[] leftovers = Directory.GetFiles(shmRoot, "*", SearchOption.AllDirectories);
            Assert.Empty(leftovers);
        }
        finally
        {
            if (Directory.Exists(shmRoot))
            {
                Directory.Delete(shmRoot, recursive: true);
            }
        }
    }

    /// <summary>パストラバーサル拒否および tar 展開時の中間 symlink 脱出防御を検証します。</summary>
    [Fact]
    public void DirectorySecurityAndTarExtraction_RejectTraversalAndSymlinks()
    {
        foreach (string bad in new[] { "", " ", ".", "..", "a/b", "a\\b", "a\0b" })
        {
            Assert.Throws<VivariumException>(() => PosixDirectorySecurity.ValidateSafeSingleSegment(bad));
        }

        string tempRoot = Path.Combine(Path.GetTempPath(), $"viv_sec_mat_{Guid.NewGuid():N}");
        string outside = Path.Combine(tempRoot, "outside");
        string extractDir = Path.Combine(tempRoot, "extract");
        Directory.CreateDirectory(outside);
        Directory.CreateDirectory(extractDir);
        try
        {
            // シンボリックリンク作成権限がある場合のみ壊れた symlink と中間 symlink を検証する。
            string brokenLink = Path.Combine(tempRoot, "broken-link");
            bool symlinksSupported = true;
            try
            {
                Directory.CreateSymbolicLink(brokenLink, Path.Combine(tempRoot, "missing-target"));
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                symlinksSupported = false;
            }

            if (symlinksSupported)
            {
                if (!OperatingSystem.IsWindows())
                {
                    Assert.Throws<VivariumException>(() => PosixDirectorySecurity.EnsurePrivateDirectory(brokenLink));
                }

                string symParent = Path.Combine(extractDir, "sub");
                Directory.CreateSymbolicLink(symParent, outside);
                string tarGzPath = Path.Combine(tempRoot, "evil.tar.gz");
                using (var fs = File.Create(tarGzPath))
                using (var gz = new GZipStream(fs, CompressionMode.Compress))
                using (var writer = new TarWriter(gz))
                {
                    var entry = new PaxTarEntry(TarEntryType.RegularFile, "sub/escape.txt")
                    {
                        DataStream = new MemoryStream("pwn"u8.ToArray()),
                    };
                    writer.WriteEntry(entry);
                }
                MethodInfo? extractMethod = typeof(PythonBundleProvisioner).GetMethod(
                    "ExtractArchiveSafe",
                    BindingFlags.NonPublic | BindingFlags.Static);
                Assert.NotNull(extractMethod);
                var ex = Assert.Throws<TargetInvocationException>(() =>
                    extractMethod.Invoke(null, [tarGzPath, PythonArchiveFormat.TarGz, extractDir]));
                Assert.IsType<VivariumException>(ex.InnerException);
                Assert.False(File.Exists(Path.Combine(outside, "escape.txt")));
            }
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    /// <summary>POSIX 特殊ファイル（0B 通常ファイル・非空・0000/0400・ディレクトリ・symlink・壊れた symlink・FIFO・待受中/死んだソケット）の全マトリクスを検証します。</summary>
    [Fact]
    public async Task PosixSpecialFileMatrix_RejectsUnsafeTargetsAndReplacesOnlyStaleSocket()
    {
        // テスト用ソケット配置と特殊ファイル検証は POSIX 上でのみ実行する。
        if (OperatingSystem.IsWindows())
        {
            return;
        }
        // macOS の AF_UNIX sun_path 上限（104 バイト）を避けるため /tmp 配下の短いパスを使用する。
        string baseTmp = Directory.Exists("/tmp") ? "/tmp" : Path.GetTempPath();
        string dir = Path.Combine(baseTmp, $"vm-{Guid.NewGuid().ToString("N")[..8]}");
        Directory.CreateDirectory(dir);
        try
        {
            static async Task AssertRejectedAsync(string path, bool shouldRemain)
            {
                bool threw = false;
                try
                {
                    await using var _ = new UnixSocketIpcListener(path, null);
                }
                catch (VivariumException)
                {
                    threw = true;
                }
                Assert.True(threw, $"'{path}' は拒否されるべきです。");
                if (shouldRemain)
                {
                    var fi = new FileInfo(path);
                    var di = new DirectoryInfo(path);
                    Assert.True(fi.Exists || di.Exists || fi.LinkTarget is not null || di.LinkTarget is not null, $"'{path}' が削除されました。");
                }
            }

            // 1. 0 バイト通常ファイル / 非空通常ファイル
            string zeroFile = Path.Combine(dir, "z");
            File.WriteAllBytes(zeroFile, []);
            await AssertRejectedAsync(zeroFile, shouldRemain: true);

            string nonEmptyFile = Path.Combine(dir, "n");
            File.WriteAllBytes(nonEmptyFile, [1, 2, 3]);
            await AssertRejectedAsync(nonEmptyFile, shouldRemain: true);

            // 2. 0000 / 0400 保護ファイル
            string mode0000 = Path.Combine(dir, "p0");
            File.WriteAllBytes(mode0000, []);
            File.SetUnixFileMode(mode0000, UnixFileMode.None);
            await AssertRejectedAsync(mode0000, shouldRemain: true);

            string mode0400 = Path.Combine(dir, "p4");
            File.WriteAllBytes(mode0400, []);
            File.SetUnixFileMode(mode0400, UnixFileMode.UserRead);
            await AssertRejectedAsync(mode0400, shouldRemain: true);

            // 3. ディレクトリ
            string subDir = Path.Combine(dir, "d");
            Directory.CreateDirectory(subDir);
            await AssertRejectedAsync(subDir, shouldRemain: true);

            // 4. symlink（通常ファイル・ディレクトリ・壊れた symlink）
            string symFile = Path.Combine(dir, "sf");
            File.CreateSymbolicLink(symFile, zeroFile);
            await AssertRejectedAsync(symFile, shouldRemain: true);

            string symDir = Path.Combine(dir, "sd");
            Directory.CreateSymbolicLink(symDir, subDir);
            await AssertRejectedAsync(symDir, shouldRemain: true);

            string brokenSym = Path.Combine(dir, "sb");
            File.CreateSymbolicLink(brokenSym, Path.Combine(dir, "nonexistent"));
            await AssertRejectedAsync(brokenSym, shouldRemain: true);

            // 5. 0 バイト FIFO（mkfifo）がブロックせず拒否されること
            string fifoPath = Path.Combine(dir, "f");
            using (var mkfifo = Process.Start(new ProcessStartInfo("mkfifo", fifoPath) { UseShellExecute = false })!)
            {
                Assert.True(mkfifo.WaitForExit(3000) && mkfifo.ExitCode == 0);
            }
            Task fifoTask = AssertRejectedAsync(fifoPath, shouldRemain: true);
            await fifoTask.WaitAsync(TimeSpan.FromSeconds(2));

            // 6. 稼働中 AF_UNIX ソケットは拒否・保持され、停止後（stale）は置換可能であること
            string sockPath = Path.Combine(dir, "s");
            await using (var active = new UnixSocketIpcListener(sockPath, null))
            {
                await AssertRejectedAsync(sockPath, shouldRemain: true);
            }
            // 別プロセスで bind 直後に _exit(0) させて unlink されない本物の stale ソケットを再現する。
            VivariumPythonResolution py = VivariumPython.Resolve();
            var stalePsi = new ProcessStartInfo(py.ExecutablePath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            stalePsi.ArgumentList.Add("-c");
            stalePsi.ArgumentList.Add("import os, socket, sys; s = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM); s.bind(sys.argv[1]); os._exit(0)");
            stalePsi.ArgumentList.Add(sockPath);
            using (Process staleProc = Process.Start(stalePsi)!)
            {
                Assert.True(staleProc.WaitForExit(5000) && staleProc.ExitCode == 0);
            }
            Assert.True(File.Exists(sockPath));
            await using (var replaced = new UnixSocketIpcListener(sockPath, null))
            {
                Assert.Equal(sockPath, replaced.Endpoint);
            }

            // 7. カスタム /tmp 指定時もユーザー別サブディレクトリで分離されること
            string sessionFile = SessionDiscovery.WriteSessionFile(
                "MatApp", "mat_app", $"inst-{Guid.NewGuid():N}", sockPath, "tok", "Matrix", dir);
            try
            {
                string expectedMarker = $"vivarium-{Environment.UserName}";
                Assert.Contains(Path.DirectorySeparatorChar + "sessions" + Path.DirectorySeparatorChar, sessionFile);
                Assert.Contains(expectedMarker, sessionFile, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                SessionDiscovery.DeleteSessionFile(sessionFile);
            }
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                // 0000 ファイルを確実に消去できるよう権限を戻してから削除する。
                string p0 = Path.Combine(dir, "p0");
                if (File.Exists(p0))
                {
                    File.SetUnixFileMode(p0, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
                Directory.Delete(dir, recursive: true);
            }
        }
    }
}
