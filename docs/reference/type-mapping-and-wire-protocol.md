---
sidebar_label: 型マッピング・ワイヤプロトコル
sidebar_position: 7
---

# 型マッピングとワイヤプロトコル仕様

VivariumSharp の C# ↔ JSON ↔ Python 型対応、識別子変換規則、DLPack `dtype` 仕様、および LSP 互換 JSON-RPC 2.0 ワイヤ仕様です。検証方式の背景は [ゼロリフレクション Source Generator の設計](../explanation/zero-reflection-source-generator.md) を参照してください。

## C# ↔ JSON ワイヤ ↔ Python 型マッピング

| C# 型 | JSON ワイヤ表現 | Python 型ヒント | 備考 |
| --- | --- | --- | --- |
| `bool` | boolean | `bool` | — |
| `sbyte` / `byte` / `short` / `ushort` / `int` / `uint` / `long` / `ulong` | integer | `int` | 64-bit 精度を保持 |
| `Half` / `float` / `double` | number | `float` | `Half` は単精度経由 |
| `decimal` | string（10 進文字列） | `decimal.Decimal` | 128-bit 10 進精度を完全保持（C# 受信時は JSON number も許容） |
| `string` | string | `str` | UTF-8 |
| `byte[]` / `ReadOnlyMemory<byte>` | Base64 string | `bytes` | Python 側は `validate=True` で厳密検証 |
| `Guid` | string (`"D"` 形式) | `str` | ハイフン区切り 36 文字 |
| `DateTimeOffset` | ISO-8601 string (`"O"` 形式) | `str` | Roundtrip でオフセット保持 |
| `TimeSpan` | number（秒） | `float` | `TotalSeconds` / `FromSeconds` |
| `BlobRef` / `TensorRef` | object | `BlobRef` / `TensorRef` | ゼロコピー共有メモリ記述子 |
| `T[]` / `List<T>` / `IReadOnlyList<T>` | array | `builtins.list[T]` | ネスト対応。メソッド名 `list` との衝突回避のため `builtins` 修飾 |
| `Dictionary<string, T>` / `IReadOnlyDictionary<string, T>` | object | `builtins.dict[str, T]` | キー型は `string` のみ |
| `enum` | string（既定 `snake_case`） | `StrEnum` | `[JsonStringEnumMemberName]` 対応 |
| `record` / `class` / `struct` | object（既定 `camelCase`） | `@dataclass(slots=True)` | `[JsonPropertyName]` / `[JsonIgnore]` 対応 |
| `[JsonPolymorphic]` + `[JsonDerivedType]` | tagged object（既定 `"kind"`） | `TypeAlias` (Union) | 引数なし空バリアント対応 |
| `T?` | 値または `null` | `T \| None` | 値型・参照型とも対応 |

## 識別子変換規則

| 要素 | C# 側 | ワイヤ JSON | Python 側 |
| --- | --- | --- | --- |
| メソッド名（属性省略時） | `AddItemAsync` | `add_item`（末尾 `Async` 除去後 `snake_case`） | `add_item` |
| 名前空間付きメソッド | `[VivariumCommand("doc.save")]` | `doc.save` | `app.doc.save(...)` |
| パラメータ / プロパティ | `ColorHex` / `colorHex` | `colorHex`（既定 `camelCase`） | `color_hex`（予約語および `self` / `cls` / `timeout` / `on_progress` は末尾 `_`） |
| Enum メンバ | `BlueCircle` | `blue_circle`（既定 `snake_case`） | `BLUE_CIRCLE` |
| イベントトピック | `[VivariumEvent("note.added", ...)]` | `note.added` | `Events.NOTE_ADDED` |
| イベント配信ヘルパー | `PublishNoteAdded(payload)` | — | — |

属性オーバーライドとして、`[JsonPropertyName("...")]`、`[JsonPolymorphic(TypeDiscriminatorPropertyName = "...")]`、`[JsonDerivedType(typeof(...), "...")]`、`[JsonStringEnumMemberName("...")]`、`[JsonIgnore]` をそのまま認識します。

## DLPack dtype 仕様表

`_shm.py` の `_DTYPE_INFO` と C# [`TensorDtypes`](csharp-shared-memory.md#tensordtypes) の対応です。

