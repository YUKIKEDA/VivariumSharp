---
sidebar_label: WPF デスクトップアプリに組み込む
sidebar_position: 3
---

# WPF デスクトップアプリに組み込む

このチュートリアルでは、リポジトリ同梱の `samples/VivariumSharp.WpfSample` の実装を追いながら、WPF アプリケーションへ次の 4 機能を組み込む手順を学びます。

1. `CaptureUiSynchronizationContext` による UI スレッド同期
2. 対話型トランザクションと Undo/Redo スナップショットスタックの統合
3. ゼロコピー 2D `float32` ヒートマップの `BitmapSource` 描画
4. `EnableSessionDiscovery` による外部ターミナル / Jupyter からのライブ接続

## 1. 同梱サンプルを動かして完成像を確認する

まずヘッドレススモークテストを実行し、3 つの Python プラグインと Undo/Redo が自動検証されることを確認します（Windows のみ）。

```bash
dotnet run --project samples/VivariumSharp.WpfSample/VivariumSharp.WpfSample.csproj -c Release -- --headless-smoke
```

次の 1 行が表示されれば成功です。

```text
WPF_HEADLESS_SMOKE_OK items=13 heatmap=64x64
```

GUI を起動する場合は引数を外して実行します。

```bash
dotnet run --project samples/VivariumSharp.WpfSample/VivariumSharp.WpfSample.csproj -c Release
```

ウィンドウのボタンから **スパイラル配置**（12 図形を 1 Undo で追加）、**ヒートマップ生成**（64×64 共有メモリ描画）、**Undo** / **Redo** を操作できます。

![VivariumSharp WPF Studio の実行画面](./assets/wpf-studio.png)

このスクリーンショットは次のコマンドで再生成できます。

```bash
dotnet run --project samples/VivariumSharp.WpfSample/VivariumSharp.WpfSample.csproj -c Release -- --capture-screenshot docs/tutorials/assets/wpf-studio.png
```

## 2. プロジェクトファイルと状態モデルを用意する

`VivariumSharp.WpfSample.csproj` は `net10.0-windows` と `<UseWPF>true</UseWPF>` を有効にします。

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>WinExe</OutputType>
    <TargetFramework>net10.0-windows</TargetFramework>
    <UseWPF>true</UseWPF>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="VivariumSharp" Version="0.1.0" />
  </ItemGroup>
  <ItemGroup>
    <None Update="Plugins\*.py" CopyToOutputDirectory="PreserveNewest" />
  </ItemGroup>
</Project>
```

状態モデル `StudioDocument`（`samples/VivariumSharp.WpfSample/StudioDocument.cs`）は `ObservableCollection<CanvasItemDto>` と Undo/Redo スタックを保持し、すべての操作前に `_dispatcher.CheckAccess()` で UI スレッドを検証します。

```csharp
public Snapshot CaptureSnapshot() =>
    new(_nextId, [.. Items], _heatmapWidth, _heatmapHeight, _heatmapData is null ? null : [.. _heatmapData]);

public void Restore(Snapshot snap)
{
    _nextId = snap.NextId;
    Items.Clear();
    foreach (CanvasItemDto item in snap.Items)
    {
        Items.Add(item);
    }
    _heatmapWidth = snap.HeatmapWidth;
    _heatmapHeight = snap.HeatmapHeight;
    // 復元後の変更が履歴スナップショットを破壊しないよう配列を複製する。
    _heatmapData = snap.Heatmap is null ? null : [.. snap.Heatmap];
    HeatmapChanged?.Invoke(_heatmapWidth, _heatmapHeight, _heatmapData);
}
```

## 3. 契約クラスと Undo/Redo トランザクションを実装する

`StudioContract`（`samples/VivariumSharp.WpfSample/StudioContract.cs`）は、トランザクション内外で Undo 粒度を揃える `RunMutating<T>` ヘルパーを持ちます。

- トランザクション外（`_activeTx is null`）: 1 回のコマンド呼び出しにつき 1 つの Undo エントリを積みます。
- トランザクション内（`_activeTx is not null`）: 複数コマンドの実行中は履歴を積まず、`CommitAsync` 時点で開始前スナップショットを 1 件だけ Undo スタックへ積みます。

ヒートマップ転送は、次の 2 メソッドでゼロコピー共有メモリを使います。

```csharp
[VivariumCommand("heatmap.allocate", Throws = typeof(StudioError))]
public TensorRef AllocateHeatmap(VivariumRequestContext ctx, int width = 128, int height = 128)
{
    _document.EnsureUiThread();
    if (width is < 4 or > 2048 || height is < 4 or > 2048)
    {
        throw new VivariumDomainException<StudioError>(
            new StudioError.ValidationFailed("ヒートマップサイズは 4 〜 2048 の範囲で指定してください。"));
    }
    using SharedTensor<float> tensor = ctx.AllocTensor<float>([height, width], clientReadOnly: false);
    return tensor.Descriptor;
}

