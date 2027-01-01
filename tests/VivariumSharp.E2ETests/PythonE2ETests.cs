using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json.Serialization;
using Xunit;

namespace VivariumSharp.E2ETests;

/// <summary>E2E 検証用列挙型。</summary>
public enum ItemKind
{
    /// <summary>基本要素。</summary>
    Alpha,
    /// <summary>拡張要素。</summary>
    [JsonStringEnumMemberName("beta_special")]
    Beta,
}

/// <summary>E2E 検証用エンティティ。</summary>
public sealed record Entity(int Id, string Name, double X, double Y, ItemKind Kind = ItemKind.Alpha);

/// <summary>E2E 検証用リッチデータ。</summary>
public sealed record RichData(
    long BigInt,
    ulong BigUInt,
    byte[] RawBytes,
    Guid Token,
    DateTimeOffset CreatedAt,
    TimeSpan Elapsed,
    IReadOnlyList<int?> Scores,
    IReadOnlyDictionary<string, byte[]> Blobs);

/// <summary>E2E 検証用ドメインエラー判別共用体。</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(EmptyName), "empty_name")]
[JsonDerivedType(typeof(NotFound), "not_found")]
public abstract record E2EError
{
    /// <summary>外部派生を禁止する非公開コンストラクタ。</summary>
    private E2EError() { }
    /// <summary>名前が空。</summary>
    public sealed record EmptyName() : E2EError;
    /// <summary>対象 ID 不在。</summary>
    public sealed record NotFound(int Id) : E2EError;
}

/// <summary>非 null 既定値を持つ Nullable フィールドの復元検証用 DTO。</summary>
public sealed record NullableDefaultDto(int? Limit = 10, string Tag = "def");

/// <summary>非 record の readonly struct 往復検証用型。</summary>
public readonly struct E2EVec2
{
    /// <summary>座標を指定して初期化します。</summary>
    public E2EVec2(double x, double y) { X = x; Y = y; }
    /// <summary>X 座標。</summary>
    public double X { get; }
    /// <summary>Y 座標。</summary>
    public double Y { get; }
}

/// <summary>計算プロパティ付き位置指定レコード往復検証用 DTO。</summary>
public sealed record E2EComputedDto(int Id, string Name)
{
    /// <summary>デシリアライズ対象外の計算プロパティ。</summary>
    public string Display => $"{Id}:{Name}";
}

/// <summary>継承 DTO の基底クラス。</summary>
public class E2EBaseDto
{
    /// <summary>基底クラスの識別子。</summary>
    public string BaseId { get; set; } = string.Empty;
}

/// <summary>継承 DTO の派生クラス。</summary>
public sealed class E2EDerivedDto : E2EBaseDto
{
    /// <summary>派生クラスのスコア。</summary>
    public int Score { get; set; }
}

/// <summary>全機能・敵対的適合テスト用の E2E ホスト契約。</summary>
[VivariumContract("e2e_app", EnvPrefix = "E2E_APP", AppFolder = "VivariumSharpE2E")]
[VivariumEvent("scene.entity_created", typeof(Entity), Summary = "エンティティ作成通知。")]
public sealed partial class E2EContract : IVivariumTransactionHandler
{
    /// <summary>エンティティ状態とスナップショットを保護するロック。</summary>
    private readonly object _gate = new();
    /// <summary>エンティティ ID 採番カウンタ。</summary>
    private int _nextId;
    /// <summary>現在のエンティティ一覧。</summary>
    private List<Entity> _entities = [];
    /// <summary>ロールバック用スナップショット。</summary>
    private (int NextId, List<Entity> Entities)? _snapshot;

    /// <summary>エンティティを作成してイベントをブロードキャストします。</summary>
    [VivariumCommand("scene.create_entity", Throws = typeof(E2EError))]
    public Entity CreateEntity(string name, double x = 0.0, double y = 0.0, ItemKind kind = ItemKind.Alpha)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new VivariumDomainException<E2EError>(new E2EError.EmptyName(), "name must not be empty");
        }
        Entity entity;
        lock (_gate)
        {
            _nextId++;
            entity = new Entity(_nextId, name, x, y, kind);
            _entities.Add(entity);
        }
        PublishSceneEntityCreated(entity);
        return entity;
    }

    /// <summary>ID でエンティティを取得します。</summary>
    [VivariumQuery("scene.get_entity", Throws = typeof(E2EError))]
    public Entity GetEntity(int id)
    {
        lock (_gate)
        {
            return _entities.FirstOrDefault(e => e.Id == id)
                ?? throw new VivariumDomainException<E2EError>(new E2EError.NotFound(id), "not found");
        }
    }

    /// <summary>登録済みエンティティ一覧を返します。</summary>
    [VivariumQuery("scene.list_entities")]
    public List<Entity> ListEntities()
    {
        lock (_gate)
        {
            return [.. _entities];
        }
    }

    /// <summary>リッチ型をエコーバックします。</summary>
    [VivariumQuery("scene.echo_rich")]
    [SuppressMessage("Performance", "CA1822", Justification = "VivariumSharp RPC ハンドラはインスタンスメソッドである必要があります。")]
    public RichData EchoRich(RichData data) => data;

    /// <summary>進捗通知と協調キャンセルに対応する低速タスク。</summary>
    [VivariumQuery("scene.slow_task")]
    public async Task<int> SlowTaskAsync(
        int steps,
        int stepMs,
        IProgress<VivariumProgress> progress,
        CancellationToken ct)
    {
        using CancellationTokenRegistration reg = ct.Register(() => Interlocked.Increment(ref _cancelledCount));
        for (int i = 1; i <= steps; i++)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(stepMs, ct).ConfigureAwait(false);
            progress.Report(new VivariumProgress((double)i / steps, $"step {i}"));
        }
        return steps;
    }

    /// <summary>非 null 既定値を持つ Nullable 引数の None 往復を検証します。</summary>
    [VivariumQuery("edge.echo_nullable")]
    [SuppressMessage("Performance", "CA1822", Justification = "VivariumSharp RPC ハンドラはインスタンスメソッドである必要があります。")]
    public int? EchoNullable(int? limit = 10) => limit;

    /// <summary>非 null 既定値を持つ Nullable DTO の往復を検証します。</summary>
    [VivariumQuery("edge.echo_dto_default")]
    [SuppressMessage("Performance", "CA1822", Justification = "VivariumSharp RPC ハンドラはインスタンスメソッドである必要があります。")]
    public NullableDefaultDto EchoDtoDefault(NullableDefaultDto dto) => dto;

    /// <summary>Python 予約引数名衝突のエスケープ往復を検証します。</summary>
    [VivariumQuery("edge.reserved_args")]
    [SuppressMessage("Performance", "CA1822", Justification = "VivariumSharp RPC ハンドラはインスタンスメソッドである必要があります。")]
    public string ReservedArgs(int timeout = 30, string onProgress = "ok", string self = "me") =>
        $"{timeout}:{onProgress}:{self}";

    /// <summary>非 record readonly struct の往復を検証します。</summary>
    [VivariumQuery("edge.echo_vec2")]
    [SuppressMessage("Performance", "CA1822", Justification = "VivariumSharp RPC ハンドラはインスタンスメソッドである必要があります。")]
    public E2EVec2 EchoVec2(E2EVec2 v) => v;

    /// <summary>計算プロパティ付き位置指定 record の往復を検証します。</summary>
    [VivariumQuery("edge.echo_computed")]
    [SuppressMessage("Performance", "CA1822", Justification = "VivariumSharp RPC ハンドラはインスタンスメソッドである必要があります。")]
    public E2EComputedDto EchoComputed(E2EComputedDto dto) => dto;

    /// <summary>クラス継承 DTO の往復を検証します。</summary>
    [VivariumQuery("edge.echo_derived")]
    [SuppressMessage("Performance", "CA1822", Justification = "VivariumSharp RPC ハンドラはインスタンスメソッドである必要があります。")]
    public E2EDerivedDto EchoDerived(E2EDerivedDto dto) => dto;

    /// <summary>現在までに観測された協調キャンセル発火回数を返します。</summary>
    [VivariumQuery("edge.cancelled_count")]
    public int GetCancelledCount() => Volatile.Read(ref _cancelledCount);

    /// <summary>指定サイズの共有メモリバイトバッファを確保して先頭バイトを埋めます。</summary>
    [VivariumCommand("shm.alloc_blob")]
    [SuppressMessage("Performance", "CA1822", Justification = "VivariumSharp RPC ハンドラはインスタンスメソッドである必要があります。")]
    public BlobRef AllocBlob(VivariumRequestContext ctx, int byteLength, byte fill, bool readOnly = false)
    {
        using SharedBlob blob = ctx.AllocBlob(byteLength, clientReadOnly: readOnly);
        blob.AsSpan().Fill(fill);
        return blob.Descriptor;
    }

    /// <summary>指定形状の 2D float32 共有メモリテンソルを確保して連番で埋めます。</summary>
    [VivariumCommand("shm.alloc_tensor2d")]
    [SuppressMessage("Performance", "CA1822", Justification = "VivariumSharp RPC ハンドラはインスタンスメソッドである必要があります。")]
    public TensorRef AllocTensor2D(VivariumRequestContext ctx, int rows, int cols, bool readOnly = false)
    {
        using SharedTensor<float> tensor = ctx.AllocTensor<float>([rows, cols], clientReadOnly: readOnly);
        Span<float> span = tensor.AsSpan();
        for (int i = 0; i < span.Length; i++)
        {
            span[i] = i + 0.5f;
        }
        return tensor.Descriptor;
    }

    /// <summary>テンソル全要素の総和をゼロコピー計算します。</summary>
    [VivariumQuery("shm.sum_tensor")]
    [SuppressMessage("Performance", "CA1822", Justification = "VivariumSharp RPC ハンドラはインスタンスメソッドである必要があります。")]
    public double SumTensor(VivariumRequestContext ctx, TensorRef tensor)
    {
        using SharedTensor<float> view = ctx.PinTensor<float>(tensor);
        double sum = 0.0;
        foreach (float v in view.AsReadOnlySpan())
        {
            sum += v;
        }
        return sum;
    }

    /// <summary>ロールバック発生回数を保持する内部カウンタ。</summary>
    private int _rollbackCount;

    /// <summary>協調キャンセル発火回数を保持する内部カウンタ。</summary>
    private int _cancelledCount;

    /// <summary>ロールバック履歴カウンター。</summary>
    public int RollbackCount => Volatile.Read(ref _rollbackCount);

    /// <summary>協調キャンセル発火回数。</summary>
    public int CancelledCount => Volatile.Read(ref _cancelledCount);

    /// <inheritdoc />
    public async Task BeginAsync(ulong txId, string label, CancellationToken cancellationToken)
    {
        if (string.Equals(label, "SlowBeginTx", StringComparison.Ordinal))
        {
            // キャンセルを無視して必ず成功応答を返すことで、__aenter__ 中断との入れ違い開始を再現する。
            await Task.Delay(120, CancellationToken.None).ConfigureAwait(false);
        }
        lock (_gate)
        {
            _snapshot = (_nextId, [.. _entities]);
        }
    }

    /// <inheritdoc />
    public Task CommitAsync(ulong txId, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            _snapshot = null;
        }
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task RollbackAsync(ulong txId, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_snapshot is { } snap)
            {
                _nextId = snap.NextId;
                _entities = [.. snap.Entities];
                _snapshot = null;
            }
            Interlocked.Increment(ref _rollbackCount);
        }
        return Task.CompletedTask;
    }
}

