---
sidebar_label: Host・Options・Context・Transaction
sidebar_position: 2
---

# C# リファレンス: Host・Options・Context・Transaction

## `VivariumHost`

アウトオブプロセス Python プラグインホストです。`IDisposable` および `IAsyncDisposable` を実装します。

### プロパティ・定数

| メンバー | 型 | 説明 |
| --- | --- | --- |
| `ProtocolVersion` | `const string` | サポートするワイヤプロトコルバージョン（`"1.0"`）。 |
| `Endpoint` | `string` | `Start()` 後のアクティブな Named Pipe / Unix Domain Socket パス。 |
| `AuthToken` | `string` | 認証トークン（既定は暗号学的 256-bit 乱数）。 |
| `InstanceId` | `string` | セッションディスカバリ JSON のホスト固有 ID。 |
| `SessionFilePath` | `string` | 書き出されたセッション JSON パス。無効時は空文字列。 |
| `PackageName` | `string` | 契約パッケージ名。 |

### メソッド

| メソッド | 説明 |
| --- | --- |
| `Start()` | IPC リスナーを起動し、必要に応じてセッション JSON を登録します。 |
| `Stop()` | ホストを同期停止します（UI スレッドでは `StopAsync()` を使用）。 |
| `StopAsync()` / `StopAsync(TimeSpan timeout)` | ホストを非同期停止し、セッション・スクリプトを終了します。 |
| `PublishEventJson(string topic, ReadOnlySpan<byte> payloadJson)` | 認証済み全クライアントへイベントを非ブロッキング送信します。 |
| `ReportProgress(ulong reqId, double progress, string? message = null)` | 指定リクエストへ `$/progress` 通知を送ります。 |
| `AllocBlob(int byteLength, bool clientReadOnly = false, ulong ownerSessionId = 0)` | ゼロコピー `SharedBlob` を確保します。 |
| `AllocTensor<T>(ReadOnlySpan<long> shape, bool clientReadOnly = false, ulong ownerSessionId = 0)` | `T` から `dtype` を自動導出して `SharedTensor<T>` を確保します。 |
| `PinLease(string leaseId)` | 既存リース ID をピン留めして `SharedBlob` を返します。 |
| `PinTensor<T>(TensorRef descriptor)` | 既存リース ID を検証・ピン留めして `SharedTensor<T>` を返します。 |
| `SpawnScript(VivariumScriptOptions options)` | 監視付き Python スクリプトをバックグラウンド起動します。 |
| `KillScript(ulong scriptId)` | 起動中スクリプトと子孫プロセスツリーを終了します。 |
| `RunScriptAsync(VivariumScriptOptions options, CancellationToken cancellationToken = default)` | スクリプトを実行し、終了結果を待機します。 |
| `StreamScriptAsync(VivariumScriptOptions options, CancellationToken cancellationToken = default)` | スクリプトの stdout / stderr を `IAsyncEnumerable<VivariumScriptOutputLine>` で受信します。 |
| `Dispose()` / `DisposeAsync()` | リソースを解放します。 |

```csharp
await using VivariumHost host = contract.CreateHost(new VivariumHostOptions
{
    WindowTitle = "My App",
    EnableSessionDiscovery = true,
});
host.Start();
await foreach (VivariumScriptOutputLine line in host.StreamScriptAsync(new VivariumScriptOptions
{
    ScriptPath = "plugin.py",
    SdkDirectory = sdkDir,
}))
{
    Console.WriteLine(line.Line);
}
```

## `VivariumHostOptions`

