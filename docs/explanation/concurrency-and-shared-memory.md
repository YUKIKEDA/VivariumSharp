---
sidebar_label: 並行実行と共有メモリ所有権
sidebar_position: 3
---

# 並行実行ゲートと共有メモリ所有権モデル

マルチスレッド通信・複数クライアント接続・対話型トランザクション・ゼロコピー共有メモリが同時に動作する状況で、順序逆転・デッドロック・ブロードキャスト詰まり・Use-After-Free を防ぐための内部不変条件を説明します。

## 1. FIFO チケット方式の Read/Write ゲート（`AsyncExecutionGate`）

非同期サーバーでロック待ちをバックグラウンドタスクに任せると、クライアントがパイプライン送信した「書き込み A → 読み取り B」の順序が OS スケジューリングで逆転し得ます。

`VivariumHost.ProcessSessionFrame` は、**フレーム受信ループ上で同期的に** `AsyncExecutionGate.EnqueueTicket(...)` を呼び出して FIFO キューへ登録します。

```mermaid
stateDiagram-v2
  [*] --> Idle: ホスト起動
  Idle --> Reading: Query チケット取得 (並列可)
  Reading --> Reading: 追加 Query 到着 (待機中 Writer なし)
  Reading --> Idle: 全 Reader 完了
  Idle --> Writing: Command / BatchTx チケット取得 (排他)
  Writing --> Idle: Writer 完了
  Idle --> InteractiveTx: rpc.tx.begin (単一セッション専有)
  InteractiveTx --> InteractiveTx: 所有セッションの Command / Query を直列実行
  InteractiveTx --> Idle: commit / rollback / timeout / 切断
```

不変条件は次の 4 点です。

- **Writer 飢餓防止**: FIFO キュー先頭に Writer チケットがある場合、後続の Reader は先回り実行せず順番を待ちます。
- **制御系バイパス**: `rpc.ping`、`rpc.shm.alloc`、`rpc.shm.release`、`$/cancelRequest` はゲートを通らず即時処理されます。
- **対話型トランザクション専有（Experimental / Opt-in）**: ホスト側で `AllowInteractiveTransactions = true` を明示設定した場合のみ `rpc.tx.begin` が受理され、`ownerSessionId` 以外の全リクエストはトランザクション終了まで待機します（既定 `false` 時は `-32004` で即時拒否）。
- **強制ロールバック経路**: `InteractiveTransactionTimeout`（既定 `30s`）超過時や所有セッション切断時の `ForceRollbackInteractiveTxAsync` は `bypassInteractiveTxWait: true` でゲートへ割り込み、ハングした対話型トランザクションを確実に回収します。

## 2. 単一 FIFO 送信チャネルと滞留対策

応答と通知（`$/progress`・`rpc.event`）を別々のチャネルやスレッドから送信すると、タスク完了直前に送った `$/progress(1.0)` が直後の RPC 応答フレームに追い越される競合が発生します。

`ClientSession` は応答・進捗通知・イベント通知を**単一の無制限 FIFO チャネル**へ投入し、1 つの送信ループ（`WriterLoopAsync`）から順番に書き出します。これにより、`$/progress(1.0)` が RPC 応答より前に到達することが構造上保証されます。

一方、読み取りを停止したクライアントがメモリを際限なく消費したり、他セッションへのイベント配信を止めたりしないよう、通知フレームのみ `_bufferedNotifications` をアトミック計測します。`MaxBufferedNotificationsPerSession`（既定 `4096`）を超過した通知は非ブロッキングで破棄し、RPC 応答フレーム自体は破棄しません。

## 3. Python 側の二重スレッド分離（再入 RPC デッドロック防止）

Python の `RpcConnection` は、受信処理を次の 2 スレッドに分離しています。

1. **`_reader_thread`**: ソケット／Named Pipe からフレームを読み、RPC 応答 Future を解決し、イベント・進捗通知を `_callback_queue` へ投入する。
2. **`_callback_thread`**: `_callback_queue` からコールバックを順に取り出して実行する。