/// <summary>Python 組み込み型名シャドウ検証用の DTO。</summary>
#pragma warning disable CA1720
public sealed record BuiltinShadowDto(string Int, int Float, bool Str);

/// <summary>Python 組み込み型名シャドウ検証用の契約。</summary>
[VivariumContract("builtin_shadow")]
public sealed partial class BuiltinShadowContract
{
    /// <summary>組み込み int 同名メソッド検証。</summary>
    [SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "RPC 契約メソッド。")]
    [VivariumQuery("ns.int")]
    public int IntMethod(int value, string @int = "ok") => value + @int.Length;

    /// <summary>組み込み float 同名トップレベルメソッド検証。</summary>
    [SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "RPC 契約メソッド。")]
    [VivariumQuery("float")]
    public BuiltinShadowDto FloatMethod(BuiltinShadowDto dto, double @float = 1.5) => dto;

    /// <summary>組み込み str 同名メソッド検証。</summary>
    [SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "RPC 契約メソッド。")]
    [VivariumQuery("ns.str")]
    public bool StrMethod(bool flag, double ratio) => flag && ratio > 0;

    /// <summary>組み込み object 同名トップレベルメソッド検証。</summary>
    [SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "RPC 契約メソッド。")]
    [VivariumQuery("object")]
    public string ObjectMethod(string label = "builtins.str") => label;
}
#pragma warning restore CA1720

/// <summary>組み合わせ E2E 検証用の列挙型（同一値エイリアス付き）。</summary>
public enum ComboAliasMode
{
    /// <summary>通常モード。</summary>
    Normal = 0,
    /// <summary>通常モードの別名。</summary>
#pragma warning disable CA1069
    Default = 0,
#pragma warning restore CA1069
    /// <summary>高精度モード。</summary>
    [JsonStringEnumMemberName("high_precision")]
    HighPrecision = 1,
}

/// <summary>組み合わせ E2E 検証用の非レコード readonly struct。</summary>
public readonly struct ComboVec2
{
    /// <summary>2D ベクトルを初期化します。</summary>
    public ComboVec2(double x, double y)
    {
        X = x;
        Y = y;
    }

    /// <summary>X 成分。</summary>
    public double X { get; }

    /// <summary>Y 成分。</summary>
    public double Y { get; }
}

/// <summary>組み合わせ E2E 検証用の判別共用体基底レコード。</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(ComboLeaf), "leaf")]
public abstract record ComboNode(string Code);

/// <summary>組み合わせ E2E 検証用の判別共用体派生レコード。</summary>
public sealed record ComboLeaf(string Code, decimal Value, string @event) : ComboNode(Code);

/// <summary>組み合わせ E2E 検証用の複合 DTO。</summary>
public sealed record ComboPayload(
    string ToWire,
    string FromWire,
    decimal Amount,
    Dictionary<string, List<decimal>> NestedDec,
    ComboVec2 Point,
    ComboNode Node,
    ComboAliasMode Mode = ComboAliasMode.Normal);

/// <summary>組み合わせ E2E 検証用の契約クラス。</summary>
[VivariumContract("combo_e2e")]
public sealed partial class ComboE2EContract
{
    /// <summary>複合 DTO を往復させ、既定値・nullable 明示 null・予約名を検証します。</summary>
    [SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "RPC 契約のインスタンスメソッドとして公開する。")]
    [VivariumQuery("combo.roundtrip")]
    public ComboPayload RoundTrip(
        ComboPayload input,
        Guid marker = default,
        int? limit = 10,
        List<byte[]?>? chunks = null) =>
        limit is null ? input with { Amount = -input.Amount } : input;
}

