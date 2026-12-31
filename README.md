# VivariumSharp

VivariumSharp は、Pure C#（`net10.0`、NativeAOT 対応、P/Invoke ゼロ、外部 NuGet 依存ゼロ）のアプリケーションに、別プロセス分離された型安全 Python プラグイン基盤・ゼロコピー共有メモリ（DLPack）・外部 VS Code / Jupyter 接続を組み込むフレームワークです。

`[VivariumContract]` を付与した `partial` クラスを書くと、同梱の Roslyn Source Generator（`VivariumSharp.Generator`）が次の 2 つをビルド時に同時生成します。

- **C# 側**: リフレクションゼロの `Utf8JsonReader` / `Utf8JsonWriter` コーデック、RPC ディスパッチャ、`CreateHost`、`Publish<Event>`、`ExportPythonSdk`
- **Python 側**: 標準ライブラリのみで動作する Sync / `asyncio` クライアント、`@dataclass(slots=True)`、`StrEnum`、型付きドメインエラー、DLPack 共有メモリビュー

```mermaid
flowchart LR
  subgraph Host["C# ホスト (.NET 10 / NativeAOT)"]
    Contract["VivariumContract partial class"]
    Gen["VivariumSharp.Generator"]
    Runtime["VivariumHost"]
    Contract --> Gen
    Gen --> Runtime
  end

  subgraph IPC["OS IPC と共有メモリ境界"]
    Pipe["Named Pipe / Unix Domain Socket (JSON-RPC 2.0)"]
    Shm["MemoryMappedFile (1 リース = 1 マッピング)"]
  end

  subgraph Guest["Python 3.11+ (内蔵 / VS Code / Jupyter)"]
    Sdk["生成 Python SDK (標準ライブラリのみ)"]
    Tensor["memoryview / NumPy / DLPack"]
    Sdk --> Tensor
  end

  Runtime <--> Pipe
  Pipe <--> Sdk
  Runtime <--> Shm
  Shm <--> Tensor
```

## 動作要件とインストール

- ホスト: `.NET 10.0` SDK（Windows / Linux / macOS、JIT および NativeAOT 対応）
- ゲスト: CPython 3.11 以降（または `VivariumPython.EnsureBundleAsync` で CPython `3.14.11` / `3.15.3` を自動同梱）

```bash
dotnet add package VivariumSharp --version 0.1.0
```

## 30 秒でわかるコード対比

### C# ホスト側（`[VivariumContract]`）

```csharp compile
using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using VivariumSharp;

namespace QuickShowcase;

public sealed record Note(int Id, string Text);

[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(InvalidText), "invalid_text")]
public abstract record StudioError
{
    private StudioError() { }
    public sealed record InvalidText(string Reason) : StudioError;
}

[VivariumContract("studio")]
[VivariumEvent("note.added", typeof(Note), Summary = "ノート追加時に通知します。")]
public sealed partial class StudioContract
{
    private readonly List<Note> _notes = [];

    [VivariumCommand("note.add", Throws = typeof(StudioError))]
    public Note AddNote(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new VivariumDomainException<StudioError>(new StudioError.InvalidText("本文は必須です。"));
        var note = new Note(_notes.Count + 1, text);
        _notes.Add(note);
        PublishNoteAdded(note);
        return note;
    }

    [VivariumQuery("note.list")]
    public List<Note> ListNotes() => [.. _notes];

    [VivariumCommand("tensor.alloc_f32")]
    public TensorRef AllocTensor(VivariumRequestContext ctx, long count)
    {
        using SharedTensor<float> t = ctx.AllocTensor<float>([count]);
        t.AsSpan().Fill(2.5f);
        return t.Descriptor;
    }
}
```

### Python ゲスト側（自動生成 SDK・外部依存ゼロ）

```python
import studio

with studio.connect() as app:
    app.add_event_listener(lambda topic, payload: print("EVENT:", topic, payload))

    note = app.note.add(text="Hello from Python")
    print(app.note.list())

    # 型付きドメインエラーをそのまま捕捉する
    try:
        app.note.add(text="")
    except studio.StudioErrorError as exc:
        print(exc.detail)  # StudioErrorInvalidText(reason='本文は必須です。')

    # ゼロコピー共有メモリ（memoryview / NumPy / DLPack）
    ref = app.tensor.alloc_f32(count=1024)
    with app.open_tensor(ref) as view:
        mv = view.as_memoryview()
        mv[0] = 42.0
        del mv
        view.flush()
```

## 主な実装パターン

### 1. ゼロコピー共有メモリ（`AllocTensor<T>` ↔ DLPack）

型引数 `T` から DLPack `dtype`（`"f32"` など）を自動導出します。

```csharp
using SharedTensor<float> heatmap = ctx.AllocTensor<float>([512, 512]);
heatmap.AsSpan().Fill(0.0f);
return heatmap.Descriptor;
```

### 2. WPF / WinUI / Avalonia UI スレッド同期

