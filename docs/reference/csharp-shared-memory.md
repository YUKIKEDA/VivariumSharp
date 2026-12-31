---
sidebar_label: 共有メモリ（Blob / Tensor）
sidebar_position: 3
---

# C# リファレンス: 共有メモリ（Blob / Tensor）

すべての型は `VivariumSharp` 名前空間に定義されています。使い分けは [ゼロコピーテンソルとバイナリを送受信する](../how-to/zero-copy-tensors.md)、所有権と参照カウントの設計は [並行実行ゲートと共有メモリ所有権モデル](../explanation/concurrency-and-shared-memory.md#4-1-リース--1-os-マッピングと参照カウント) を参照してください。

## `BlobRef`

任意のゼロコピー共有メモリバイトバッファを表すワイヤ記述子です。

```csharp
public sealed record BlobRef(
    string LeaseId,
    string MapKind,
    string MapPath,
    long OffsetBytes,
    long ByteLength,
    bool ReadOnly,
    bool SessionOwned = false);
```

### プロパティ

| 名前 | 型 | 既定値 | 説明 |
| --- | --- | --- | --- |
| `LeaseId` | `string` | 必須 | ホストが発行した一意のリース ID。 |
| `MapKind` | `string` | 必須 | Windows は `"win_named"`、Linux / macOS は `"file"`。 |
| `MapPath` | `string` | 必須 | 名前付きマッピング名（`Local\vivarium-<hex>`）またはファイルパス。 |
| `OffsetBytes` | `long` | 必須 | バッキング領域先頭からのバイトオフセット。 |
| `ByteLength` | `long` | 必須 | 論理データ長（バイト）。`0` 以上。 |
| `ReadOnly` | `bool` | 必須 | Python ゲスト側で書き込みを禁止する場合 `true`。 |
| `SessionOwned` | `bool` | `false` | ゲストセッション所有リースで `with` 終了時に自動解放対象となる場合 `true`。 |

### メソッド

| シグネチャ | 戻り値 | 例外 / 説明 |
| --- | --- | --- |
| `WriteJson(Utf8JsonWriter writer)` | `void` | リフレクションなしで UTF-8 JSON へ出力。`writer` が `null` の場合 `ArgumentNullException`。 |
| `ReadJson(ref Utf8JsonReader reader)` | `static BlobRef` | JSON オブジェクトから復元。必須フィールド欠落・型不正時は `JsonException`。 |

### 使用例

```csharp compile
using System.IO;
using System.Text.Json;
using VivariumSharp;

namespace RefShm;

internal static class BlobRefExample
{
    public static BlobRef RoundTrip(BlobRef source)
    {
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            source.WriteJson(writer);
        }
        var reader = new Utf8JsonReader(ms.ToArray());
        reader.Read();
        return BlobRef.ReadJson(ref reader);
    }
}
```

関連: [型マッピングとワイヤプロトコル仕様](type-mapping-and-wire-protocol.md)

## `TensorRef`

DLPack 互換の N 次元ゼロコピー共有メモリテンソルを表すワイヤ記述子です。

```csharp
public sealed record TensorRef(
    BlobRef Blob,
    string Dtype,
    long[] Shape,
    long[] ByteStrides);
```

### プロパティ

| 名前 | 型 | 説明 |
| --- | --- | --- |
| `Blob` | `BlobRef` | バッキング共有メモリバッファ記述子。 |
| `Dtype` | `string` | 標準要素型名（[DLPack dtype 仕様表](type-mapping-and-wire-protocol.md#dlpack-dtype-仕様表) 参照）。 |
| `Shape` | `long[]` | 各次元の要素数。 |
| `ByteStrides` | `long[]` | 各次元のバイトストライド。 |

### メソッド

| シグネチャ | 戻り値 | 例外 / 説明 |
| --- | --- | --- |
| `WriteJson(Utf8JsonWriter writer)` | `void` | リフレクションなしで UTF-8 JSON へ出力。 |
| `ReadJson(ref Utf8JsonReader reader)` | `static TensorRef` | JSON オブジェクトから復元。構造不正時は `JsonException`。 |

### 使用例

```csharp compile
using System.IO;
using System.Text.Json;
using VivariumSharp;

namespace RefShm;

internal static class TensorRefExample
{
    public static TensorRef RoundTrip(TensorRef source)
    {
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            source.WriteJson(writer);
        }
        var reader = new Utf8JsonReader(ms.ToArray());
        reader.Read();
        return TensorRef.ReadJson(ref reader);
    }
}
```

関連: [ゼロコピーテンソルとバイナリを送受信する](../how-to/zero-copy-tensors.md)

## `TensorDtypes`

CLR アンマネージ型と標準 `dtype` 名、要素バイト幅、C 連続レイアウト計算を提供する静的クラスです。

```csharp
public static class TensorDtypes
```

### メソッド

| シグネチャ | 戻り値 | 例外 / 説明 |
| --- | --- | --- |
| `FromType<T>()` (`where T : unmanaged`) | `string` | `bool`, `sbyte`, `byte`, `short`, `ushort`, `int`, `uint`, `long`, `ulong`, `Half`, `float`, `double` を標準 `dtype` 名へ変換。未対応型は `NotSupportedException`。 |
| `GetElementSize(string dtype)` | `int` | `"bool"` 〜 `"f64"`（`"bf16"` 含む 13 種）のバイト幅を返却。未対応時は `VivariumRpcException`（`-32005`）。 |
| `ComputeContiguousLayout(ReadOnlySpan<long> shape, int elementSize)` | `(long[] ByteStrides, long TotalBytes)` | C 連続（row-major）ストライドと総バイト数をオーバーフロー検証付きで算出。負次元・オーバーフロー時は `VivariumRpcException`（`-32005`）。 |

### 使用例

```csharp compile
using VivariumSharp;

namespace RefShm;

internal static class DtypesExample
{
    public static (string Dtype, int ElemBytes, long[] Strides, long TotalBytes) Describe()
    {
        string dtype = TensorDtypes.FromType<double>();
        int elemBytes = TensorDtypes.GetElementSize(dtype);
        var (strides, totalBytes) = TensorDtypes.ComputeContiguousLayout([4, 8], elemBytes);
        return (dtype, elemBytes, strides, totalBytes);
    }
}
```

関連: [DLPack dtype 仕様表](type-mapping-and-wire-protocol.md#dlpack-dtype-仕様表)

## `SharedBlob`

ピン留めされたゼロコピー共有メモリバイトビューです。`Dispose()` でピン参照カウントを `-1` します。

```csharp
public sealed unsafe class SharedBlob : IDisposable
```

### プロパティ

| 名前 | 型 | 説明 |
| --- | --- | --- |
| `Descriptor` | `BlobRef` | ワイヤ記述子。 |
| `ReadOnly` | `bool` | Python 側で読み取り専用扱いとするか（`Descriptor.ReadOnly`）。 |
| `Length` | `int` | 論理バイト長。 |

### メソッド

| シグネチャ | 戻り値 | 例外 / 説明 |
| --- | --- | --- |
| `AsSpan()` | `Span<byte>` | 可変ゼロコピービュー。破棄済み時は `ObjectDisposedException`。 |
| `AsReadOnlySpan()` | `ReadOnlySpan<byte>` | 読み取り専用ゼロコピービュー。 |
| `AsMemory()` | `Memory<byte>` | `async` 境界を跨げる可変ビュー（`Dispose()` 前まで有効）。 |
| `AsReadOnlyMemory()` | `ReadOnlyMemory<byte>` | `async` 境界を跨げる読み取り専用ビュー。 |
| `Dispose()` | `void` | 冪等にピン参照を解除。 |

### 使用例

```csharp compile
using System;
using VivariumSharp;

namespace RefShm;

internal static class SharedBlobExample
{
    public static void FillPattern(VivariumRequestContext ctx)
    {
        using SharedBlob blob = ctx.AllocBlob(256, clientReadOnly: false);
        blob.AsSpan().Fill(0x7F);
        ReadOnlyMemory<byte> ro = blob.AsReadOnlyMemory();
        _ = ro.Length;
    }
}
```

関連: [ゼロコピーテンソルとバイナリを送受信する](../how-to/zero-copy-tensors.md)

## `SharedTensor<T>`

ピン留めされた型付きゼロコピー共有メモリテンソルビューです。構築時に `dtype` 一致・型アラインメント・C 連続ストライド・バッファ境界・オーバーフローを検証し、失敗時は取得済みピンを即解放してから `VivariumRpcException`（`-32005`）を送出します。

```csharp
public sealed unsafe class SharedTensor<T> : IDisposable where T : unmanaged
```

### プロパティ

| 名前 | 型 | 説明 |
| --- | --- | --- |
| `Descriptor` | `TensorRef` | ワイヤ記述子。 |
| `ElementCount` | `int` | 総要素数（`0` を含む次元がある場合は `0`）。 |

### メソッド

| シグネチャ | 戻り値 | 例外 / 説明 |
| --- | --- | --- |
| `AsSpan()` | `Span<T>` | 型付き可変ゼロコピービュー。破棄済み時は `ObjectDisposedException`。 |
| `AsReadOnlySpan()` | `ReadOnlySpan<T>` | 型付き読み取り専用ゼロコピービュー。 |
| `AsMemory()` | `Memory<T>` | `async` 境界を跨げる型付き可変ビュー。 |
| `AsReadOnlyMemory()` | `ReadOnlyMemory<T>` | `async` 境界を跨げる型付き読み取り専用ビュー。 |
| `Dispose()` | `void` | 冪等にピン参照を解除。 |

### 使用例

```csharp compile
using System;
using VivariumSharp;

namespace RefShm;

internal static class SharedTensorExample
{
    public static TensorRef CreateMatrix(VivariumRequestContext ctx)
    {
        using SharedTensor<int> tensor = ctx.AllocTensor<int>([2, 3], clientReadOnly: false);
        tensor.AsSpan()[0] = 42;
        ReadOnlySpan<int> ro = tensor.AsReadOnlySpan();
        _ = ro.Length;
        return tensor.Descriptor;
    }
}
```

関連: [ゼロコピーテンソルとバイナリを送受信する](../how-to/zero-copy-tensors.md)
