---
sidebar_label: Host・Options・Context・Transaction
sidebar_position: 2
---

# C# リファレンス: Host・Options・Context・Transaction

すべての型は `VivariumSharp` 名前空間に定義されています。設計背景は [並行実行ゲートと共有メモリ所有権モデル](../explanation/concurrency-and-shared-memory.md) を参照してください。

## `VivariumHost`

アウトオブプロセス Python プラグインホストです。`IDisposable` と `IAsyncDisposable` を実装します。

```csharp
public sealed class VivariumHost : IDisposable, IAsyncDisposable
```

### コンストラクタ

| シグネチャ | 引数 | 説明 |
| --- | --- | --- |
| `VivariumHost(VivariumContractDescriptor contract, VivariumHostOptions? options = null, IVivariumTransactionHandler? transactionHandler = null)` | `contract`: 生成記述子、`options`: 設定、`transactionHandler`: 任意の Tx 実装 | 通常は生成メソッド `CreateHost` から呼び出します。 |

### 定数・プロパティ

| メンバー | 型 | 既定値 / 説明 |
| --- | --- | --- |
| `ProtocolVersion` | `const string` | `"1.0"`。サポートするワイヤプロトコルバージョン。 |
| `Endpoint` | `string` | `Start()` 後に有効になる Named Pipe または Unix Domain Socket パス。起動前は空文字列。 |
| `AuthToken` | `string` | 認証トークン文字列。未指定時は暗号学的 256-bit 乱数（64 文字 hex）。 |
| `InstanceId` | `string` | `<packageName>-<pid>-<rand8>` 形式のホスト固有識別子。 |
| `SessionFilePath` | `string` | 書き出したセッションディスカバリ JSON のパス。無効時は空文字列。 |
| `PackageName` | `string` | 契約記述子の Python パッケージ名。 |

### メソッド

| シグネチャ | 戻り値 | 例外 / 説明 |
| --- | --- | --- |
| `Start()` | `void` | IPC リスナー・受付ループ・任意のディスカバリ JSON 書き出しを開始。既起動／破棄済み時は `InvalidOperationException` / `ObjectDisposedException`。 |
| `Stop()` | `void` | タイムアウト 5 秒で同期停止。UI スレッドからは使用禁止。 |
| `StopAsync()` | `Task` | タイムアウト 5 秒で非同期停止。 |
| `StopAsync(TimeSpan timeout)` | `Task` | 冪等な非同期停止。全リスナー・セッション・スクリプトを停止し `timeout` まで待機。 |
| `PublishEventJson(string topic, ReadOnlySpan<byte> payloadJson)` | `void` | 認証済み全セッションへ `rpc.event` を非ブロッキング送信。 |
| `ReportProgress(ulong reqId, double progress, string? message = null)` | `void` | 対象リクエストへ `$/progress` を送信（`0.0..1.0` クランプ）。 |
| `AllocBlob(int byteLength, bool clientReadOnly = false, ulong ownerSessionId = 0)` | `SharedBlob` | 共有メモリバイトバッファを確保（`ownerSessionId = 0` はホスト所有）。 |
| `AllocTensor<T>(ReadOnlySpan<long> shape, bool clientReadOnly = false, ulong ownerSessionId = 0)` | `SharedTensor<T>` | `T : unmanaged` から `dtype` を導出しテンソルを確保。 |
| `PinLease(string leaseId)` | `SharedBlob` | 既存リースの参照カウントを `+1` してビューを返却。 |
| `PinBlob(BlobRef descriptor)` | `SharedBlob` | 既存 `BlobRef` スライスの `OffsetBytes` / `ByteLength` を検証してピン留めビューを返却。 |
| `PinTensor<T>(TensorRef descriptor)` | `SharedTensor<T>` | 既存リースをピン留めし、`BlobRef` スライス境界・`dtype`・形状・連続性を検証。 |
| `ReleaseLease(string leaseId)` | `bool` | 指定リースの基本参照を解放（ピン留め中ビューがある場合は全ビュー破棄後に実メモリ回収）。 |
| `SpawnScript(VivariumScriptOptions options)` | `ulong` | 監視付き Python スクリプトをバックグラウンド起動しスクリプト ID を返却。 |
| `KillScript(ulong scriptId)` | `void` | 対象スクリプトと子孫プロセスツリーを終了。 |
| `RunScriptAsync(VivariumScriptOptions options, CancellationToken cancellationToken = default)` | `Task<VivariumScriptResult>` | スクリプトを実行し終了結果を待機。 |
| `StreamScriptAsync(VivariumScriptOptions options, CancellationToken cancellationToken = default)` | `IAsyncEnumerable<VivariumScriptOutputLine>` | stdout / stderr 行を逐次非同期ストリームとして受信。 |
| `Dispose()` | `void` | ホストを同期停止して共有メモリ・タイマーを解放。 |
| `DisposeAsync()` | `ValueTask` | ホストを非同期停止して共有メモリ・タイマーを解放。 |