`CaptureUiSynchronizationContext()` を呼ぶと、コマンドとトランザクションコールバックを UI スレッド上で実行できます。終了時は `await host.DisposeAsync()` を使います。

```csharp
VivariumHostOptions options = new VivariumHostOptions
{
    WindowTitle = "My Studio",
    EnableSessionDiscovery = true,
}.CaptureUiSynchronizationContext(marshalQueries: true);

await using VivariumHost host = contract.CreateHost(options);
host.Start();
```

### 3. VS Code / Jupyter からのライブ接続

`EnableSessionDiscovery = true` で起動したアプリには、環境変数なしで外部 Python セッションから接続できます。

```python
import vivarium_studio

with vivarium_studio.connect(window_title="My Studio") as app:
    print(app.canvas.list_items())
```

### 4. ポータブル CPython の自動同梱

`VivariumPython.EnsureBundleAsync` は CPython `3.14.11` / `3.15.3` のダウンロード、SHA-256 検証、展開、`_pth` パッチ、`pip` 導入を非同期実行します。

```csharp
VivariumPythonBundleResult bundle = await VivariumPython.EnsureBundleAsync(new VivariumPythonBundleOptions
{
    OutputDirectory = AppContext.BaseDirectory,
    Version = "3.15",
    Packages = ["numpy"],
});
```

### 5. NativeAOT 単一バイナリ公開

リフレクションを使用しないため、NuGet パッケージ利用時は追加設定なしで `PublishAot=true` を有効化できます。

```bash
dotnet publish -c Release -r win-x64 -p:PublishAot=true -o artifacts/publish
```

## リポジトリ同梱サンプルとテストの実行

```bash
# コンソールサンプル（JIT）
dotnet run --project samples/VivariumSharp.Sample/VivariumSharp.Sample.csproj -c Release

# NativeAOT 単一バイナリ公開と実行（Windows）
dotnet publish samples/VivariumSharp.Sample/VivariumSharp.Sample.csproj -c Release -r win-x64 -p:PublishAot=true -o artifacts/sample-aot
./artifacts/sample-aot/VivariumSharp.Sample.exe

# WPF デスクトップサンプルのヘッドレス検証（Windows）
dotnet run --project samples/VivariumSharp.WpfSample/VivariumSharp.WpfSample.csproj -c Release -- --headless-smoke

# 全テスト実行（単体 + 開発規範 + ドキュメント整合性 + 実 Python E2E）
dotnet test VivariumSharp.sln -c Release
```

## ドキュメント（Diátaxis 構成）

全公開 API のシグネチャ・既定値・例外仕様・Roslyn 診断コード・ワイヤ JSON スキーマ・解説は `docs/`（Docusaurus 3 サイト）に収録しています。

| セクション | 目的 | ページ |
| --- | --- | --- |
| **チュートリアル** | 順に手を動かして学ぶ | [最初のプラグイン](docs/tutorials/getting-started.md) / [トランザクションとテンソル](docs/tutorials/transactions-and-tensors.md) / [WPF デスクトップ連携](docs/tutorials/wpf-desktop-plugin.md) |
| **ハウツーガイド** | 特定の課題を解決する | [UI スレッド同期](docs/how-to/marshal-ui-thread.md) / [ゼロコピーテンソル](docs/how-to/zero-copy-tensors.md) / [トランザクション](docs/how-to/transactions-and-rollback.md) / [エラー・進捗・キャンセル](docs/how-to/errors-progress-cancellation.md) / [スクリプト監視とストリーム](docs/how-to/supervise-and-stream-scripts.md) / [VS Code・Jupyter 接続](docs/how-to/attach-vscode-jupyter.md) / [CPython 同梱](docs/how-to/bundle-portable-python.md) / [NativeAOT 公開](docs/how-to/publish-nativeaot.md) |
| **リファレンス** | 正確な仕様・全 API を引く | [属性・契約・診断](docs/reference/csharp-attributes-and-contracts.md) / [Host と Context](docs/reference/csharp-host-and-context.md) / [共有メモリ](docs/reference/csharp-shared-memory.md) / [Python 解決・バンドラ](docs/reference/csharp-python-and-bundler.md) / [エラー型](docs/reference/csharp-errors.md) / [Python ゲスト SDK](docs/reference/python-guest-sdk.md) / [型マッピング・プロトコル](docs/reference/type-mapping-and-wire-protocol.md) |
| **解説** | 設計判断と不変条件を理解する | [アウトオブプロセス分離](docs/explanation/out-of-process-architecture.md) / [ゼロリフレクション生成器](docs/explanation/zero-reflection-source-generator.md) / [並行実行と共有メモリ所有権](docs/explanation/concurrency-and-shared-memory.md) |

ローカルでドキュメントサイトをビルドするには次のコマンドを実行します。

```bash
npm --prefix website install
npm --prefix website run build:all
```

## ライセンス

[MIT](LICENSE)
