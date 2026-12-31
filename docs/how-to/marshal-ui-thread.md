---
sidebar_label: UI スレッドへマーシャリングする
sidebar_position: 1
---

# UI スレッドへ安全にマーシャリングする

WPF / WinUI / Avalonia などの UI スレッドに親和性がある状態を RPC ハンドラから操作する場合、`VivariumHostOptions.CaptureUiSynchronizationContext` を使用します。

## 手順

1. UI スレッド上で `CaptureUiSynchronizationContext` を呼び出します。
2. 終了時は同期 `Stop()` ではなく `await host.DisposeAsync()` または `await host.StopAsync()` を使用します。

```csharp
VivariumHostOptions options = new VivariumHostOptions
{
    WindowTitle = "My Desktop Studio",
    EnableSessionDiscovery = true,
}.CaptureUiSynchronizationContext(marshalQueries: true);

VivariumHost host = contract.CreateHost(options);
host.Start();

// ウィンドウ終了時（UI スレッドをブロックしない）
Closed += async (_, _) => await host.DisposeAsync().ConfigureAwait(false);
```

## 読み取りクエリを並列化したい場合

スレッドセーフな読み取りモデルを別途保持している場合は `marshalQueries: false` を指定します。コマンドとトランザクションコールバックのみが UI スレッドへマーシャリングされ、`[VivariumQuery]` はスレッドプールで並列実行されます。
