---
sidebar_label: UI スレッドへマーシャリングする
sidebar_position: 1
---

# UI スレッドへ安全にマーシャリングする

WPF / WinUI 3 / Avalonia / WinForms の UI スレッド所有オブジェクト（`ObservableCollection<T>`、`DependencyObject`、コントロール）を RPC ハンドラから安全に操作します。

## 前提知識

- [Host・Options・Context・Transaction リファレンス](../reference/csharp-host-and-context.md)
- [並行実行ゲートと共有メモリ所有権モデル](../explanation/concurrency-and-shared-memory.md)

## 手順: `CaptureUiSynchronizationContext` を設定する

1. UI スレッド上（`Window` コンストラクタ、`Loaded` イベント、または `DispatcherQueue` 初期化後）で [`VivariumHostOptions.CaptureUiSynchronizationContext`](../reference/csharp-host-and-context.md#vivariumhostoptions) を呼びます。
2. ウィンドウ終了時は同期 `Stop()` / `Dispose()` を呼ばず、`await host.DisposeAsync()` を呼びます。

```csharp
VivariumHostOptions options = new VivariumHostOptions
{
    WindowTitle = "My Desktop Studio",
    EnableSessionDiscovery = true,
}.CaptureUiSynchronizationContext(marshalQueries: true);

await using VivariumHost host = contract.CreateHost(options);
host.Start();
```

`SynchronizationContext.Current` が `null` のスレッド（`Task.Run` やコンソールアプリの既定スレッドなど）で `CaptureUiSynchronizationContext` を呼ぶと `InvalidOperationException` が送出されます。

## 分岐: `marshalQueries` の選び方

| 選択 | 動作 | 適するケース |
| --- | --- | --- |
| `marshalQueries: true`（既定） | コマンド・トランザクション・クエリのすべてを UI スレッドへ送出する | クエリが `ObservableCollection<T>` や UI コントロールを直接読む場合 |
| `marshalQueries: false` | コマンドとトランザクションのみ UI スレッドへ送り、クエリはスレッドプールで並列実行する | UI 状態とは別の不変スナップショットやロック保護モデルからクエリを返す場合 |

UI 描画が重いアプリで大量の読み取りクエリを捌く場合は、読み取り専用の不変スナップショットを `Interlocked.Exchange` 等で更新し、`marshalQueries: false` を選びます。

## ヘッドレステスト環境での設定

WPF の `Application.OnStartup` などでウィンドウを表示する前にホストを起動する場合、ディスパッチャ用の `SynchronizationContext` を明示設定してから `CaptureUiSynchronizationContext` を呼びます。

```csharp
// WPF ヘッドレス実行時（STA スレッド）
SynchronizationContext.SetSynchronizationContext(
    new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));

VivariumHostOptions options = new VivariumHostOptions()
    .CaptureUiSynchronizationContext(marshalQueries: true);
```

## 非 UI アプリで単一スレッドアクター直列化を行う

GUI を持たないサービスやコンソールアプリでコマンドとトランザクションだけを排他スケジューラ上で直列化し、クエリは並列実行したい場合は `ConcurrentExclusiveSchedulerPair` を渡します。

```csharp compile
using System.Threading.Tasks;
using VivariumSharp;

namespace SchedulerGuide;

internal static class SchedulerFactory
{
    public static VivariumHostOptions CreateActorOptions()
    {
        var pair = new ConcurrentExclusiveSchedulerPair();
        return new VivariumHostOptions
        {
            CommandScheduler = pair.ExclusiveScheduler,
            QueryScheduler = pair.ConcurrentScheduler,
        };
    }
}
```

## デッドロックを防ぐ 3 つの原則

1. **UI スレッド上で `host.Stop()` / `host.Dispose()` を呼ばない**: 停止処理は進行中 RPC タスクの完了を待機します。UI スレッドを同期ブロックすると、UI スレッドへマーシャリング待ちのハンドラが完了できずデッドロックします。必ず `await host.StopAsync()` または `await host.DisposeAsync()` を使います。
2. **`OnOutput` から UI を直接触らない**: [`VivariumScriptOptions.OnOutput`](../reference/csharp-python-and-bundler.md#vivariumscriptoptions) はバックグラウンドのパイプ読み取りスレッドから呼ばれます。WPF では `Dispatcher.InvokeAsync(...)` 経由で UI を更新します。
3. **ハンドラ内で `RunScriptAsync(...).Wait()` を呼ばない**: 同一ホストへ再入するスクリプトを同期待機すると実行ゲートと競合します。必ず `await` を使うか、別ボタン・非同期イベントから起動します。

## 関連ページ

- [WPF デスクトップアプリに組み込む](../tutorials/wpf-desktop-plugin.md)
- [Python スクリプトを監視実行・ストリーミングする](supervise-and-stream-scripts.md)
