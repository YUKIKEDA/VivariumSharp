# VivariumSharp

**VivariumSharp** は、Pure C#（`net10.0` / NativeAOT 対応 / P/Invoke ゼロ / 外部 NuGet 依存ゼロ）で構築されたデスクトップ・業務アプリケーションに、**別プロセス分離された型安全 Python プラグイン実行基盤・ゼロコピー共有メモリ（DLPack）・外部 VS Code / Jupyter 接続**を組み込むフレームワークです。

`[VivariumContract]` を付けた `partial` クラスを書くだけで、同梱の Roslyn Source Generator が **リフレクションゼロの JSON シリアライザー** と **外部 PyPI 依存ゼロの Sync / `asyncio` Python ゲスト SDK** を同時に生成します。

```mermaid
flowchart LR
  subgraph Host["C# ホスト (.NET 10 / NativeAOT)"]
    Contract["[VivariumContract]\npartial class"] --> Gen["Roslyn Source Generator\n(リフレクションゼロ)"]
    Gen --> Runtime["VivariumHost\n(R/W ゲート・SHM・監視ランナー)"]
  end

  subgraph IPC["OS IPC・共有メモリ境界"]
    Pipe["Named Pipe / Unix Domain Socket\n(JSON-RPC 2.0 + 256-bit 認証)"]
    Shm["MemoryMappedFile\n(1 リース = 1 OS マッピング)"]
  end

  subgraph Guest["Python 3.11+ (内蔵 / VS Code / Jupyter)"]
    Sdk["生成 Python SDK\n(依存ゼロ / Sync・asyncio)"]
    Tensor["memoryview / NumPy / PyTorch\n(DLPack ゼロコピー)"]
    Sdk --> Tensor
  end

  Runtime <--> Pipe <--> Sdk
  Runtime <--> Shm <--> Tensor
```

## 30 秒でわかる使い勝手

左が C# ホストの契約定義、右が自動生成された Python SDK の呼び出しコードです。外部 IDL も CLI も必要ありません。

### C# ホスト側（`[VivariumContract]`）

```csharp compile
using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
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

    # 型付きドメインエラーをそのまま捕捉
    try:
        app.note.add(text="")
    except studio.StudioErrorError as exc:
        print(exc.detail)  # StudioErrorInvalidText(reason='本文は必須です。')

    # ゼロコピー共有メモリ（DLPack / NumPy / memoryview）
    ref = app.tensor.alloc_f32(count=1024)
    with app.open_tensor(ref) as view:
        mv = view.as_memoryview()
        mv[0] = 42.0
        view.flush()
```

## 主なユースケース別のコード例

### 1. ゼロコピー共有メモリ（`AllocTensor<T>` ↔ DLPack / NumPy / `memoryview`）

`T` から DLPack `dtype` が自動導出されるため、文字列指定（`"f32"` など）のタイポがありません。

```csharp
using SharedTensor<float> heatmap = ctx.AllocTensor<float>([512, 512]);
heatmap.AsSpan().Fill(0.0f);
return heatmap.Descriptor; // Python 側で np.from_dlpack / view.as_memoryview() で直接編集
```

### 2. WPF / WinUI / Avalonia UI スレッド同期と自動ロールバック

`CaptureUiSynchronizationContext()` を呼ぶだけで、コマンドやトランザクションを UI スレッド上で安全に実行できます。Python 側が途中で例外終了・クラッシュしても、対話型トランザクションは自動ロールバックされます。

```csharp
VivariumHostOptions options = new VivariumHostOptions
{
    WindowTitle = "My Studio",
    EnableSessionDiscovery = true,
}.CaptureUiSynchronizationContext(marshalQueries: true);

await using VivariumHost host = contract.CreateHost(options);
host.Start();
```

### 3. 稼働中アプリへ VS Code / Jupyter から 1 行接続

`EnableSessionDiscovery = true` のアプリには、環境変数やポート番号なしで外部 Python セッションから接続できます。

