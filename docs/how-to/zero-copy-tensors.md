---
sidebar_label: ゼロコピーテンソルを転送する
sidebar_position: 2
---

# ゼロコピーテンソルとバイナリを送受信する

画像フレーム・数値配列・大容量バイナリを JSON へ Base64 エンコードせずに、`SharedTensor<T>` と `SharedBlob` で OS 共有メモリ上に直接受け渡します。

## 前提知識

- [共有メモリリファレンス](../reference/csharp-shared-memory.md)
- [DLPack 13 種 dtype 仕様](../reference/type-mapping-and-wire-protocol.md#dlpack-dtype-仕様表)
- [並行実行ゲートと共有メモリ所有権モデル](../explanation/concurrency-and-shared-memory.md#4-1-リース--1-os-マッピングと参照カウント)

## パターン 1: ホストが確保して Python へ渡す

[`VivariumRequestContext.AllocTensor<T>`](../reference/csharp-host-and-context.md#vivariumrequestcontext) は、型引数 `T` から DLPack `dtype` を自動導出し、呼び出し元セッションが所有するリースとして確保します。

```csharp compile
using System;
using VivariumSharp;

namespace TensorGuideHost;

[VivariumContract("vision")]
public sealed partial class VisionContract
{
    [VivariumCommand("frame.alloc")]
    public TensorRef AllocFrame(VivariumRequestContext ctx, int height, int width)
    {
        using SharedTensor<float> tensor = ctx.AllocTensor<float>([height, width], clientReadOnly: false);
        tensor.AsSpan().Fill(0.0f);
        return tensor.Descriptor;
    }

    [VivariumCommand("frame.alloc_readonly")]
    public TensorRef AllocReadOnlyFrame(VivariumRequestContext ctx, int count)
    {
        // Python 側から書き込めない読み取り専用ビューとして公開する。
        using SharedTensor<float> tensor = ctx.AllocTensor<float>([count], clientReadOnly: true);
        Span<float> span = tensor.AsSpan();
        for (int i = 0; i < span.Length; i++)
        {
            span[i] = i * 0.5f;
        }
        return tensor.Descriptor;
    }

    [VivariumQuery("frame.sum")]
    public double SumFrame(VivariumRequestContext ctx, TensorRef tensor)
    {
        using SharedTensor<float> view = ctx.PinTensor<float>(tensor);
        double total = 0.0;
        foreach (float v in view.AsReadOnlySpan())
        {
            total += v;
        }
        return total;
    }

    [VivariumCommand("blob.alloc")]
    public BlobRef AllocRawBytes(VivariumRequestContext ctx, int byteLength)
    {
        using SharedBlob blob = ctx.AllocBlob(byteLength, clientReadOnly: false);
        blob.AsSpan().Clear();
        return blob.Descriptor;
    }
}
```

複数セッションから同じ共有バッファを参照したい場合は、`ctx.AllocTensor<T>` の代わりに [`host.AllocTensor<T>(shape, clientReadOnly: true, ownerSessionId: 0)`](../reference/csharp-host-and-context.md#vivariumhost) を使ってホスト所有リースを作成します。ホスト所有リースは、`SharedTensor<T>` / `SharedBlob` ビューを `Dispose()` しても基本参照が残り、特定の Python セッションが切断されても解放されません。不要になった時点で `host.ReleaseLease(leaseId)`（または `host.Dispose()`）を呼び出して明示的に解放してください。

```csharp
string leaseId;
using (SharedTensor<float> tensor = host.AllocTensor<float>([64, 64], clientReadOnly: true, ownerSessionId: 0))
{
    leaseId = tensor.Descriptor.Blob.LeaseId;
    tensor.AsSpan().Fill(1.0f);
}
// 各セッションが参照し終えた後に基本参照を解放する（ピン留め中ビューが残っていれば全解除後に回収）。
host.ReleaseLease(leaseId);
```

## パターン 2: Python が確保してホストへ渡す

Python 側から `app.alloc_tensor(shape, dtype="f32")` または `app.alloc_blob(byte_length)` で領域を確保し、値を書き込んでからホストのコマンド／クエリに記述子を渡します。

```python
import vision

with vision.connect() as app:
    with app.alloc_tensor((64, 64), dtype="f32") as tensor:
        mv = tensor.as_memoryview()
        mv[0, 0] = 12.5
        mv[63, 63] = 7.5
        del mv
        tensor.flush()
        total = app.frame.sum(tensor=tensor.ref)
        print("sum:", total)
```

ホスト側では必ず `ctx.PinTensor<T>(tensor)` または `ctx.PinBlob(blob)`（全体を参照する場合は `ctx.PinLease(blob.LeaseId)`）を呼んで参照カウントを `+1` し、`using` で囲んでから `AsSpan()` / `AsReadOnlySpan()` にアクセスします。`PinBlob` / `PinTensor<T>` は `OffsetBytes` / `ByteLength` スライス境界も自動検証し、`PinTensor<T>` はさらに `dtype`・アラインメント・C 連続ストライドを検証して不一致時は `-32005`（`VivariumErrorCodes.SharedMemoryError`）を送出します。

## Python 側の 3 つのゼロコピーアクセス手段

| 方法 | 必要な依存 | 特徴・注意点 |
| --- | --- | --- |
| `tensor.as_memoryview()` | 標準ライブラリのみ | 形状・型付きの `memoryview` を返す。`close()` や `with` 終了前に必ず `del mv` で参照を手放す（残っていると `BufferError` になる）。なお `f16` は Python 構造制約により 1D またはフォールバック形式になる場合がある。 |
| `tensor.as_numpy()` | `numpy` | `np.lib.stride_tricks.as_strided` 経由で `writeable=not read_only` の `ndarray` ビューを返す。 |
| `torch.from_dlpack(tensor)` | PyTorch / JAX / CuPy 等 | `__dlpack__()` が `"dltensor"` `PyCapsule` を返す。カプセルが消費されると `weakref.finalize` によりビュー回収後に遅延解放される。 |

書き込み内容を他プロセスから確実に可視化するため、Python 側で書き込みを終えたら RPC 呼び出し前に `tensor.flush()` を呼びます。

## C# `async` ハンドラ内で `await` を跨ぐ場合

`Span<T>` は `await` 境界を跨げません。非同期処理中に共有メモリを参照するときは `AsMemory()` または `AsReadOnlyMemory()` を使います。

```csharp
using SharedBlob view = ctx.PinLease(blobRef.LeaseId);
ReadOnlyMemory<byte> memory = view.AsReadOnlyMemory();
await stream.WriteAsync(memory, ctx.CancellationToken).ConfigureAwait(false);
```

`using` スコープを抜ける前に `await` が完了していることを保証してください。`Dispose()` 後に `AsMemory()` が指す領域を読み書きすると `ObjectDisposedException` または不正アクセスになります。

## クォータと POSIX 配置先の制御

悪意ある・バグのあるプラグインによるメモリ枯渇を防ぐため、[`VivariumHostOptions`](../reference/csharp-host-and-context.md#vivariumhostoptions) で上限を設定します。

```csharp
var options = new VivariumHostOptions
{
    MaxLeasesPerSession = 256,
    MaxShmBytesPerSession = 256L * 1024 * 1024, // 256 MiB / session
    MaxTotalShmBytes = 1024L * 1024 * 1024,     // 1 GiB / host
    SharedMemoryDir = OperatingSystem.IsLinux() ? "/dev/shm/my-app" : null,
};
```

- 上限超過時はホストが `-32005`（Python 側では `VivariumSharedMemoryError`）を返します。
- `0` バイトリースは OS の `MemoryMappedFile` が拒否するため仮想エントリとして管理しますが、`MaxLeasesPerSession` の件数上限には含まれます。
- Python セッションがクラッシュ・切断すると、ホストはそのセッションが所有する未ピン留めリースを自動的に回収します。
- `clientReadOnly: true` は Python SDK 上で `mmap.ACCESS_READ` を選択させる協調的な誤書き込み防止機構です。プラグインはホストと同一 OS ユーザー権限で動作するため、悪意あるネイティブ拡張に対する OS サンドボックスではなく、クラッシュ分離・クォータ保護として扱ってください。

## よくあるエラーと対処

| 現象 | 原因 | 対処 |
| --- | --- | --- |
| `VivariumSharedMemoryError` (`-32005`) | クォータ超過、`dtype` 不一致、非 C 連続ストライド、他セッション所有リースの解放要求 | リースを `with` で閉じる、要素型と `shape`/`byteStrides` を一致させる、`MaxShmBytesPerSession` を見直す |
| Python で `BufferError` | `with app.open_tensor(ref)` 終了時に `memoryview` への参照が残っている | `with` を抜ける前に `del mv` を実行するか `with tensor.as_memoryview() as mv:` を使う |
| `SharedTensor` が読み取り専用で書き込めない | `clientReadOnly: true` で確保されている | ホスト側で `clientReadOnly: false` に変更する |