### 使用例

```csharp compile
using System;
using System.Threading.Tasks;
using VivariumSharp;

namespace RefHost;

internal static class HostExample
{
    public static async Task RunAsync(VivariumHost host, string scriptPath, string sdkDir)
    {
        host.Start();
        await foreach (VivariumScriptOutputLine line in host.StreamScriptAsync(new VivariumScriptOptions
        {
            ScriptPath = scriptPath,
            SdkDirectory = sdkDir,
            Timeout = TimeSpan.FromSeconds(30),
        }).ConfigureAwait(false))
        {
            Console.WriteLine(line.Line);
        }
        await host.StopAsync().ConfigureAwait(false);
    }
}
```

関連: [UI スレッドへ安全にマーシャリングする](../how-to/marshal-ui-thread.md) / [Python スクリプトを監視実行・ストリーミングする](../how-to/supervise-and-stream-scripts.md)

## `VivariumHostOptions`

`VivariumHost` の待受・認証・スケジューリング・クォータ・タイムアウトを設定します。

```csharp
public sealed class VivariumHostOptions
```

### 定数・プロパティ

| メンバー | 型 | 既定値 | 説明 |
| --- | --- | --- | --- |
| `DefaultMaxFrameBytes` | `const int` | `67108864` (64 MiB) | 既定の最大フレームサイズ定数。 |
| `DefaultMaxLeasesPerSession` | `const int` | `1024` | 既定の 1 セッションあたり最大リース数定数。 |
| `DefaultMaxPendingResponsesPerSession` | `const int` | `8192` | 既定の 1 セッションあたり最大待機 RPC 応答件数定数。 |
| `DefaultMaxBatchCommands` | `const int` | `4096` | 既定のバッチトランザクション最大コマンド数定数。 |
| `CustomEndpoint` | `string?` | `null` | カスタム Named Pipe パスまたは Unix Domain Socket パス（POSIX では通常ファイル・symlink 不可、`0700` ディレクトリ配下推奨）。 |
| `CustomAuthToken` | `string?` | `null` | 明示認証トークン。`null` 時は 256-bit 乱数。 |
| `WindowTitle` | `string?` | `null` | ディスカバリ JSON と `rpc.ping` に公開するタイトル。 |
| `EnableSessionDiscovery` | `bool` | `false` | 外部接続用セッション JSON 書き出しを有効化。 |
| `SessionDiscoveryBaseDir` | `string?` | `null` | ディスカバリ JSON ルートディレクトリオーバーライド。 |
| `SharedMemoryDir` | `string?` | `null` | POSIX 共有メモリファイル配置先オーバーライド（例: `/dev/shm/...`）。 |
| `XdgRuntimeDir` | `string?` | `null` | POSIX Unix Domain Socket 配置先オーバーライド。 |
| `MaxFrameBytes` | `int` | `DefaultMaxFrameBytes` | LSP `Content-Length` 最大ペイロードバイト数。 |
| `MaxConcurrentSessions` | `int` | `0` | 同時接続上限（`0` は無制限）。 |
| `MaxBufferedNotificationsPerSession` | `int` | `4096` | セッションあたりの最大通知キュー件数。超過時は新規通知を非ブロッキング破棄。 |
| `MaxPendingResponsesPerSession` | `int` | `DefaultMaxPendingResponsesPerSession` | セッションあたりの最大待機 RPC 応答件数。超過時は受信停止クライアントとみなし切断（`0` は無制限）。 |
| `MaxBatchCommands` | `int` | `DefaultMaxBatchCommands` | 単一バッチトランザクションの最大コマンド数（`0` は無制限）。 |
| `RequestTimeout` | `TimeSpan` | `TimeSpan.Zero` | 単一 RPC リクエストの最大実行時間（超過時は `-32003`、`Zero` は無制限）。 |
| `CommandScheduler` | `TaskScheduler?` | `null` | コマンドとトランザクションコールバックの実行先スケジューラ。 |
| `QueryScheduler` | `TaskScheduler?` | `null` | クエリの実行先スケジューラ。`null` 時はスレッドプール。 |
| `MaxLeasesPerSession` | `int` | `DefaultMaxLeasesPerSession` | 1 セッションあたり最大共有メモリリース数（`0` バイトリース含む）。 |
| `MaxShmBytesPerSession` | `long` | `0` | 1 セッションあたり最大共有メモリバイト数（`0` は無制限）。 |
| `MaxTotalShmBytes` | `long` | `0` | ホスト全体最大共有メモリバイト数（`0` は無制限）。 |
| `AllowInteractiveTransactions` | `bool` | `false` | **Experimental / Opt-in**: 対話型トランザクション（`rpc.tx.begin`）を許可します。既定は無効（`-32004` 拒否）で、バッチトランザクションは常に有効です。 |
| `InteractiveTransactionTimeout` | `TimeSpan` | `30s` | 対話型トランザクションのアイドル自動ロールバック時間（`Zero` 以下は無制限）。 |
| `HandshakeTimeout` | `TimeSpan` | `15s` | 未認証接続を切断するタイムアウト。 |
| `IncludeExceptionDetails` | `bool` | `true` | 未処理例外の元メッセージを `-32603` 等へ含めるかどうか。`false` 時は汎用メッセージへ置換。 |
| `OnSessionClosed` | `Action<ulong>?` | `null` | セッション切断時に呼ばれるコールバック。 |

