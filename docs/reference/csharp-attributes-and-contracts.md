---
sidebar_label: 属性・契約・Roslyn 診断
sidebar_position: 1
---

# C# リファレンス: 属性・契約・Roslyn 診断

すべての属性は `VivariumSharp` 名前空間に定義されています。設計背景は [ゼロリフレクション Source Generator の設計](../explanation/zero-reflection-source-generator.md) を参照してください。

## `VivariumContractAttribute`

`partial` クラスを VivariumSharp の RPC 契約としてマークします。

```csharp
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
public sealed class VivariumContractAttribute : Attribute
```

### コンストラクタ

| シグネチャ | 引数 | 説明 |
| --- | --- | --- |
| `VivariumContractAttribute(string packageName)` | `packageName`: 小文字 `snake_case` 識別子 | 生成する Python パッケージ名を指定します。 |

### プロパティ

| 名前 | 型 | 既定値 | 説明 |
| --- | --- | --- | --- |
| `PackageName` | `string` | 必須 | `ExportPythonSdk` が出力する Python パッケージ名。 |
| `EnvPrefix` | `string?` | `PackageName` の大文字 | `<ENV_PREFIX>_PIPE` などの環境変数接頭辞（大文字英数字と `_` のみ）。 |
| `AppFolder` | `string?` | `PackageName` の PascalCase | セッションディスカバリ JSON のフォルダ名（パス区切り不可）。 |

### 使用例

```csharp compile
using VivariumSharp;

namespace RefAttrs;

[VivariumContract("my_studio", EnvPrefix = "MY_STUDIO", AppFolder = "MyStudio")]
public sealed partial class StudioContract
{
}
```

関連: [最初の Python プラグインをゼロから動かす](../tutorials/getting-started.md)

## `VivariumCommandAttribute`

状態を変更する RPC コマンドハンドラメソッドをマークします。トランザクション外では排他ライターゲート上で直列実行されます。

```csharp
[AttributeUsage(AttributeTargets.Method, Inherited = false, AllowMultiple = false)]
public sealed class VivariumCommandAttribute : Attribute
```

### コンストラクタ

| シグネチャ | 引数 | 説明 |
| --- | --- | --- |
| `VivariumCommandAttribute(string? wireName = null)` | `wireName`: `"namespace.method"` または `"method"` | 省略時はメソッド名末尾の `Async` を除き `snake_case` を導出します。 |

### プロパティ

| 名前 | 型 | 既定値 | 説明 |
| --- | --- | --- | --- |
| `WireName` | `string?` | `null` | 明示指定されたワイヤ RPC メソッド名。 |
| `Throws` | `Type?` | `null` | 型付きドメインエラー型（`record`、`class`、または `[JsonPolymorphic]` 判別共用体）。 |

### 使用例

```csharp compile
using VivariumSharp;

namespace RefAttrs;

public sealed record AppError(string Reason);

[VivariumContract("cmd_demo")]
public sealed partial class CmdContract
{
    [VivariumCommand("doc.save", Throws = typeof(AppError))]
    public void Save(string path)
    {
        if (string.IsNullOrEmpty(path))
            throw new VivariumDomainException<AppError>(new AppError("path is required"));
    }
}
```

関連: [トランザクションと自動ロールバックを実装する](../how-to/transactions-and-rollback.md)

## `VivariumQueryAttribute`

読み取り専用の RPC クエリハンドラメソッドをマークします。トランザクション外ではリーダーゲート上で並列実行できます。戻り値（`T` / `Task<T>` / `ValueTask<T>`）が必須です。

```csharp
[AttributeUsage(AttributeTargets.Method, Inherited = false, AllowMultiple = false)]
public sealed class VivariumQueryAttribute : Attribute
```

### コンストラクタ

| シグネチャ | 引数 | 説明 |
| --- | --- | --- |
| `VivariumQueryAttribute(string? wireName = null)` | `wireName`: `"namespace.method"` または `"method"` | 省略時はメソッド名末尾の `Async` を除き `snake_case` を導出します。 |

### プロパティ

| 名前 | 型 | 既定値 | 説明 |
| --- | --- | --- | --- |
| `WireName` | `string?` | `null` | 明示指定されたワイヤ RPC メソッド名。 |
| `Throws` | `Type?` | `null` | 型付きドメインエラー型。 |

### 使用例

```csharp compile
using System.Collections.Generic;
using VivariumSharp;

namespace RefAttrs;

[VivariumContract("qry_demo")]
public sealed partial class QryContract
{
    [VivariumQuery("item.list")]
    public List<string> ListItems() => [];
}
```

関連: [並行実行ゲートと共有メモリ所有権モデル](../explanation/concurrency-and-shared-memory.md)

## `VivariumEventAttribute`

契約クラスに複数回付与でき、認証済み全クライアントへブロードキャストするイベントトピックを宣言します。

```csharp
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = true)]
public sealed class VivariumEventAttribute : Attribute
```

### コンストラクタ

| シグネチャ | 引数 | 説明 |
| --- | --- | --- |
| `VivariumEventAttribute(string topic, Type payloadType)` | `topic`: イベントトピック名、`payloadType`: CLR 型 | イベントトピックとペイロード型を登録します。 |

### プロパティ

| 名前 | 型 | 既定値 | 説明 |
| --- | --- | --- | --- |
| `Topic` | `string` | 必須 | ワイヤ上のイベントトピック名（例: `"note.added"`）。 |
| `PayloadType` | `Type` | 必須 | JSON シリアライズされるペイロード CLR 型。 |
| `Summary` | `string?` | `null` | Python ゲスト SDK の生成コメント・説明に埋め込む文字列。 |

### 使用例

