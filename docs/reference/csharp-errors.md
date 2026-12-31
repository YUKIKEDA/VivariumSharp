---
sidebar_label: エラー型とエラーコード
sidebar_position: 5
---

# C# リファレンス: エラー型とエラーコード

すべての型は `VivariumSharp` 名前空間に定義されています。使い分けのガイドは [型付きドメインエラー・進捗通知・キャンセルを実装する](../how-to/errors-progress-cancellation.md) を参照してください。

## `VivariumErrorCodes`

VivariumSharp が使用する標準 JSON-RPC 2.0 および拡張エラーコード定数です。

```csharp
public static class VivariumErrorCodes
```

### 定数一覧と Python 例外対応

| 定数 | 値 | 主な発生条件 | 対応する Python 例外（`_errors.py`） |
| --- | --- | --- | --- |
| `InvalidRequest` | `-32600` | 非オブジェクトフレーム、不正 JSON、実行中と重複する JSON-RPC `id` | `VivariumRpcError` |
| `MethodNotFound` | `-32601` | 未登録の RPC メソッド呼び出し | `VivariumMethodNotFoundError` |
| `InvalidParams` | `-32602` | パラメータ型不一致、必須項目欠落、非オブジェクト `params` | `VivariumInvalidParamsError` |
| `InternalError` | `-32603` | ホスト内部の未処理例外 | `VivariumHostError` |
| `Unauthorized` | `-32001` | `rpc.handshake` 未完了、トークン不一致、同時接続上限到達 | `VivariumAuthError` |
| `ValidationError` | `-32002` | バリデーション失敗または型付きドメインエラー（`error.data` 付き） | `VivariumValidationError` / `VivariumDomainError` |
| `OperationCancelled` | `-32003` | `$/cancelRequest` やホスト停止による協調キャンセル | `VivariumCancelledError` |
| `TransactionAborted` | `-32004` | トランザクション開始・コミット失敗、バッチ内クエリ、ロールバック発生 | `VivariumTransactionError` |
| `SharedMemoryError` | `-32005` | 共有メモリクォータ超過、所有権違反、不正な `dtype` / `byteStrides` / 境界 | `VivariumSharedMemoryError` |

### 使用例

```csharp compile
using VivariumSharp;

namespace RefErrors;

internal static class ErrorCodeExample
{
    public static VivariumRpcException MakeQuotaError() =>
        new(VivariumErrorCodes.SharedMemoryError, "共有メモリ上限を超えました。");
}
```

関連: [Python 例外階層](python-guest-sdk.md#例外階層_errorspy)

## `VivariumException`

VivariumSharp が送出するすべての例外の基底クラスです。バンドラの SHA-256 検証失敗、未対応 RID、`VivariumPython.Resolve()` での Python 未検出時にも直接送出されます。

```csharp
public class VivariumException : Exception
```

### コンストラクタ

| シグネチャ | 引数 | 説明 |
| --- | --- | --- |
| `VivariumException(string message, Exception? innerException = null)` | `message`: エラーメッセージ、`innerException`: 原因例外 | 基底例外を初期化します。 |

### 使用例

```csharp compile
using System;
using VivariumSharp;

namespace RefErrors;

internal static class BaseExceptionExample
{
    public static string? TryFindPython()
    {
        try
        {
            return VivariumPython.Resolve().ExecutablePath;
        }
        catch (VivariumException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return null;
        }
    }
}
```

## `VivariumRpcException`

構造化 JSON-RPC 2.0 エラー応答として Python 呼び出し元へ返却される例外です。`VivariumException` を継承します。

```csharp
public class VivariumRpcException : VivariumException
```

### コンストラクタ

| シグネチャ | 引数 | 説明 |
| --- | --- | --- |
| `VivariumRpcException(int rpcCode, string message, ReadOnlyMemory<byte> dataJson = default, Exception? innerException = null)` | `rpcCode`: エラーコード、`message`: メッセージ、`dataJson`: 任意の UTF-8 JSON `error.data`、`innerException`: 原因例外 | JSON-RPC エラー例外を初期化します。 |

### プロパティ

| 名前 | 型 | 説明 |
| --- | --- | --- |
| `RpcCode` | `int` | ワイヤ上の数値エラーコード（[`VivariumErrorCodes`](#vivariumerrorcodes)）。 |
| `DataJson` | `ReadOnlyMemory<byte>` | 任意の UTF-8 JSON エンコード済み `error.data` バイト列。未指定時は空。 |

### 使用例

```csharp compile
using System.Text;
using VivariumSharp;

namespace RefErrors;

internal static class RpcExceptionExample
{
    public static void ThrowInvalid() =>
        throw new VivariumRpcException(
            VivariumErrorCodes.InvalidParams,
            "負のインデックスは指定できません。",
            Encoding.UTF8.GetBytes("""{"field":"index"}"""));
}
```

## `VivariumDomainException<TError>`

契約の `Throws = typeof(TError)` で宣言された型付きドメインエラーを返す例外です。`VivariumRpcException` を継承し、`RpcCode` は常に `VivariumErrorCodes.ValidationError`（`-32002`）になります。生成ディスパッチャが `Detail` をリフレクションゼロで JSON 化し、`error.data` へ設定します。

```csharp
public sealed class VivariumDomainException<TError> : VivariumRpcException
```

### コンストラクタ

| シグネチャ | 引数 | 説明 |
| --- | --- | --- |
| `VivariumDomainException(TError detail, string? message = null)` | `detail`: `error.data` へ変換されるエラー詳細、`message`: 任意メッセージ（省略時は `$"Domain error: {typeof(TError).Name}"`） | 型付きドメインエラー例外を初期化します。 |

### プロパティ

| 名前 | 型 | 説明 |
| --- | --- | --- |
| `Detail` | `TError` | Python 側で `<ErrorType>Error.detail` として復元されるエラー詳細オブジェクト。 |

### 使用例

```csharp compile
using System.Text.Json.Serialization;
using VivariumSharp;

namespace RefErrors;

[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(NotFound), "not_found")]
public abstract record ItemError
{
    private ItemError() { }
    public sealed record NotFound(int Id) : ItemError;
}

internal static class DomainExceptionExample
{
    public static void ThrowNotFound(int id) =>
        throw new VivariumDomainException<ItemError>(
            new ItemError.NotFound(id),
            $"ID {id} が見つかりません。");
}
```

関連: [属性・契約・Roslyn 診断](csharp-attributes-and-contracts.md#vivariumcommandattribute)
