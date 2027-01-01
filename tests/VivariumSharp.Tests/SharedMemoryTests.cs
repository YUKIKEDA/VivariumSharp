using VivariumSharp.SharedMemory;
using Xunit;

namespace VivariumSharp.Tests;

/// <summary>
/// 共有メモリ（<see cref="SharedBlob"/> / <see cref="SharedTensor{T}"/> / <see cref="SharedMemoryManager"/>）を検証します。
/// </summary>
public sealed class SharedMemoryTests
{
    /// <summary>全 12 種のアンマネージ型が正しい DLPack dtype で確保できることを検証します。</summary>
    [Fact]
    public void AllocTensor_SupportsAllTwelveUnmanagedTypes()
    {
        using var shm = new SharedMemoryManager(1024, 0, 0, null, "test-types");
        CheckType<bool>(shm, "bool");
        CheckType<sbyte>(shm, "i8");
        CheckType<byte>(shm, "u8");
        CheckType<short>(shm, "i16");
        CheckType<ushort>(shm, "u16");
        CheckType<int>(shm, "i32");
        CheckType<uint>(shm, "u32");
        CheckType<long>(shm, "i64");
        CheckType<ulong>(shm, "u64");
        CheckType<Half>(shm, "f16");
        CheckType<float>(shm, "f32");
        CheckType<double>(shm, "f64");
    }

    /// <summary>単一アンマネージ型について dtype・Span・Memory ビューを検証します。</summary>
    private static void CheckType<T>(SharedMemoryManager shm, string expectedDtype) where T : unmanaged
    {
        // Span と async 境界を跨げる Memory の双方が同一要素数を返すことを確認します。
        using SharedTensor<T> tensor = shm.AllocTensor<T>([2, 3], clientReadOnly: false, ownerSessionId: 0);
        Assert.Equal(expectedDtype, tensor.Descriptor.Dtype);
        Assert.Equal(6, tensor.ElementCount);
        Assert.Equal(6, tensor.AsSpan().Length);
        Assert.Equal(6, tensor.AsMemory().Length);
    }

    /// <summary>Dispose 後の Span / Memory アクセスが ObjectDisposedException を送出することを検証します。</summary>
    [Fact]
    public void DisposedBlobAndTensor_ThrowObjectDisposedException()
    {
        using var shm = new SharedMemoryManager(1024, 0, 0, null, "test-disposed");
        SharedBlob blob = shm.AllocBlob(16, clientReadOnly: false, ownerSessionId: 0);
        blob.AsSpan()[0] = 42;
        Assert.Equal(42, blob.AsMemory().Span[0]);
        blob.Dispose();
        Assert.Throws<ObjectDisposedException>(() => blob.AsSpan());
        Assert.Throws<ObjectDisposedException>(() => blob.AsMemory());

        SharedTensor<float> tensor = shm.AllocTensor<float>([4], clientReadOnly: false, ownerSessionId: 0);
        tensor.AsSpan()[0] = 3.5f;
        Assert.Equal(3.5f, tensor.AsMemory().Span[0]);
        tensor.Dispose();
        Assert.Throws<ObjectDisposedException>(() => tensor.AsSpan());
        Assert.Throws<ObjectDisposedException>(() => tensor.AsMemory());
    }