### メソッド

| シグネチャ | 戻り値 | 例外 / 説明 |
| --- | --- | --- |
| `CaptureUiSynchronizationContext(bool marshalQueries = true)` | `VivariumHostOptions` | 現在スレッドの `SynchronizationContext` を取得し `CommandScheduler`（および `marshalQueries` が `true` なら `QueryScheduler`）へ設定。`SynchronizationContext.Current` が `null` の場合は `InvalidOperationException`。 |

### 使用例

```csharp compile
using System;
using VivariumSharp;

namespace RefHost;

internal static class OptionsExample
{
    public static VivariumHostOptions Build() => new()
    {
        WindowTitle = "Analysis Studio",
        EnableSessionDiscovery = true,
        MaxConcurrentSessions = 8,
        MaxShmBytesPerSession = 256L * 1024 * 1024,
        InteractiveTransactionTimeout = TimeSpan.FromSeconds(30),
        HandshakeTimeout = TimeSpan.FromSeconds(10),
    };
}
```

関連: [稼働中のアプリへ VS Code / Jupyter から接続する](../how-to/attach-vscode-jupyter.md)

## `VivariumRequestContext`

個別の RPC 呼び出しに関連付けられるコンテキストです。ハンドラの任意の位置へ引数宣言すると自動注入されます。

```csharp
public sealed class VivariumRequestContext
```

### プロパティ

| 名前 | 型 | 説明 |
| --- | --- | --- |
| `Host` | `VivariumHost` | 親ホストインスタンス。 |
| `ReqId` | `ulong` | ホスト内部のリクエスト相関 ID。 |
| `TxId` | `ulong` | 実行中トランザクション ID。トランザクション外は `0`。 |
| `SessionId` | `ulong` | 呼び出し元セッション ID。 |
| `CancellationToken` | `CancellationToken` | `$/cancelRequest` またはホスト停止で発火するトークン。 |
| `Progress` | `IProgress<VivariumProgress>` | 進捗レポーター。 |

### メソッド

| シグネチャ | 戻り値 | 説明 |
| --- | --- | --- |
| `ReportProgress(double progress, string? message = null)` | `void` | `$/progress` 通知を送信。 |
| `AllocBlob(int byteLength, bool clientReadOnly = false)` | `SharedBlob` | 呼び出し元セッション所有の `SharedBlob` を確保。 |
| `AllocTensor<T>(ReadOnlySpan<long> shape, bool clientReadOnly = false)` | `SharedTensor<T>` | 呼び出し元セッション所有の `SharedTensor<T>` を確保。 |
| `PinLease(string leaseId)` | `SharedBlob` | 既存リースをピン留めして取得。 |
| `PinBlob(BlobRef descriptor)` | `SharedBlob` | 既存 `BlobRef` スライスの境界を検証してピン留め取得。 |
| `PinTensor<T>(TensorRef descriptor)` | `SharedTensor<T>` | 既存テンソル記述子を検証・ピン留めして取得。 |
| `ReleaseLease(string leaseId)` | `bool` | 呼び出し元セッションが所有するリースの基本参照を解放。 |

### 使用例

```csharp compile
using VivariumSharp;

namespace RefHost;

[VivariumContract("ctx_demo")]
public sealed partial class CtxContract
{
    [VivariumCommand("job.run")]
    public BlobRef Run(VivariumRequestContext ctx)
    {
        ctx.ReportProgress(0.5, "半分完了");
        using SharedBlob blob = ctx.AllocBlob(64, clientReadOnly: false);
        return blob.Descriptor;
    }
}
```