[VivariumCommand("heatmap.commit", Throws = typeof(StudioError))]
public void CommitHeatmap(VivariumRequestContext ctx, TensorRef tensor)
{
    _document.EnsureUiThread();
    if (tensor.Shape.Length != 2)
    {
        throw new VivariumDomainException<StudioError>(
            new StudioError.ValidationFailed("2 次元 [height, width] テンソルを指定してください。"));
    }
    int height = checked((int)tensor.Shape[0]);
    int width = checked((int)tensor.Shape[1]);
    using SharedTensor<float> view = ctx.PinTensor<float>(tensor);
    float[] copy = view.AsReadOnlySpan().ToArray();
    RunMutating(() => _document.SetHeatmapCore(width, height, copy));
}
```

`CommitHeatmap` では `ctx.PinTensor<float>(tensor)` でリースをピン留めして OS マッピングの生存を保証したうえで `float[]` スナップショットを取り、Undo 履歴に安全に残せるようにします。

## 4. `MainWindow` で UI スレッド同期・実行ログ・非同期終了を組む

`MainWindow` コンストラクタ（`samples/VivariumSharp.WpfSample/MainWindow.xaml.cs`）では、`CaptureUiSynchronizationContext(marshalQueries: true)` を指定してホストを起動します。

```csharp
VivariumHostOptions options = new VivariumHostOptions
{
    WindowTitle = "VivariumSharp WPF Studio",
    EnableSessionDiscovery = true,
    AllowInteractiveTransactions = true,
}.CaptureUiSynchronizationContext(marshalQueries: true);

_host = _contract.CreateHost(options);
_host.Start();

Closed += async (_, _) =>
{
    // UI スレッドをブロックしないよう同期 Dispose() ではなく DisposeAsync() を使う。
    await _host.DisposeAsync().ConfigureAwait(false);
    try { if (Directory.Exists(_sdkDir)) Directory.Delete(_sdkDir, recursive: true); } catch (IOException) { }
};
```

スクリプト実行時の `OnOutput` コールバックはバックグラウンドの読み取りスレッドから呼ばれるため、`Dispatcher.InvokeAsync` 経由で `LogBox` へ追記します。

```csharp
VivariumScriptResult result = await _host.RunScriptAsync(new VivariumScriptOptions
{
    ScriptPath = path,
    SdkDirectory = _sdkDir,
    Timeout = TimeSpan.FromSeconds(60),
    OnOutput = line => Dispatcher.InvokeAsync(() => AppendLog(line.Line)),
}).ConfigureAwait(true);
```

## 5. 3 つの Python プラグインを確認する

`samples/VivariumSharp.WpfSample/Plugins/` には、次の 3 本が同梱されています。

### スパイラル配置（対話型トランザクション = Undo 1 回分）

`01_spiral_layout.py` は実験的（Experimental / Opt-in）な `interactive=True` のトランザクションで 12 個の図形を追加します（ホスト側の `AllowInteractiveTransactions = true` が必要です。既定のアイドルタイムアウトは 30 秒です）。

```python
import math
import vivarium_studio

with vivarium_studio.connect() as app:
    with app.transaction("Spiral Layout", interactive=True):
        for i in range(12):
            angle = i * 0.55
            radius = 40.0 + i * 16.0
            x = 340.0 + math.cos(angle) * radius
            y = 280.0 + math.sin(angle) * radius
            kind = (
                vivarium_studio.ShapeKind.CIRCLE
                if i % 2 == 0
                else vivarium_studio.ShapeKind.RECT
            )
            app.canvas.add_item(
                name=f"Node-{i}",
                kind=kind,
                x=x,
                y=y,
                size=24.0,
                color_hex="#38BDF8",
            )
```

### ゼロコピー 2D ヒートマップ

`02_zero_copy_heatmap.py` は NumPy 導入環境では `as_numpy()`、未導入環境では標準 `as_memoryview()` に自動フォールバックして波紋干渉パターンを書き込み、`tensor.flush()` 後に `commit` を呼びます。

### 外部プロセスからのセッションアタッチ

`03_external_attach_demo.py` は `VIVARIUM_STUDIO_PIPE` / `VIVARIUM_STUDIO_TOKEN` 環境変数を持たない外部プロセスを模擬し、`discover_sessions()` と `connect()` だけで稼働中の WPF ウィンドウへ図形を 1 件追加します。

```python
import os
import vivarium_studio

session_dir = os.environ.get("VIVARIUM_STUDIO_SESSION_DIR")
sessions = vivarium_studio.discover_sessions(session_base_dir=session_dir)
assert sessions, "稼働中セッションが見つかりません。"

with vivarium_studio.connect(session_base_dir=session_dir) as app:
    app.canvas.add_item(
        name="FromExternalAttach",
        kind=vivarium_studio.ShapeKind.DIAMOND,
        x=120.0,
        y=120.0,
    )
```

## 次のステップ

- `marshalQueries: false` で読み取りクエリを並列化する判断基準は [UI スレッドへ安全にマーシャリングする](../how-to/marshal-ui-thread.md) を参照してください。
- 外部 VS Code / Jupyter の型補完設定は [稼働中のアプリへ VS Code / Jupyter から接続する](../how-to/attach-vscode-jupyter.md) を参照してください。
- アプリに CPython を同梱して配布するには [ポータブル CPython を同梱・配布する](../how-to/bundle-portable-python.md) を参照してください。