    /// <summary>0 バイトリースの件数上限とバイト上限クォータが厳格に適用されることを検証します。</summary>
    [Fact]
    public void ZeroByteLeaseQuota_AndByteQuotas_AreEnforced()
    {
        using var shm = new SharedMemoryManager(maxLeasesPerSession: 4, maxBytesPerSession: 64, maxTotalBytes: 96, null, "test-quota");
        var leases = new List<BlobRef>();
        for (int i = 0; i < 4; i++)
        {
            leases.Add(shm.AllocGuestBlob(0, false, ownerSessionId: 1));
        }

        VivariumRpcException countEx = Assert.Throws<VivariumRpcException>(() => shm.AllocGuestBlob(0, false, ownerSessionId: 1));
        Assert.Equal(VivariumErrorCodes.SharedMemoryError, countEx.RpcCode);

        Assert.True(shm.ReleaseLease(leases[0].LeaseId, 1, enforceOwner: true));
        BlobRef reallocated = shm.AllocGuestBlob(0, false, ownerSessionId: 1);
        Assert.Equal(0, reallocated.ByteLength);

        _ = shm.AllocGuestBlob(64, false, ownerSessionId: 2);
        Assert.Throws<VivariumRpcException>(() => shm.AllocGuestBlob(1, false, ownerSessionId: 2));
        Assert.Throws<VivariumRpcException>(() => shm.AllocGuestBlob(33, false, ownerSessionId: 3));
    }

    /// <summary>ゲスト解放後もホスト側ピンが生存し続ける（UAF 防止）ことを検証します。</summary>
    [Fact]
    public void PinnedView_SurvivesRemoteReleaseUntilDisposed()
    {
        using var shm = new SharedMemoryManager(16, 0, 0, null, "test-pin-survives");
        BlobRef guest = shm.AllocGuestBlob(8, false, ownerSessionId: 1);
        using (SharedBlob pinned = shm.PinLease(guest.LeaseId))
        {
            // リモート解放はリーステーブル参照のみを減らすため、ホストピン破棄まで読み書き可能です。
            pinned.AsSpan()[0] = 0xAB;
            Assert.True(shm.ReleaseLease(guest.LeaseId, 1, enforceOwner: true));
            Assert.Equal(0xAB, pinned.AsSpan()[0]);
        }
        Assert.Throws<VivariumRpcException>(() => shm.PinLease(guest.LeaseId));
    }

    /// <summary>PinBlob と PinTensor が BlobRef.OffsetBytes / ByteLength スライスを反映し、不正境界を拒否して参照カウントをリークさせないことを検証します。</summary>
    [Fact]
    public unsafe void PinBlobAndPinTensor_HonorSliceOffsets_AndRejectOutOfBoundsWithoutLeakingPin()
    {
        using var shm = new SharedMemoryManager(16, 0, 0, null, "test-slice");
        BlobRef baseLease = shm.AllocGuestBlob(32, false, ownerSessionId: 1);
        using (SharedBlob full = shm.PinLease(baseLease.LeaseId))
        {
            // 先頭 8 バイトをスキップし、オフセット 8 から float 4 個分（16 バイト）のスライスを構築する。
            Span<float> floats = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(full.AsSpan().Slice(8, 16));
            floats[0] = 1.5f;
            floats[1] = 2.5f;
            floats[2] = 3.5f;
            floats[3] = 4.5f;
        }

        BlobRef slice = baseLease with { OffsetBytes = 8, ByteLength = 16 };
        using (SharedBlob pinnedBlob = shm.PinBlob(slice))
        {
            Assert.Equal(16, pinnedBlob.Length);
            Assert.Equal(1.5f, System.Runtime.InteropServices.MemoryMarshal.Read<float>(pinnedBlob.AsReadOnlySpan()));
        }

        var sliceTensor = new TensorRef(slice, "f32", [4], [4]);
        using (SharedTensor<float> pinnedTensor = shm.PinTensor<float>(sliceTensor))
        {
            Assert.Equal(4, pinnedTensor.ElementCount);
            Assert.Equal(4.5f, pinnedTensor.AsReadOnlySpan()[3]);
        }

        // 負のオフセット・範囲外長さは -32005 で拒否される。
        Assert.Throws<VivariumRpcException>(() => shm.PinBlob(baseLease with { OffsetBytes = -1, ByteLength = 4 }));
        Assert.Throws<VivariumRpcException>(() => shm.PinBlob(baseLease with { OffsetBytes = 24, ByteLength = 16 }));
        Assert.Throws<VivariumRpcException>(() => shm.PinTensor<float>(new TensorRef(baseLease with { OffsetBytes = 24, ByteLength = 16 }, "f32", [4], [4])));

        // 検証失敗や未対応型（decimal）でもピン参照が解放されていることを releasePin 呼び出し回数で確認する。
        int released = 0;
        Assert.Throws<VivariumRpcException>(() => new SharedBlob(baseLease, null, (long)int.MaxValue + 1, () => released++));
        Assert.Equal(1, released);

        int tensorReleased = 0;
        Assert.Throws<NotSupportedException>(() => new SharedTensor<decimal>(new TensorRef(baseLease, "f64", [1], [16]), null, 16, () => tensorReleased++));
        Assert.Equal(1, tensorReleased);
    }

