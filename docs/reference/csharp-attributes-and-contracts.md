---
sidebar_label: 属性・契約・Roslyn 診断
sidebar_position: 1
---

# C# リファレンス: 属性・契約・Roslyn 診断

すべての属性は `VivariumSharp` 名前空間に定義されています。

## `VivariumContractAttribute`

`partial` クラスを RPC 契約としてマークします。

| メンバー | 型 | 説明 |
| --- | --- | --- |
| `PackageName` | `string` | `ExportPythonSdk` が出力する snake_case の Python パッケージ名。 |
| `EnvPrefix` | `string?` | 接続情報環境変数の接頭辞。省略時は `PackageName` の大文字。 |
| `AppFolder` | `string?` | セッションディスカバリ JSON 保存先フォルダ名。省略時は `PackageName` の PascalCase。 |

```csharp
[VivariumContract("my_studio", EnvPrefix = "MY_STUDIO", AppFolder = "MyStudio")]
public sealed partial class StudioContract
{
}
```

## `VivariumCommandAttribute`

状態を変更する排他ライターゲート上の RPC コマンドメソッドをマークします。

| メンバー | 型 | 説明 |
| --- | --- | --- |
| `WireName` | `string?` | 明示ワイヤ RPC メソッド名（例: `"doc.save"`）。省略時はメソッド名から snake_case を導出します。 |
| `Throws` | `Type?` | 型付きドメインエラー型（レコード、クラス、または `[JsonPolymorphic]` 判別共用体）。 |

```csharp
[VivariumCommand("note.add", Throws = typeof(StudioError))]
public Note AddNote(string text) => new(1, text);
```

## `VivariumQueryAttribute`

読み取り専用の RPC クエリメソッドをマークします。トランザクション外ではリーダーゲート上で並列実行されます。戻り値（`T` / `Task<T>` / `ValueTask<T>`）が必須です。

| メンバー | 型 | 説明 |
| --- | --- | --- |
| `WireName` | `string?` | 明示ワイヤ RPC メソッド名。省略時はメソッド名から snake_case を導出します。 |
| `Throws` | `Type?` | 型付きドメインエラー型。 |

```csharp
[VivariumQuery("note.list")]
public List<Note> ListNotes() => [];
```

## `VivariumEventAttribute`

契約クラスに複数回付与でき、ブロードキャストイベントトピックを宣言します。

| メンバー | 型 | 説明 |
| --- | --- | --- |
| `Topic` | `string` | ワイヤイベントトピック名（例: `"note.added"`）。 |
| `PayloadType` | `Type` | イベントペイロードの CLR 型。 |
| `Summary` | `string?` | Python SDK docstring に埋め込む説明文。 |

```csharp
[VivariumEvent("note.added", typeof(Note), Summary = "ノート追加時に通知します。")]
public sealed partial class StudioContract { }
```

## Source Generator が生成する契約メンバー

`[VivariumContract]` クラスに対して次のメンバーが生成されます。

| 生成メンバー | 説明 |
| --- | --- |
| `VivariumPackageName` | 契約の Python パッケージ名定数。 |
| `Event<PascalTopic>` | 各イベントトピックのワイヤ名定数。 |
| `Publish<PascalTopic>(payload)` | `CreateHost` で関連付けたホストからイベント配信。 |
| `Publish<PascalTopic>(host, payload)` | 明示指定したホストからイベント配信。 |
| `CreateHost(options, transactionHandler)` | `VivariumHost` を生成し、イベントシンクを自動バインド。 |
| `ExportPythonSdk(outputDirectory)` | Python 3.11+ ゲスト SDK パッケージを指定ディレクトリへ出力。 |

## Roslyn 診断コード一覧

| コード | 重大度 | 条件 |
| --- | --- | --- |
| `VIV001` | Error | 契約クラスがトップレベルの非ジェネリック `partial` クラスではない。 |
| `VIV002` | Error | `PackageName`、`EnvPrefix`、`AppFolder` の形式が不正。 |
| `VIV003` | Error | ワイヤ名が空、予約接頭辞（`rpc.` / `$/`）、または重複している。 |
| `VIV004` | Error | 未対応の CLR 型またはハンドラシグネチャ（静的・ジェネリック等）。 |
| `VIV005` | Error | `[VivariumQuery]` の戻り値が `void` / `Task` / `ValueTask`。 |
| `VIV006` | Error | `Throws` 型がレコード・クラス・判別共用体ではない。 |
| `VIV007` | Error | `[JsonPolymorphic]` 型に `[JsonDerivedType]` が 1 つも無い。 |
| `VIV008` | Error | 同一契約内でパラメータ名または生成識別子が衝突している。 |