```python
import vivarium_studio

with vivarium_studio.connect(window_title="My Studio") as app:
    print(app.canvas.list_items())
```

### 4. ポータブル CPython ランタイムの自動同梱（`EnsureBundleAsync`）

外部ツール不要、サードパーティ NuGet 依存ゼロで、CPython 3.14 / 3.15 のダウンロード・SHA-256 検証・展開・`_pth` パッチ・`pip` / wheelhouse 導入を非同期で完結できます。

```csharp
VivariumPythonBundleResult bundle = await VivariumPython.EnsureBundleAsync(new VivariumPythonBundleOptions
{
    OutputDirectory = AppContext.BaseDirectory,
    Version = "3.15",
    Packages = ["numpy"],
});
```

## すぐ動かす

```bash
# コンソールサンプル（JIT）
dotnet run --project samples/VivariumSharp.Sample/VivariumSharp.Sample.csproj -c Release

# NativeAOT 単一バイナリ公開 & 実行（Windows）
dotnet publish samples/VivariumSharp.Sample/VivariumSharp.Sample.csproj -c Release -r win-x64 -p:PublishAot=true -o artifacts/sample-aot
./artifacts/sample-aot/VivariumSharp.Sample.exe

# WPF デスクトップサンプルのヘッドレス検証（Windows）
dotnet run --project samples/VivariumSharp.WpfSample/VivariumSharp.WpfSample.csproj -c Release -- --headless-smoke

# テスト実行（単体 + ドキュメント検証 + 実 Python 3.15 E2E + 敵対的適合テスト）
dotnet test VivariumSharp.sln -c Release
```

## ドキュメント（Diátaxis 構成）

全公開 API の詳細・使用例・Roslyn 診断コード・プロトコル仕様は、Docusaurus 3 サイト（`docs/`）で **Diátaxis** 4 象限に整理しています。

| セクション | 目的 | 主なページ |
| --- | --- | --- |
| **チュートリアル** | 手を動かして学ぶ | [最初のプラグインを作る](docs/tutorials/getting-started.md) / [WPF デスクトップ連携](docs/tutorials/wpf-desktop-plugin.md) |
| **ハウツーガイド** | 特定の課題を解決する | [UI スレッド同期](docs/how-to/marshal-ui-thread.md) / [ゼロコピーテンソル](docs/how-to/zero-copy-tensors.md) / [トランザクション](docs/how-to/transactions-and-rollback.md) / [エラー・進捗・キャンセル](docs/how-to/errors-progress-cancellation.md) / [VS Code・Jupyter 接続](docs/how-to/attach-vscode-jupyter.md) / [CPython 同梱](docs/how-to/bundle-portable-python.md) / [NativeAOT 公開](docs/how-to/publish-nativeaot.md) |
| **リファレンス** | 正確な仕様・全 API を引く | [属性・契約・診断](docs/reference/csharp-attributes-and-contracts.md) / [Host と Context](docs/reference/csharp-host-and-context.md) / [共有メモリ](docs/reference/csharp-shared-memory.md) / [Python 解決・バンドラ](docs/reference/csharp-python-and-bundler.md) / [エラー型](docs/reference/csharp-errors.md) / [Python ゲスト SDK](docs/reference/python-guest-sdk.md) / [型マッピング・プロトコル](docs/reference/type-mapping-and-wire-protocol.md) |
| **解説** | 設計理由を理解する | [アウトオブプロセス分離](docs/explanation/out-of-process-architecture.md) / [ゼロリフレクション生成器](docs/explanation/zero-reflection-source-generator.md) / [並行実行と共有メモリ所有権](docs/explanation/concurrency-and-shared-memory.md) |

ローカルでドキュメントサイトをビルド・閲覧するには、次のコマンドを実行します。

```bash
npm --prefix website install
npm --prefix website run build:all
```

## ライセンス

[MIT](LICENSE)
