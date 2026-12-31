---
sidebar_label: 共有メモリ（Blob / Tensor）
sidebar_position: 3
---

# C# リファレンス: 共有メモリ（Blob / Tensor）

ゼロコピー共有メモリ関連の公開型は `VivariumSharp` 名前空間に定義されています。

## `BlobRef`

`sealed record BlobRef(string LeaseId, string MapKind, string MapPath, long OffsetBytes, long ByteLength, bool ReadOnly, bool SessionOwned = false)`

| メンバー | 型 | 説明 |
| --- | --- | --- |
| `LeaseId` | `string` | 所有権と生存期間を管理するホスト発行リース ID。 |
| `MapKind` | `string` | `"win_named"`（Windows）または `"file"`（POSIX）。 |
| `MapPath` | `string` | 名前付きマッピング名またはファイルパス。 |
| `OffsetBytes` | `long` | バッキング先頭からのオフセットバイト。 |
| `ByteLength` | `long` | 論理データ長（バイト）。 |
| `ReadOnly` | `bool` | Python 側で書き込み禁止かどうか。 |
| `SessionOwned` | `bool` | セッション所有リースかどうか。 |
| `WriteJson(Utf8JsonWriter writer)` | `void` | リフレクションなしで JSON へ書き込みます。 |
| `ReadJson(ref Utf8JsonReader reader)` | `static BlobRef` | リフレクションなしで JSON から復元します。 |

```csharp
using SharedBlob blob = ctx.AllocBlob(256);
BlobRef descriptor = blob.Descriptor;
```

## `TensorRef`

`sealed record TensorRef(BlobRef Blob, string Dtype, long[] Shape, long[] ByteStrides)`

| メンバー | 型 | 説明 |
| --- | --- | --- |
| `Blob` | `BlobRef` | バッキング共有メモリバッファ記述子。 |
| `Dtype` | `string` | 標準要素型名（`"bool"`, `"i8"`, `"u8"`, `"i16"`, `"u16"`, `"i32"`, `"u32"`, `"i64"`, `"u64"`, `"f16"`, `"bf16"`, `"f32"`, `"f64"`）。 |
| `Shape` | `long[]` | 各次元の要素数。 |
| `ByteStrides` | `long[]` | 各次元のバイトストライド。 |
| `WriteJson(Utf8JsonWriter writer)` | `void` | リフレクションなしで JSON へ書き込みます。 |
| `ReadJson(ref Utf8JsonReader reader)` | `static TensorRef` | リフレクションなしで JSON から復元します。 |

```csharp
using SharedTensor<float> tensor = ctx.AllocTensor<float>([128, 128]);
TensorRef descriptor = tensor.Descriptor;
```

## `TensorDtypes`

| メソッド | 説明 |
| --- | --- |
| `FromType<T>()` | サポートする CLR アンマネージ型から標準 `dtype` 名を返します。 |
| `GetElementSize(string dtype)` | 標準 `dtype` 名から要素バイト幅を返します。 |
| `ComputeContiguousLayout(ReadOnlySpan<long> shape, int elementSize)` | C 連続バイトストライド配列と総バイト数をオーバーフロー検証付きで算出します。 |

```csharp
string dtype = TensorDtypes.FromType<double>(); // "f64"
int elemBytes = TensorDtypes.GetElementSize(dtype); // 8
var (strides, totalBytes) = TensorDtypes.ComputeContiguousLayout([4, 8], elemBytes);
```

## `SharedBlob`

ピン留めされたゼロコピーバイトバッファビュー（`IDisposable`）。

| メンバー | 型 | 説明 |
| --- | --- | --- |
| `Descriptor` | `BlobRef` | ワイヤ記述子。 |
| `ReadOnly` | `bool` | Python 側で読み取り専用かどうか。 |
| `Length` | `int` | 論理バイト長。 |
| `AsSpan()` | `Span<byte>` | 可変ゼロコピースパン。 |
| `AsReadOnlySpan()` | `ReadOnlySpan<byte>` | 読み取り専用ゼロコピースパン。 |
| `AsMemory()` | `Memory<byte>` | `async` 境界を跨げる可変メモリ。 |
| `AsReadOnlyMemory()` | `ReadOnlyMemory<byte>` | `async` 境界を跨げる読み取り専用メモリ。 |
| `Dispose()` | `void` | ピン参照を解除します。 |

```csharp
using SharedBlob blob = ctx.AllocBlob(16);
blob.AsSpan().Fill(0x7F);
Memory<byte> mem = blob.AsMemory();
```

## `SharedTensor<T>`

ピン留めされた型付きゼロコピーテンソルビュー（`where T : unmanaged`, `IDisposable`）。

| メンバー | 型 | 説明 |
| --- | --- | --- |
| `Descriptor` | `TensorRef` | ワイヤ記述子。 |
| `ElementCount` | `int` | 総要素数。 |
| `AsSpan()` | `Span<T>` | 型付き可変ゼロコピースパン。 |
| `AsReadOnlySpan()` | `ReadOnlySpan<T>` | 型付き読み取り専用ゼロコピースパン。 |
| `AsMemory()` | `Memory<T>` | `async` 境界を跨げる型付き可変メモリ。 |
| `AsReadOnlyMemory()` | `ReadOnlyMemory<T>` | `async` 境界を跨げる型付き読み取り専用メモリ。 |
| `Dispose()` | `void` | ピン参照を解除します。 |

```csharp
using SharedTensor<int> tensor = ctx.AllocTensor<int>([2, 3]);
tensor.AsSpan()[0] = 42;
ReadOnlyMemory<int> roMem = tensor.AsReadOnlyMemory();
```
