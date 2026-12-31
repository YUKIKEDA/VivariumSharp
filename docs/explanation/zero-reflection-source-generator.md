---
sidebar_label: ゼロリフレクション生成器
sidebar_position: 2
---

# ゼロリフレクション Source Generator の設計

`VivariumSharp.Generator` は Roslyn の `IIncrementalGenerator` として動作し、コンパイル時に C# 契約クラスから **C# 側コーデック／ディスパッチャ** と **Python 3.11+ ゲスト SDK** を同時に生成します。

## なぜ `System.Text.Json` のリフレクションや `JsonSerializerContext` だけでは足りないのか

リフレクションベースの `JsonSerializer` は、`PublishAot=true` や IL Trimming 有効時に警告を出し、未使用と誤判定された型情報やコンストラクタが実行時に欠落します。

一方、標準の `JsonSerializerContext`（ソース生成）は DTO 単位の JSON 変換しか担えません。プラグイン RPC 基盤ではさらに次の責務が必要です。

1. メソッド引数・戻り値・`[VivariumCommand]` / `[VivariumQuery]` のワイヤ名マッピングとディスパッチテーブル生成。
2. `VivariumRequestContext`・`CancellationToken`・`IProgress<VivariumProgress>` の任意位置自動注入とワイヤ引数からの除外。
3. `Throws = typeof(TError)` による `VivariumDomainException<TError>` の捕捉と `error.data` シリアライズ。
4. Python 側の `@dataclass(slots=True)`・`StrEnum`・`Union`・`Client`・`AsyncClient`・`<ErrorType>Error` の同期生成。

VivariumSharp は中間 JSON スキーマファイルや外部コード生成 CLI を挟まず、`[VivariumContract]` を付けた C# コードを単一情報源として直接両言語を生成します。

## 増分パイプラインの構造

```mermaid
flowchart LR
  Attr["ForAttributeWithMetadataName (VivariumContractAttribute)"] --> Extract["ContractExtractor (型検証と診断生成)"]
  Extract --> Cache["EquatableContractResult (文字列フィンガープリント)"]
  Cache --> CsEmit["CSharpContractEmitter (Utf8JsonReader / Writer)"]
  Cache --> PyEmit["PythonSdkEmitter (Client / AsyncClient / DTO)"]
  CsEmit --> Out["*.Vivarium.g.cs (ソース追加)"]
  PyEmit --> Out
```

IDE での入力補完や大規模ソリューションの再ビルドを遅延させないため、増分キャッシュをまたぐ `EquatableContractResult` には `ISymbol` や `SyntaxNode` を一切保持しません。

- 契約・イベント・メソッド・引数・列挙・オブジェクト・共用体を正規化した文字列フィンガープリントで等価判定します。
- 診断情報（`VIV001`〜`VIV008`）は `DiagnosticInfo` として `FilePath`・`TextSpan`・`LinePositionSpan`・書式引数文字列のみへ変換して保持します。

これにより、契約に関係ないメソッド本体を編集しても C# コーデックと Python SDK の再生成はスキップされます。

## 双方向ワイヤファイアウォール

生成コードは、C# ホストと Python ゲストの両端で入力を厳格に検証します。

| 境界 | 検証内容 | 違反時の挙動 |
| --- | --- | --- |
| フレーム読込（ホスト） | 非オブジェクト JSON、JSON 構文エラー | `-32600`（`InvalidRequest`） |
| 実行中 `id` 重複（ホスト） | 同一セッション内で処理中の JSON-RPC `id` と衝突 | 元の実行中処理を中断せず、重複呼び出しのみ `-32600` で拒否 |
| 引数検証（ホスト） | 非オブジェクト `params`、必須パラメータ欠落、型不一致 | `-32602`（`InvalidParams`） |
| 未知プロパティ（ホスト / ゲスト） | 既知名に一致しない JSON キー | `reader.Skip()` で安全に読み飛ばし（前方互換性） |
| Base64 バイナリ（ゲスト） | `byte[]` / `ReadOnlyMemory<byte>` 復元 | `base64.b64decode(..., validate=True)` で不正文字を拒否 |
| 非 null 戻り値（ゲスト） | 非バッチ時に `null` 応答を受信 | `VivariumValidationError`（`-32002`）を送出。バッチ記録中は `in_batch_transaction` 判定で `cast(Any, None)` を返却 |

## 生成 Python SDK の品質保証

`PythonSdkEmitter` が生成する `__init__.py` は、次の制約を満たすように設計されています。

- **組み込み型シャドウ回避**: RPC メソッド名が `list` や `dict` になっても型注釈が壊れないよう、配列・辞書型ヒントを `builtins.list[...]` / `builtins.dict[...]` と修飾します。
- **LF 改行統一**: Windows ホスト上で `ExportPythonSdk` を実行しても、`__init__.py` を含む全 5 ファイルが LF 改行（UTF-8 BOM なし）で書き出されます。
- **`ruff` + `ty` 3 OS 合格**: CI ではサンプルからエクスポートした実パッケージに対して `ruff check`（Google docstring 含む）、`ruff format --check`、および `ty check --error-on-warning`（`win32` / `linux` / `darwin`）を実行します。
- **PEP 561 対応**: `py.typed` マーカーを同梱するため、VS Code（Pylance / Pyright）や `ty` で追加設定なしに型推論が有効になります。

## 設計上の割り切りと制約

中間表現ファイルや動的コード生成を廃する代わりに、次の制約をコンパイル時診断（`VIV001`〜`VIV008`）で明示的に課しています。

| 制約 | 診断コード | 理由 |
| --- | --- | --- |
| 契約クラスはトップレベル非ジェネリック `partial class` | `VIV001` | 生成 partial 宣言と型引数解決を一意に保つため |
| 静的 / ジェネリックメソッドは RPC ハンドラ不可 | `VIV004` | リフレクションなしの固定ディスパッチテーブルへ登録するため |
| 辞書キー型は `string` のみ | `VIV004` | JSON オブジェクトのキー制約と直接対応させるため |
| 多態型は `[JsonDerivedType]` で閉じた集合として宣言 | `VIV007` | NativeAOT 環境でも実行時型探索を行わず全分岐を生成するため |
| `[VivariumQuery]` は戻り値必須 | `VIV005` | 副作用のない読み取り専用メソッドという契約を明確化するため |

## 関連ページ

- [属性・契約・Roslyn 診断](../reference/csharp-attributes-and-contracts.md)
- [型マッピングとワイヤプロトコル仕様](../reference/type-mapping-and-wire-protocol.md)
- [NativeAOT 単一バイナリとして公開する](../how-to/publish-nativeaot.md)
