using VivariumSharp.SharedMemory;
using Xunit;

namespace VivariumSharp.Tests;

/// <summary>
/// 共有メモリ（<see cref="SharedBlob"/> / <see cref="SharedTensor{T}"/> / <see cref="SharedMemoryManager"/>）を検証します。
/// </summary>
public sealed class SharedMemoryTests
{
    [Fact]
    public void AllocTensor_SupportsAllTwelveUnmanagedTypes()
    {
        using var shm = new SharedMemoryManager(1024, 0, 0, null);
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

    private static void CheckType<T>(SharedMemoryManager shm, string expectedDtype) where T : unmanaged
    {
        using SharedTensor<T> tensor = shm.AllocTensor<T>([2, 3], clientReadOnly: false, ownerSessionId: 0);
        Assert.Equal(expectedDtype, tensor.Descriptor.Dtype);
        Assert.Equal(6, tensor.ElementCount);
        Assert.Equal(6, tensor.AsSpan().Length);
        Assert.Equal(6, tensor.AsMemory().Length);
    }

    [Fact]
    public void DisposedBlobAndTensor_ThrowObjectDisposedException()
    {
        using var shm = new SharedMemoryManager(1024, 0, 0, null);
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

    [Fact]
    public void ZeroByteLeaseQuota_AndByteQuotas_AreEnforced()
    {
        using var shm = new SharedMemoryManager(maxLeasesPerSession: 4, maxBytesPerSession: 64, maxTotalBytes: 96, null);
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

    [Fact]
    public void PinnedView_SurvivesRemoteReleaseUntilDisposed()
    {
        using var shm = new SharedMemoryManager(16, 0, 0, null);
        BlobRef guest = shm.AllocGuestBlob(8, false, ownerSessionId: 1);
        using (SharedBlob pinned = shm.PinLease(guest.LeaseId))
        {
            pinned.AsSpan()[0] = 0xAB;
            Assert.True(shm.ReleaseLease(guest.LeaseId, 1, enforceOwner: true));
            Assert.Equal(0xAB, pinned.AsSpan()[0]);
        }
        Assert.Throws<VivariumRpcException>(() => shm.PinLease(guest.LeaseId));
    }
}
