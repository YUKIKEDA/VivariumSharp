using System.IO.MemoryMappedFiles;
using System.Security.Cryptography;

namespace VivariumSharp.SharedMemory;

/// <summary>
/// 「1 リース = 1 OS マッピング」方式でゼロコピー共有メモリとクォータ・参照カウントを管理します。
/// </summary>
internal sealed unsafe class SharedMemoryManager : IDisposable
{
    /// <summary>リーステーブルとクォータ辞書を保護するロック。</summary>
    private readonly object _gate = new();
    /// <summary>リース ID をキーとしたアクティブリース一覧。</summary>
    private readonly Dictionary<string, LeaseEntry> _leases = new(StringComparer.Ordinal);
    /// <summary>セッションごとの確保済み合計バイト数。</summary>
    private readonly Dictionary<ulong, long> _bytesBySession = new();
    /// <summary>セッションごとの確保済みリース件数。</summary>
    private readonly Dictionary<ulong, int> _countBySession = new();
    /// <summary>1 セッションあたりの最大リース件数。</summary>
    private readonly int _maxLeasesPerSession;
    /// <summary>1 セッションあたりの最大バイト数。</summary>
    private readonly long _maxBytesPerSession;
    /// <summary>ホスト全体の最大バイト数。</summary>
    private readonly long _maxTotalBytes;
    /// <summary>POSIX ファイルバックド共有メモリの配置ディレクトリ。</summary>
    private readonly string? _posixShmDir;
    /// <summary>このインスタンスが POSIX 共有メモリディレクトリを専有所有し、破棄時に削除すべきかどうか。</summary>
    private readonly bool _ownsPosixShmDir;
    /// <summary>現在確保済みのホスト全体バイト数。</summary>
    private long _totalBytes;
    /// <summary>破棄済みフラグ。</summary>
    private bool _disposed;

    /// <summary>クォータ設定と配置先ディレクトリを指定してマネージャーを初期化します。</summary>
    public SharedMemoryManager(
        int maxLeasesPerSession,
        long maxBytesPerSession,
        long maxTotalBytes,
        string? sharedMemoryDir,
        string instanceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);
        _maxLeasesPerSession = maxLeasesPerSession <= 0 ? VivariumHostOptions.DefaultMaxLeasesPerSession : maxLeasesPerSession;
        _maxBytesPerSession = maxBytesPerSession;
        _maxTotalBytes = maxTotalBytes;