この分離により、ユーザーが `on_progress` やイベントリスナーの内部から別の同期 RPC（例: 状態再取得クエリ）を呼び出しても、`_reader_thread` がブロックされないためデッドロックしません。また `call_raw` は `on_progress` 指定時に `_drain_enqueued_callbacks()` で投入済み進捗コールバックの完了を待機してから戻り値を返します。

## 4. 1 リース = 1 OS マッピングと参照カウント

すべての共有メモリ領域を 1 つの巨大な共有ファイルから切り出す方式は、別セッションの機密データや解放済み領域へのアクセスリスクを伴います。VivariumSharp は **1 リース = 1 OS マッピング**（Windows は `Local\vivarium-<hex>`、POSIX は `0600` ファイル）を採用しています。

### 参照カウント規則

- ホストのリーステーブルが確保時に基本参照 `1` を保持します。
- C# 側で `PinLease` / `PinTensor<T>` を呼ぶたびに参照カウントを `+1` し、`SharedBlob.Dispose()` / `SharedTensor<T>.Dispose()` で `-1` します。
- Python 側が `rpc.shm.release` を呼ぶか切断すると、リーステーブルの基本参照 `1` が減算されます。
- 参照カウントが `0` に到達した時点でのみ OS マッピングと POSIX バッキングファイルを破棄します。

このため、Python 側が先にリリースまたはクラッシュしても、C# 側が `using SharedTensor<T> view = ctx.PinTensor<T>(tensor);` を保持している限り Use-After-Free は発生しません。

### 0 バイト仮想リースとクォータ

OS の `MemoryMappedFile` や Python の `mmap` はサイズ `0` のマッピングを拒否します。そのため `0` バイトの `BlobRef` / 空テンソルは実マッピングを作成せず仮想エントリとして管理します。ただし、大量作成によるテーブル枯渇を防ぐため、`MaxLeasesPerSession`（既定 `1024`）の件数上限には含めます。

### Python DLPack `PyCapsule` と遅延解放

`SharedTensor.__dlpack__()` は `"dltensor"` という名前の `PyCapsule` を返します。PyTorch などの消費側ライブラリがカプセルを受け取ると、カプセル名は `"used_dltensor"` へ変更され、所有権は消費側へ移ります。`SharedTensor.close()` や `with` 終了時にまだエクスポート済みビュー（`memoryview` / NumPy / DLPack テンソル）が生存して `BufferError` が発生した場合、`weakref.finalize` によりビュー回収後にファイルハンドルと `rpc.shm.release` を遅延解放します。

## 5. 不変条件と自動検証テストの対応

ここで説明した各不変条件は、`tests/VivariumSharp.E2ETests/PythonE2ETests.cs` および `tests/VivariumSharp.Tests/SharedMemoryTests.cs` で毎回検証しています。

| 不変条件 | 主な検証対象 |
| --- | --- |
| 対話型トランザクションの単一所有・アイドル自動ロールバック・`os._exit(99)` 切断ロールバック | `PythonE2ETests.Transactions_BatchRollback_IdleTimeoutRollback_AndAbruptKillRollback` |
| `$/progress(1.0)` が直後の RPC 応答より前に到達する単一 FIFO 順序保証 | `PythonE2ETests.SyncAndAsync_FullRoundtrip_TypesErrorsEventsProgressAndCancel` |
| 実行中と重複する JSON-RPC `id` を元処理保護付きで `-32600` 拒否 | `PythonE2ETests`（敵対的適合テスト） |
| 滞留クライアントでの非ブロッキング通知上限ドロップ | `PythonE2ETests`（敵対的適合テスト） |
| `0` バイト仮想リースのクォータ計測・所有権違反の拒否・DLPack `PyCapsule` 検証 | `SharedMemoryTests` / `PythonE2ETests` |

## 関連ページ

- [ゼロコピーテンソルとバイナリを送受信する](../how-to/zero-copy-tensors.md)
- [トランザクションと自動ロールバックを実装する](../how-to/transactions-and-rollback.md)
- [共有メモリ（Blob / Tensor）リファレンス](../reference/csharp-shared-memory.md)