関連: [ゼロコピーテンソルとバイナリを送受信する](../how-to/zero-copy-tensors.md)

## `VivariumProgress`

RPC 呼び出しまたはバンドラ構築の進捗通知を表す値型です。

```csharp
public readonly record struct VivariumProgress(double Progress, string? Message = null);
```

| プロパティ | 型 | 既定値 | 説明 |
| --- | --- | --- | --- |
| `Progress` | `double` | 必須 | 完了割合（ホスト送信時に `0.0` 〜 `1.0` にクランプ、`NaN` は `0.0`）。 |
| `Message` | `string?` | `null` | 任意の状態メッセージ。 |

### 使用例

```csharp compile
using System;
using VivariumSharp;

namespace RefHost;

internal static class ProgressExample
{
    public static void Notify(IProgress<VivariumProgress> progress) =>
        progress.Report(new VivariumProgress(0.75, "処理中"));
}
```

関連: [型付きドメインエラー・進捗通知・キャンセルを実装する](../how-to/errors-progress-cancellation.md)

## `IVivariumTransactionHandler`

バッチ・対話型トランザクションのライフサイクルコールバックインターフェースです。契約クラス自身が実装すると `CreateHost()` で自動登録されます。

```csharp
public interface IVivariumTransactionHandler
```

### メソッド

| シグネチャ | 戻り値 | 説明 |
| --- | --- | --- |
| `BeginAsync(ulong txId, string label, CancellationToken cancellationToken)` | `Task` | トランザクション開始時に呼ばれます。 |
| `CommitAsync(ulong txId, CancellationToken cancellationToken)` | `Task` | コミット時に呼ばれます。失敗時は `RollbackAsync` が呼ばれます。 |
| `RollbackAsync(ulong txId, CancellationToken cancellationToken)` | `Task` | 明示中止・例外・アイドルタイムアウト・切断時に呼ばれます。 |

### 使用例

```csharp compile
using System.Threading;
using System.Threading.Tasks;
using VivariumSharp;

namespace RefHost;

public sealed class NoOpTxHandler : IVivariumTransactionHandler
{
    public Task BeginAsync(ulong txId, string label, CancellationToken cancellationToken) => Task.CompletedTask;
    public Task CommitAsync(ulong txId, CancellationToken cancellationToken) => Task.CompletedTask;
    public Task RollbackAsync(ulong txId, CancellationToken cancellationToken) => Task.CompletedTask;
}
```

関連: [トランザクションと自動ロールバックを実装する](../how-to/transactions-and-rollback.md)

## `VivariumContractDescriptor`

Source Generator が契約メタデータとメソッドテーブルを `VivariumHost` へ渡すための記述子です。

```csharp
public sealed class VivariumContractDescriptor
```

### コンストラクタ・プロパティ

| メンバー | 型 | 説明 |
| --- | --- | --- |
| `VivariumContractDescriptor(string packageName, string envPrefix, string appFolder, IReadOnlyList<VivariumMethodDescriptor> methods)` | ctor | 必須引数が `null` / 空白の場合は `ArgumentException` / `ArgumentNullException`。 |
| `PackageName` | `string` | Python ゲストパッケージ名。 |
| `EnvPrefix` | `string` | 接続環境変数接頭辞。 |
| `AppFolder` | `string` | ディスカバリフォルダ名。 |
| `Methods` | `IReadOnlyList<VivariumMethodDescriptor>` | 登録済み RPC メソッド一覧。 |

関連: [ゼロリフレクション Source Generator の設計](../explanation/zero-reflection-source-generator.md)

## `VivariumMethodDescriptor`

`VivariumContractDescriptor` に登録される単一 RPC メソッドの実行エントリです。

```csharp
public readonly record struct VivariumMethodDescriptor(
    string Method,
    bool IsQuery,
    Func<VivariumRequestContext, ReadOnlyMemory<byte>, Task<byte[]>> Invoke);
```

| プロパティ | 型 | 説明 |
| --- | --- | --- |
| `Method` | `string` | ワイヤ上の RPC メソッド名。 |
| `IsQuery` | `bool` | 読み取り専用クエリの場合 `true`、コマンドの場合 `false`。 |
| `Invoke` | `Func<VivariumRequestContext, ReadOnlyMemory<byte>, Task<byte[]>>` | UTF-8 JSON params を受け取り、UTF-8 JSON result を返すディスパッチデリゲート。 |

関連: [並行実行ゲートと共有メモリ所有権モデル](../explanation/concurrency-and-shared-memory.md)