| `dtype` | 要素バイト幅 | `memoryview` format | NumPy `typestr` | DLPack `(code, bits)` | 対応 CLR 型 |
| --- | --- | --- | --- | --- | --- |
| `"bool"` | 1 | `?` | `\|b1` | `(6, 8)` | `bool` |
| `"i8"` | 1 | `b` | `\|i1` | `(0, 8)` | `sbyte` |
| `"i16"` | 2 | `h` | `<i2` | `(0, 16)` | `short` |
| `"i32"` | 4 | `i` | `<i4` | `(0, 32)` | `int` |
| `"i64"` | 8 | `q` | `<i8` | `(0, 64)` | `long` |
| `"u8"` | 1 | `B` | `\|u1` | `(1, 8)` | `byte` |
| `"u16"` | 2 | `H` | `<u2` | `(1, 16)` | `ushort` |
| `"u32"` | 4 | `I` | `<u4` | `(1, 32)` | `uint` |
| `"u64"` | 8 | `Q` | `<u8` | `(1, 64)` | `ulong` |
| `"f16"` | 2 | `e` | `<f2` | `(2, 16)` | `Half` |
| `"bf16"` | 2 | —（`__dlpack__` 専用） | —（`__dlpack__` 専用） | `(4, 16)` | —（Python/外部経由） |
| `"f32"` | 4 | `f` | `<f4` | `(2, 32)` | `float` |
| `"f64"` | 8 | `d` | `<f8` | `(2, 64)` | `double` |

## LSP フレーミング仕様

制御チャネル上の全メッセージは UTF-8 JSON-RPC 2.0 を LSP 互換ヘッダーでフレーミングします。

```text
Content-Length: 108\r\n
\r\n
{"jsonrpc":"2.0","id":1,"method":"rpc.handshake","params":{"token":"<64-char-hex>","protocolVersion":"1.0"}}
```

- ヘッダー最大長: `16 KiB`（`16384` バイト）
- 本文最大長: 既定 `64 MiB`（`VivariumHostOptions.MaxFrameBytes` で変更可）
- 重複する `Content-Length` ヘッダーを含むフレームは拒否します。
- 実行中リクエストと重複する `id` を受信した場合、元の処理を中断せず重複リクエストのみ `-32600` で拒否します。

## 予約 JSON-RPC メソッドと通知ペイロード

### `rpc.handshake`（接続直後に必須）

```json
// Request
{"jsonrpc":"2.0","id":1,"method":"rpc.handshake","params":{"token":"<64-char-hex>","protocolVersion":"1.0"}}
// Response
{"jsonrpc":"2.0","id":1,"result":{"protocolVersion":"1.0","packageName":"studio","hostPid":12345,"instanceId":"studio-12345-a1b2c3d4","windowTitle":"My Studio"}}
```

### `rpc.ping`

```json
// Request
{"jsonrpc":"2.0","id":2,"method":"rpc.ping","params":{}}
// Response (rpc.handshake と同一構造)
{"jsonrpc":"2.0","id":2,"result":{"protocolVersion":"1.0","packageName":"studio","hostPid":12345,"instanceId":"studio-12345-a1b2c3d4","windowTitle":"My Studio"}}
```

### `rpc.batch_transaction`

```json
// Request
{"jsonrpc":"2.0","id":3,"method":"rpc.batch_transaction","params":{"label":"Batch Add","commands":[{"method":"item.add","params":{"name":"A"}}]}}
// Response
{"jsonrpc":"2.0","id":3,"result":{"txId":1,"results":[null]}}
```

### `rpc.tx.begin` / `rpc.tx.commit` / `rpc.tx.rollback`

対話型トランザクションは **Experimental / Opt-in** 機能です。ホスト側で `VivariumHostOptions.AllowInteractiveTransactions = true` を設定した場合のみ利用でき、既定（`false`）では `rpc.tx.begin` が `-32004` で拒否されます（既定アイドルタイムアウトは `30s`）。開始後、そのトランザクションに属するドメイン呼び出しおよび `rpc.tx.commit` / `rpc.tx.rollback` にはトップレベル `"txId"` フィールド（`uint64`）を付与します（生成 Python SDK は自動で付与します）。

