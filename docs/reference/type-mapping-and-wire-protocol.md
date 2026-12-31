---
sidebar_label: 型マッピング・ワイヤプロトコル
sidebar_position: 7
---

# 型マッピングとワイヤプロトコル仕様

## C# ↔ JSON ワイヤ ↔ Python 型マッピング

| C# 型 | JSON ワイヤ形式 | Python 型 | 備考 |
| --- | --- | --- | --- |
| `bool` | boolean | `bool` | — |
| `sbyte` / `byte` / `short` / `ushort` / `int` / `uint` / `long` / `ulong` | integer | `int` | 64-bit 整数精度を保持 |
| `Half` / `float` / `double` / `decimal` | number | `float` | — |
| `string` | string | `str` | — |
| `byte[]` / `ReadOnlyMemory<byte>` | Base64 string | `bytes` | `validate=True` で検証 |
| `Guid` | string (`"D"`) | `str` | — |
| `DateTimeOffset` | ISO-8601 string (`"O"`) | `str` | RoundtripKind で復元 |
| `TimeSpan` | number（秒） | `float` | `TotalSeconds` / `FromSeconds` |
| `BlobRef` / `TensorRef` | object | `BlobRef` / `TensorRef` | ゼロコピー共有メモリ記述子 |
| `T[]` / `List<T>` / `IReadOnlyList<T>` | array | `list[T]` | ネスト対応 |
| `Dictionary<string, T>` / `IReadOnlyDictionary<string, T>` | object | `dict[str, T]` | キーは `string` |
| `enum` | string（既定 `snake_case`） | `Enum` | `[JsonStringEnumMemberName]` 対応 |
| `record` / `class` / `struct` | object（既定 `camelCase`） | `@dataclass(slots=True)` | `[JsonPropertyName]` / `[JsonIgnore]` 対応 |
| `[JsonPolymorphic]` + `[JsonDerivedType]` | tagged object（既定 `"kind"`） | `TypeAlias` (Union) | 空バリアント対応 |
| `T?` | value または `null` | `T \| None` | 値型・参照型とも対応 |

## フレーミングと予約 RPC

制御プレーンは LSP 互換の `Content-Length: <bytes>\r\n\r\n<utf8-json>` 上の JSON-RPC 2.0（`protocolVersion: "1.0"`）です。

| メソッド | 種別 | 説明 |
| --- | --- | --- |
| `rpc.handshake` | Request | 接続直後に必須。定数時間比較で 256-bit トークンを検証。 |
| `rpc.ping` | Request | 生存確認とメタデータ取得。 |
| `rpc.batch_transaction` | Request | 複数コマンドを一括実行。失敗時ロールバック（`-32004`）。 |
| `rpc.tx.begin` / `commit` / `rollback` | Request | 単一オーナー対話型トランザクション制御。 |
| `rpc.shm.alloc` / `release` | Request | ゲストセッション所有の共有メモリリース確保・解放。 |
| `$/cancelRequest` | Notification | 実行中リクエストへ協調キャンセル通知。 |
| `$/progress` | Host → Client 通知 | 進捗率（`0.0..1.0`）とメッセージ通知。 |
| `rpc.event` | Host → Client 通知 | 認証済み全セッションへのブロードキャスト通知。 |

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