    /// <summary>同一プロセス内の複数 SharedMemoryManager で一方を先破棄しても他方の共有メモリ確保が継続できることを検証します。</summary>
    [Fact]
    public void MultipleManagers_IsolateDefaultPosixDirs_AndPreserveCustomSharedDir()
    {
        var mgrA = new SharedMemoryManager(16, 0, 0, null, $"host-a-{Guid.NewGuid():N}");
        using var mgrB = new SharedMemoryManager(16, 0, 0, null, $"host-b-{Guid.NewGuid():N}");
        mgrA.Dispose();
        using (SharedBlob b = mgrB.AllocBlob(16, clientReadOnly: false, ownerSessionId: 0))
        {
            b.AsSpan()[0] = 77;
            Assert.Equal(77, b.AsReadOnlySpan()[0]);
        }

        string sharedDir = Path.Combine(Path.GetTempPath(), $"viv_shared_custom_{Guid.NewGuid():N}");
        try
        {
            var customA = new SharedMemoryManager(16, 0, 0, sharedDir, $"custom-a-{Guid.NewGuid():N}");
            using var customB = new SharedMemoryManager(16, 0, 0, sharedDir, $"custom-b-{Guid.NewGuid():N}");
            customA.Dispose();
            using SharedBlob cb = customB.AllocBlob(8, clientReadOnly: false, ownerSessionId: 0);
            cb.AsSpan()[0] = 99;
            Assert.Equal(99, cb.AsReadOnlySpan()[0]);
        }
        finally
        {
            if (Directory.Exists(sharedDir))
            {
                Directory.Delete(sharedDir, recursive: true);
            }
        }
    }

    /// <summary>MemoryHandle ピン保持中は Dispose 後もリース解放を遅延し、Unpin 完了後に 1 回だけ解放することを検証します。</summary>
    [Fact]
    public unsafe void MemoryHandlePin_DelaysLeaseReleaseUntilUnpinned()
    {
        byte[] backing = new byte[16];
        int releaseCount = 0;
        fixed (byte* ptr = backing)
        {
            var blob = new SharedBlob(
                new BlobRef("lease-pin", "file", "", 0, 16, ReadOnly: false),
                ptr,
                16,
                () => releaseCount++);
            System.Buffers.MemoryHandle handle = blob.AsMemory().Pin();
            blob.Dispose();

            // ピン保持中はまだ解放されず、ハンドル経由のアクセスも有効のまま。
            Assert.Equal(0, releaseCount);
            *(byte*)handle.Pointer = 0x5A;
            Assert.Equal(0x5A, backing[0]);
            Assert.Throws<ObjectDisposedException>(() => blob.AsSpan());
            Assert.Throws<ObjectDisposedException>(() => blob.AsMemory().Pin());

            handle.Dispose();
            Assert.Equal(1, releaseCount);
        }
    }