```json
// Begin
{"jsonrpc":"2.0","id":4,"method":"rpc.tx.begin","params":{"label":"Spiral Layout"}}
{"jsonrpc":"2.0","id":4,"result":{"txId":2}}

// Domain call inside interactive tx
{"jsonrpc":"2.0","id":5,"txId":2,"method":"item.add","params":{"name":"A"}}

// Commit
{"jsonrpc":"2.0","id":6,"txId":2,"method":"rpc.tx.commit","params":{}}
{"jsonrpc":"2.0","id":6,"result":{"txId":2,"committed":true}}

// Rollback
{"jsonrpc":"2.0","id":7,"txId":2,"method":"rpc.tx.rollback","params":{}}
{"jsonrpc":"2.0","id":7,"result":{"txId":2,"rolledBack":true}}
```

アイドルタイムアウト発生後、旧 `"txId"` を付けた要求は `-32004` で拒否されます。明示 `"txId"` を使用していたクライアントは旧 `"txId"` の拒否後にフラグが解除され、後続の非トランザクション要求（`"txId"` なし）で即座に復帰できます。`"txId"` を付与しない他言語クライアントではタイムアウト後に後続要求が `-32004` となるため、`rpc.tx.rollback` または新規 `rpc.tx.begin` で状態をリセットしてください。

### `rpc.shm.alloc` / `rpc.shm.release`

```json
// Blob 確保
{"jsonrpc":"2.0","id":7,"method":"rpc.shm.alloc","params":{"kind":"blob","byteLength":4096,"readOnly":false}}
{"jsonrpc":"2.0","id":7,"result":{"leaseId":"lease-1","mapKind":"win_named","mapPath":"Local\\vivarium-0123abcd","offsetBytes":0,"byteLength":4096,"readOnly":false,"sessionOwned":true}}

// Tensor 確保
{"jsonrpc":"2.0","id":8,"method":"rpc.shm.alloc","params":{"kind":"tensor","dtype":"f32","shape":[64,64],"readOnly":false}}
{"jsonrpc":"2.0","id":8,"result":{"blob":{"leaseId":"lease-2","mapKind":"win_named","mapPath":"Local\\vivarium-4567ef01","offsetBytes":0,"byteLength":16384,"readOnly":false,"sessionOwned":true},"dtype":"f32","shape":[64,64],"byteStrides":[256,4]}}

// 解放
{"jsonrpc":"2.0","id":9,"method":"rpc.shm.release","params":{"leaseId":"lease-1"}}
{"jsonrpc":"2.0","id":9,"result":{"released":true}}
```

### 通知（`$/cancelRequest`, `$/progress`, `rpc.event`）

```json
// Client -> Host: 協調キャンセル
{"jsonrpc":"2.0","method":"$/cancelRequest","params":{"id":10}}

// Host -> Client: 進捗通知
{"jsonrpc":"2.0","method":"$/progress","params":{"id":10,"progress":0.5,"message":"step 1/2"}}

// Host -> Client: ブロードキャストイベント
{"jsonrpc":"2.0","method":"rpc.event","params":{"topic":"note.added","payload":{"id":1,"text":"Hello"}}}
```

## セッションディスカバリ JSON 形式

```json
{
  "instanceId": "vivarium_studio-12345-a1b2c3d4",
  "packageName": "vivarium_studio",
  "pid": 12345,
  "processStartTime": 134118000000000000,
  "endpoint": "\\\\.\\pipe\\vivarium-vivarium_studio-12345-0123456789abcdef",
  "token": "<64-char-hex-token>",
  "windowTitle": "VivariumSharp WPF Studio",
  "startedAt": "2026-12-31T08:00:00.0000000+00:00"
}
```

### OS 別エンドポイント・ソケットパス規則

- **Windows**: `\\.\pipe\vivarium-<packageName>-<pid>-<rand16>`（`PipeOptions.CurrentUserOnly`）
- **Linux / macOS**: `<baseDir>/v-<user>/v-<pid>-<rand8>.sock`（親ディレクトリ `0700`、ソケット `0600`）。`<baseDir>` は `VivariumHostOptions.XdgRuntimeDir` → 環境変数 `XDG_RUNTIME_DIR` → `/tmp` → `Path.GetTempPath()` の順で解決し、macOS の `sun_path` 104 バイト制限を回避するため常に短縮パスを使用します。
