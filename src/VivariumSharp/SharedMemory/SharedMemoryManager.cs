using System.IO.MemoryMappedFiles;
using System.Security.Cryptography;

namespace VivariumSharp.SharedMemory;

/// <summary>
/// 「1 リース = 1 OS マッピング」方式でゼロコピー共有メモリとクォータ・参照カウントを管理します。
/// </summary>
internal sealed unsafe class SharedMemoryManager : IDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<string, LeaseEntry> _leases = new(StringComparer.Ordinal);
    private readonly Dictionary<ulong, long> _bytesBySession = new();
    private readonly Dictionary<ulong, int> _countBySession = new();
    private readonly int _maxLeasesPerSession;
    private readonly long _maxBytesPerSession;
    private readonly long _maxTotalBytes;
    private readonly string? _posixShmDir;
    private long _totalBytes;
    private bool _disposed;

    public SharedMemoryManager(
        int maxLeasesPerSession,
        long maxBytesPerSession,
        long maxTotalBytes,
        string? sharedMemoryDir)
    {
        _maxLeasesPerSession = maxLeasesPerSession <= 0 ? VivariumHostOptions.DefaultMaxLeasesPerSession : maxLeasesPerSession;
        _maxBytesPerSession = maxBytesPerSession;
        _maxTotalBytes = maxTotalBytes;

        if (!OperatingSystem.IsWindows())
        {
            string baseDir = !string.IsNullOrWhiteSpace(sharedMemoryDir)
                ? sharedMemoryDir
                : Path.Combine(Path.GetTempPath(), $"vivarium-shm-{Environment.ProcessId}");
            EnsurePrivateDirectory(baseDir);
            _posixShmDir = baseDir;
        }
    }

    public SharedBlob AllocBlob(long byteLength, bool clientReadOnly, ulong ownerSessionId)
    {
        if (byteLength < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(byteLength), "バイト長は 0 以上である必要があります。");
        }

        LeaseEntry entry = CreateLease(byteLength, clientReadOnly, ownerSessionId);
        // 呼び出し側ガード用に追加ピン参照を 1 つ加算して返却します。
        AddPin(entry);
        return new SharedBlob(entry.Descriptor, entry.DataPtr, entry.ByteLength, () => ReleasePin(entry));
    }

    public SharedTensor<T> AllocTensor<T>(ReadOnlySpan<long> shape, bool clientReadOnly, ulong ownerSessionId)
        where T : unmanaged
    {
        string dtype = TensorDtypes.FromType<T>();
        (long[] strides, long totalBytes) = TensorDtypes.ComputeContiguousLayout(shape, sizeof(T));
        LeaseEntry entry = CreateLease(totalBytes, clientReadOnly, ownerSessionId);
        var tensorRef = new TensorRef(entry.Descriptor, dtype, shape.ToArray(), strides);
        AddPin(entry);
        return new SharedTensor<T>(tensorRef, entry.DataPtr, entry.ByteLength, () => ReleasePin(entry));
    }

    public TensorRef AllocGuestTensor(string dtype, long[] shape, bool clientReadOnly, ulong ownerSessionId)
    {
        int elemSize = TensorDtypes.GetElementSize(dtype);
        (long[] strides, long totalBytes) = TensorDtypes.ComputeContiguousLayout(shape, elemSize);
        LeaseEntry entry = CreateLease(totalBytes, clientReadOnly, ownerSessionId);
        return new TensorRef(entry.Descriptor, dtype, shape, strides);
    }

    public BlobRef AllocGuestBlob(long byteLength, bool clientReadOnly, ulong ownerSessionId)
    {
        if (byteLength < 0)
        {
            throw new VivariumRpcException(VivariumErrorCodes.SharedMemoryError, "バイト長は 0 以上である必要があります。");
        }
        LeaseEntry entry = CreateLease(byteLength, clientReadOnly, ownerSessionId);
        return entry.Descriptor;
    }

    public SharedBlob PinLease(string leaseId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(leaseId);
        LeaseEntry entry;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_leases.TryGetValue(leaseId, out entry!))
            {
                throw new VivariumRpcException(
                    VivariumErrorCodes.SharedMemoryError,
                    $"共有メモリリース '{leaseId}' が見つからないか、既に解放されています。");
            }
            entry.RefCount++;
        }
        return new SharedBlob(entry.Descriptor, entry.DataPtr, entry.ByteLength, () => ReleasePin(entry));
    }

    public SharedTensor<T> PinTensor<T>(TensorRef descriptor) where T : unmanaged
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        LeaseEntry entry;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_leases.TryGetValue(descriptor.Blob.LeaseId, out entry!))
            {
                throw new VivariumRpcException(
                    VivariumErrorCodes.SharedMemoryError,
                    $"共有メモリリース '{descriptor.Blob.LeaseId}' が見つからないか、既に解放されています。");
            }
            entry.RefCount++;
        }
        return new SharedTensor<T>(descriptor, entry.DataPtr, entry.ByteLength, () => ReleasePin(entry));
    }

    public bool ReleaseLease(string leaseId, ulong callerSessionId, bool enforceOwner)
    {
        LeaseEntry? removed = null;
        lock (_gate)
        {
            if (!_leases.TryGetValue(leaseId, out LeaseEntry? entry))
            {
                return false;
            }
            if (enforceOwner && (entry.OwnerSessionId == 0 || entry.OwnerSessionId != callerSessionId))
            {
                throw new VivariumRpcException(
                    VivariumErrorCodes.SharedMemoryError,
                    $"リース '{leaseId}' を解放する所有権がありません。");
            }
            if (_leases.Remove(leaseId))
            {
                DecrementQuotaLocked(entry.OwnerSessionId, entry.ByteLength);
                entry.RefCount--;
                if (entry.RefCount == 0)
                {
                    removed = entry;
                }
            }
        }
        removed?.DisposeBacking();
        return true;
    }

    public void ReleaseSessionLeases(ulong sessionId)
    {
        if (sessionId == 0)
        {
            return;
        }
        List<LeaseEntry> toDispose = [];
        lock (_gate)
        {
            List<string> keys = [];
            foreach (KeyValuePair<string, LeaseEntry> kv in _leases)
            {
                if (kv.Value.OwnerSessionId == sessionId)
                {
                    keys.Add(kv.Key);
                }
            }
            foreach (string key in keys)
            {
                LeaseEntry entry = _leases[key];
                _leases.Remove(key);
                DecrementQuotaLocked(entry.OwnerSessionId, entry.ByteLength);
                entry.RefCount--;
                if (entry.RefCount == 0)
                {
                    toDispose.Add(entry);
                }
            }
        }
        foreach (LeaseEntry entry in toDispose)
        {
            entry.DisposeBacking();
        }
    }

    public void Dispose()
    {
        List<LeaseEntry> toDispose = [];
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            foreach (LeaseEntry entry in _leases.Values)
            {
                entry.RefCount--;
                if (entry.RefCount == 0)
                {
                    toDispose.Add(entry);
                }
            }
            _leases.Clear();
            _bytesBySession.Clear();
            _countBySession.Clear();
            _totalBytes = 0;
        }
        foreach (LeaseEntry entry in toDispose)
        {
            entry.DisposeBacking();
        }
        if (_posixShmDir is not null)
        {
            try
            {
                if (Directory.Exists(_posixShmDir) && !Directory.EnumerateFileSystemEntries(_posixShmDir).Any())
                {
                    Directory.Delete(_posixShmDir);
                }
            }
            catch (IOException)
            {
            }
        }
    }

    private LeaseEntry CreateLease(long byteLength, bool clientReadOnly, ulong ownerSessionId)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (ownerSessionId != 0)
            {
                int curCount = _countBySession.GetValueOrDefault(ownerSessionId);
                if (curCount >= _maxLeasesPerSession)
                {
                    throw new VivariumRpcException(
                        VivariumErrorCodes.SharedMemoryError,
                        $"セッションあたりの共有メモリリース上限（{_maxLeasesPerSession}）に達しました。");
                }
                if (_maxBytesPerSession > 0)
                {
                    long curBytes = _bytesBySession.GetValueOrDefault(ownerSessionId);
                    if (curBytes > _maxBytesPerSession - byteLength)
                    {
                        throw new VivariumRpcException(
                            VivariumErrorCodes.SharedMemoryError,
                            $"セッションあたりの共有メモリバイト上限（{_maxBytesPerSession}）を超えます。");
                    }
                }
            }

            if (_maxTotalBytes > 0 && _totalBytes > _maxTotalBytes - byteLength)
            {
                throw new VivariumRpcException(
                    VivariumErrorCodes.SharedMemoryError,
                    $"ホスト全体の共有メモリバイト上限（{_maxTotalBytes}）を超えます。");
            }

            string leaseId = RandomNumberGenerator.GetHexString(32, lowercase: true);
            string mapKind;
            string mapPath;
            MemoryMappedFile? mmf = null;
            MemoryMappedViewAccessor? accessor = null;
            byte* dataPtr = null;
            string? fileToDelete = null;

            if (byteLength == 0)
            {
                // OS の MemoryMappedFile と Python mmap は 0 バイト領域を拒否するため仮想リースとして登録します。
                mapKind = OperatingSystem.IsWindows() ? "win_named" : "file";
                mapPath = OperatingSystem.IsWindows()
                    ? $@"Local\vivarium-empty-{leaseId}"
                    : string.Empty;
            }
            else if (OperatingSystem.IsWindows())
            {
                mapKind = "win_named";
                mapPath = $@"Local\vivarium-{leaseId}";
                mmf = MemoryMappedFile.CreateNew(mapPath, byteLength, MemoryMappedFileAccess.ReadWrite);
                accessor = mmf.CreateViewAccessor(0, byteLength, MemoryMappedFileAccess.ReadWrite);
                byte* raw = null;
                accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref raw);
                dataPtr = raw + accessor.PointerOffset;
            }
            else
            {
                mapKind = "file";
                mapPath = Path.Combine(_posixShmDir!, $"shm-{leaseId}.bin");
                fileToDelete = mapPath;
                try
                {
                    var options = new FileStreamOptions
                    {
                        Mode = FileMode.CreateNew,
                        Access = FileAccess.ReadWrite,
                        Share = FileShare.ReadWrite | FileShare.Delete,
                        PreallocationSize = byteLength,
                        UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
                    };
                    using var fs = new FileStream(mapPath, options);
                    fs.SetLength(byteLength);
                    mmf = MemoryMappedFile.CreateFromFile(
                        fs,
                        mapName: null,
                        byteLength,
                        MemoryMappedFileAccess.ReadWrite,
                        HandleInheritability.None,
                        leaveOpen: false);
                    accessor = mmf.CreateViewAccessor(0, byteLength, MemoryMappedFileAccess.ReadWrite);
                    byte* raw = null;
                    accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref raw);
                    dataPtr = raw + accessor.PointerOffset;
                }
                catch
                {
                    accessor?.Dispose();
                    mmf?.Dispose();
                    TryDeleteFile(fileToDelete);
                    throw;
                }
            }

            var descriptor = new BlobRef(
                LeaseId: leaseId,
                MapKind: mapKind,
                MapPath: mapPath,
                OffsetBytes: 0,
                ByteLength: byteLength,
                ReadOnly: clientReadOnly,
                SessionOwned: ownerSessionId != 0);

            var entry = new LeaseEntry(descriptor, ownerSessionId, byteLength, mmf, accessor, dataPtr, fileToDelete);
            _leases[leaseId] = entry;
            _totalBytes += byteLength;
            if (ownerSessionId != 0)
            {
                _countBySession[ownerSessionId] = _countBySession.GetValueOrDefault(ownerSessionId) + 1;
                _bytesBySession[ownerSessionId] = _bytesBySession.GetValueOrDefault(ownerSessionId) + byteLength;
            }
            return entry;
        }
    }

    private void AddPin(LeaseEntry entry)
    {
        lock (_gate)
        {
            entry.RefCount++;
        }
    }

    private void ReleasePin(LeaseEntry entry)
    {
        bool shouldDispose = false;
        lock (_gate)
        {
            entry.RefCount--;
            if (entry.RefCount == 0)
            {
                shouldDispose = true;
            }
        }
        if (shouldDispose)
        {
            entry.DisposeBacking();
        }
    }

    private void DecrementQuotaLocked(ulong ownerSessionId, long byteLength)
    {
        _totalBytes = Math.Max(0, _totalBytes - byteLength);
        if (ownerSessionId == 0)
        {
            return;
        }
        if (_countBySession.TryGetValue(ownerSessionId, out int c))
        {
            if (c <= 1) _countBySession.Remove(ownerSessionId);
            else _countBySession[ownerSessionId] = c - 1;
        }
        if (_bytesBySession.TryGetValue(ownerSessionId, out long b))
        {
            long next = b - byteLength;
            if (next <= 0) _bytesBySession.Remove(ownerSessionId);
            else _bytesBySession[ownerSessionId] = next;
        }
    }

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

    private static void TryDeleteFile(string? path)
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

    private sealed class LeaseEntry
    {
        private readonly MemoryMappedFile? _mmf;
        private readonly MemoryMappedViewAccessor? _accessor;
        private readonly string? _fileToDelete;
        private int _backingDisposed;

        public LeaseEntry(
            BlobRef descriptor,
            ulong ownerSessionId,
            long byteLength,
            MemoryMappedFile? mmf,
            MemoryMappedViewAccessor? accessor,
            byte* dataPtr,
            string? fileToDelete)
        {
            Descriptor = descriptor;
            OwnerSessionId = ownerSessionId;
            ByteLength = byteLength;
            _mmf = mmf;
            _accessor = accessor;
            DataPtr = dataPtr;
            _fileToDelete = fileToDelete;
            RefCount = 1; // リーステーブル上の基本参照
        }

        public BlobRef Descriptor { get; }
        public ulong OwnerSessionId { get; }
        public long ByteLength { get; }
        public byte* DataPtr { get; }
        public int RefCount { get; set; }

        public void DisposeBacking()
        {
            if (Interlocked.Exchange(ref _backingDisposed, 1) != 0)
            {
                return;
            }
            if (_accessor is not null)
            {
                try
                {
                    _accessor.SafeMemoryMappedViewHandle.ReleasePointer();
                }
                catch (ObjectDisposedException)
                {
                }
                _accessor.Dispose();
            }
            _mmf?.Dispose();
            TryDeleteFile(_fileToDelete);
        }
    }
}