        if (!OperatingSystem.IsWindows())
        {
            if (!string.IsNullOrWhiteSpace(sharedMemoryDir))
            {
                _posixShmDir = sharedMemoryDir;
                _ownsPosixShmDir = false;
            }
            else
            {
                // 同一プロセス内の複数ホストが互いの作業ディレクトリを削除しないよう instanceId ごとに分離します。
                _posixShmDir = Path.Combine(Path.GetTempPath(), $"vivarium-shm-{instanceId}");
                _ownsPosixShmDir = true;
            }
            EnsurePrivateDirectory(_posixShmDir);
        }
    }

    /// <summary>ホスト側ピン参照付きの <see cref="SharedBlob"/> を確保します。</summary>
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

    /// <summary>ホスト側ピン参照付きの型付き <see cref="SharedTensor{T}"/> を確保します。</summary>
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

    /// <summary>Python ゲスト要求に応じてテンソルリースを確保し記述子を返します。</summary>
    public TensorRef AllocGuestTensor(string dtype, long[] shape, bool clientReadOnly, ulong ownerSessionId)
    {
        int elemSize = TensorDtypes.GetElementSize(dtype);
        (long[] strides, long totalBytes) = TensorDtypes.ComputeContiguousLayout(shape, elemSize);
        LeaseEntry entry = CreateLease(totalBytes, clientReadOnly, ownerSessionId);
        return new TensorRef(entry.Descriptor, dtype, shape, strides);
    }

    /// <summary>Python ゲスト要求に応じてバイトバッファリースを確保し記述子を返します。</summary>
    public BlobRef AllocGuestBlob(long byteLength, bool clientReadOnly, ulong ownerSessionId)
    {
        if (byteLength < 0)
        {
            throw new VivariumRpcException(VivariumErrorCodes.SharedMemoryError, "バイト長は 0 以上である必要があります。");
        }
        LeaseEntry entry = CreateLease(byteLength, clientReadOnly, ownerSessionId);
        return entry.Descriptor;
    }

    /// <summary>既存リースを参照カウント加算してピン留めし、<see cref="SharedBlob"/> を返します。</summary>
    public SharedBlob PinLease(string leaseId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(leaseId);
        LeaseEntry entry = AcquirePin(leaseId);
        return new SharedBlob(entry.Descriptor, entry.DataPtr, entry.ByteLength, () => ReleasePin(entry));
    }

    /// <summary>既存リースの <see cref="BlobRef"/> スライスを境界検証してピン留めし、<see cref="SharedBlob"/> を返します。</summary>
    public SharedBlob PinBlob(BlobRef descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        LeaseEntry entry = AcquirePin(descriptor.LeaseId);
        long sliceLength = ResolveSlice(entry, descriptor, out byte* slicePtr);
        return new SharedBlob(descriptor, slicePtr, sliceLength, () => ReleasePin(entry));
    }

    /// <summary>既存リースを参照カウント加算してピン留めし、型付き <see cref="SharedTensor{T}"/> を返します。</summary>
    public SharedTensor<T> PinTensor<T>(TensorRef descriptor) where T : unmanaged
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        LeaseEntry entry = AcquirePin(descriptor.Blob.LeaseId);
        long sliceLength = ResolveSlice(entry, descriptor.Blob, out byte* slicePtr);
        return new SharedTensor<T>(descriptor, slicePtr, sliceLength, () => ReleasePin(entry));
    }

    /// <summary>指定リース ID の参照カウントをロック下で 1 加算してエントリを返します。</summary>
    private LeaseEntry AcquirePin(string leaseId)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_leases.TryGetValue(leaseId, out LeaseEntry? entry))
            {
                throw new VivariumRpcException(
                    VivariumErrorCodes.SharedMemoryError,
                    $"共有メモリリース '{leaseId}' が見つからないか、既に解放されています。");
            }
            entry.RefCount++;
            return entry;
        }
    }

    /// <summary>リース本体に対するスライス記述子のオフセットと長さを検証し、実ポインタを算出します。</summary>
    private long ResolveSlice(LeaseEntry entry, BlobRef slice, out byte* slicePtr)
    {
        if (slice.OffsetBytes < 0 || slice.ByteLength < 0
            || slice.OffsetBytes > entry.ByteLength
            || slice.ByteLength > entry.ByteLength - slice.OffsetBytes)
        {
            ReleasePin(entry);
            throw new VivariumRpcException(
                VivariumErrorCodes.SharedMemoryError,
                $"共有メモリスライス境界が不正です（offset={slice.OffsetBytes}, length={slice.ByteLength}, leaseLength={entry.ByteLength}）。");
        }
        slicePtr = entry.DataPtr is null ? null : entry.DataPtr + slice.OffsetBytes;
        return slice.ByteLength;
    }

    /// <summary>所有権を確認してリースの基本参照を解除します。</summary>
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

    /// <summary>切断されたセッションが所有するすべてのリースの基本参照を解放します。</summary>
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

    /// <summary>全リースの基本参照を解除し、空になった POSIX 作業ディレクトリを削除します。</summary>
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
        if (_posixShmDir is not null && _ownsPosixShmDir)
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

    /// <summary>クォータを検証し、新規 OS 共有メモリマッピング（0 バイト時は仮想エントリ）を作成します。</summary>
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
                EnsurePrivateDirectory(_posixShmDir!);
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

    /// <summary>リースのホストピン参照カウントを 1 加算します。</summary>
    private void AddPin(LeaseEntry entry)
    {
        lock (_gate)
        {
            entry.RefCount++;
        }
    }

    /// <summary>リースのピン参照カウントを 1 減算し、0 到達時に OS バッキングを解放します。</summary>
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

    /// <summary>ロック保持下で全体およびセッション別クォータ集計を減算します。</summary>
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

    /// <summary>POSIX 上で所有者専用の <c>0700</c> ディレクトリを作成します。</summary>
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

    /// <summary>ファイルバックド共有メモリファイルをベストエフォートで削除します。</summary>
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

    /// <summary>単一共有メモリースの OS バッキングハンドルと参照カウントを保持します。</summary>
    private sealed class LeaseEntry
    {
        /// <summary>メモリマップドファイル。</summary>
        private readonly MemoryMappedFile? _mmf;
        /// <summary>ビューアクセサ。</summary>
        private readonly MemoryMappedViewAccessor? _accessor;
        /// <summary>破棄時に削除する POSIX ファイルパス。</summary>
        private readonly string? _fileToDelete;
        /// <summary>二重解放防止フラグ。</summary>
        private int _backingDisposed;

        /// <summary>OS バッキングと初期基本参照（1）でエントリを初期化します。</summary>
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

        /// <summary>ワイヤ記述子。</summary>
        public BlobRef Descriptor { get; }
        /// <summary>所有セッション ID（ホスト所有時は 0）。</summary>
        public ulong OwnerSessionId { get; }
        /// <summary>論理バイト長。</summary>
        public long ByteLength { get; }
        /// <summary>マップされた先頭データポインタ。</summary>
        public byte* DataPtr { get; }
        /// <summary>テーブル基本参照とホストピン数の合計参照カウント。</summary>
        public int RefCount { get; set; }

        /// <summary>OS ビューポインタ解放・マッピング破棄・POSIX ファイル削除を 1 回だけ実行します。</summary>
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