/// <summary>
/// 実 Python 3.15 サブプロセスを起動して全機能と敵対的適合ケースを検証する E2E テストスイートです。
/// </summary>
public sealed class PythonE2ETests : IDisposable
{
    /// <summary>生成 SDK と一時スクリプトを配置する作業ディレクトリ。</summary>
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"viv_e2e_{Guid.NewGuid():N}");

    /// <summary>E2E テスト用の Python SDK を一時ディレクトリへ出力します。</summary>
    public PythonE2ETests()
    {
        Directory.CreateDirectory(_tempDir);
        E2EContract.ExportPythonSdk(_tempDir);
    }

    /// <summary>テスト用一時ディレクトリを削除します。</summary>
    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch (IOException) { }
    }

    /// <summary>インライン Python コードを一時ファイルへ書いて監視実行します。</summary>
    private async Task<VivariumScriptResult> RunPyInlineAsync(
        VivariumHost host,
        string code,
        Dictionary<string, string?>? extraEnv = null,
        TimeSpan? timeout = null)
    {
        string script = Path.Combine(_tempDir, $"test_{Guid.NewGuid():N}.py");
        await File.WriteAllTextAsync(script, code);
        return await host.RunScriptAsync(new VivariumScriptOptions
        {
            ScriptPath = script,
            SdkDirectory = _tempDir,
            Timeout = timeout ?? TimeSpan.FromSeconds(30),
            Environment = extraEnv,
        });
    }

    /// <summary>同期 / asyncio の全型往復・エラー・イベント・進捗・キャンセルを検証します。</summary>
    [Fact]
    public async Task SyncAndAsync_FullRoundtrip_TypesErrorsEventsProgressAndCancel()
    {
        var contract = new E2EContract();
        await using VivariumHost host = contract.CreateHost(new VivariumHostOptions { WindowTitle = "E2E Roundtrip" });
        host.Start();

        VivariumScriptResult res = await RunPyInlineAsync(host, """
            import asyncio
            import concurrent.futures
            import e2e_app

            def run_sync():
                with e2e_app.connect() as app:
                    ev = []
                    app.add_event_listener(lambda t, p: ev.append((t, p.name)) if isinstance(p, e2e_app.Entity) else None)
                    e1 = app.scene.create_entity(name="A", x=1.5, y=2.5, kind=e2e_app.ItemKind.BETA)
                    assert e1.kind == e2e_app.ItemKind.BETA
                    assert app.scene.get_entity(id=e1.id).name == "A"

                    # ドメインエラー（空バリアント & フィールド付きバリアント）
                    try:
                        app.scene.create_entity(name="  ")
                        raise AssertionError("expected EmptyName")
                    except e2e_app.E2EErrorError as ex:
                        assert isinstance(ex.detail, e2e_app.E2EErrorEmptyName)
                    try:
                        app.scene.get_entity(id=999)
                        raise AssertionError("expected NotFound")
                    except e2e_app.E2EErrorError as ex:
                        assert isinstance(ex.detail, e2e_app.E2EErrorNotFound) and ex.detail.id == 999

                    # リッチ型ラウンドトリップ（64-bit 整数・Base64・Guid・DateTimeOffset・TimeSpan）
                    rd = e2e_app.RichData(
                        big_int=9223372036854775807,
                        big_u_int=18446744073709551615,
                        raw_bytes=b"\x00\x01\x02\xff",
                        token="11111111-2222-3333-4444-555555555555",
                        created_at="2026-12-31T08:00:00.0000000+00:00",
                        elapsed=3.75,
                        scores=[10, None, 30],
                        blobs={"a": b"xyz"},
                    )
                    echoed = app.scene.echo_rich(data=rd)
                    assert echoed.big_int == 9223372036854775807
                    assert echoed.big_u_int == 18446744073709551615
                    assert echoed.raw_bytes == b"\x00\x01\x02\xff"
                    assert echoed.blobs == {"a": b"xyz"}

                    # 進捗通知
                    progs = []
                    assert app.scene.slow_task(steps=3, step_ms=10, on_progress=lambda p, m: progs.append(p)) == 3
                    assert progs and progs[-1] == 1.0

                    # 協調キャンセル
                    try:
                        app.scene.slow_task(steps=50, step_ms=25, timeout=0.05)
                        raise AssertionError("expected timeout")
                    except concurrent.futures.TimeoutError:
                        pass

                    # イベント受信（poll_event + 型付きペイロード検証）
                    polled = app.poll_event(timeout=2.0)
                    assert polled is not None and polled[0] == e2e_app.Events.SCENE_ENTITY_CREATED
                    assert isinstance(polled[1], e2e_app.Entity) and polled[1].name == "A"

            async def run_async():
                async with await e2e_app.connect_async() as app:
                    ping = await app.ping()
                    assert ping["packageName"] == "e2e_app"
                    items = await app.scene.list_entities()
                    assert len(items) == 1
                    async with app.transaction("AsyncBatch"):
                        await app.scene.create_entity(name="B")
                    items = await app.scene.list_entities()
                    assert len(items) == 2

            run_sync()
            asyncio.run(run_async())
            print("ROUNDTRIP_OK")
            """);
        Assert.True(res.ExitCode == 0, $"Exit={res.ExitCode}\nSTDOUT={res.StandardOutput}\nSTDERR={res.StandardError}");
        Assert.Contains("ROUNDTRIP_OK", res.StandardOutput);
    }

    /// <summary>NumPy なし環境でのゼロコピー Blob / Tensor および DLPack PyCapsule を検証します。</summary>
    [Fact]
    public async Task SharedMemory_ZeroCopyAndDlPackPyCapsule_WorkWithoutNumpy()
    {
        var contract = new E2EContract();
        await using VivariumHost host = contract.CreateHost();
        host.Start();

        VivariumScriptResult res = await RunPyInlineAsync(host, """
            import ctypes
            import gc
            import e2e_app

            _PyCapsule_GetPointer = ctypes.pythonapi.PyCapsule_GetPointer
            _PyCapsule_GetPointer.argtypes = [ctypes.py_object, ctypes.c_char_p]
            _PyCapsule_GetPointer.restype = ctypes.c_void_p

            class _DLDevice(ctypes.Structure):
                _fields_ = [("device_type", ctypes.c_int32), ("device_id", ctypes.c_int32)]
            class _DLDataType(ctypes.Structure):
                _fields_ = [("code", ctypes.c_uint8), ("bits", ctypes.c_uint8), ("lanes", ctypes.c_uint16)]
            class _DLTensor(ctypes.Structure):
                _fields_ = [
                    ("data", ctypes.c_void_p), ("device", _DLDevice), ("ndim", ctypes.c_int32),
                    ("dtype", _DLDataType), ("shape", ctypes.POINTER(ctypes.c_int64)),
                    ("strides", ctypes.POINTER(ctypes.c_int64)), ("byte_offset", ctypes.c_uint64),
                ]
            class _DLManagedTensor(ctypes.Structure):
                pass
            _DeleterFn = ctypes.CFUNCTYPE(None, ctypes.POINTER(_DLManagedTensor))
            _DLManagedTensor._fields_ = [("dl_tensor", _DLTensor), ("manager_ctx", ctypes.c_void_p), ("deleter", _DeleterFn)]

            with e2e_app.connect() as app:
                # 1. Blob ゼロコピー読み書き
                bref = app.shm.alloc_blob(byte_length=16, fill=7)
                with app.open_blob(bref) as blob:
                    assert blob.read_bytes() == bytes([7] * 16)
                    blob.write_bytes(b"hello!")
                    blob.flush()

                # 2. 読み取り専用 Blob 保護
                ro_ref = app.shm.alloc_blob(byte_length=8, fill=3, read_only=True)
                with app.open_blob(ro_ref) as ro:
                    try:
                        ro.write_bytes(b"bad")
                        raise AssertionError("expected read-only error")
                    except e2e_app.VivariumSharedMemoryError:
                        pass

                # 3. 2D Tensor memoryview + DLPack PyCapsule 生ポインタ検証
                tref = app.shm.alloc_tensor2d(rows=2, cols=3)
                assert abs(app.shm.sum_tensor(tensor=tref) - 18.0) < 1e-6
                with app.open_tensor(tref) as t:
                    assert t.__dlpack_device__() == (1, 0)
                    cap = t.__dlpack__()
                    ptr = _PyCapsule_GetPointer(cap, b"dltensor")
                    managed = ctypes.cast(ptr, ctypes.POINTER(_DLManagedTensor)).contents
                    assert managed.dl_tensor.ndim == 2
                    assert managed.dl_tensor.dtype.code == 2 and managed.dl_tensor.dtype.bits == 32
                    # DLPack のデータポインタから直接 float[0] を書き換えてホスト側で確認
                    floats = ctypes.cast(managed.dl_tensor.data, ctypes.POINTER(ctypes.c_float))
                    floats[0] = 100.5
                    # deleter 解放 + 未消費 capsule の GC テスト
                    del cap
                    gc.collect()
                    t.flush()
                    assert abs(app.shm.sum_tensor(tensor=tref) - 118.0) < 1e-6

                # 4. ゲスト側 alloc_tensor -> ホスト側 PinTensor
                with app.alloc_tensor((2, 2), dtype="f32") as gt:
                    mv = gt.as_memoryview()
                    mv[0, 0] = 1.0
                    mv[0, 1] = 2.0
                    mv[1, 0] = 3.0
                    mv[1, 1] = 4.0
                    del mv
                    gt.flush()
                    assert abs(app.shm.sum_tensor(tensor=gt.ref) - 10.0) < 1e-6

            print("SHM_DLPACK_OK")
            """);
        Assert.True(res.ExitCode == 0, $"Exit={res.ExitCode}\nSTDOUT={res.StandardOutput}\nSTDERR={res.StandardError}");
        Assert.Contains("SHM_DLPACK_OK", res.StandardOutput);
    }

    /// <summary>バッチ失敗・アイドルタイムアウト・サブプロセス強制終了時の自動ロールバックを検証します。</summary>
    [Fact]
    public async Task Transactions_BatchRollback_IdleTimeoutRollback_AndAbruptKillRollback()
    {
        var contract = new E2EContract();
        await using VivariumHost host = contract.CreateHost(new VivariumHostOptions
        {
            AllowInteractiveTransactions = true,
            InteractiveTransactionTimeout = TimeSpan.FromMilliseconds(250),
        });
        host.Start();

        // 1. Batch rollback & idle-timeout interactive rollback
        VivariumScriptResult txRes = await RunPyInlineAsync(host, """
            import time
            import e2e_app

            with e2e_app.connect() as app:
                # Batch 途中失敗で -32004 ロールバック
                try:
                    with app.transaction("FailBatch"):
                        app.scene.create_entity(name="BeforeFail")
                        app.scene.create_entity(name="   ")
                except e2e_app.VivariumTransactionError as ex:
                    assert ex.code == -32004
                assert app.scene.list_entities() == []

                # Interactive 明示ロールバック
                try:
                    with app.transaction("ManualRollback", interactive=True):
                        app.scene.create_entity(name="Temp")
                        assert len(app.scene.list_entities()) == 1
                        raise RuntimeError("abort")
                except RuntimeError:
                    pass
                assert app.scene.list_entities() == []

                # Interactive アイドルタイムアウト自動ロールバック & タイムアウト後の後続要求拒否 (-32004)
                with e2e_app.connect() as tx_app:
                    try:
                        with tx_app.transaction("IdleTx", interactive=True):
                            tx_app.scene.create_entity(name="WillTimeout")
                            time.sleep(0.55)
                            try:
                                tx_app.scene.create_entity(name="AfterTimeout")
                                raise AssertionError("expected TransactionAborted after idle timeout")
                            except e2e_app.VivariumTransactionError as ex:
                                assert ex.code == -32004
                            raise RuntimeError("user-error-after-timeout")
                    except RuntimeError as ex:
                        assert str(ex) == "user-error-after-timeout"
                assert app.scene.list_entities() == []

                # 実行時間 > InteractiveTransactionTimeout の処理中でも誤タイムアウトしないこと
                with e2e_app.connect() as busy_app:
                    try:
                        with busy_app.transaction("BusyTx", interactive=True):
                            busy_app.scene.create_entity(name="KeepAlive")
                            busy_app.scene.slow_task(steps=2, step_ms=220)
                            assert len(busy_app.scene.list_entities()) == 1
                            raise RuntimeError("cleanup-keepalive")
                    except RuntimeError as ex:
                        assert str(ex) == "cleanup-keepalive"
                assert app.scene.list_entities() == []

            print("TX_OK")
            """);
        Assert.True(txRes.ExitCode == 0, txRes.StandardError);
        Assert.Contains("TX_OK", txRes.StandardOutput);

        // 2. 対話型トランザクション中に Python プロセスを強制終了 -> 自動ロールバック検証
        string killerScript = Path.Combine(_tempDir, "abrupt_kill.py");
        await File.WriteAllTextAsync(killerScript, """
            import os
            import e2e_app

            with e2e_app.connect() as app:
                app._conn.begin_tx("CrashTx", interactive=True)
                app.scene.create_entity(name="LostOnCrash")
                os._exit(99)
            """);
        VivariumScriptResult crashRes = await host.RunScriptAsync(new VivariumScriptOptions
        {
            ScriptPath = killerScript,
            SdkDirectory = _tempDir,
            Timeout = TimeSpan.FromSeconds(15),
        });
        Assert.Equal(99, crashRes.ExitCode);

        // 切断後ロールバック完了を待って別セッションが即座に排他ゲートを取得できることを確認
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline && contract.ListEntities().Count != 0)
        {
            await Task.Delay(25);
        }
        Assert.Empty(contract.ListEntities());
        Assert.True(contract.RollbackCount >= 3);
    }

    /// <summary>セッションディスカバリのフィルタリングと認証拒否（-32001）を検証します。</summary>
    [Fact]
    public async Task DiscoveryAndSecurity_FiltersAndAuthRejection()
    {
        string discDir = Path.Combine(_tempDir, "disc");
        var contract = new E2EContract();
        await using VivariumHost host = contract.CreateHost(new VivariumHostOptions
        {
            WindowTitle = "UniqueTitleXYZ",
            EnableSessionDiscovery = true,
            SessionDiscoveryBaseDir = discDir,
            MaxConcurrentSessions = 2,
        });
        host.Start();

        VivariumScriptResult res = await RunPyInlineAsync(host, """
            import json
            import os
            import e2e_app
            from e2e_app import _runtime

            d = os.environ["DISC_DIR"]
            sessions = e2e_app.discover_sessions(window_title="UniqueTitleXYZ", session_base_dir=d)
            assert len(sessions) == 1
            assert e2e_app.discover_sessions(window_title="NoSuchWindow", session_base_dir=d) == []

            with e2e_app.connect(session_base_dir=d) as app:
                assert app.ping()["windowTitle"] == "UniqueTitleXYZ"

            # 不正トークン拒否 (-32001)
            try:
                e2e_app.connect(endpoint=sessions[0]["endpoint"], token="bad_token")
                raise AssertionError("expected auth error")
            except e2e_app.VivariumAuthError as ex:
                assert ex.code == -32001

            # 未認証状態での他メソッド呼び出し拒否 (-32001)
            t = _runtime._open_transport(sessions[0]["endpoint"])
            try:
                body = json.dumps({"jsonrpc": "2.0", "id": 1, "method": "rpc.ping", "params": {}}).encode("utf-8")
                t.write_all(f"Content-Length: {len(body)}\r\n\r\n".encode("ascii") + body)
                raw = _runtime._read_lsp_frame(t, bytearray())
                msg = json.loads(raw.decode("utf-8"))
                assert msg["error"]["code"] == -32001
            finally:
                t.close()

            print("DISCOVERY_SEC_OK")
            """, new Dictionary<string, string?>
        {
            ["E2E_APP_PIPE"] = null,
            ["E2E_APP_TOKEN"] = null,
            ["DISC_DIR"] = discDir,
        });
        Assert.True(res.ExitCode == 0, $"STDOUT={res.StandardOutput}\nSTDERR={res.StandardError}");
        Assert.Contains("DISCOVERY_SEC_OK", res.StandardOutput);
    }

    /// <summary>6 種の敵対的適合シナリオ（パイプライン順序・キャンセル衝突・重複 ID・滞留購読者・再入 RPC・0 バイト上限）を検証します。</summary>
    [Fact]
    public async Task AdversarialConformance_AllSixInvariantsHold()
    {
        var contract = new E2EContract();
        await using VivariumHost host = contract.CreateHost(new VivariumHostOptions { AllowInteractiveTransactions = true });
        host.Start();

        VivariumScriptResult res = await RunPyInlineAsync(host, """
            import concurrent.futures
            import json
            import os
            import queue
            import threading
            import time
            import e2e_app
            from e2e_app import _runtime

            EP = os.environ["E2E_APP_PIPE"]
            TOK = os.environ["E2E_APP_TOKEN"]

            def enc(obj):
                b = json.dumps(obj).encode("utf-8")
                return f"Content-Length: {len(b)}\r\n\r\n".encode("ascii") + b

            def raw_hs():
                t = _runtime._open_transport(EP)
                buf = bytearray()
                t.write_all(enc({"jsonrpc": "2.0", "id": 1, "method": "rpc.handshake", "params": {"protocolVersion": _runtime.PROTOCOL_VERSION, "token": TOK}}))
                raw = _runtime._read_lsp_frame(t, buf)
                assert "result" in json.loads(raw.decode("utf-8"))
                return t, buf

            # 1. Interactive tx パイプライン送信の厳密 FIFO 順
            t, buf = raw_hs()
            try:
                t.write_all(enc({"jsonrpc": "2.0", "id": 10, "method": "rpc.tx.begin", "params": {"label": "PipeTx"}}))
                assert "result" in json.loads(_runtime._read_lsp_frame(t, buf).decode("utf-8"))
                burst = b"".join([
                    enc({"jsonrpc": "2.0", "id": 11, "method": "scene.create_entity", "params": {"name": "P1"}}),
                    enc({"jsonrpc": "2.0", "id": 12, "method": "scene.list_entities", "params": {}}),
                    enc({"jsonrpc": "2.0", "id": 13, "method": "scene.create_entity", "params": {"name": "P2"}}),
                    enc({"jsonrpc": "2.0", "id": 14, "method": "scene.list_entities", "params": {}}),
                    enc({"jsonrpc": "2.0", "id": 15, "method": "rpc.tx.commit", "params": {}}),
                ])
                t.write_all(burst)
                replies = {}
                while len(replies) < 5:
                    msg = json.loads(_runtime._read_lsp_frame(t, buf).decode("utf-8"))
                    if msg.get("id") in {11, 12, 13, 14, 15}:
                        replies[msg["id"]] = msg
                assert [e["name"] for e in replies[12]["result"]] == ["P1"]
                assert [e["name"] for e in replies[14]["result"]] == ["P1", "P2"]
                assert "result" in replies[15]
            finally:
                t.close()

            # 2. 48 並列の完了 vs キャンセル衝突ストーム
            with e2e_app.connect() as app:
                def worker(i):
                    try:
                        if i % 3 == 0:
                            app.scene.slow_task(steps=1, step_ms=15, timeout=0.015)
                        elif i % 3 == 1:
                            app.scene.slow_task(steps=2, step_ms=8, timeout=0.016)
                        else:
                            app.scene.slow_task(steps=1, step_ms=4)
                    except (concurrent.futures.TimeoutError, e2e_app.VivariumCancelledError):
                        pass
                with concurrent.futures.ThreadPoolExecutor(max_workers=8) as pool:
                    for f in [pool.submit(worker, i) for i in range(48)]:
                        f.result(timeout=15.0)
                assert app.ping()["packageName"] == "e2e_app"

            # 3. 重複 in-flight wire id の -32600 拒否
            t, buf = raw_hs()
            try:
                t.write_all(enc({"jsonrpc": "2.0", "id": 99, "method": "scene.slow_task", "params": {"steps": 40, "stepMs": 25}}))
                time.sleep(0.05)
                t.write_all(enc({"jsonrpc": "2.0", "id": 99, "method": "scene.list_entities", "params": {}}))
                t.write_all(enc({"jsonrpc": "2.0", "method": "$/cancelRequest", "params": {"id": 99}}))
                dup_seen = False
                orig_done = False
                while not (dup_seen and orig_done):
                    msg = json.loads(_runtime._read_lsp_frame(t, buf).decode("utf-8"))
                    if msg.get("id") == 99 and "error" in msg:
                        if msg["error"]["code"] == -32600: dup_seen = True
                        elif msg["error"]["code"] == -32003: orig_done = True
                    elif msg.get("id") == 99 and "result" in msg:
                        orig_done = True
                assert dup_seen and orig_done
            finally:
                t.close()

            # 4. 滞留購読者が健全な購読者の 200 件ブロードキャストを止めない
            wedged, _ = raw_hs()
            try:
                with e2e_app.connect() as healthy:
                    rec = 0
                    lk = threading.Lock()
                    def on_ev(topic, _p):
                        global rec
                        if topic == e2e_app.Events.SCENE_ENTITY_CREATED:
                            with lk: rec += 1
                    healthy.add_event_listener(on_ev)
                    t0 = time.monotonic()
                    for i in range(200):
                        healthy.scene.create_entity(name=f"E{i}")
                    assert time.monotonic() - t0 < 15.0
                    dl = time.monotonic() + 5.0
                    while time.monotonic() < dl:
                        with lk:
                            if rec >= 200: break
                        time.sleep(0.02)
                    assert rec >= 200, rec
            finally:
                wedged.close()

            # 5. on_event / on_progress コールバック内からの同期 RPC 非デッドロック
            with e2e_app.connect() as app:
                ev_ok = []
                done = threading.Event()
                app.add_event_listener(lambda topic, _p: (ev_ok.append(app.ping()["packageName"]), done.set()) if topic == e2e_app.Events.SCENE_ENTITY_CREATED else None)
                app.scene.create_entity(name="CbItem")
                assert done.wait(timeout=5.0) and ev_ok == ["e2e_app"]
                prog_ok = []
                app.scene.slow_task(steps=2, step_ms=15, on_progress=lambda _p, _m: prog_ok.append(len(app.scene.list_entities())))
                assert prog_ok

            # 6. 0 バイト SHM 1024 リース上限と解放後の回復
            with e2e_app.connect() as app:
                blobs = [app.alloc_blob(0) for _ in range(1024)]
                try:
                    try:
                        app.alloc_blob(0)
                        raise AssertionError("expected quota error")
                    except e2e_app.VivariumSharedMemoryError as ex:
                        assert ex.code == -32005
                finally:
                    for b in blobs[:16]: b.close()
                r = app.alloc_blob(0)
                try:
                    assert r.ref.byte_length == 0
                finally:
                    r.close()
                    for b in blobs[16:]: b.close()

            print("ADVERSARIAL_ALL_6_OK")
            """, timeout: TimeSpan.FromSeconds(60));
        Assert.True(res.ExitCode == 0, $"Exit={res.ExitCode}\nSTDOUT={res.StandardOutput}\nSTDERR={res.StandardError}");
        Assert.Contains("ADVERSARIAL_ALL_6_OK", res.StandardOutput);
    }

    /// <summary>複数セッション接続時の対話型トランザクション非デッドロックと、AsyncClient 並行タスク隔離、SpawnScript クリーンアップを検証します。</summary>
    [Fact]
    public async Task MultiSessionInteractiveTx_AsyncContextVarIsolation_AndSpawnCleanup()
    {
        var contract = new E2EContract();
        await using VivariumHost host = contract.CreateHost(new VivariumHostOptions
        {
            AllowInteractiveTransactions = true,
            InteractiveTransactionTimeout = TimeSpan.FromSeconds(10),
        });
        host.Start();

        // 1. 2 セッション競合でも対話型 Tx がデッドロックしないこと & AsyncClient 並行タスク分離
        VivariumScriptResult res = await RunPyInlineAsync(host, """
            import asyncio
            import threading
            import time
            import e2e_app

            # (a) 2 セッションで一方の対話型 Tx 中に他方がクエリ・コマンドを送っても永久停止しない
            with e2e_app.connect() as c1, e2e_app.connect() as c2:
                other_result = []
                other_err = []
                def run_other():
                    try:
                        other_result.append(len(c2.scene.list_entities()))
                    except Exception as exc:
                        other_err.append(exc)

                with c1.transaction("S1Tx", interactive=True):
                    c1.scene.create_entity(name="FromS1")
                    th = threading.Thread(target=run_other)
                    th.start()
                    time.sleep(0.1)
                    # c2 が先行待機していても c1 の後続操作・commit が完了すること
                    assert len(c1.scene.list_entities()) == 1
                th.join(timeout=5.0)
                assert not th.is_alive(), "session 2 deadlocked"
                assert not other_err, other_err
                assert other_result == [1], other_result

            # (b) 単一 AsyncClient 上でバッチ Tx と通常クエリ／コマンドを並行実行しても衝突しない
            async def run_async_isolation():
                async with await e2e_app.connect_async() as app:
                    async def batch_task():
                        async with app.transaction("BatchA"):
                            await app.scene.create_entity(name="BatchItem1")
                            await asyncio.sleep(0.05)
                            await app.scene.create_entity(name="BatchItem2")
                        return "batch_done"

                    async def normal_task():
                        await asyncio.sleep(0.01)
                        res_ent = await app.scene.create_entity(name="OutsideItem")
                        assert res_ent is not None and res_ent.name == "OutsideItem"
                        listed = await app.scene.list_entities()
                        assert isinstance(listed, list)
                        return "normal_done"

                    out = await asyncio.gather(batch_task(), normal_task())
                    assert out == ["batch_done", "normal_done"], out
                    names = sorted(e.name for e in await app.scene.list_entities())
                    assert names == ["BatchItem1", "BatchItem2", "FromS1", "OutsideItem"], names

            asyncio.run(run_async_isolation())
            print("REGRESSION_OK")
            """, timeout: TimeSpan.FromSeconds(30));
        Assert.True(res.ExitCode == 0, $"Exit={res.ExitCode}\nSTDOUT={res.StandardOutput}\nSTDERR={res.StandardError}");
        Assert.Contains("REGRESSION_OK", res.StandardOutput);

        // 2. SpawnScript で短命スクリプトを複数起動・終了させてもホスト停止までリークや残留がないこと
        string quickPy = Path.Combine(_tempDir, "quick_spawn.py");
        await File.WriteAllTextAsync(quickPy, "print('spawn_ok')\n");
        var ids = new List<ulong>();
        for (int i = 0; i < 5; i++)
        {
            ids.Add(host.SpawnScript(new VivariumScriptOptions
            {
                ScriptPath = quickPy,
                SdkDirectory = _tempDir,
                Timeout = TimeSpan.FromSeconds(10),
            }));
        }
        Assert.Equal(5, ids.Count);
        await Task.Delay(1500);
        await host.StopAsync();
    }

    /// <summary>AsyncClient のスレッド非枯渇・キャンセル即時伝播・Nullable None 送信・予約引数・DTO 継承/struct・型付きイベント・タイムアウト後復帰を検証します。</summary>
    [Fact]
    public async Task AsyncClient_NoDeadlock_CancelPropagation_NullableNone_TypedEvents_AndTxTimeoutRecovery()
    {
        var contract = new E2EContract();
        // #1〜#4・#6・#7 はタイムアウトさせたくないため十分な猶予を与え、#5 のみ短い期限の別ホストで決定論的に検証する。
        await using VivariumHost host = contract.CreateHost(new VivariumHostOptions
        {
            AllowInteractiveTransactions = true,
            InteractiveTransactionTimeout = TimeSpan.FromSeconds(10),
        });
        host.Start();

        VivariumScriptResult res = await RunPyInlineAsync(host, """
            import asyncio
            import time
            import e2e_app

            async def main():
                # 1. 対話型 Tx 中に 40 個の並行コルーチンが同一 AsyncClient を叩いてもスレッドプール枯渇デッドロックしない
                async with await e2e_app.connect_async() as app:
                    async def tx_owner():
                        async with app.transaction("AsyncInteractive", interactive=True):
                            await app.scene.create_entity(name="Owner1")
                            await asyncio.sleep(0.15)
                            await app.scene.create_entity(name="Owner2")
                            items = await app.scene.list_entities()
                            assert len(items) == 2

                    async def bystander(i):
                        await asyncio.sleep(0.02)
                        res = await app.scene.list_entities()
                        return len(res)

                    results = await asyncio.gather(tx_owner(), *(bystander(i) for i in range(40)))
                    assert all(r == 2 for r in results[1:]), results

                    # 2. asyncio.wait_for / task.cancel() の双方で接続切断前にホスト側へ $/cancelRequest が即時到達する
                    before_cancel = await app.edge.cancelled_count()
                    try:
                        await asyncio.wait_for(app.scene.slow_task(steps=80, step_ms=50), timeout=0.05)
                        raise AssertionError("expected TimeoutError")
                    except TimeoutError:
                        pass

                    task = asyncio.create_task(app.scene.slow_task(steps=80, step_ms=50))
                    await asyncio.sleep(0.05)
                    task.cancel()
                    try:
                        await task
                        raise AssertionError("expected CancelledError")
                    except asyncio.CancelledError:
                        pass

                    deadline = time.monotonic() + 3.0
                    while time.monotonic() < deadline:
                        if await app.edge.cancelled_count() >= before_cancel + 2:
                            break
                        await asyncio.sleep(0.02)
                    assert await app.edge.cancelled_count() >= before_cancel + 2

                    # 3. Nullable 非 null 既定値の None 透過・DTO from_wire・予約引数・readonly struct / 計算プロパティ / 継承
                    assert await app.edge.echo_nullable() == 10
                    assert await app.edge.echo_nullable(limit=None) is None
                    assert e2e_app.NullableDefaultDto.from_wire({}).limit == 10
                    assert e2e_app.NullableDefaultDto.from_wire({"limit": None}).limit is None
                    assert e2e_app.NullableDefaultDto.from_wire({}).tag == "def"
                    assert await app.edge.reserved_args(timeout_=42, on_progress_="hi", self_="yo", timeout=5.0) == "42:hi:yo"
                    assert await app.edge.echo_vec2(v=e2e_app.E2EVec2(x=1.5, y=2.5)) == e2e_app.E2EVec2(x=1.5, y=2.5)
                    assert await app.edge.echo_computed(dto=e2e_app.E2EComputedDto(id=3, name="N")) == e2e_app.E2EComputedDto(id=3, name="N")
                    assert await app.edge.echo_derived(dto=e2e_app.E2EDerivedDto(base_id="B1", score=88)) == e2e_app.E2EDerivedDto(base_id="B1", score=88)

                    # 4. 型付きイベント・remove_event_listener・AsyncClient.poll_event
                    seen = []
                    def on_ev(topic, payload):
                        seen.append((topic, payload))
                    app.add_event_listener(on_ev)
                    await app.scene.create_entity(name="Ev1")
                    deadline = time.monotonic() + 2.0
                    while time.monotonic() < deadline and not seen:
                        await asyncio.sleep(0.02)
                    assert seen and isinstance(seen[-1][1], e2e_app.Entity) and seen[-1][1].name == "Ev1"
                    assert app.remove_event_listener(on_ev) is True
                    assert app.remove_event_listener(on_ev) is False

                    # キューを空にしてから新規イベントを非ブロッキング待機取得
                    while await app.poll_event(timeout=0.0) is not None:
                        pass
                    await app.scene.create_entity(name="Ev2")
                    polled = await app.poll_event(timeout=2.0)
                    assert polled is not None and polled[0] == e2e_app.Events.SCENE_ENTITY_CREATED
                    assert isinstance(polled[1], e2e_app.Entity) and polled[1].name == "Ev2"

                # 6a. rpc.tx.begin 応答入れ違い中の __aenter__ キャンセルでデッドロック・巻き込みロールバックが起きないこと
                async with await e2e_app.connect_async() as abort_app:
                    try:
                        async with asyncio.timeout(0.03):
                            async with abort_app.transaction("SlowBeginTx", interactive=True):
                                raise AssertionError("should have timed out in __aenter__")
                    except TimeoutError:
                        pass

                    # 入れ違いロールバック完了を待ってから同一タスクで後続バッチ Tx が正常成立すること
                    assert isinstance(await abort_app.scene.list_entities(), list)
                    async with abort_app.transaction("AfterAbortBatch"):
                        await abort_app.scene.create_entity(name="SurvivedAfterAbort")
                    names = [e.name for e in await abort_app.scene.list_entities()]
                    assert "SurvivedAfterAbort" in names, names

                async with await e2e_app.connect_async() as other_app:
                    assert any(e.name == "SurvivedAfterAbort" for e in await other_app.scene.list_entities())
                    async with other_app.transaction("OtherSessionTx", interactive=True):
                        await other_app.scene.create_entity(name="OtherOk")

                # 6b. 先行対話型 Tx 待機中の後続タスク __aenter__ キャンセルが接続を壊さないこと
                async with await e2e_app.connect_async() as wait_app:
                    entered = asyncio.Event()
                    release = asyncio.Event()

                    async def hold_tx():
                        async with wait_app.transaction("HoldTx", interactive=True):
                            entered.set()
                            await release.wait()
                            await wait_app.scene.create_entity(name="HeldCommit")

                    async def cancel_waiter():
                        await entered.wait()
                        try:
                            async with asyncio.timeout(0.03):
                                async with wait_app.transaction("WaiterCancel", interactive=True):
                                    raise AssertionError("should not acquire while held")
                        except TimeoutError:
                            pass
                        finally:
                            release.set()

                    await asyncio.gather(hold_tx(), cancel_waiter())
                    async with wait_app.transaction("FollowUpTx", interactive=True):
                        await wait_app.scene.create_entity(name="FollowUpOk")
                    final_names = [e.name for e in await wait_app.scene.list_entities()]
                    assert "HeldCommit" in final_names and "FollowUpOk" in final_names, final_names

                # 7. 高速ローカル IPC 下での対話型 Tx 連続開始/コミット (50 回) と起床/キャンセル競合
                with e2e_app.connect() as rapid_sync:
                    for i in range(25):
                        with rapid_sync.transaction(f"RapidSync-{i}", interactive=True):
                            pass

                async with await e2e_app.connect_async() as rapid_async:
                    for i in range(25):
                        async with rapid_async.transaction(f"RapidAsync-{i}", interactive=True):
                            pass

                    # 待機タスク一斉キャンセルと解放通知 (_resolve_unit_futures) の競合ストレス
                    for round_idx in range(5):
                        hold_ready = asyncio.Event()
                        hold_release = asyncio.Event()

                        async def holder():
                            async with rapid_async.transaction(f"RaceHold-{round_idx}", interactive=True):
                                hold_ready.set()
                                await hold_release.wait()

                        async def racing_waiter():
                            await hold_ready.wait()
                            await rapid_async.scene.list_entities()

                        h_task = asyncio.create_task(holder())
                        waiters = [asyncio.create_task(racing_waiter()) for _ in range(16)]
                        await hold_ready.wait()
                        await asyncio.sleep(0.01)
                        hold_release.set()
                        for wt in waiters:
                            wt.cancel()
                        await asyncio.gather(h_task, *waiters, return_exceptions=True)

                    assert isinstance(await rapid_async.scene.list_entities(), list)

            asyncio.run(main())
            print("ALL_REVIEW_REGRESSIONS_OK")
            """, timeout: TimeSpan.FromSeconds(45));
        Assert.True(res.ExitCode == 0, $"Exit={res.ExitCode}\nSTDOUT={res.StandardOutput}\nSTDERR={res.StandardError}");
        Assert.Contains("ALL_REVIEW_REGRESSIONS_OK", res.StandardOutput);

        // #5. 短いアイドル期限の専用ホストで旧 txId の -32004 拒否と後続の非 Tx 自動復帰を検証する。
        var timeoutContract = new E2EContract();
        await using VivariumHost timeoutHost = timeoutContract.CreateHost(new VivariumHostOptions
        {
            AllowInteractiveTransactions = true,
            InteractiveTransactionTimeout = TimeSpan.FromMilliseconds(350),
        });
        timeoutHost.Start();

        VivariumScriptResult timeoutRes = await RunPyInlineAsync(timeoutHost, """
            import asyncio
            import e2e_app

            async def main():
                async with await e2e_app.connect_async() as tx_app:
                    try:
                        async with tx_app.transaction("TimeoutRecover", interactive=True):
                            await tx_app.scene.create_entity(name="Temp")
                            await asyncio.sleep(0.55)
                            try:
                                await tx_app.scene.create_entity(name="Stale")
                                raise AssertionError("expected -32004")
                            except e2e_app.VivariumTransactionError as ex:
                                assert ex.code == -32004
                    except e2e_app.VivariumTransactionError:
                        pass
                    assert isinstance(await tx_app.scene.list_entities(), list)

            asyncio.run(main())
            print("TIMEOUT_RECOVER_OK")
            """, timeout: TimeSpan.FromSeconds(30));
        Assert.True(timeoutRes.ExitCode == 0, $"Exit={timeoutRes.ExitCode}\nSTDOUT={timeoutRes.StandardOutput}\nSTDERR={timeoutRes.StandardError}");
        Assert.Contains("TIMEOUT_RECOVER_OK", timeoutRes.StandardOutput);
    }

    /// <summary>Python 側の NaN 送信即時拒否と、StreamScriptAsync の早期 break 時子プロセス終了を検証します。</summary>
    [Fact]
    public async Task NanRejection_And_StreamScriptEarlyBreakTerminatesChild()
    {
        var contract = new E2EContract();
        await using VivariumHost host = contract.CreateHost();
        host.Start();

        // 1. float("nan") は送信前に ValueError となりハングしない。
        VivariumScriptResult nanRes = await RunPyInlineAsync(host, """
            import e2e_app

            with e2e_app.connect() as app:
                try:
                    app._conn.call_raw("rpc.ping", {"bad": float("nan")}, timeout=2.0)
                    raise AssertionError("expected ValueError for NaN")
                except ValueError:
                    pass
                # 送信失敗後も _pending や接続状態が壊れず後続 RPC が正常動作する。
                assert app.ping()["protocolVersion"] == "1.0"
            print("NAN_GUARD_OK")
            """, timeout: TimeSpan.FromSeconds(15));
        Assert.True(nanRes.ExitCode == 0, $"STDOUT={nanRes.StandardOutput}\nSTDERR={nanRes.StandardError}");
        Assert.Contains("NAN_GUARD_OK", nanRes.StandardOutput);

        // 2. StreamScriptAsync の await foreach を途中 break しても子プロセスが即時終了する。
        string pidFile = Path.Combine(_tempDir, "stream_child.pid");
        string longScript = Path.Combine(_tempDir, "stream_long.py");
        await File.WriteAllTextAsync(longScript, $$"""
            import os, sys, time
            from pathlib import Path
            Path(r"{{pidFile}}").write_text(str(os.getpid()), encoding="utf-8")
            print("READY", flush=True)
            time.sleep(60)
            """);

        int received = 0;
        await foreach (VivariumScriptOutputLine line in host.StreamScriptAsync(new VivariumScriptOptions
        {
            ScriptPath = longScript,
            SdkDirectory = _tempDir,
            Timeout = TimeSpan.FromSeconds(60),
        }))
        {
            if (line.Line.Contains("READY", StringComparison.Ordinal))
            {
                received++;
                break;
            }
        }
        Assert.Equal(1, received);
        int childPid = int.Parse((await File.ReadAllTextAsync(pidFile)).Trim(), System.Globalization.CultureInfo.InvariantCulture);

        var deadline = DateTime.UtcNow.AddSeconds(5);
        bool exited = false;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var proc = System.Diagnostics.Process.GetProcessById(childPid);
                if (proc.HasExited)
                {
                    exited = true;
                    break;
                }
            }
            catch (ArgumentException)
            {
                exited = true;
                break;
            }
            await Task.Delay(50);
        }
        Assert.True(exited, $"StreamScriptAsync の早期 break 後も子プロセス PID={childPid} が生存しています。");
    }

    /// <summary>バッチ失敗時の先行 SHM リース一括回収・部分接続指定エラー・MaxBatchCommands / RequestTimeout を検証します。</summary>
    [Fact]
    public async Task DeepAuditE2E_BatchLeaseRollback_PartialConnectError_LimitsAndTimeout()
    {
        var allocFailContract = new E2EContract();
        var batchMethod = new VivariumMethodDescriptor(
            "shm.alloc_in_tx",
            IsQuery: false,
            (ctx, _) =>
            {
                using SharedBlob b = ctx.AllocBlob(32, clientReadOnly: false);
                b.AsSpan()[0] = 0x33;
                return Task.FromResult("null"u8.ToArray());
            });
        var failMethod = new VivariumMethodDescriptor(
            "tx.fail",
            IsQuery: false,
            (_, _) => throw new InvalidOperationException("boom"));
        var slowMethod = new VivariumMethodDescriptor(
            "op.slow",
            IsQuery: true,
            async (ctx, _) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ctx.CancellationToken);
                return "null"u8.ToArray();
            });
        var descriptor = new VivariumContractDescriptor(
            "e2e_app",
            "E2E_APP",
            "E2eApp",
            [batchMethod, failMethod, slowMethod]);

        await using var host = new VivariumHost(
            descriptor,
            new VivariumHostOptions
            {
                MaxLeasesPerSession = 1,
                MaxBatchCommands = 2,
                RequestTimeout = TimeSpan.FromMilliseconds(250),
            },
            allocFailContract);
        host.Start();

        VivariumScriptResult res = await RunPyInlineAsync(host, """
            import e2e_app

            # 1. endpoint / token の片方のみ指定は即座に VivariumConnectionError
            try:
                e2e_app.connect(endpoint="pipe-only", token=None)
                raise AssertionError("expected VivariumConnectionError for partial endpoint/token")
            except e2e_app.VivariumConnectionError:
                pass

            with e2e_app.connect() as app:
                # 2. バッチ内 cmd1 が SHM 確保後に cmd2 が失敗 -> 先行リースも回収され上限 1 のまま再試行可能
                for _ in range(3):
                    try:
                        app._conn.call_raw(
                            "rpc.batch_transaction",
                            {
                                "label": "FailAfterAlloc",
                                "commands": [
                                    {"method": "shm.alloc_in_tx", "params": {}},
                                    {"method": "tx.fail", "params": {}},
                                ],
                            },
                        )
                        raise AssertionError("expected batch rollback")
                    except e2e_app.VivariumTransactionError as ex:
                        assert ex.code == -32004
                with app.alloc_blob(16) as b:
                    assert b.ref.byte_length == 16

                # 3. MaxBatchCommands 超過は -32602
                try:
                    app._conn.call_raw(
                        "rpc.batch_transaction",
                        {
                            "label": "TooMany",
                            "commands": [
                                {"method": "tx.fail", "params": {}},
                                {"method": "tx.fail", "params": {}},
                                {"method": "tx.fail", "params": {}},
                            ],
                        },
                    )
                    raise AssertionError("expected InvalidParams for MaxBatchCommands")
                except e2e_app.VivariumInvalidParamsError as ex:
                    assert ex.code == -32602

                # 4. RequestTimeout 超過は -32003
                try:
                    app._conn.call_raw("op.slow", {})
                    raise AssertionError("expected OperationCancelled for RequestTimeout")
                except e2e_app.VivariumCancelledError as ex:
                    assert ex.code == -32003

                # 5. GC 遅延解放キューが _lock 保持中でもデッドロックしないことを検証
                with app.alloc_tensor((4,), dtype="f32") as t:
                    mv = t.as_memoryview()
                    # _lock 保持中に _auto_release_shm を呼んでも SimpleQueue へ逃がして即座に戻る
                    app._conn._lock.acquire()
                    try:
                        assert app._conn._auto_release_shm(t.ref.blob.lease_id) is True
                    finally:
                        app._conn._lock.release()
                    del mv

            print("DEEP_AUDIT_E2E_OK")
            """, timeout: TimeSpan.FromSeconds(20));
        Assert.True(res.ExitCode == 0, $"STDOUT={res.StandardOutput}\nSTDERR={res.StandardError}");
        Assert.Contains("DEEP_AUDIT_E2E_OK", res.StandardOutput);
    }

    /// <summary>startedAt のタイムゾーン混在ソートが UTC 時刻順になることを検証します。</summary>
    [Fact]
    public async Task DiscoverSessions_SortsMixedTimezoneStartedAtChronologically()
    {
        var contract = new E2EContract();
        await using VivariumHost host = contract.CreateHost();
        host.Start();

        VivariumScriptResult res = await RunPyInlineAsync(host, """
            from e2e_app import _runtime

            # +09:00 の 2026-01-01T10:00:00+09:00 (= 01:00Z) より
            # UTC の 2026-01-01T02:00:00Z の方が新しい。
            items = [
                {"startedAt": "2026-01-01T10:00:00+09:00", "name": "older_jst"},
                {"startedAt": "2026-01-01T02:00:00Z", "name": "newer_utc"},
                {"startedAt": "invalid", "name": "bad"},
            ]
            items.sort(key=lambda x: _runtime._started_at_epoch(x.get("startedAt")), reverse=True)
            assert [x["name"] for x in items] == ["newer_utc", "older_jst", "bad"], items
            print("TZ_SORT_OK")
            """, timeout: TimeSpan.FromSeconds(15));
        Assert.True(res.ExitCode == 0, $"STDOUT={res.StandardOutput}\nSTDERR={res.StandardError}");
        Assert.Contains("TZ_SORT_OK", res.StandardOutput);
    }

    /// <summary>ソリューションルートディレクトリを探索します。</summary>
    /// <returns><c>VivariumSharp.sln</c> を含む絶対パス。</returns>
    private static string FindRepoRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir, "VivariumSharp.sln")))
            {
                return dir;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        throw new InvalidOperationException("VivariumSharp.sln が見つかりませんでした。");
    }

    /// <summary>実ファイル化された <c>vivarium_guest_runtime</c> に対する Python 単体・競合テストを直接実行します。</summary>
    [Fact]
    public void GuestRuntimePythonUnitTests_PassDirectlyAgainstSourcePackage()
    {
        string repoRoot = FindRepoRoot();
        string pythonRoot = Path.Combine(repoRoot, "src", "VivariumSharp", "Python");
        string testsDir = Path.Combine(repoRoot, "tests", "VivariumSharp.E2ETests", "PythonTests");
        VivariumPythonResolution py = VivariumPython.Resolve();

        var psi = new System.Diagnostics.ProcessStartInfo(py.ExecutablePath)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.ArgumentList.Add("-m");
        psi.ArgumentList.Add("unittest");
        psi.ArgumentList.Add("discover");
        psi.ArgumentList.Add("-s");
        psi.ArgumentList.Add(testsDir);
        psi.ArgumentList.Add("-v");
        psi.Environment["PYTHONPATH"] = pythonRoot;

        using var proc = System.Diagnostics.Process.Start(psi) ?? throw new InvalidOperationException("Python unittest を起動できませんでした。");
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        Assert.True(proc.ExitCode == 0, $"Python 単体テスト失敗:\nSTDOUT={stdout}\nSTDERR={stderr}");
    }

    /// <summary>環境変数・PATH・リポジトリ相対 venv の順で任意の Python 検証ツールを探索します。</summary>
    /// <param name="repoRoot">ソリューションルートディレクトリ。</param>
    /// <param name="toolName">探索するツール名（拡張子なし）。</param>
    /// <returns>見つかった実行ファイルパス。見つからない場合は空文字列。</returns>
    private static string FindOptionalPythonTool(string repoRoot, string toolName)
    {
        string exe = OperatingSystem.IsWindows() ? toolName + ".exe" : toolName;
        string? envDir = Environment.GetEnvironmentVariable("VIVARIUM_PYTHON_TOOLS_DIR");
        if (!string.IsNullOrWhiteSpace(envDir))
        {
            string envCandidate = Path.Combine(envDir, exe);
            if (File.Exists(envCandidate))
            {
                return envCandidate;
            }
        }
        foreach (string d in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string c = Path.Combine(d, exe);
            if (File.Exists(c))
            {
                return c;
            }
        }
        string localVenv = Path.Combine(repoRoot, ".venv", OperatingSystem.IsWindows() ? "Scripts" : "bin", exe);
        return File.Exists(localVenv) ? localVenv : string.Empty;
    }

    /// <summary>組み合わせ契約 SDK の ruff/3-OS ty 検証と、同期・asyncio 両クライアントの実機往復一致を検証します。</summary>
    [Fact]
    public async Task CombinatorialContract_PassesRuffTyAndLiveSyncAsyncRoundTrip()
    {
        string sdkDir = Path.Combine(Path.GetTempPath(), $"viv_combo_sdk_{Guid.NewGuid():N}");
        Directory.CreateDirectory(sdkDir);
        try
        {
            ComboE2EContract.ExportPythonSdk(sdkDir);
            string repoRoot = FindRepoRoot();

            // ruff / ty が利用可能な環境では生成 SDK に対しても静的解析・3 OS 型チェックを実行する。
            string ruff = FindOptionalPythonTool(repoRoot, "ruff");
            if (ruff.Length > 0)
            {
                var rPsi = new System.Diagnostics.ProcessStartInfo(ruff) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
                rPsi.ArgumentList.Add("check");
                rPsi.ArgumentList.Add("--config");
                rPsi.ArgumentList.Add(Path.Combine(repoRoot, "pyproject.toml"));
                rPsi.ArgumentList.Add(sdkDir);
                using var rProc = System.Diagnostics.Process.Start(rPsi)!;
                string rOut = rProc.StandardOutput.ReadToEnd();
                string rErr = rProc.StandardError.ReadToEnd();
                rProc.WaitForExit();
                Assert.True(rProc.ExitCode == 0, $"combo_e2e ruff 失敗:\n{rOut}\n{rErr}");
            }

            string ty = FindOptionalPythonTool(repoRoot, "ty");
            if (ty.Length > 0)
            {
                foreach (string plat in new[] { "win32", "linux", "darwin" })
                {
                    var tPsi = new System.Diagnostics.ProcessStartInfo(ty) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
                    tPsi.ArgumentList.Add("check");
                    tPsi.ArgumentList.Add("--error-on-warning");
                    tPsi.ArgumentList.Add("--extra-search-path");
                    tPsi.ArgumentList.Add(sdkDir);
                    tPsi.ArgumentList.Add("--python-platform");
                    tPsi.ArgumentList.Add(plat);
                    tPsi.ArgumentList.Add(sdkDir);
                    using var tProc = System.Diagnostics.Process.Start(tPsi)!;
                    string tOut = tProc.StandardOutput.ReadToEnd();
                    string tErr = tProc.StandardError.ReadToEnd();
                    tProc.WaitForExit();
                    Assert.True(tProc.ExitCode == 0, $"combo_e2e ty ({plat}) 失敗:\n{tOut}\n{tErr}");
                }
            }

            var contract = new ComboE2EContract();
            await using VivariumHost host = contract.CreateHost();
            host.Start();

            string scriptPath = Path.Combine(sdkDir, "check_combo.py");
            await File.WriteAllTextAsync(scriptPath, """
                import asyncio
                from decimal import Decimal
                import combo_e2e

                payload = combo_e2e.ComboPayload(
                    to_wire_="tw",
                    from_wire_="fw",
                    amount=Decimal("12345678901234567890.12345678"),
                    nested_dec={"g": [Decimal("0.00000000000000000001")]},
                    point=combo_e2e.ComboVec2(x=1.5, y=-2.5),
                    node=combo_e2e.ComboNodeComboLeaf(code="L", value=Decimal("99.99"), event="ev"),
                    mode=combo_e2e.ComboAliasMode.HIGH_PRECISION,
                )

                with combo_e2e.connect() as app:
                    r1 = app.combo.roundtrip(payload)
                    assert r1.amount == Decimal("12345678901234567890.12345678")
                    assert r1.to_wire_ == "tw" and r1.from_wire_ == "fw"
                    assert r1.point.x == 1.5 and r1.point.y == -2.5
                    assert r1.mode == combo_e2e.ComboAliasMode.HIGH_PRECISION
                    assert isinstance(r1.node, combo_e2e.ComboNodeComboLeaf) and r1.node.event == "ev"
                    r_null = app.combo.roundtrip(payload, limit=None, chunks=[b"ab", None])
                    assert r_null.amount == -Decimal("12345678901234567890.12345678")

                async def run_async() -> None:
                    async with await combo_e2e.connect_async() as aapp:
                        ar = await aapp.combo.roundtrip(payload, limit=None)
                        assert ar.amount == -Decimal("12345678901234567890.12345678")

                asyncio.run(run_async())
                print("COMBO_E2E_OK")
                """, new UTF8Encoding(false));

            VivariumScriptResult res = await host.RunScriptAsync(new VivariumScriptOptions
            {
                ScriptPath = scriptPath,
                SdkDirectory = sdkDir,
                Timeout = TimeSpan.FromSeconds(30),
            });
            Assert.True(res.ExitCode == 0, $"STDOUT={res.StandardOutput}\nSTDERR={res.StandardError}");
            Assert.Contains("COMBO_E2E_OK", res.StandardOutput);
        }
        finally
        {
            if (Directory.Exists(sdkDir))
            {
                Directory.Delete(sdkDir, recursive: true);
            }
        }
    }

    /// <summary>バッチトランザクション内での Blob 確保・遅延解放と 0 次元スカラーテンソルの形状一致を実機検証します。</summary>
    [Fact]
    public async Task BatchTransactionShmAndZeroDimScalarTensor_WorkEndToEnd()
    {
        byte[]? receivedBytes = null;
        var ingestMethod = new VivariumMethodDescriptor(
            "blob.ingest",
            IsQuery: false,
            (ctx, paramsJson) =>
            {
                var reader = new System.Text.Json.Utf8JsonReader(paramsJson.Span);
                BlobRef? desc = null;
                while (reader.Read() && reader.TokenType != System.Text.Json.JsonTokenType.EndObject)
                {
                    if (reader.TokenType == System.Text.Json.JsonTokenType.PropertyName && reader.ValueTextEquals("blob"u8))
                    {
                        reader.Read();
                        desc = BlobRef.ReadJson(ref reader);
                        break;
                    }
                    if (reader.TokenType == System.Text.Json.JsonTokenType.PropertyName)
                    {
                        reader.Read();
                        reader.Skip();
                    }
                }
                using SharedBlob blob = ctx.PinBlob(desc!);
                receivedBytes = blob.AsReadOnlySpan().ToArray();
                return Task.FromResult("null"u8.ToArray());
            });
        var scalarMethod = new VivariumMethodDescriptor(
            "tensor.scalar0d",
            IsQuery: true,
            (ctx, _) =>
            {
                using SharedTensor<float> t = ctx.AllocTensor<float>([], clientReadOnly: true);
                t.AsSpan()[0] = 42.5f;
                using var ms = new MemoryStream();
                using (var w = new System.Text.Json.Utf8JsonWriter(ms))
                {
                    t.Descriptor.WriteJson(w);
                }
                return Task.FromResult(ms.ToArray());
            });
        var descriptor = new VivariumContractDescriptor(
            "e2e_app",
            "E2E_APP",
            "E2eApp",
            [ingestMethod, scalarMethod]);

        await using var host = new VivariumHost(descriptor, new VivariumHostOptions { MaxLeasesPerSession = 1 });
        host.Start();

        VivariumScriptResult res = await RunPyInlineAsync(host, """
            import asyncio
            import e2e_app

            with e2e_app.connect() as app:
                # 1. 同期バッチ内で with alloc_blob を抜けても batch_transaction 完了までリースを保持する。
                with app.transaction("batch-shm-sync"):
                    with app.alloc_blob(5) as blob:
                        blob.write_bytes(b"hello")
                        app._conn.invoke_command("blob.ingest", {"blob": blob.ref.to_wire()})
                # バッチ終了後に解放されているため上限 1 のまま即座に再確保できる。
                with app.alloc_blob(4) as check_blob:
                    assert check_blob.ref.byte_length == 4

                # 2. 0 次元スカラーテンソルが Python で ndim == 0, shape == () になる。
                tref = e2e_app.TensorRef.from_wire(app._conn.invoke_query("tensor.scalar0d", {}))
                with app.open_tensor(tref) as st:
                    mv = st.as_memoryview()
                    assert mv.ndim == 0 and mv.shape == (), (mv.ndim, mv.shape)
                    assert mv[()] == 42.5

            async def run_async_batch() -> None:
                async with await e2e_app.connect_async() as aapp:
                    async with aapp.transaction("batch-shm-async"):
                        with await aapp._conn.alloc_blob_async(5) as ablob:
                            ablob.write_bytes(b"world")
                            await aapp._conn.invoke_command_async(
                                "blob.ingest", {"blob": ablob.ref.to_wire()}
                            )

            asyncio.run(run_async_batch())
            print("BATCH_SHM_0D_OK")
            """, timeout: TimeSpan.FromSeconds(20));
        Assert.True(res.ExitCode == 0, $"STDOUT={res.StandardOutput}\nSTDERR={res.StandardError}");
        Assert.Contains("BATCH_SHM_0D_OK", res.StandardOutput);
        Assert.Equal("world"u8.ToArray(), receivedBytes);
    }

    /// <summary>
    /// int/float/str 等の組み込み型名メソッド・引数・フィールドでも ruff / 3-OS ty check と実機往復が通り、
    /// IncludeExceptionDetails=false で未処理例外メッセージがマスクされることを検証します。
    /// </summary>
    [Fact]
    public async Task BuiltinShadowContract_AndRedactedInternalErrors_WorkEndToEnd()
    {
        string sdkDir = Path.Combine(Path.GetTempPath(), $"viv_shadow_sdk_{Guid.NewGuid():N}");
        Directory.CreateDirectory(sdkDir);
        try
        {
            BuiltinShadowContract.ExportPythonSdk(sdkDir);
            string repoRoot = FindRepoRoot();
            string ruff = FindOptionalPythonTool(repoRoot, "ruff");
            if (ruff.Length > 0)
            {
                foreach (string[] args in new[]
                {
                    new[] { "check", "--config", Path.Combine(repoRoot, "pyproject.toml"), sdkDir },
                    new[] { "format", "--check", "--config", Path.Combine(repoRoot, "pyproject.toml"), sdkDir },
                })
                {
                    var rPsi = new System.Diagnostics.ProcessStartInfo(ruff) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
                    foreach (string a in args) rPsi.ArgumentList.Add(a);
                    using var rProc = System.Diagnostics.Process.Start(rPsi)!;
                    string rOut = rProc.StandardOutput.ReadToEnd();
                    string rErr = rProc.StandardError.ReadToEnd();
                    rProc.WaitForExit();
                    Assert.True(rProc.ExitCode == 0, $"builtin_shadow ruff 失敗:\n{rOut}\n{rErr}");
                }
            }

            string ty = FindOptionalPythonTool(repoRoot, "ty");
            if (ty.Length > 0)
            {
                foreach (string plat in new[] { "win32", "linux", "darwin" })
                {
                    var tPsi = new System.Diagnostics.ProcessStartInfo(ty) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
                    tPsi.ArgumentList.Add("check");
                    tPsi.ArgumentList.Add("--error-on-warning");
                    tPsi.ArgumentList.Add("--extra-search-path");
                    tPsi.ArgumentList.Add(sdkDir);
                    tPsi.ArgumentList.Add("--python-platform");
                    tPsi.ArgumentList.Add(plat);
                    tPsi.ArgumentList.Add(sdkDir);
                    using var tProc = System.Diagnostics.Process.Start(tPsi)!;
                    string tOut = tProc.StandardOutput.ReadToEnd();
                    string tErr = tProc.StandardError.ReadToEnd();
                    tProc.WaitForExit();
                    Assert.True(tProc.ExitCode == 0, $"builtin_shadow ty ({plat}) 失敗:\n{tOut}\n{tErr}");
                }
            }

            var contract = new BuiltinShadowContract();
            await using VivariumHost host = contract.CreateHost();
            host.Start();
            string scriptPath = Path.Combine(sdkDir, "check_shadow.py");
            await File.WriteAllTextAsync(scriptPath, """
                import asyncio
                import builtin_shadow
                dto = builtin_shadow.BuiltinShadowDto(int="hello", float=3, str=True)
                with builtin_shadow.connect() as app:
                    assert app.ns.int(10, int_="abc") == 13
                    assert app.ns.str(True, 1.5) is True
                    assert app.object() == "builtins.str"
                    r = app.float(dto, float_=2.5)
                    assert r.int == "hello" and r.float == 3 and r.str is True

                async def run_async() -> None:
                    async with await builtin_shadow.connect_async() as aapp:
                        assert await aapp.object("hi") == "hi"

                asyncio.run(run_async())
                print("SHADOW_OK")
                """, new UTF8Encoding(false));
            VivariumScriptResult sRes = await host.RunScriptAsync(new VivariumScriptOptions
            {
                ScriptPath = scriptPath,
                SdkDirectory = sdkDir,
                Timeout = TimeSpan.FromSeconds(20),
            });
            Assert.True(sRes.ExitCode == 0, $"STDOUT={sRes.StandardOutput}\nSTDERR={sRes.StandardError}");
            Assert.Contains("SHADOW_OK", sRes.StandardOutput);

            // IncludeExceptionDetails = false では生の例外メッセージがゲストへ露出しない。
            var secretMethod = new VivariumMethodDescriptor(
                "op.secret_fail",
                IsQuery: true,
                (_, _) => throw new InvalidOperationException("SECRET_TOKEN_XYZ"));
            var desc = new VivariumContractDescriptor("e2e_app", "E2E_APP", "E2eApp", [secretMethod]);
            await using var redactedHost = new VivariumHost(desc, new VivariumHostOptions { IncludeExceptionDetails = false });
            redactedHost.Start();
            VivariumScriptResult rRes = await RunPyInlineAsync(redactedHost, """
                import e2e_app
                with e2e_app.connect() as app:
                    try:
                        app._conn.call_raw("op.secret_fail", {})
                        raise AssertionError("expected VivariumHostError")
                    except e2e_app.VivariumHostError as ex:
                        assert ex.code == -32603
                        assert "SECRET_TOKEN_XYZ" not in ex.message, ex.message
                print("REDACTED_OK")
                """, timeout: TimeSpan.FromSeconds(15));
            Assert.True(rRes.ExitCode == 0, $"STDOUT={rRes.StandardOutput}\nSTDERR={rRes.StandardError}");
            Assert.Contains("REDACTED_OK", rRes.StandardOutput);
        }
        finally
        {
            if (Directory.Exists(sdkDir))
            {
                Directory.Delete(sdkDir, recursive: true);
            }
        }
    }

    /// <summary>
    /// 対話型 Tx 中のイベント発火＋進捗コールバック内 RPC がデッドロックしないこと、および
    /// ScriptSupervisor が改行なし大量出力・上限超過時に切り捨てをラッチすることを実機検証します。
    /// </summary>
    [Fact]
    public async Task InteractiveTxProgressAndOutputTruncationLatch_WorkEndToEnd()
    {
        VivariumHost? hostRef = null;
        var workMethod = new VivariumMethodDescriptor(
            "tx.emit_and_progress",
            IsQuery: false,
            async (ctx, _) =>
            {
                hostRef!.PublishEventJson("tx.note", "{\"ok\":true}"u8);
                ctx.Progress.Report(new VivariumProgress(0.5, "mid"));
                await Task.Yield();
                return "1"u8.ToArray();
            });
        var readMethod = new VivariumMethodDescriptor(
            "tx.read_inside",
            IsQuery: true,
            (_, _) => Task.FromResult("99"u8.ToArray()));
        var desc = new VivariumContractDescriptor("e2e_app", "E2E_APP", "E2eApp", [workMethod, readMethod]);
        await using var host = new VivariumHost(desc, new VivariumHostOptions { AllowInteractiveTransactions = true });
        hostRef = host;
        host.Start();

        // 1. Sync / Async 対話型 Tx 中にイベント発火と on_progress 内 RPC を同時実行してもデッドロックしない。
        VivariumScriptResult txRes = await RunPyInlineAsync(host, """
            import asyncio
            import threading
            import e2e_app

            with e2e_app.connect() as app:
                ev_done = threading.Event()
                ev_errs = []
                prog_vals = []

                def on_ev(_t, _p):
                    try:
                        app._conn.invoke_query("tx.read_inside", {})
                    except BaseException as ex:
                        ev_errs.append(ex)
                    finally:
                        ev_done.set()

                def on_prog(_p, _m):
                    prog_vals.append(app._conn.invoke_query("tx.read_inside", {}))

                app.add_event_listener(on_ev)
                with app.transaction("live-dl", interactive=True):
                    assert app._conn.invoke_command("tx.emit_and_progress", {}, on_progress=on_prog) == 1
                assert ev_done.wait(timeout=3.0)
                assert prog_vals == [99], prog_vals
                assert len(ev_errs) == 1 and isinstance(ev_errs[0], e2e_app.VivariumTransactionError), ev_errs

            async def run_async_case() -> None:
                async with await e2e_app.connect_async() as aapp:
                    prog_vals_a = []
                    def on_prog_a(_p, _m):
                        prog_vals_a.append(aapp._conn.invoke_query("tx.read_inside", {}))
                    async with aapp.transaction("live-dl-async", interactive=True):
                        assert await aapp._conn.invoke_command_async(
                            "tx.emit_and_progress", {}, on_progress=on_prog_a
                        ) == 1
                    assert prog_vals_a == [99], prog_vals_a

            asyncio.run(run_async_case())
            print("LIVE_TX_PROGRESS_OK")
            """, timeout: TimeSpan.FromSeconds(20));
        Assert.True(txRes.ExitCode == 0, $"STDOUT={txRes.StandardOutput}\nSTDERR={txRes.StandardError}");
        Assert.Contains("LIVE_TX_PROGRESS_OK", txRes.StandardOutput);

        // 2. MaxCapturedOutputBytes を超える改行なし連続出力＋後続の短い行でラッチが働き、不連続追記が起きない。
        string tmpDir = Path.Combine(Path.GetTempPath(), $"viv_trunc_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            string scriptPath = Path.Combine(tmpDir, "flood.py");
            await File.WriteAllTextAsync(scriptPath, """
                import sys
                sys.stdout.write("A" * 200)
                sys.stdout.write("\nAFTER_TAIL\n")
                sys.stdout.flush()
                """, new UTF8Encoding(false));

            VivariumScriptResult floodRes = await host.RunScriptAsync(new VivariumScriptOptions
            {
                ScriptPath = scriptPath,
                MaxCapturedOutputBytes = 64,
                Timeout = TimeSpan.FromSeconds(15),
            });
            Assert.Equal(0, floodRes.ExitCode);
            Assert.True(Encoding.UTF8.GetByteCount(floodRes.StandardOutput) <= 64, $"len={Encoding.UTF8.GetByteCount(floodRes.StandardOutput)}");
            Assert.DoesNotContain("AFTER_TAIL", floodRes.StandardOutput);
            Assert.Equal(new string('A', 64), floodRes.StandardOutput);
        }
        finally
        {
            if (Directory.Exists(tmpDir))
            {
                Directory.Delete(tmpDir, recursive: true);
            }
        }
    }

    /// <summary>
    /// 既定ホスト（AllowInteractiveTransactions=false）が Sync / Async の interactive=True を -32004 で拒否し、
    /// バッチトランザクションと後続クエリが正常に継続動作することを実機検証します。
    /// </summary>
    [Fact]
    public async Task InteractiveTransactions_DisabledByDefault_RejectWithMinus32004AndKeepBatchWorking()
    {
        var contract = new E2EContract();
        await using VivariumHost host = contract.CreateHost();
        host.Start();

        VivariumScriptResult res = await RunPyInlineAsync(host, """
            import asyncio
            import e2e_app

            with e2e_app.connect() as app:
                try:
                    with app.transaction("ForbiddenSync", interactive=True):
                        app.scene.create_entity("ShouldNotRun")
                    raise AssertionError("expected VivariumTransactionError")
                except e2e_app.VivariumTransactionError as ex:
                    assert ex.code == -32004, ex

                with app.transaction("AllowedBatch"):
                    app.scene.create_entity("BatchOk")
                assert [e.name for e in app.scene.list_entities()] == ["BatchOk"]

            async def run_async() -> None:
                async with await e2e_app.connect_async() as aapp:
                    try:
                        async with aapp.transaction("ForbiddenAsync", interactive=True):
                            await aapp.scene.create_entity("ShouldNotRunAsync")
                        raise AssertionError("expected VivariumTransactionError")
                    except e2e_app.VivariumTransactionError as ex:
                        assert ex.code == -32004, ex

                    async with aapp.transaction("AllowedAsyncBatch"):
                        await aapp.scene.create_entity("AsyncBatchOk")
                    names = [e.name for e in await aapp.scene.list_entities()]
                    assert names == ["BatchOk", "AsyncBatchOk"], names

            asyncio.run(run_async())
            print("INTERACTIVE_OPT_IN_GUARD_OK")
            """, timeout: TimeSpan.FromSeconds(20));
        Assert.True(res.ExitCode == 0, $"STDOUT={res.StandardOutput}\nSTDERR={res.StandardError}");
        Assert.Contains("INTERACTIVE_OPT_IN_GUARD_OK", res.StandardOutput);
    }
}