    /// <summary>ホスト所有リースが ReleaseLease 呼び出しで解放され、クォータが回復することを検証します。</summary>
    [Fact]
    public void HostOwnedLease_ReleaseLeaseFreesQuotaAndAllowsReallocation()
    {
        using var host = new CodecTestContract().CreateHost(new VivariumHostOptions
        {
            MaxTotalShmBytes = 128,
        });

        string blobLeaseId;
        using (SharedBlob b1 = host.AllocBlob(128, clientReadOnly: true, ownerSessionId: 0))
        {
            blobLeaseId = b1.Descriptor.LeaseId;
            b1.AsSpan()[0] = 42;
        }
        // Dispose() 後もホスト所有の基本参照が残るため、解放前はクォータ上限に達する。
        Assert.Throws<VivariumRpcException>(() => host.AllocBlob(1, clientReadOnly: true, ownerSessionId: 0));

        Assert.True(host.ReleaseLease(blobLeaseId));
        Assert.False(host.ReleaseLease(blobLeaseId));

        string tensorLeaseId;
        using (SharedTensor<float> t = host.AllocTensor<float>([32], clientReadOnly: true, ownerSessionId: 0))
        {
            tensorLeaseId = t.Descriptor.Blob.LeaseId;
            t.AsSpan()[0] = 3.5f;
        }
        Assert.Throws<VivariumRpcException>(() => host.AllocBlob(1, clientReadOnly: true, ownerSessionId: 0));
        Assert.True(host.ReleaseLease(tensorLeaseId));

        using SharedBlob b2 = host.AllocBlob(128, clientReadOnly: false, ownerSessionId: 0);
        Assert.Equal(128, b2.Descriptor.ByteLength);
    }

    /// <summary>ハンドラ例外送出時に ctx.AllocBlob で確保したセッション所有リースが自動回収されることを検証します。</summary>
    [Fact]
    public void RequestContext_RollbackAllocatedLeases_ReleasesOrphanLease()
    {
        using var host = new CodecTestContract().CreateHost(new VivariumHostOptions
        {
            MaxLeasesPerSession = 1,
        });
        var ctx = new VivariumRequestContext(host, reqId: 1, txId: 0, sessionId: 7, CancellationToken.None);

        string orphanLeaseId;
        using (SharedBlob b = ctx.AllocBlob(64, clientReadOnly: false))
        {
            orphanLeaseId = b.Descriptor.LeaseId;
            b.AsSpan()[0] = 0xAA;
        }
        // 未解放のままでは同一セッションの上限 1 件に達している。
        Assert.Throws<VivariumRpcException>(() => ctx.AllocBlob(64, clientReadOnly: false));

        ctx.RollbackAllocatedLeases();
        Assert.False(host.ReleaseLease(orphanLeaseId));

        using SharedBlob b2 = ctx.AllocBlob(64, clientReadOnly: false);
        Assert.True(ctx.ReleaseLease(b2.Descriptor.LeaseId));
    }

    /// <summary>並列 AllocBlob と ReleaseSessionLeases の競合下で UAF（無効ポインタ復帰）が発生しないことを検証します。</summary>
    [Fact]
    public async Task ConcurrentAllocAndReleaseSessionLeases_NeverResurrectsDisposedEntry()
    {
        using var shm = new SharedMemoryManager(maxLeasesPerSession: 1024, 0, 0, null, $"race-{Guid.NewGuid():N}");
        for (int iter = 0; iter < 150; iter++)
        {
            ulong sid = (ulong)(iter + 1);
            var startBarrier = new ManualResetEventSlim(false);
            Task allocTask = Task.Run(() =>
            {
                startBarrier.Wait();
                try
                {
                    using SharedBlob b = shm.AllocBlob(32, clientReadOnly: false, ownerSessionId: sid);
                    b.AsSpan()[0] = 0x5E;
                    Assert.Equal(0x5E, b.AsReadOnlySpan()[0]);
                }
                catch (VivariumRpcException)
                {
                    // セッション切断が先に確定した場合はクリーンに拒否される。
                }
            });
            Task releaseTask = Task.Run(() =>
            {
                startBarrier.Wait();
                shm.ReleaseSessionLeases(sid);
            });
            startBarrier.Set();
            await Task.WhenAll(allocTask, releaseTask);
        }
    }