```csharp compile
using VivariumSharp;

namespace RefAttrs;

public sealed record ChangedEvent(int Revision);

[VivariumContract("ev_demo")]
[VivariumEvent("doc.changed", typeof(ChangedEvent), Summary = "ドキュメント更新通知。")]
public sealed partial class EvContract
{
    [VivariumCommand("doc.touch")]
    public void Touch(int revision) => PublishDocChanged(new ChangedEvent(revision));
}
```

関連: [Python ゲスト SDK リファレンス](python-guest-sdk.md)

## サポートされるハンドラ戻り値と自動注入パラメータ

### 戻り値形状

| C# 戻り値型 | `[VivariumCommand]` | `[VivariumQuery]` |
| --- | --- | --- |
| `void` | 可 | 不可（`VIV005`） |
| `T` | 可 | 可 |
| `Task` | 可 | 不可（`VIV005`） |
| `Task<T>` | 可 | 可 |
| `ValueTask` | 可 | 不可（`VIV005`） |
| `ValueTask<T>` | 可 | 可 |

### 自動注入される特殊パラメータ

次の 3 型はハンドラの任意の引数位置に置けます。ワイヤ JSON 引数と Python SDK シグネチャからは自動的に除外されます。

- `VivariumRequestContext`
- `System.Threading.CancellationToken`
- `System.IProgress<VivariumProgress>`

## Source Generator が契約クラスへ生成するメンバー

| 生成メンバー | シグネチャ | 説明 |
| --- | --- | --- |
| `VivariumPackageName` | `public const string VivariumPackageName` | 契約で指定した Python パッケージ名。 |
| `Event<PascalTopic>` | `public const string Event<PascalTopic>` | 各 `[VivariumEvent]` トピックの定数文字列。 |
| `Publish<PascalTopic>(payload)` | `public void Publish<PascalTopic>(<Payload> payload)` | `CreateHost` で関連付けたホストからイベントを配信します。 |
| `Publish<PascalTopic>(host, payload)` | `public static void Publish<PascalTopic>(VivariumHost host, <Payload> payload)` | 明示指定したホストからイベントを配信します。 |
| `CreateHost(...)` | `public VivariumHost CreateHost(VivariumHostOptions? options = null, IVivariumTransactionHandler? transactionHandler = null)` | 契約記述子・スケジューラ・トランザクションハンドラを組み込んだ `VivariumHost` を生成します。 |
| `ExportPythonSdk(dir)` | `public static void ExportPythonSdk(string outputDirectory)` | `<outputDirectory>/<package_name>/` 配下へ 5 ファイル（`__init__.py`, `_errors.py`, `_runtime.py`, `_shm.py`, `py.typed`）を LF 改行で出力します。 |

## Roslyn 診断コード一覧（`VIV001` 〜 `VIV008`）

すべて重大度 `Error` です。

### `VIV001`: 契約クラスがトップレベル非ジェネリック `partial` クラスではない

- **NG**: `public sealed class BadContract { }` またはネストクラス・ジェネリッククラス
- **OK**: `public sealed partial class GoodContract { }`

### `VIV002`: 契約メタデータ（`PackageName` / `EnvPrefix` / `AppFolder`）の形式が不正

- **NG**: `[VivariumContract("MyApp")]`（大文字）、`EnvPrefix = "bad-prefix"`、`AppFolder = "a/b"`
- **OK**: `[VivariumContract("my_app", EnvPrefix = "MY_APP", AppFolder = "MyApp")]`

### `VIV003`: ワイヤ名が空、予約接頭辞、または重複している

- **NG**: `[VivariumCommand("rpc.custom")]`、`[VivariumCommand("$/ping")]`、同一契約内での重複 `"doc.save"`
- **OK**: `[VivariumCommand("doc.save")]`（ドットは最大 1 個、`"namespace.method"` または `"method"`）

### `VIV004`: 未対応の CLR 型またはハンドラシグネチャ

- **NG**: `static` / ジェネリックメソッド、キーが `string` 以外の `Dictionary<int, string>`、未対応型（`object`, `IntPtr`, デリゲート等）
- **OK**: 非静的・非ジェネリックのインスタンスメソッドと [型マッピング表](type-mapping-and-wire-protocol.md) のサポート型

### `VIV005`: `[VivariumQuery]` の戻り値がない

- **NG**: `[VivariumQuery("status.check")] public void Check() { }`
- **OK**: `[VivariumQuery("status.check")] public bool Check() => true;`

### `VIV006`: `Throws` 型が不正

- **NG**: `[VivariumCommand("x.run", Throws = typeof(int))]`（プリミティブや `enum` は指定不可）
- **OK**: `record` / `class` または `[JsonPolymorphic]` 判別共用体

### `VIV007`: `[JsonPolymorphic]` 型に `[JsonDerivedType]` が 1 つもない

- **NG**: `[JsonPolymorphic] public abstract record EmptyUnion { }`
- **OK**: 1 つ以上の `[JsonDerivedType(typeof(VariantA), "a")]` を付与する

### `VIV008`: 識別子またはパラメータ名が衝突している

- **NG**: 同一メソッド内で `fooBar` と `[JsonPropertyName("fooBar")] other` が衝突、複数イベントの PascalCase / Python 定数名変換結果が衝突、`"a.b_c"` と `"a_b.c"` の C# ディスパッチャ名衝突、同一名前空間内の `"note.getId"` と `"note.get_id"` の Python メソッド名衝突、または `Client` / `AsyncClient` 予約メンバー名（`ping`, `transaction`, `alloc_blob`, `alloc_tensor`, `open_blob`, `open_tensor`, `add_event_listener`, `remove_event_listener`, `poll_event`, `close`, `_conn`）との衝突
- **OK**: ワイヤ名および変換後識別子が一意になり、予約メンバー名と衝突しないようリネームする
