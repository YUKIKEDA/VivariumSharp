---
sidebar_label: ゼロリフレクション生成器
sidebar_position: 2
---

# ゼロリフレクション Source Generator の設計

`VivariumSharp.Generator` は `IIncrementalGenerator` として実装されており、ビルド時に C# 契約クラスから次の 2 つを同時に出力します。

1. **C# 側**: `Utf8JsonReader` / `Utf8JsonWriter` による直接コーデック、RPC ディスパッチャ、`CreateHost`、`Publish*`、`ExportPythonSdk`
2. **Python 側**: 型ヒント付き `@dataclass(slots=True)`、`Enum`、判別共用体、`VivariumDomainError` サブクラス、Sync / `asyncio` クライアントを含む `__init__.py`

## 中間 IR（SchemaIr）を持たない利点

多言語共通の中間 JSON スキーマを挟まないため、次の無駄がありません。

- C# 固有の型（`Guid`、`DateTimeOffset`、`TimeSpan`、`ReadOnlyMemory<byte>`、`Half`、`decimal`）を直接変換できる。
- `.NET` 標準の `[JsonPropertyName]`・`[JsonPolymorphic]`・`[JsonDerivedType]`・`[JsonStringEnumMemberName]`・`[JsonIgnore]` をそのまま認識できる。
- 外部 CLI ツールを配布・起動する必要がなく、`ExportPythonSdk(dir)` だけで完結する。

## 増分キャッシュ設計

増分パイプライン内では `ISymbol` や `SyntaxNode` を保持せず、文字列フィンガープリントと `DiagnosticInfo` スナップショットのみを保持しています。そのため大規模ソリューションでも IDE の補完や再ビルドを阻害しません。