    /// <summary>カスタム SharedMemoryDir 自体の権限が変更されず、Dispose 後もルートディレクトリが残ることを検証します。</summary>
    [Fact]
    public void CustomSharedMemoryDir_PreservesRootDirectoryAndPermissions()
    {
        string customRoot = Path.Combine(Path.GetTempPath(), $"viv_root_{Guid.NewGuid():N}");
        Directory.CreateDirectory(customRoot);
        try
        {
            UnixFileMode beforeMode = OperatingSystem.IsWindows() ? UnixFileMode.None : File.GetUnixFileMode(customRoot);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(customRoot, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
                beforeMode = File.GetUnixFileMode(customRoot);
            }

            var mgr = new SharedMemoryManager(16, 0, 0, customRoot, $"sub-{Guid.NewGuid():N}");
            using (SharedBlob b = mgr.AllocBlob(16, false, ownerSessionId: 0))
            {
                b.AsSpan()[0] = 1;
            }
            mgr.Dispose();

            Assert.True(Directory.Exists(customRoot));
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(beforeMode, File.GetUnixFileMode(customRoot));
            }
        }
        finally
        {
            if (Directory.Exists(customRoot))
            {
                Directory.Delete(customRoot, recursive: true);
            }
        }
    }

    /// <summary>巨大外側次元を持つ 0 要素テンソルがオーバーフローせず 0 バイトとして扱われることを検証します。</summary>
    [Fact]
    public unsafe void ZeroElementTensor_WithHugeOuterDimensions_DoesNotOverflow()
    {
        (long[] _, long totalA) = TensorDtypes.ComputeContiguousLayout([1_000_000_000_000L, 1_000_000_000_000L, 0L], sizeof(float));
        Assert.Equal(0, totalA);
        (long[] _, long totalB) = TensorDtypes.ComputeContiguousLayout([0L, 1_000_000_000_000L, 1_000_000_000_000L], sizeof(float));
        Assert.Equal(0, totalB);

        var desc = new TensorRef(new BlobRef("zero-huge", "file", "", 0, 0, false), "f32", [1_000_000_000_000L, 1_000_000_000_000L, 0L], [0, 0, 4]);
        using var tensor = new SharedTensor<float>(desc, null, 0, () => { });
        Assert.Equal(0, tensor.ElementCount);
    }

    /// <summary>RegisterSession モードで多数セッションを切断してもアクティブ表が 0 件へ戻りリークしないことを検証します。</summary>
    [Fact]
    public async Task ActiveSessionRegistry_ReleasesAndRejectsClosedSessionsWithoutAccumulation()
    {
        using var shm = new SharedMemoryManager(16, 0, 0, null, $"reg-{Guid.NewGuid():N}");
        for (ulong sid = 1; sid <= 300; sid++)
        {
            shm.RegisterSession(sid);
            using (SharedBlob b = shm.AllocBlob(16, false, ownerSessionId: sid))
            {
                b.AsSpan()[0] = 7;
            }
            shm.ReleaseSessionLeases(sid);
            Assert.Throws<VivariumRpcException>(() => shm.AllocBlob(16, false, ownerSessionId: sid));
        }

        // POSIX でカスタムエンドポイントが 0 バイト通常ファイル・0400 保護ファイルをブロックせず拒否することを検証する。
        if (OperatingSystem.IsWindows())
        {
            return;
        }
        // macOS の AF_UNIX sun_path 上限（104 バイト）を避けるため /tmp 配下の短いパスを使用する。
        string baseTmp = Directory.Exists("/tmp") ? "/tmp" : Path.GetTempPath();
        string dir = Path.Combine(baseTmp, $"vs-{Guid.NewGuid().ToString("N")[..8]}");
        Directory.CreateDirectory(dir);
        try
        {
            string regularZero = Path.Combine(dir, "zero.sock");
            File.WriteAllBytes(regularZero, []);
            bool threwRegular = false;
            try
            {
                await using var _ = new VivariumSharp.Transport.UnixSocketIpcListener(regularZero, null);
            }
            catch (VivariumException)
            {
                threwRegular = true;
            }
            Assert.True(threwRegular);
            Assert.True(File.Exists(regularZero));

            string readOnlyZero = Path.Combine(dir, "ro.sock");
            File.WriteAllBytes(readOnlyZero, []);
            File.SetUnixFileMode(readOnlyZero, UnixFileMode.UserRead);
            bool threwReadOnly = false;
            try
            {
                await using var _ = new VivariumSharp.Transport.UnixSocketIpcListener(readOnlyZero, null);
            }
            catch (VivariumException)
            {
                threwReadOnly = true;
            }
            Assert.True(threwReadOnly);
            Assert.True(File.Exists(readOnlyZero));
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    /// <summary>PinBlob / PinTensor がゲストから渡された改ざん MapPath / MapKind をホスト正本へ正規化することを検証します。</summary>
    [Fact]
    public void PinBlobAndTensor_NormalizeTamperedDescriptorToAuthoritativeLease()
    {
        using var shm = new SharedMemoryManager(16, 0, 0, null, $"norm-{Guid.NewGuid():N}");
        BlobRef rawBlob = shm.AllocGuestBlob(64, clientReadOnly: true, ownerSessionId: 1);
        BlobRef tamperedBlob = rawBlob with
        {
            MapPath = "/etc/passwd",
            MapKind = "evil_kind",
            OffsetBytes = 8,
            ByteLength = 16,
            ReadOnly = false,
        };
        using (SharedBlob pinnedBlob = shm.PinBlob(tamperedBlob))
        {
            Assert.Equal(rawBlob.MapPath, pinnedBlob.Descriptor.MapPath);
            Assert.Equal(rawBlob.MapKind, pinnedBlob.Descriptor.MapKind);
            Assert.Equal(8, pinnedBlob.Descriptor.OffsetBytes);
            Assert.Equal(16, pinnedBlob.Descriptor.ByteLength);
            Assert.True(pinnedBlob.Descriptor.ReadOnly);
        }

        TensorRef rawTensor = shm.AllocGuestTensor("f32", [4], clientReadOnly: true, ownerSessionId: 1);
        TensorRef tamperedTensor = rawTensor with
        {
            Blob = rawTensor.Blob with
            {
                MapPath = "/etc/shadow",
                MapKind = "evil_kind",
                ReadOnly = false,
            },
        };
        using (SharedTensor<float> pinnedTensor = shm.PinTensor<float>(tamperedTensor))
        {
            Assert.Equal(rawTensor.Blob.MapPath, pinnedTensor.Descriptor.Blob.MapPath);
            Assert.Equal(rawTensor.Blob.MapKind, pinnedTensor.Descriptor.Blob.MapKind);
            Assert.True(pinnedTensor.Descriptor.Blob.ReadOnly);
        }
    }

    /// <summary>Windows で Start() 直後に Named Pipe へ接続しても ERROR_FILE_NOT_FOUND が起きないことを検証します。</summary>
    [Fact]
    public async Task NamedPipeListener_PreCreatesInstanceBeforeAcceptAsync()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        await using var listener = new VivariumSharp.Transport.NamedPipeIpcListener("pipe_precreate", null);
        string bareName = listener.Endpoint[@"\\.\pipe\".Length..];
        using var client = new System.IO.Pipes.NamedPipeClientStream(".", bareName, System.IO.Pipes.PipeDirection.InOut, System.IO.Pipes.PipeOptions.Asynchronous);
        // AcceptAsync をまだ呼ぶ前でもカーネル上に待受パイプが存在し、即座に接続できる。
        await client.ConnectAsync(1000);
        await using Stream accepted = await listener.AcceptAsync(CancellationToken.None);
        Assert.NotNull(accepted);
    }
}