| メンバー | 型 | 説明 |
| --- | --- | --- |
| `DefaultMaxFrameBytes` | `const int` | 既定の最大フレームサイズ（64 MiB）。 |
| `DefaultMaxLeasesPerSession` | `const int` | 既定の 1 セッションあたり最大リース数（1024）。 |
| `CustomEndpoint` | `string?` | カスタム Pipe / Socket パス。 |
| `CustomAuthToken` | `string?` | 明示認証トークン。 |
| `WindowTitle` | `string?` | セッションディスカバリおよび `rpc.ping` に公開するタイトル。 |
| `EnableSessionDiscovery` | `bool` | ライブセッション JSON の書き出しを有効化。 |
| `SessionDiscoveryBaseDir` | `string?` | ディスカバリ JSON 保存ルートオーバーライド。 |
| `SharedMemoryDir` | `string?` | Linux / macOS 共有メモリファイル配置先オーバーライド。 |
| `XdgRuntimeDir` | `string?` | Linux / macOS ソケット配置先オーバーライド。 |
| `MaxFrameBytes` | `int` | 最大フレーム長（バイト）。 |
| `MaxConcurrentSessions` | `int` | 同時接続セッション上限（`0` は無制限）。 |
| `MaxBufferedNotificationsPerSession` | `int` | 1 セッションあたりの最大通知キュー件数（既定 `4096`）。 |
| `CommandScheduler` | `TaskScheduler?` | コマンドおよびトランザクション実行先スケジューラ。 |
| `QueryScheduler` | `TaskScheduler?` | クエリ実行先スケジューラ。 |
| `MaxLeasesPerSession` | `int` | 1 セッションあたり最大共有メモリリース数。 |
| `MaxShmBytesPerSession` | `long` | 1 セッションあたり最大共有メモリバイト数（`0` は無制限）。 |
| `MaxTotalShmBytes` | `long` | ホスト全体最大共有メモリバイト数（`0` は無制限）。 |
| `InteractiveTransactionTimeout` | `TimeSpan` | 対話型トランザクションのアイドル自動ロールバック時間。 |
| `HandshakeTimeout` | `TimeSpan` | 未認証接続を切断するタイムアウト（既定 15 秒）。 |
| `OnSessionClosed` | `Action<ulong>?` | セッション切断時コールバック。 |
| `CaptureUiSynchronizationContext(bool marshalQueries = true)` | `VivariumHostOptions` | 現在スレッドの `SynchronizationContext` を取得しスケジューラへ設定。 |

```csharp
var opts = new VivariumHostOptions
{
    MaxConcurrentSessions = 8,
    InteractiveTransactionTimeout = TimeSpan.FromSeconds(30),
}.CaptureUiSynchronizationContext(marshalQueries: false);
```

## `VivariumRequestContext`

ハンドラの任意の引数位置で受け取れるリクエストコンテキストです。

| メンバー | 型 | 説明 |
| --- | --- | --- |
| `Host` | `VivariumHost` | 親ホストインスタンス。 |
| `ReqId` | `ulong` | 内部リクエスト相関 ID。 |
| `TxId` | `ulong` | アクティブなトランザクション ID（トランザクション外は `0`）。 |
| `SessionId` | `ulong` | 呼び出し元セッション ID。 |
| `CancellationToken` | `CancellationToken` | 協調キャンセルトークン。 |
| `Progress` | `IProgress<VivariumProgress>` | 進捗レポーター。 |
| `ReportProgress(double progress, string? message = null)` | `void` | `$/progress` を直接送信。 |
| `AllocBlob(int byteLength, bool clientReadOnly = false)` | `SharedBlob` | 呼び出し元セッション所有の `SharedBlob` を確保。 |
| `AllocTensor<T>(ReadOnlySpan<long> shape, bool clientReadOnly = false)` | `SharedTensor<T>` | 呼び出し元セッション所有の `SharedTensor<T>` を確保。 |
| `PinLease(string leaseId)` | `SharedBlob` | 既存リースをピン留め。 |
| `PinTensor<T>(TensorRef descriptor)` | `SharedTensor<T>` | 既存テンソル記述子を検証・ピン留め。 |

```csharp
[VivariumCommand("job.run")]
public BlobRef RunJob(VivariumRequestContext ctx)
{
    ctx.ReportProgress(0.5, "半分完了");
    using SharedBlob blob = ctx.AllocBlob(128);
    return blob.Descriptor;
}
```

## `VivariumProgress`

`readonly record struct VivariumProgress(double Progress, string? Message = null)`

```csharp
progress.Report(new VivariumProgress(0.75, "処理中"));
```

## `IVivariumTransactionHandler`

| メソッド | 説明 |
| --- | --- |
| `BeginAsync(ulong txId, string label, CancellationToken cancellationToken)` | トランザクション開始時に呼ばれます。 |
| `CommitAsync(ulong txId, CancellationToken cancellationToken)` | コミット時に呼ばれます。 |
| `RollbackAsync(ulong txId, CancellationToken cancellationToken)` | 失敗・明示中止・タイムアウト・切断時に呼ばれます。 |

## `VivariumContractDescriptor` / `VivariumMethodDescriptor`

Source Generator が内部利用する契約登録型です。通常は `CreateHost()` 経由で自動生成されます。

- `VivariumContractDescriptor`: `PackageName`, `EnvPrefix`, `AppFolder`, `Methods`
- `VivariumMethodDescriptor`: `Method`, `IsQuery`, `Invoke`
