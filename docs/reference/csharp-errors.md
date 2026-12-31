---
sidebar_label: エラー型とエラーコード
sidebar_position: 5
---

# C# リファレンス: エラー型とエラーコード

## `VivariumErrorCodes`

| 定数 | 値 | 意味 |
| --- | --- | --- |
| `InvalidRequest` | `-32600` | 不正なリクエスト、または重複した実行中 JSON-RPC `id`。 |
| `MethodNotFound` | `-32601` | 未登録の RPC メソッド。 |
| `InvalidParams` | `-32602` | 型不一致、必須パラメータ欠落、非オブジェクト `params`。 |
| `InternalError` | `-32603` | ホスト内部の未処理エラー。 |
| `Unauthorized` | `-32001` | ハンドシェイク未完了または認証トークン不一致。 |
| `ValidationError` | `-32002` | バリデーション失敗または型付きドメインエラー。 |
| `OperationCancelled` | `-32003` | `$/cancelRequest` による協調キャンセル。 |
| `TransactionAborted` | `-32004` | トランザクション失敗またはロールバック。 |
| `SharedMemoryError` | `-32005` | 共有メモリ確保・クォータ・所有権・レイアウト違反。 |

## `VivariumException`

VivariumSharp が送出する全例外の基底クラスです。バンドラ検証失敗や Python 未検出でも送出されます。

## `VivariumRpcException`

構造化 JSON-RPC 2.0 エラーとして Python 側へ返す例外です。

| プロパティ | 型 | 説明 |
| --- | --- | --- |
| `RpcCode` | `int` | ワイヤ上のエラーコード。 |
| `DataJson` | `ReadOnlyMemory<byte>` | 任意の UTF-8 JSON `error.data`。 |

```csharp
throw new VivariumRpcException(VivariumErrorCodes.ValidationError, "不正な入力です。");
```

## `VivariumDomainException<TError>`

契約の `Throws = typeof(TError)` で宣言された型付きドメインエラーを返す例外です。

| プロパティ | 型 | 説明 |
| --- | --- | --- |
| `Detail` | `TError` | 生成ディスパッチャがゼロリフレクションで `error.data` へ変換するエラー詳細。 |

```csharp
throw new VivariumDomainException<StudioError>(
    new StudioError.InvalidText("空文字は許可されていません。"),
    "入力検証に失敗しました");
```
